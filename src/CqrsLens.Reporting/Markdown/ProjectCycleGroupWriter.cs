using System.Text;

namespace CqrsLens;

internal static class ProjectCycleGroupWriter
{
    internal static void Write(StringBuilder md, AnalysisResult result)
    {
        if (!result.Checks.Any(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode)) return;

        var groups = ProjectLayerChecks.CyclicProjectGroups(result).ToList();
        if (groups.Count == 0) return;

        md.AppendLine();
        md.AppendLine("### Cyclic project groups");
        md.AppendLine();
        md.AppendLine("Each row groups mutually reachable projects across the scan" +
            (result.BaselineApplied ? ", including known cycles." : ".") +
            " Follow the sample loop to inspect the `ProjectReference` entries. The findings list can be capped; group membership is not.");
        md.AppendLine();
        md.AppendLine("| Size | Projects | Example reference loop |");
        md.AppendLine("| ---: | --- | --- |");
        foreach (var (members, example) in groups)
        {
            var projects = ReportGenerator.TableCell(string.Join(", ", members));
            var loop = ReportGenerator.TableCell(string.Join(" → ", example));
            md.AppendLine($"| {members.Count} | {projects} | {loop} |");
        }
        md.AppendLine();
    }
}
