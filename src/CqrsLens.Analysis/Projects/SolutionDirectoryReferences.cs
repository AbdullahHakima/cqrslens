using System.Collections.Frozen;

namespace CqrsLens;

/// <summary>Bind literal SolutionDir references only after the scan's project scope is known.</summary>
internal static class SolutionDirectoryReferences
{
    private const string Prefix = "$(SolutionDir)";
    internal static bool UsesProperty(string include) => include.Contains(Prefix, StringComparison.OrdinalIgnoreCase);

    internal static void Bind(AnalysisResult result, AnalysisOptions options)
    {
        var pending = result.Projects.Where(p => p.ReferenceIncludes.Any(UsesProperty)).ToList();
        if (pending.Count == 0) return;

        var byPath = result.Projects.ToDictionary(p => Path.GetFullPath(p.FilePath), PathComparer.Ordinal);
        var directories = FindDirectories(result, options);
        foreach (var project in pending)
        {
            var directory = options.SelectedSolutionDirectory ?? directories.GetValueOrDefault(project);
            var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var include in project.ReferenceIncludes.Where(UsesProperty))
            {
                if (directory is not null && ResolveLiteral(directory, include) is { } path && byPath.TryGetValue(path, out var target))
                {
                    resolved[include] = target.FilePath;
                    if (!project.ReferenceNames.Contains(target.Name)) project.ReferenceNames.Add(target.Name);
                    continue;
                }
                var reason = directory is null
                    ? "no unambiguous declaring solution directory; scan the applicable .sln or .slnx"
                    : "expected a literal path to a project in this scan";
                result.RecordDiagnostic(new AnalysisDiagnostic("UnresolvedSolutionReference", AnalysisDiagnosticSeverity.Warning,
                    $"Could not resolve ProjectReference '{include}': {reason}.",
                    SourceLocation.FromLine(project.FilePath, result.RootPath, 1, 1), project.Name));
            }
            if (resolved.Count == 0) continue;
            project.SolutionReferencePaths = resolved.ToFrozenDictionary(StringComparer.Ordinal);
            project.ReferenceNames.Sort(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static Dictionary<ProjectInfo, string?> FindDirectories(AnalysisResult result, AnalysisOptions options)
    {
        var directories = new Dictionary<ProjectInfo, string?>();
        // A filter is not a solution directory. Do not borrow a nearby solution for a scoped scan.
        if (options.ProjectScope is not null && options.WorkspaceSolutions is null ||
            options.WorkspaceSolutions?.Any(p => p.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)) == true)
            return directories;

        foreach (var solution in WorkspaceTopologyBuilder.ReadSolutions(result, options.WorkspaceSolutions))
        {
            var directory = Path.GetDirectoryName(solution.FullPath);
            foreach (var project in solution.Projects)
                if (!directories.TryAdd(project, directory) && !PathComparer.Ordinal.Equals(directories[project], directory))
                    directories[project] = null; // Conflicting directories stay ambiguous, irrespective of traversal order.
        }
        return directories;
    }

    private static string? ResolveLiteral(string directory, string include)
    {
        if (!include.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var suffix = include[Prefix.Length..].TrimStart('/', '\\');
        if (suffix.Length == 0 || Path.IsPathRooted(suffix) || suffix.Contains("$(") || suffix.Contains("@(") ||
            suffix.Contains("%(") || suffix.Contains('*') || suffix.Contains('?')) return null;
        return MsBuildProjectLoader.ResolvePath(directory, suffix);
    }
}
