using System.Runtime.CompilerServices;

namespace CqrsLens;

/// <summary>
/// Finds the project that owns a source file, preferring the deepest directory. A file outside every project folder belongs to
/// the first project (by name) whose <c>&lt;Compile Include&gt;</c> links it, as in the source scan (D4, R12).
/// </summary>
internal static class ProjectLocator {
    private static readonly ConditionalWeakTable<IReadOnlyList<ProjectInfo>, LocatorIndex> Cache = new();
    public static ProjectInfo? FindOwningProject(IReadOnlyList<ProjectInfo> projects, string file) {
        if (projects.Count == 0 || string.IsNullOrEmpty(file)) return null;
        var index = Index(projects);
        return index.Find(file) ?? index.Linking?.FirstLinking(file);
    }

    /// <summary>Folder ownership only; <see cref="CompileItemOwnership"/> builds on it.</summary>
    internal static ProjectInfo? FindByFolder(IReadOnlyList<ProjectInfo> projects, string file) =>
        projects.Count == 0 || string.IsNullOrEmpty(file) ? null : Index(projects).Find(file);

    private static LocatorIndex Index(IReadOnlyList<ProjectInfo> projects) {
        var index = Cache.GetValue(projects, static p => new LocatorIndex(p));
        if (!index.Matches(projects.Count, projects[0], projects[^1])) { index = new LocatorIndex(projects); Cache.AddOrUpdate(projects, index); }
        return index;
    }

    private sealed class LocatorIndex {
        private readonly int _count; private readonly ProjectInfo _first;
        private readonly ProjectInfo _last; private readonly (string Prefix, ProjectInfo Project)[]? _smallEntries;
        private readonly Dictionary<string, ProjectInfo>? _byDir; private readonly int[]? _lengthsDesc;
        private readonly ProjectInfo? _rootProject;
        public LocatorIndex(IReadOnlyList<ProjectInfo> projects) {
            _linking = new Lazy<CompileItemOwnership?>(() => projects.Any(p => p.CompileIncludes.Count > 0) ? new CompileItemOwnership(projects) : null,
                LazyThreadSafetyMode.PublicationOnly);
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
        private readonly Lazy<CompileItemOwnership?> _linking;
        /// <summary>Null when no project lists compile items, so the common case never normalises a path.</summary>
        public CompileItemOwnership? Linking => _linking.Value;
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
