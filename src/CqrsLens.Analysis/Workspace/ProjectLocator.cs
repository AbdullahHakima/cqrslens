using System.Runtime.CompilerServices;

namespace CqrsLens;

/// <summary>Finds the project that owns a source file, preferring the deepest directory.</summary>
internal static class ProjectLocator {
    private static readonly ConditionalWeakTable<IReadOnlyList<ProjectInfo>, LocatorIndex> Cache = new();
    public static ProjectInfo? FindOwningProject(IReadOnlyList<ProjectInfo> projects, string file) {
        if (projects.Count == 0 || string.IsNullOrEmpty(file)) return null;
        var first = projects[0];
        var last = projects[^1];
        var index = Cache.GetValue(projects, static p => new LocatorIndex(p));
        if (!index.Matches(projects.Count, first, last)) { index = new LocatorIndex(projects); Cache.AddOrUpdate(projects, index); }
        return index.Find(file);
    }

    private sealed class LocatorIndex {
        private readonly int _count; private readonly ProjectInfo _first;
        private readonly ProjectInfo _last; private readonly (string Prefix, ProjectInfo Project)[]? _smallEntries;
        private readonly Dictionary<string, ProjectInfo>? _byDir; private readonly int[]? _lengthsDesc;
        private readonly ProjectInfo? _rootProject;
        public LocatorIndex(IReadOnlyList<ProjectInfo> projects) {
            _count = projects.Count;
            _first = projects[0];
            _last = projects[^1];
            if (projects.Count <= 4) {
                var arr = new (string Prefix, int Index, ProjectInfo Project)[projects.Count];
                for (var i = 0; i < projects.Count; i++) arr[i] = (NormalizePrefix(projects[i].DirectoryPath), i, projects[i]);
                Array.Sort(arr, static (a, b) => b.Prefix.Length != a.Prefix.Length ? b.Prefix.Length.CompareTo(a.Prefix.Length) : a.Index.CompareTo(b.Index));
                _smallEntries = Array.ConvertAll(arr, static x => (x.Prefix, x.Project));
                return;
            }
            var byDir = new Dictionary<string, ProjectInfo>(projects.Count, PathComparer.Ordinal);
            var lengths = new HashSet<int>();
            foreach (var p in projects) {
                var trimmed = TrimTrailingSeparators(p.DirectoryPath);
                if (trimmed.Length == 0) { _rootProject ??= p; continue; }
                if (byDir.TryAdd(trimmed, p)) lengths.Add(trimmed.Length);
            }
            _byDir = byDir;
            var sorted = lengths.ToArray();
            Array.Sort(sorted, static (a, b) => b.CompareTo(a));
            _lengthsDesc = sorted;
        }
        public bool Matches(int count, ProjectInfo first, ProjectInfo last)
            => _count == count && ReferenceEquals(_first, first) && ReferenceEquals(_last, last);
        public ProjectInfo? Find(string file) {
            if (_smallEntries is not null) {
                foreach (var (prefix, project) in _smallEntries) { if (file.StartsWith(prefix, PathComparer.Comparison)) return project; }
                return null;
            }
            var sep = Path.DirectorySeparatorChar;
            foreach (var len in _lengthsDesc!) {
                if (file.Length > len && file[len] == sep && _byDir!.TryGetValue(file[..len], out var project)) return project;
            }
            return _rootProject is not null && file[0] == sep ? _rootProject : null;
        }
        private static string NormalizePrefix(string dir) => TrimTrailingSeparators(dir) + Path.DirectorySeparatorChar;
        private static string TrimTrailingSeparators(string dir) => dir.TrimEnd(Path.DirectorySeparatorChar);
    }
}
