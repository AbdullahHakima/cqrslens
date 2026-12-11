using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Finds the places in a code span that raise a failure: <c>throw</c>, guard clauses, and failure-result factories.</summary>
internal static partial class FailureRaiseScanner {
    internal readonly record struct RaiseSite(string Failure, string Kind, int Index);

    [GeneratedRegex(@"\bthrow\s+new\s+(?:global::)?(?:[A-Za-z_]\w*\.)*(?<ex>[A-Za-z_]\w*Exception)\b" +
                    @"|\bthrow\s+(?:global::)?(?:[A-Za-z_]\w*\.)*(?<exf>[A-Za-z_]\w*Exception)\s*\.\s*[A-Za-z_]\w*\s*\(" +
                    @"|\bGuard\s*\.\s*Against\s*\.\s*(?<guard>[A-Za-z_]\w*)\s*[<(]" +
                    @"|(?<![\w.])(?<throwif>ArgumentNullException|ArgumentException|ArgumentOutOfRangeException|ObjectDisposedException|InvalidOperationException)\s*\.\s*ThrowIf\w*\s*\(" +
                    @"|(?<![\w.])Result(?:\s*<(?:[^<>()]|<[^<>()]*>)*>)?\s*\.\s*(?<result>NotFound|Invalid|Error|Conflict|Unauthorized|Forbidden|CriticalError|Unavailable|Fail)\s*\(" +
                    @"|(?<![\w.])Error\s*\.\s*(?<error>NotFound|Validation|Conflict|Unauthorized|Forbidden|Failure|Unexpected)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RaiseRegex();

    [GeneratedRegex(@"(?<![\w.])(?:this\s*\.\s*)?(?<recv>[A-Za-z_]\w*)\s*\??\s*\.\s*SaveChanges(?:Async)?\s*\(" +
                    @"|\.\s*(?<linq>First|Single|Last)(?:Async)?\s*(?:<[^<>();]*>)?\s*\(" +
                    @"|\.\s*(?<fv>ValidateAndThrow)(?:Async)?\s*(?:<[^<>();]*>)?\s*\(" +
                    @"|\.\s*(?<http>EnsureSuccessStatusCode)\s*\(" +
                    @"|(?<![\w.])(?<parse>int|long|short|byte|decimal|double|float|Int16|Int32|Int64|Byte|Decimal|Double|Single|Guid|DateTime|DateTimeOffset|TimeSpan)\s*\.\s*Parse\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex FrameworkCallRegex();

    /// <summary>
    /// P5.3: exceptions documented as part of a framework call's contract (docs/design/failure-paths-2.md §4).
    /// <paramref name="isDbContextMember"/> says whether a receiver name is a member typed as a DbContext, so a repository's own
    /// <c>SaveChangesAsync</c> is not taken for EF Core's.
    /// </summary>
    internal static IEnumerable<RaiseSite> ScanFramework(string code, SourceMask mask, int start, int end, Func<string, bool> isDbContextMember) {
        end = Math.Min(end, code.Length);
        if (start < 0 || end <= start) yield break;
        var sites = new List<RaiseSite>();
        try {
            for (var m = FrameworkCallRegex().Match(code, start, end - start); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index)) continue;
                if (m.Groups["recv"].Success) {
                    if (!isDbContextMember(m.Groups["recv"].Value)) continue;
                    sites.Add(new RaiseSite("DbUpdateException", "framework", m.Index));
                    sites.Add(new RaiseSite("DbUpdateConcurrencyException", "framework", m.Index));
                }
                else if (m.Groups["linq"].Success) sites.Add(new RaiseSite("InvalidOperationException", "framework", m.Index));
                else if (m.Groups["fv"].Success) sites.Add(new RaiseSite("ValidationException", "framework", m.Index));
                else if (m.Groups["http"].Success) sites.Add(new RaiseSite("HttpRequestException", "framework", m.Index));
                else if (m.Groups["parse"].Success) sites.Add(new RaiseSite("FormatException", "framework", m.Index));
            }
        } catch (RegexMatchTimeoutException) { }
        foreach (var site in sites) yield return site;
    }

    internal static IEnumerable<RaiseSite> Scan(string code, SourceMask mask, int start, int end) {
        end = Math.Min(end, code.Length);
        if (start < 0 || end <= start) yield break;
        var sites = new List<RaiseSite>();
        try {
            for (var m = RaiseRegex().Match(code, start, end - start); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index)) continue;
                if (m.Groups["ex"].Success) sites.Add(new RaiseSite(m.Groups["ex"].Value, "exception", m.Index));
                else if (m.Groups["exf"].Success) sites.Add(new RaiseSite(m.Groups["exf"].Value, "exception", m.Index));
                else if (m.Groups["guard"].Success) sites.Add(new RaiseSite(GuardException(m.Groups["guard"].Value), "exception", m.Index));
                else if (m.Groups["throwif"].Success) sites.Add(new RaiseSite(m.Groups["throwif"].Value, "exception", m.Index));
                else if (m.Groups["result"].Success) sites.Add(new RaiseSite("Result." + m.Groups["result"].Value, "result", m.Index));
                else if (m.Groups["error"].Success) sites.Add(new RaiseSite("Error." + m.Groups["error"].Value, "result", m.Index));
            }
        } catch (RegexMatchTimeoutException) { }
        foreach (var site in sites) yield return site;
    }

    /// <summary>The exception an Ardalis.GuardClauses <c>Guard.Against.X</c> clause throws.</summary>
    private static string GuardException(string clause) => clause switch {
        "NotFound" => "NotFoundException",
        "Null" => "ArgumentNullException",
        "OutOfRange" or "EnumOutOfRange" or "Negative" or "NegativeOrZero" or "Zero" or "Default" => "ArgumentOutOfRangeException",
        _ => "ArgumentException",
    };
}
