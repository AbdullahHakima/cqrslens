using System.Xml.Linq;

namespace CqrsLens;

/// <summary>Parses Visual Studio TRX test results safely using <see cref="SafeXmlLoader"/> (DTD/XXE-prohibited and size-bounded).</summary>
public static class TrxTestResultsParser {
    private const int MaxErrorMessageLength = 500;
    public static TrxTestSummary ParseFile(string path) {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ParseDocument(SafeXmlLoader.LoadDocument(path), path);
    }
    public static TrxTestSummary Parse(TextReader reader, string displayPath) {
        ArgumentNullException.ThrowIfNull(reader); ArgumentNullException.ThrowIfNull(displayPath);
        return ParseDocument(SafeXmlLoader.ParseDocument(reader), displayPath);
    }
    private static TrxTestSummary ParseDocument(XDocument document, string sourceFile) {
        if (document.Root is null || !string.Equals(document.Root.Name.LocalName, "TestRun", StringComparison.Ordinal))
            throw new InvalidDataException("Expected a TRX <TestRun> root element.");
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        var byMethod = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var unitTest in document.Root.Elements().Where(e => e.Name.LocalName == "TestDefinitions").SelectMany(d => d.Elements()).Where(u => u.Name.LocalName == "UnitTest"))
        {
            string? id = unitTest.Attribute("id")?.Value?.Trim(), unitName = unitTest.Attribute("name")?.Value?.Trim();
            var tm = unitTest.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            var rawClass = tm?.Attribute("className")?.Value?.Trim();
            if (string.IsNullOrEmpty(rawClass)) continue;
            var comma = rawClass.IndexOf(',');
            var cleanClass = (comma >= 0 ? rawClass[..comma] : rawClass).Trim().Replace('+', '.');
            if (cleanClass.Length == 0) continue;
            if (!string.IsNullOrEmpty(id)) byId.TryAdd(id, cleanClass);
            var methodAttr = tm?.Attribute("name")?.Value?.Trim() ?? unitName;
            if (!string.IsNullOrEmpty(methodAttr)) byMethod[methodAttr] = byMethod.TryGetValue(methodAttr, out var ex) && ex != cleanClass ? null : cleanClass;
        }
        var results = new List<TrxUnitTestResult>();
        int passed = 0, failed = 0, skipped = 0;
        foreach (var unit in document.Root.Elements().Where(e => e.Name.LocalName == "Results").SelectMany(r => r.Elements()).Where(u => u.Name.LocalName == "UnitTestResult"))
        {
            var testName = unit.Attribute("testName")?.Value?.Trim();
            if (string.IsNullOrEmpty(testName)) testName = "<unknown>";
            else {
                var pIdx = testName.IndexOf('(');
                var head = pIdx > 0 ? testName[..pIdx] : testName;
                if (!head.Contains('.', StringComparison.Ordinal)) {
                    var testId = unit.Attribute("testId")?.Value?.Trim();
                    string? cls = (!string.IsNullOrEmpty(testId) && byId.TryGetValue(testId, out var idCls)) ? idCls
                        : (byMethod.TryGetValue(head, out var mCls) || byMethod.TryGetValue(testName, out mCls)) ? mCls : null;
                    if (!string.IsNullOrEmpty(cls)) testName = $"{cls}.{testName}";
                }
            }
            var outcome = unit.Attribute("outcome")?.Value?.Trim() switch {
                var o when string.Equals(o, "Passed", StringComparison.OrdinalIgnoreCase) => "passed",
                var o when string.Equals(o, "Failed", StringComparison.OrdinalIgnoreCase) => "failed",
                var o when string.Equals(o, "NotExecuted", StringComparison.OrdinalIgnoreCase) || string.Equals(o, "Inconclusive", StringComparison.OrdinalIgnoreCase) => "skipped",
                _ => "other",
            };
            if (outcome == "passed") passed++; else if (outcome == "failed") failed++; else if (outcome == "skipped") skipped++;
            var dur = unit.Attribute("duration")?.Value?.Trim();
            results.Add(new(testName, outcome, string.IsNullOrEmpty(dur) ? null : dur, ExtractErrorMessage(unit)));
        }
        return new(sourceFile, results.Count, passed, failed, skipped, results);
    }
    private static string? ExtractErrorMessage(XElement unitResult) {
        var raw = unitResult.Elements().Where(e => e.Name.LocalName == "Output").SelectMany(o => o.Elements()).Where(e => e.Name.LocalName == "ErrorInfo")
            .SelectMany(ei => ei.Elements()).FirstOrDefault(m => m.Name.LocalName == "Message")?.Value
            ?? unitResult.Descendants().Where(e => e.Name.LocalName == "ErrorInfo").SelectMany(ei => ei.Elements()).FirstOrDefault(m => m.Name.LocalName == "Message")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = raw.Trim();
        return t.Length > MaxErrorMessageLength ? t[..MaxErrorMessageLength] : t;
    }
}
