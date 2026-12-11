namespace CqrsLens;

/// <summary>Project-reference reachability over the scanned project graph.</summary>
internal sealed class ProjectReach(IEnumerable<ProjectInfo> projects) {
    private readonly Dictionary<string, ProjectInfo> _projectsByName = projects
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="from"/> is <paramref name="to"/> or references it transitively.</summary>
    internal bool Reaches(string? from, string? to) {
        if (from is null || to is null) return false;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>([from]);
        while (stack.Count > 0) {
            var name = stack.Pop();
            if (string.Equals(name, to, StringComparison.OrdinalIgnoreCase)) return true;
            if (!visited.Add(name) || !_projectsByName.TryGetValue(name, out var project)) continue;
            foreach (var reference in project.ReferenceNames) stack.Push(reference);
        }
        return false;
    }
}
