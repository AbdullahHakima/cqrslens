using System.Text;

namespace CqrsLens;

/// <summary>Compact Markdown intended for $GITHUB_STEP_SUMMARY. The full architecture report remains the primary artifact; this surfaces counts and actionable findings next to the job log.</summary>
public static class SummaryGenerator {
    public static string Generate(AnalysisResult result, string? ciRoot = null) => Generate(result, ciRoot, diff: null);
    internal static string Generate(AnalysisResult result, string? ciRoot, ArchitectureDiff? diff) {
        var markdown = new StringBuilder();
        SummaryCountsWriter.Write(markdown, result, diff);
        SummaryChecksWriter.Write(markdown, result, ciRoot);
        markdown.AppendLine();
        SummaryDiagnosticsWriter.Write(markdown, result, ciRoot);
        return markdown.ToString();
    }

    internal static class SummaryChecksWriter {
        private const int MaxNewFindings = 10; private const int MaxKnownFindings = 5;
        public static void Write(StringBuilder markdown, AnalysisResult result, string? ciRoot) {
            markdown.AppendLine("### Architecture checks");
            markdown.AppendLine();
            if (result.Checks.Count == 0) { markdown.AppendLine("All checks passed."); return; }
            var newChecks = result.BaselineApplied ? result.Checks.Where(finding => !finding.IsKnown).ToList() : result.Checks;
            var knownChecks = result.BaselineApplied ? result.Checks.Where(finding => finding.IsKnown).ToList() : new List<CheckFinding>();
            WriteCounts(markdown, result, newChecks, knownChecks);
            markdown.AppendLine();
            AppendFindings(markdown, result, ciRoot, "New findings", newChecks, MaxNewFindings);
            if (knownChecks.Count > 0) AppendFindings(markdown, result, ciRoot, "Known findings", knownChecks, MaxKnownFindings);
        }
        private static void WriteCounts(StringBuilder markdown, AnalysisResult result, IReadOnlyList<CheckFinding> newChecks,
            IReadOnlyList<CheckFinding> knownChecks) {
            var newErrors = newChecks.Count(finding => finding.Severity == CheckSeverity.Error);
            var newWarnings = newChecks.Count - newErrors;
            if (result.BaselineApplied) {
                markdown.AppendLine($"**{newErrors}** new error(s), **{newWarnings}** new warning(s); " + $"{knownChecks.Count} known finding(s) from the baseline.");
                if (newChecks.Count == 0) { markdown.AppendLine(); markdown.AppendLine("No new findings."); }
                return;
            }
            markdown.AppendLine($"**{newErrors}** error(s), **{newWarnings}** warning(s).");
        }
        private static void AppendFindings(StringBuilder markdown, AnalysisResult result, string? ciRoot,
            string title, IReadOnlyList<CheckFinding> findings, int limit) {
            if (findings.Count == 0) return;
            markdown.AppendLine($"#### {title}");
            markdown.AppendLine();
            markdown.AppendLine("| Severity | Rule | Finding | Location |");
            markdown.AppendLine("| --- | --- | --- | --- |");
            foreach (var finding in findings.Take(limit)) {
                var severity = finding.Severity == CheckSeverity.Error ? "error" : "warning";
                var location = finding.Location is null ? "—" : ReportGenerator.TableCell($"{CiPath.Relative(result, finding.Location.File, ciRoot)}:" +
                        $"{finding.Location.Line}:{finding.Location.Column}");
                markdown.AppendLine($"| {severity} | {ReportGenerator.TableCell(finding.Code)} | " + $"{ReportGenerator.TableCell(finding.Message)} | {location} |");
            }
            if (findings.Count > limit) {
                markdown.AppendLine();
                markdown.AppendLine($"_…and {findings.Count - limit} more in the full report._");
            }
            markdown.AppendLine();
        }
    }

    internal static class SummaryCountsWriter {
        public static void Write(StringBuilder markdown, AnalysisResult result, ArchitectureDiff? diff) {
            markdown.AppendLine("## CqrsLens architecture summary");
            markdown.AppendLine();
            markdown.AppendLine($"Scanned **{result.Projects.Count}** project(s) with the " +
                $"**{ReportGenerator.InlineText(result.ScannerName)}** scanner on " + $"{result.GeneratedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.");
            markdown.AppendLine();
            markdown.AppendLine("| Requests | Handlers | Validators | Behaviors | DbContexts |");
            markdown.AppendLine("| ---: | ---: | ---: | ---: | ---: |");
            markdown.AppendLine($"| {result.Requests.Count} | {result.Handlers.Count} | {result.Validators.Count} | " +
                $"{result.Behaviors.Count} | {result.DbContexts.Count} |");
            markdown.AppendLine();
            if (diff is null) return;
            markdown.AppendLine("### Architecture diff");
            markdown.AppendLine();
            markdown.AppendLine(ReportGenerator.InlineText(ArchitectureDiffer.FormatConsoleSummary(diff)));
            markdown.AppendLine();
        }
    }

    internal static class SummaryDiagnosticsWriter {
        private const int MaxDiagnostics = 5;
        public static void Write(StringBuilder markdown, AnalysisResult result, string? ciRoot) {
            markdown.AppendLine("### Scan diagnostics");
            markdown.AppendLine();
            if (result.Diagnostics.Count == 0) { markdown.AppendLine("No scan diagnostics."); return; }
            var errors = result.Diagnostics.Count(diagnostic => diagnostic.Severity == AnalysisDiagnosticSeverity.Error);
            var warnings = result.Diagnostics.Count(diagnostic => diagnostic.Severity == AnalysisDiagnosticSeverity.Warning);
            var info = result.Diagnostics.Count - errors - warnings;
            markdown.AppendLine($"{errors} error(s), {warnings} warning(s), {info} info item(s).");
            foreach (var diagnostic in result.Diagnostics.Take(MaxDiagnostics)) {
                var badge = diagnostic.Severity switch { AnalysisDiagnosticSeverity.Error => "❌", AnalysisDiagnosticSeverity.Warning => "⚠️", _ => "ℹ️", };
                var location = diagnostic.Location is null ? ""
                    : $" ({ReportGenerator.CodeSpan($"{CiPath.Relative(result, diagnostic.Location.File, ciRoot)}:{diagnostic.Location.Line}")})";
                markdown.AppendLine($"- {badge} **{ReportGenerator.InlineText(diagnostic.Code)}** — " + $"{ReportGenerator.InlineText(diagnostic.Message)}{location}");
            }
            if (result.Diagnostics.Count > MaxDiagnostics)
                markdown.AppendLine($"- …and {result.Diagnostics.Count - MaxDiagnostics} more in the full report.");
        }
    }
}
