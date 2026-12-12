namespace CqrsLens;

/// <summary>Added resolved edges on cycles, independent of display names and the elementary-cycle cap.</summary>
internal sealed class ProjectCycleDiff
{
    private const int MaxRows = 20;
    private static readonly StringComparer Paths = ProjectCycleGraph.Comparer;
    internal sealed record Edge(string Source, string Target, IReadOnlyList<string> ReturnPath,
        bool AlreadyCyclic, bool Joint);

    internal List<Edge> Rows { get; } = new();
    internal int Count { get; private set; }
    internal string? Note { get; private init; }

    internal static ProjectCycleDiff? Compare(AnalysisResult? baseline, AnalysisResult head, bool scoped, bool newCycleFinding)
    {
        var active = head.Checks.Where(c => !c.IsKnown && c.Code == ArchitectureChecker.CircularProjectDependencyCode).ToArray();
        if (active.Length == 0) return null;
        ProjectCycleDiff? Unknown(string reason) => !newCycleFinding ? null : new() {
            Note = $"Cannot identify added cycle edges: {reason}. Compare complete, matching folders with --diff"
        };
        if (baseline is null) return Unknown("the snapshot does not record resolved reference paths");
        if (scoped || baseline.HasSourceFilters || head.HasSourceFilters || !baseline.CanRunStrictChecks || !head.CanRunStrictChecks)
            return Unknown("a scan is incomplete or restricted");
        var before = PathsByProject(baseline);
        var after = PathsByProject(head);
        if (before is null || after is null) return Unknown("a project reference is conditional, unresolved or ambiguous");
        if (!before.Keys.Any(after.ContainsKey)) return Unknown("the project paths do not overlap");

        var oldGroups = Components(before);
        var groups = Components(after);
        var activeGroups = active.Select(c => c.Location?.File).OfType<string>().Where(groups.ContainsKey)
            .Select(file => groups[file]).ToHashSet();
        var kept = new Dictionary<string, List<string>>(Paths);
        var added = new List<(string Source, string Target)>();
        foreach (var source in after.Keys.OrderBy(p => p, Paths))
        {
            var old = before.TryGetValue(source, out var references) ? references.ToHashSet(Paths) : new HashSet<string>(Paths);
            kept[source] = [];
            foreach (var target in after[source])
            {
                if (old.Contains(target)) kept[source].Add(target);
                else if (groups[source] == groups[target] && activeGroups.Contains(groups[source]))
                    added.Add((source, target));
            }
        }
        if (added.Count == 0) return null;

        var evidence = new ProjectCycleDiff { Count = added.Count };
        foreach (var (source, target) in added.Take(MaxRows))
        {
            // A shorter new route must not hide a surviving base route. Only if every return
            // needs another added edge do we describe the loop as a joint change.
            bool WithinGroup(string node) => groups[node] == groups[source];
            var self = Paths.Equals(source, target);
            var unchanged = self ? [source] : ProjectLayerChecks.ShortestPath(target, source, kept, Paths, WithinGroup);
            var path = unchanged ?? ProjectLayerChecks.ShortestPath(target, source, after, Paths, WithinGroup);
            if (path is null) return Unknown("the return path could not be verified");
            var existing = oldGroups.TryGetValue(source, out var prior) && prior.Count > 1 && prior.Contains(target, Paths);
            evidence.Rows.Add(new Edge(source, target, path, existing, unchanged is null));
        }
        return evidence;
    }

    private static Dictionary<string, List<string>> Components(Dictionary<string, List<string>> graph)
    {
        var index = new Dictionary<string, List<string>>(Paths);
        foreach (var component in ProjectLayerChecks.FindStronglyConnectedComponents(graph.Keys.ToArray(), graph, Paths))
            foreach (var member in component) index.Add(member, component);
        return index;
    }

    private static Dictionary<string, List<string>>? PathsByProject(AnalysisResult scan)
    {
        var graph = new ProjectCycleGraph(scan, ArchitectureChecker.BuildProjectNameIndex(scan));
        if (graph.Projects.Count != scan.Projects.Count) return null;
        var paths = new Dictionary<string, string>(Paths);
        foreach (var (label, project) in graph.Projects)
        {
            if (project.RelativePath(scan.RootPath) is not { } path || project.ConditionalReferences.Count > 0 ||
                (project.ReferenceIncludes.Count == 0 && project.ReferenceNames.Count > 0)) return null;
            paths.Add(label, path);
        }
        var edges = new Dictionary<string, List<string>>(Paths);
        foreach (var (label, project) in graph.Projects)
        {
            var targets = graph.Targets(project, out var resolved);
            if (!resolved || !edges.TryAdd(paths[label], targets.Select(t => paths[t]).OrderBy(t => t, Paths).ToList())) return null;
        }
        return edges;
    }
}
