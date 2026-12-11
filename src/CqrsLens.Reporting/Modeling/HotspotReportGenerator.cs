using System.Text;
using System.Text.Json;

namespace CqrsLens;

/// <summary>JSON and Markdown output for <c>--hotspots</c> (R9).</summary>
public static class HotspotReportGenerator {
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
        WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string GenerateJson(HotspotReport report) => JsonSerializer.Serialize(new {
        report.Since, report.ChurnSource, report.Reason, shallow = report.Shallow ? true : (bool?)null, report.CommitsRead,
        note = Note(report), hotspots = report.Hotspots,
    }, JsonOptions);

    public static string GenerateMarkdown(HotspotReport report) {
        var md = new StringBuilder();
        md.AppendLine("# Slice Hotspots").AppendLine();
        md.AppendLine(Note(report) ?? $"Churn: commits since \"{report.Since}\" that touched a slice's files ({report.CommitsRead} commits read). Score = commits × handler lines.").AppendLine();
        md.AppendLine(report.ChurnSource == HotspotReport.SourceGit
            ? "| Slice | Handler lines | Commits | Authors | Score |" : "| Slice | Handler lines |");
        md.AppendLine(report.ChurnSource == HotspotReport.SourceGit ? "| --- | ---: | ---: | ---: | ---: |" : "| --- | ---: |");
        foreach (var h in report.Hotspots) {
            var name = h.Request.Replace("|", "\\|", StringComparison.Ordinal);
            md.AppendLine(report.ChurnSource == HotspotReport.SourceGit
                ? $"| {name} | {h.HandlerLines} | {h.Commits} | {h.Authors} | {h.Score} |" : $"| {name} | {h.HandlerLines} |");
        }
        return md.ToString();
    }

    private static string? Note(HotspotReport report) {
        if (report.ChurnSource == HotspotReport.SourceUnavailable)
            return $"Git history is unavailable ({report.Reason}); slices are ranked by handler size only.";
        return report.Shallow
            ? $"This is a shallow clone, so churn is limited to the fetched history ({report.CommitsRead} commits since \"{report.Since}\")." : null;
    }
}
