using System.Text;

namespace CqrsLens;

internal static class ProjectCycleDiffWriter
{
    internal static void Write(StringBuilder markdown, ProjectCycleDiff? evidence, AnalysisResult? head, string? ciRoot)
    {
        if (evidence is null) return;
        if (evidence.Note is not null)
        {
            markdown.AppendLine($"> {evidence.Note}.").AppendLine();
            return;
        }

        string File(string path) => ReportGenerator.TableCell(head is null ? path : CiPath.Relative(head, path, ciRoot));
        markdown.AppendLine("### Added project references on cycles").AppendLine();
        markdown.AppendLine("Inspect each added `ProjectReference` and follow the return path. Rows are edges, not additional findings.");
        markdown.AppendLine();
        markdown.AppendLine("| Added reference | Return path | Context |");
        markdown.AppendLine("| --- | --- | --- |");
        foreach (var edge in evidence.Rows)
        {
            var context = edge.ReturnPath.Count == 1 ? "Self-reference"
                : edge.Joint ? "Uses other added references" : "Unchanged return path";
            if (edge.AlreadyCyclic) context = "Already cyclic; " + context.ToLowerInvariant();
            markdown.AppendLine($"| {File(edge.Source)} → {File(edge.Target)} | {string.Join(" → ", edge.ReturnPath.Select(File))} | {context} |");
        }
        markdown.AppendLine();
        if (evidence.Rows.Count < evidence.Count)
            markdown.AppendLine($"Showing {evidence.Rows.Count} of {evidence.Count} added references on cycles.").AppendLine();
    }
}
