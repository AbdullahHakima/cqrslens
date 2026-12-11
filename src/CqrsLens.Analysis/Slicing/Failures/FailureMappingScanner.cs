using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Finds failure → HTTP status mappings in source: exception-handler and middleware switches, <c>catch</c> blocks,
/// <c>typeof(X), Handler</c> dictionaries, Hellang <c>MapToStatusCode&lt;X&gt;</c>, and Ardalis <c>ResultStatus</c> /
/// ErrorOr <c>ErrorType</c> switches. A mapping is an arm that starts at a key and holds a status before the next key.
/// </summary>
internal static partial class FailureMappingScanner {
    private const int MaxArmLength = 800;
    private const string ExceptionType = @"(?:[A-Za-z_]\w*\.)*(?<ex>[A-Za-z_]\w*Exception)";

    [GeneratedRegex(@"\bcase\s+" + ExceptionType + @"\b" +
                    @"|(?<![\w.])" + ExceptionType + @"(?:\s+@?[A-Za-z_]\w*)?\s*(?:when\b[^=;{}]*)?=>" +
                    @"|\bcatch\s*\(\s*" + ExceptionType + @"\b" +
                    @"|\btypeof\s*\(\s*" + ExceptionType + @"\s*\)\s*,\s*(?<method>[A-Za-z_]\w*)\s*[}),]" +
                    @"|\bMapToStatusCode\s*<\s*" + ExceptionType + @"\s*>\s*\(" +
                    @"|(?:\bcase\s+)?\bResultStatus\s*\.\s*(?<rs>[A-Za-z_]\w*)\s*(?:=>|:)" +
                    @"|(?:\bcase\s+)?\bErrorType\s*\.\s*(?<et>[A-Za-z_]\w*)\s*(?:=>|:)",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"[\s>\]?]$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DeclarationPrefixRegex();

    /// <summary>A failure → status mapping found in a file, before the scan-specific project and location are attached.</summary>
    private sealed record Mapping(string Failure, int StatusCode, int Index);

    /// <summary>Mappings per file: a pure function of the file's text and mask, reused for unchanged files (docs/design/incremental-rescans.md).</summary>
    private static readonly FileMemo<SourceMask, Mapping[]> MappingsByFile = new();

    internal static void Scan(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result) {
        // The text search and regex matching are per file and pure; they run in parallel and are added in file order (P7.2).
        var found = new Mapping[]?[parsedFiles.Count];
        Parallel.For(0, parsedFiles.Count, i => {
            var (file, _, mask) = parsedFiles[i];
            if (LooksRelevant(file.Code)) found[i] = MappingsByFile.Get(mask, _ => FindMappings(file.Code, mask));
        });
        for (var i = 0; i < parsedFiles.Count; i++) {
            if (found[i] is not { Length: > 0 } mappings) continue;
            var (file, _, _) = parsedFiles[i];
            var code = file.Code;
            var owner = ProjectLocator.FindOwningProject(result.Projects, file.Path);
            if (owner is not null && TestProjectDiscovery.IsTestProject(owner)) continue;
            foreach (var mapping in mappings) {
                result.ExceptionMappings.Add(new ExceptionMappingInfo {
                    Failure = mapping.Failure, StatusCode = mapping.StatusCode, ProjectName = owner?.Name ?? file.ProjectName,
                    Location = SourceLocation.Create(file.Path, result.RootPath, code, mapping.Index),
                });
            }
        }
    }

    private static Mapping[] FindMappings(string code, SourceMask mask) {
        var mappings = new List<Mapping>();
        var keys = DeepSliceSyntax.SafeMatches(KeyRegex(), code).Where(m => mask.IsCode(m.Index)).ToList();
        for (var i = 0; i < keys.Count; i++) {
            var key = keys[i];
            var failure = key.Groups["ex"].Success ? key.Groups["ex"].Value
                : key.Groups["rs"].Success ? "Result." + key.Groups["rs"].Value
                : "Error." + key.Groups["et"].Value;
            if (failure is "Exception" or "Result.Ok" or "Result.Created" or "Result.NoContent" or "Error.None") continue;
            int? status;
            if (key.Groups["method"].Success) {
                status = StatusInMethod(code, mask, key.Groups["method"].Value);
            } else {
                var armStart = key.Index + key.Length;
                var armEnd = Math.Min(code.Length, Math.Min(i + 1 < keys.Count ? keys[i + 1].Index : int.MaxValue, armStart + MaxArmLength));
                if (key.Value.StartsWith("catch", StringComparison.Ordinal)) armEnd = Math.Min(armEnd, CatchBlockEnd(code, mask, armStart));
                status = FailureStatusConventions.FirstStatus(code, mask, armStart, armEnd);
            }
            if (status is not { } code4xx5xx || code4xx5xx < 400) continue;
            mappings.Add(new Mapping(failure, code4xx5xx, key.Index));
        }
        return mappings.ToArray();
    }

    private static int CatchBlockEnd(string code, SourceMask mask, int from) {
        var close = code.IndexOf(')', from);
        var open = close < 0 ? -1 : code.IndexOf('{', close);
        var end = open < 0 ? -1 : mask.FindMatchingBrace(open);
        return end < 0 ? code.Length : end;
    }

    private static bool LooksRelevant(string code) =>
        code.Contains("Exception", StringComparison.Ordinal) || code.Contains("ResultStatus", StringComparison.Ordinal) ||
        code.Contains("ErrorType", StringComparison.Ordinal);

    /// <summary>Status set by the method named in a <c>{ typeof(X), HandleX }</c> dictionary entry, declared in the same file.</summary>
    private static int? StatusInMethod(string code, SourceMask mask, string method) {
        var pattern = new Regex(@"\b" + Regex.Escape(method) + @"\s*(?:<[^<>()]*>)?\s*\(", RegexOptions.None, TimeSpan.FromSeconds(2));
        foreach (var m in DeepSliceSyntax.SafeMatches(pattern, code)) {
            if (!mask.IsCode(m.Index) || m.Index == 0 || !DeclarationPrefixRegex().IsMatch(code[Math.Max(0, m.Index - 1)..m.Index])) continue;
            var before = code[..m.Index].TrimEnd();
            if (before.EndsWith('.') || before.EndsWith("new", StringComparison.Ordinal) || before.EndsWith(',') || before.EndsWith('{')) continue;
            var openParen = m.Index + m.Length - 1;
            var closeParen = DeepSliceSyntax.FindMatchingParen(code, mask, openParen);
            if (closeParen < 0) continue;
            var end = DeepSliceSyntax.FindMethodEnd(code, mask, closeParen + 1, code.Length);
            if (FailureStatusConventions.FirstStatus(code, mask, closeParen + 1, end) is { } status) return status;
        }
        return null;
    }
}
