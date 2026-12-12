using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Unicode;

namespace CqrsLens;

/// <summary>The files read for one analysis plus their shared text-parsing artifacts. Built once by <see cref="Analyzer"/> and passed to every scanner stage.</summary>
internal sealed class SourceWorkspace {
    public SourceWorkspace(IReadOnlyList<SourceFile> files, IReadOnlyList<ParsedSourceFile> parsedFiles,
        IReadOnlyDictionary<string, string>? parseContextByProject = null) {
        Files = files; ParsedFiles = parsedFiles;
        _parseContextByProject = parseContextByProject ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }
    private readonly IReadOnlyDictionary<string, string> _parseContextByProject;

    /// <summary>
    /// What, besides its own text, a file's parse depends on: its project's preprocessor symbol set. Files outside every project keep
    /// their directives, so they share the empty context.
    /// </summary>
    public string ParseContextFor(string? project) =>
        project is not null && _parseContextByProject.TryGetValue(project, out var key) ? key : "";
    public IReadOnlyList<SourceFile> Files { get; }

    /// <summary>Parsed files in stable path order. A file whose text parse failed has a null Scan.</summary>
    public IReadOnlyList<ParsedSourceFile> ParsedFiles { get; }
    public IEnumerable<ParsedSourceFile> SuccessfullyParsed => ParsedFiles.Where(f => f.Scan is not null && f.Mask is not null);
    internal static SourceWorkspace Build(string root, SourcePathFilter pathFilter, AnalysisResult result,
        Action<ScanProgress>? progress, Analyzer.PhaseRecorder phases,
        Func<string, string?, string, ParsedSourceFile?>? tryReuse = null, Func<string, bool>? projectScopeFilter = null, SourceOverlays? overlays = null) {
        overlays ??= SourceOverlays.None;
        progress?.Invoke(new ScanProgress("Reading source files", 1, 4, $"{result.Projects.Count} project(s)"));
        var files = ScanFiles.For(result).SourceFiles().Where(file => pathFilter.IsIncluded(
                Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/')) &&
                (projectScopeFilter is null || projectScopeFilter(file))).ToList();
        var ownership = new CompileItemOwnership(result.Projects);
        var symbolsByProject = result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => PreprocessorSymbols.For(g.First()), StringComparer.OrdinalIgnoreCase);
        var parseContextByProject = symbolsByProject.ToDictionary(kv => kv.Key, kv => kv.Value.Signature, StringComparer.OrdinalIgnoreCase);
        string ParseContext(string? project) => project is not null && parseContextByProject.TryGetValue(project, out var key) ? key : "";
        var owners = new Dictionary<string, string?>(PathComparer.Ordinal);
        var notCompiled = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        files = files.Where(file => {
            if (ownership.TryResolve(file, out var owner)) { owners[file] = owner?.Name; return true; }
            var dirOwner = ProjectLocator.FindOwningProject(result.Projects, file)?.Name ?? "";
            notCompiled[dirOwner] = notCompiled.GetValueOrDefault(dirOwner) + 1;
            return false;
        }).ToList();
        foreach (var (project, count) in notCompiled.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.SourceNotCompiledCode, AnalysisDiagnosticSeverity.Info,
                $"{count} source file(s) under `{project}` are not compiled by it (not listed in its <Compile> items, or removed with <Compile Remove>); they were not scanned.",
                null, project));
        result.DiscoveredFileCount = files.Count;
        // `files` is already sorted OrdinalIgnoreCase by FindSourceFiles; indexed arrays
        // preserve that exact order across Parallel.For without ConcurrentBag or re-sorting.
        var parallel = new ParallelOptions { CancellationToken = phases.Token };
        var reusedSlots = tryReuse is null ? null : new ParsedSourceFile?[files.Count];
        var readFiles = new SourceFile?[files.Count];
        var unreadable = new ConcurrentBag<string>();
        Parallel.For(0, files.Count, parallel, i => {
            var path = files[i];
            try {
                var project = owners[path];
                if (reusedSlots is not null && tryReuse!(path, project, ParseContext(project)) is { } cached) {
                    reusedSlots[i] = cached;
                    return;
                }
                var code = overlays.TryGet(path, out var overlay) ? overlay.Content : ReadFileTextFast(path);
                // Files outside every project keep their directives: their build symbols are unknown.
                if (project is not null && symbolsByProject.TryGetValue(project, out var symbols)) code = ConditionalCompilation.Apply(code, symbols.IsDefined);
                readFiles[i] = new SourceFile(path, code, project);
            } catch { unreadable.Add(path); }
        });
        foreach (var path in unreadable.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)) result.RecordSkippedFile(path);
        var sourceFiles = new List<SourceFile>(files.Count);
        var parsedSlots = new ParsedSourceFile?[files.Count];
        for (var i = 0; i < files.Count; i++) {
            if (reusedSlots?[i] is { } r) { sourceFiles.Add(r.File); parsedSlots[i] = r; }
            else if (readFiles[i] is { } rf) sourceFiles.Add(rf);
        }
        phases.Record("Read sources");
        progress?.Invoke(new ScanProgress("Parsing C# files", 1, 4, $"{sourceFiles.Count} file(s)"));
        var parseFailures = new ConcurrentBag<string>();
        if (reusedSlots is null) {
            Parallel.For(0, sourceFiles.Count, parallel, i => {
                var file = sourceFiles[i];
                try {
                    var mask = SourceMask.Build(file.Code);
                    parsedSlots[i] = new ParsedSourceFile(file, CSharpScanner.ScanText(file.Code, mask), mask);
                } catch { parseFailures.Add(file.Path); }
            });
        } else {
            var pending = new List<(int Slot, SourceFile File)>();
            for (var i = 0; i < files.Count; i++) {
                if (reusedSlots[i] is null && readFiles[i] is { } rf) pending.Add((i, rf));
            }
            Parallel.For(0, pending.Count, parallel, k => {
                var (targetSlot, file) = pending[k];
                try {
                    var mask = SourceMask.Build(file.Code);
                    parsedSlots[targetSlot] = new ParsedSourceFile(file, CSharpScanner.ScanText(file.Code, mask), mask);
                } catch { parseFailures.Add(file.Path); }
            });
        }
        foreach (var path in parseFailures.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) result.RecordSkippedFile(path);
        var parsed = new List<ParsedSourceFile>(sourceFiles.Count);
        foreach (var item in parsedSlots) { if (item is not null) parsed.Add(item); }
        var workspace = new SourceWorkspace(sourceFiles, parsed, parseContextByProject);
        phases.Record("Parse sources");
        return workspace;
    }

    /// <summary>Builds a workspace from in-memory sources (used by tests and MCP tools).</summary>
    internal static SourceWorkspace FromFiles(IReadOnlyList<SourceFile> files) {
        var parsed = files.Select(file => {
                var mask = SourceMask.Build(file.Code);
                return new ParsedSourceFile(file, CSharpScanner.ScanText(file.Code, mask), mask);
            }).ToList();
        return new SourceWorkspace(files, parsed);
    }
    private static string ReadFileTextFast(string path) {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        var lenLong = RandomAccess.GetLength(handle);
        if (lenLong <= 0 || lenLong > 512 * 1024) return File.ReadAllText(path);
        var len = (int)lenLong;
        var buf = ArrayPool<byte>.Shared.Rent(len);
        try {
            var total = 0;
            while (total < len) {
                var n = RandomAccess.Read(handle, buf.AsSpan(total, len - total), total);
                if (n == 0) break;
                total += n;
            }
            var span = buf.AsSpan(0, total);
            // Strip UTF-8 BOM if present; fall back for UTF-16/UTF-32 BOMs or non-UTF-8 encodings.
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span[3..];
            else if (span.Length >= 2 && ((span[0] == 0xFF && span[1] == 0xFE) || (span[0] == 0xFE && span[1] == 0xFF))) return File.ReadAllText(path);
            return Utf8.IsValid(span) ? Encoding.UTF8.GetString(span) : File.ReadAllText(path);
        } finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    internal sealed class ParsedSourceFile {
        public ParsedSourceFile(SourceFile file, CSharpScanner.FileScan? scan, SourceMask? mask) { File = file; Scan = scan; Mask = mask; }
        public SourceFile File { get; } public CSharpScanner.FileScan? Scan { get; }
        public SourceMask? Mask { get; }
    }
}
