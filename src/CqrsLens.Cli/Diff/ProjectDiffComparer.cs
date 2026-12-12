using static CqrsLens.ArchitectureDiff;

namespace CqrsLens;

/// <summary>Match projects within name groups. A duplicate on either side requires path identity on both.</summary>
internal static class ProjectDiffComparer {
    public static ProjectDiffSection Compare(IReadOnlyList<JsonProject> baseProjects, IReadOnlyList<JsonProject> headProjects) {
        var section = new ProjectDiffSection();
        var before = baseProjects.ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var after = headProjects.ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var names = before.Select(g => g.Key).Union(after.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)) {
            var old = before[name].ToArray();
            var current = after[name].ToArray();
            if (old.Length > 1 || current.Length > 1) section.QualifiedNames.Add(name);
            if (old.Length == 0) { section.Added.AddRange(current); continue; }
            if (current.Length == 0) { section.Removed.AddRange(old); continue; }
            if (old.Length == 1 && current.Length == 1) {
                // Only legacy snapshots may fall back to a unique name. Never infer a move.
                var oldPath = PathKey(old[0]);
                var newPath = PathKey(current[0]);
                if (oldPath is null || newPath is null || oldPath == newPath) {
                    ComparePair(old[0], current[0], section);
                    continue;
                }
                section.QualifiedNames.Add(name);
            }
            var remaining = ByPath(old);
            foreach (var (path, head) in ByPath(current)) {
                if (remaining.Remove(path, out var baseline)) ComparePair(baseline, head, section);
                else section.Added.Add(head);
            }
            section.Removed.AddRange(remaining.Values);
        }
        return section;
    }

    private static string? PathKey(JsonProject project) =>
        string.IsNullOrWhiteSpace(project.Path) ? null : project.Path.Replace('\\', '/');

    private static SortedDictionary<string, JsonProject> ByPath(IEnumerable<JsonProject> projects) {
        var index = new SortedDictionary<string, JsonProject>(StringComparer.Ordinal);
        foreach (var project in projects) {
            if (PathKey(project) is not { } path || !index.TryAdd(path, project))
                throw new DiffException($"ambiguous project '{project.Name}': distinct relative paths are required; regenerate the snapshot with --format json.");
        }
        return index;
    }

    private static void ComparePair(JsonProject baseline, JsonProject head, ProjectDiffSection section) {
        var layerChanged = !string.Equals(baseline.Layer, head.Layer, StringComparison.OrdinalIgnoreCase);
        var addedReferences = Difference(head.References, baseline.References);
        var removedReferences = Difference(baseline.References, head.References);
        var addedPackages = Difference(head.Packages, baseline.Packages);
        var removedPackages = Difference(baseline.Packages, head.Packages);
        if (!layerChanged && addedReferences.Count == 0 && removedReferences.Count == 0 &&
            addedPackages.Count == 0 && removedPackages.Count == 0) return;
        section.Modified.Add(new ModifiedProjectDiff {
            Name = head.Name, Path = head.Path, OldLayer = layerChanged ? baseline.Layer : null,
            NewLayer = layerChanged ? head.Layer : null, AddedReferences = addedReferences,
            RemovedReferences = removedReferences, AddedPackages = addedPackages, RemovedPackages = removedPackages,
        });
    }

    private static List<string> Difference(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Except(right, StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
}
