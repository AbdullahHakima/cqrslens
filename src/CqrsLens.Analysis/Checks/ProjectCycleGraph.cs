namespace CqrsLens;

/// <summary>
/// Resolve project edges by their actual Include, not by the target file's stem. Keep existing
/// cycle labels (and baseline keys) for unique names; qualify only namesakes with relative paths.
/// </summary>
internal sealed class ProjectCycleGraph {
    // Preserve the previous case-insensitive name ordering for stable baselines, but do not
    // merge different paths on a case-sensitive volume. Name-only references are canonicalized below.
    internal static StringComparer Comparer { get; } = new VertexComparer();
    private sealed class VertexComparer : StringComparer {
        public override int Compare(string? x, string? y) {
            var order = StringComparer.OrdinalIgnoreCase.Compare(x, y);
            return order != 0 ? order : PathComparer.Ordinal.Compare(x, y);
        }
        public override bool Equals(string? x, string? y) => PathComparer.Ordinal.Equals(x, y);
        public override int GetHashCode(string obj) => PathComparer.Ordinal.GetHashCode(obj);
    }

    private readonly Dictionary<string, string> _byPath = new(PathComparer.Ordinal);
    private readonly Dictionary<string, string> _uniqueNames = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, ProjectInfo> Projects { get; } = new(Comparer);

    internal ProjectCycleGraph(AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> byName) {
        foreach (var project in result.Projects) {
            string key;
            if (byName[project.Name].Count == 1) {
                key = project.Name;
                _uniqueNames.Add(project.Name, key);
            } else {
                if (project.RelativePath(result.RootPath) is not { } path) continue;
                // A slash keeps a root-level file distinct from any possible project name.
                key = path.Contains('/') ? path : "./" + path;
            }
            Projects.Add(key, project);
            if (!string.IsNullOrEmpty(project.FilePath)) _byPath[Path.GetFullPath(project.FilePath)] = key;
        }
    }

    internal HashSet<string> Targets(ProjectInfo project) => Targets(project, out _);

    internal HashSet<string> Targets(ProjectInfo project, out bool resolved) {
        resolved = true;
        var targets = new HashSet<string>(Comparer);
        if (project.ReferenceIncludes.Count > 0) {
            // An excluded or missing target must not be redirected to an in-scope namesake.
            foreach (var include in project.ReferenceIncludes)
                if (MsBuildProjectLoader.ResolvePath(project.DirectoryPath, include) is { } path &&
                    _byPath.TryGetValue(path, out var key)) targets.Add(key);
                else resolved = false;
        } else {
            // Programmatically constructed models can contain names only. Never guess on ties.
            foreach (var name in project.ReferenceNames)
                if (_uniqueNames.TryGetValue(name, out var key)) targets.Add(key);
                else resolved = false;
        }
        return targets;
    }
}
