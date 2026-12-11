using System.Runtime.CompilerServices;
using StatEntry = CqrsLens.Analyzer.AnalysisWorkspaceCache.StatEntry;

namespace CqrsLens;

/// <summary>
/// The files under a scan's root, listed once per scan (P6.2, docs/design/incremental-rescans.md).
/// <para>
/// Several phases walked the whole tree on their own (sources, Razor files, solution files, markup for entrypoints). When the analysis
/// cache is on, the scan already has a stat walk of every tracked input with the same folder rules (bin, obj, .git and node_modules
/// skipped, reparse points not followed), so the listings are filtered from it instead. Each listing reproduces the walk it replaces,
/// including its sort; when that sort would have to break a tie between two paths it cannot reproduce, or the extension is not
/// tracked, the original walk runs. With the cache off, every call is the original walk.
/// </para>
/// <para>Markup (.razor/.cshtml) text is also kept between scans, keyed by the stat walk's identity of the file.</para>
/// </summary>
internal sealed class ScanFiles {
    private static readonly ConditionalWeakTable<AnalysisResult, ScanFiles> ByResult = new();
    private static readonly HashSet<string> TrackedExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".cs", ".csproj", ".razor", ".cshtml", ".props", ".targets", ".sln", ".slnx", ".slnf",
    };
    private static readonly object MarkupGate = new();
    private static readonly Dictionary<string, (StatEntry Identity, string Text)> MarkupByPath = new(PathComparer.Ordinal);
    private const int MaxMarkupEntries = 50_000;
    private const long RecentTicks = 2 * TimeSpan.TicksPerSecond;

    private readonly string _root;
    private readonly List<string>? _underRoot;
    private readonly Dictionary<string, StatEntry>? _stats;

    private ScanFiles(string root, StatEntry[]? stats) {
        _root = root;
        if (stats is null) return;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        _underRoot = new List<string>(stats.Length);
        _stats = new Dictionary<string, StatEntry>(stats.Length, PathComparer.Ordinal);
        foreach (var stat in stats) {
            _stats[stat.FullPath] = stat;
            if (stat.FullPath.StartsWith(prefix, StringComparison.Ordinal)) _underRoot.Add(stat.FullPath);
        }
    }

    /// <summary>Makes <paramref name="stats"/> (the scan's stat walk, null when the cache is off) the listing source for this scan.</summary>
    internal static void Register(AnalysisResult result, string root, StatEntry[]? stats) => ByResult.AddOrUpdate(result, new ScanFiles(root, stats));

    /// <summary>The scan's listing; a result that no scan registered (tests, tools) gets the original walks.</summary>
    internal static ScanFiles For(AnalysisResult result) => ByResult.TryGetValue(result, out var files) ? files : new ScanFiles(result.RootPath, null);

    /// <summary>True when listings come from the scan's stat walk rather than fresh walks (tests).</summary>
    internal bool UsesStatWalk => _underRoot is not null;

    /// <summary>
    /// Non-MSBuild inputs of the workspace topology: compose files, <c>.proto</c> files and Dockerfiles (docs/design/cross-solution-microservices.md),
    /// sorted case-insensitively with an ordinal tie-break so the stat walk and a fresh walk list them in the same order.
    /// </summary>
    public List<string> WorkspaceInputs() {
        var files = _underRoot?.Where(p => IsWorkspaceInput(Path.GetFileName(p.AsSpan()))).ToList()
            ?? ProjectFileDiscovery.FindFiles(_root, static name => IsWorkspaceInput(name));
        files.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a, b) is var c && c != 0 ? c : string.CompareOrdinal(a, b));
        return files;
    }

    /// <summary>True for a file name the workspace topology reads; the analysis cache tracks these so an edit invalidates a warm result.</summary>
    internal static bool IsWorkspaceInput(ReadOnlySpan<char> name)
        => ComposeFileReader.IsComposeFileName(name) || Path.GetExtension(name).Equals(".proto", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase) ||
           name.EndsWith(".Dockerfile", StringComparison.OrdinalIgnoreCase);

    /// <summary>Same as <see cref="ProjectFileDiscovery.FindSourceFiles"/> for the root.</summary>
    public List<string> SourceFiles() => WithExtensions([".cs"]) ?? ProjectFileDiscovery.FindSourceFiles(_root);

    /// <summary>Same as <see cref="ProjectFileDiscovery.FindRazorFiles"/> for the root.</summary>
    public List<string> RazorFiles() => WithExtensions([".razor"]) ?? ProjectFileDiscovery.FindRazorFiles(_root);

    /// <summary>Same as <see cref="ProjectFileDiscovery.FindMatchingFiles"/> for the root with extensions only.</summary>
    public List<string> Matching(IReadOnlySet<string> extensions) =>
        WithExtensions(extensions) ?? ProjectFileDiscovery.FindMatchingFiles(_root, extensions, fileNames: null);

    /// <summary>
    /// The .cshtml and .razor files system-entrypoint discovery reads: every such file whose full path does not contain a bin, obj,
    /// node_modules or .git segment, each list sorted with <see cref="PathComparer.Ordinal"/>.
    /// </summary>
    public (List<string> Cshtml, List<string> Razor) EntrypointMarkup() {
        if (_underRoot is not null) {
            var cshtml = new List<string>();
            var razor = new List<string>();
            foreach (var path in _underRoot) {
                if (HasExcludedSegment(path)) continue;
                if (path.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)) cshtml.Add(path);
                else if (path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) razor.Add(path);
            }
            if (SortWithoutTies(cshtml, PathComparer.Ordinal) && SortWithoutTies(razor, PathComparer.Ordinal)) return (cshtml, razor);
        }
        return WalkEntrypointMarkup(_root);
    }

    /// <summary>A markup file's text, or null when it cannot be read. Unchanged files (same stat identity) are not read again.</summary>
    public string? ReadMarkup(string path) {
        if (_stats is null || !_stats.TryGetValue(path, out var identity)) return ApiEndpointDiscovery.TryReadMarkupFile(path);
        lock (MarkupGate) {
            if (MarkupByPath.TryGetValue(path, out var cached) && SameIdentity(identity, cached.Identity)) return cached.Text;
        }
        var text = ApiEndpointDiscovery.TryReadMarkupFile(path);
        // A file written within the last two seconds and not hashed by the walk has no trustworthy identity yet.
        if (text is null || (identity.Hash is null && DateTime.UtcNow.Ticks - identity.MtimeTicks < RecentTicks)) return text;
        lock (MarkupGate) {
            if (MarkupByPath.Count >= MaxMarkupEntries) MarkupByPath.Clear();
            MarkupByPath[path] = (identity, text);
        }
        return text;
    }

    private static bool SameIdentity(StatEntry current, StatEntry cached) {
        if (current.Length != cached.Length || current.MtimeTicks != cached.MtimeTicks) return false;
        if (current.Hash is null && cached.Hash is null) return DateTime.UtcNow.Ticks - current.MtimeTicks >= RecentTicks;
        return current.Hash is not null && cached.Hash is not null && current.Hash.AsSpan().SequenceEqual(cached.Hash);
    }

    private List<string>? WithExtensions(IEnumerable<string> extensions) {
        if (_underRoot is null) return null;
        var set = extensions as IReadOnlySet<string> ?? new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
        if (set.Any(e => !TrackedExtensions.Contains(e))) return null;
        var lookup = new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
        var files = _underRoot.Where(p => lookup.Contains(Path.GetExtension(p))).ToList();
        // The walks sort with OrdinalIgnoreCase (List.Sort); without ties the result does not depend on the walk's order.
        return SortWithoutTies(files, StringComparer.OrdinalIgnoreCase) ? files : null;
    }

    private static bool SortWithoutTies(List<string> files, StringComparer comparer) {
        files.Sort(comparer);
        for (var i = 1; i < files.Count; i++)
            if (comparer.Compare(files[i - 1], files[i]) == 0) return false;
        return true;
    }

    private static bool HasExcludedSegment(string path) {
        var norm = path.Replace('\\', '/');
        return norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase) || norm.Contains("/.git/", StringComparison.OrdinalIgnoreCase);
    }

    private static (List<string> Cshtml, List<string> Razor) WalkEntrypointMarkup(string root) {
        var cshtmlFiles = new List<string>();
        var razorFiles = new List<string>();
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root)) {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var p in Directory.EnumerateFiles(root, "*.*", opts)) {
                if (HasExcludedSegment(p)) continue;
                if (p.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)) cshtmlFiles.Add(p);
                else if (p.EndsWith(".razor", StringComparison.OrdinalIgnoreCase)) razorFiles.Add(p);
            }
            cshtmlFiles.Sort(PathComparer.Ordinal);
            razorFiles.Sort(PathComparer.Ordinal);
        }
        return (cshtmlFiles, razorFiles);
    }
}
