namespace CqrsLens;

/// <summary>
/// Decides which project compiles a source file. Directory containment is the default (SDK-style projects compile
/// every <c>*.cs</c> below them), refined by explicit <c>&lt;Compile Include&gt;</c> items: a legacy (MSBuild 2003)
/// project, or one with <c>EnableDefaultCompileItems=false</c>, compiles only the files it lists, and a linked item (<c>..\Shared\X.cs</c>) gives an otherwise
/// unowned file to the project that links it. A <c>&lt;Compile Remove&gt;</c> item that the project does not re-include takes the
/// file away from its directory owner (test resources, snapshots, templates), so it is reported as not compiled.
/// </summary>
internal sealed class CompileItemOwnership {
    private readonly IReadOnlyList<ProjectInfo> _projects;
    private readonly List<(ProjectInfo Project, ItemSet Includes, ItemSet Removes)> _withItems;

    // Absolute globs can be expensive to compile even if no source lives under their fixed prefix
    // (for example, <Compile Remove="Logs/**/*.cs" /> in every project). Defer the regular expression
    // until a file can match. Non-ASCII casing is left to the original culture-invariant matcher.
    private sealed class ItemGlob {
        private readonly string _prefix;
        private readonly Lazy<GlobPattern?> _glob;

        public ItemGlob(string pattern) {
            var normalized = GlobPattern.Normalize(pattern);
            var prefix = normalized.AsSpan(0, normalized.IndexOfAny(['*', '?']));
            _prefix = System.Text.Ascii.IsValid(prefix) ? prefix.ToString() : "";
            _glob = new(() => TryGlob(pattern));
        }

        public bool Matches(string path) {
            var normalized = GlobPattern.Normalize(path);
            if (normalized.Length < _prefix.Length) return false;
            var start = normalized.AsSpan(0, _prefix.Length);
            if (System.Text.Ascii.IsValid(start) && !start.Equals(_prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return _glob.Value?.IsMatchNormalized(normalized) == true;
        }
    }

    private sealed record ItemSet(string[] Exact, ItemGlob[] Globs) {
        public static ItemSet From(IEnumerable<string> items) {
            var list = items.ToList();
            return new ItemSet(list.Where(i => !IsGlob(i)).ToArray(), list.Where(IsGlob).Select(i => new ItemGlob(i)).ToArray());
        }
        public bool Matches(string normalized) => Exact.Contains(normalized, StringComparer.OrdinalIgnoreCase) || Globs.Any(g => g.Matches(normalized));
    }

    public CompileItemOwnership(IReadOnlyList<ProjectInfo> projects) {
        _projects = projects;
        _withItems = projects.Where(p => p.CompileIncludes.Count > 0 || p.CompileRemoves.Count > 0)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(p => (p, ItemSet.From(p.CompileIncludes), ItemSet.From(p.CompileRemoves)))
            .ToList();
    }

    /// <summary>Returns false when the file is not compiled by any project (it sits in a legacy project that does not list it).</summary>
    public bool TryResolve(string file, out ProjectInfo? owner) {
        owner = ProjectLocator.FindByFolder(_projects, file);
        if (_withItems.Count == 0) return true;
        var normalized = GlobPattern.Normalize(Path.GetFullPath(file));
        if (owner is { } explicitOwner && CompilesOnlyListedItems(explicitOwner)) {
            if (Lists(explicitOwner, normalized)) return true;
            owner = FirstLinkingNormalized(normalized);
            return owner is not null;
        }
        if (owner is { } directoryOwner && Removes(directoryOwner, normalized) && !Lists(directoryOwner, normalized)) {
            owner = FirstLinkingNormalized(normalized);
            return owner is not null;
        }
        owner ??= FirstLinkingNormalized(normalized);
        return true;
    }

    private static bool CompilesOnlyListedItems(ProjectInfo project)
        => project.CompileIncludes.Count > 0 && (project.IsLegacyFormat || !project.EnableDefaultCompileItems);

    internal static string? NormalizeAbsolute(string projectDirectory, string include) {
        try {
            var native = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            if (!IsGlob(native)) return GlobPattern.Normalize(Path.GetFullPath(Path.Combine(projectDirectory, native)));
            // Resolve the fixed prefix only; keep wildcard segments for matching.
            var firstWildcard = native.IndexOfAny(['*', '?']);
            var cut = native.LastIndexOf(Path.DirectorySeparatorChar, Math.Max(0, firstWildcard));
            var prefix = cut < 0 ? projectDirectory : Path.GetFullPath(Path.Combine(projectDirectory, native[..cut]));
            var rest = cut < 0 ? native : native[(cut + 1)..];
            return GlobPattern.Normalize(prefix) + "/" + rest.Replace(Path.DirectorySeparatorChar, '/');
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private bool Lists(ProjectInfo project, string normalized) {
        foreach (var (p, includes, _) in _withItems)
            if (ReferenceEquals(p, project)) return includes.Matches(normalized);
        return false;
    }

    private bool Removes(ProjectInfo project, string normalized) {
        foreach (var (p, _, removes) in _withItems)
            if (ReferenceEquals(p, project)) return removes.Matches(normalized);
        return false;
    }

    /// <summary>The first project (by name) whose compile items list the file, for a file no project folder contains.</summary>
    internal ProjectInfo? FirstLinking(string file) {
        try {
            return FirstLinkingNormalized(GlobPattern.Normalize(Path.GetFullPath(file)));
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private ProjectInfo? FirstLinkingNormalized(string normalized) {
        foreach (var (p, includes, _) in _withItems)
            if (includes.Matches(normalized)) return p;
        return null;
    }

    private static bool IsGlob(string value) => value.IndexOfAny(['*', '?']) >= 0;
    /// <summary>
    /// Compiled globs by pattern text. A <see cref="GlobPattern"/> is immutable and a pure function of its pattern, and building its
    /// NonBacktracking regex dominated this class's cost on every rescan (P6.2), so patterns are shared across scans. Bounded: the
    /// cache is dropped when it grows past <see cref="MaxCachedGlobs"/> entries.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, GlobPattern?> GlobCache = new(StringComparer.Ordinal);
    private const int MaxCachedGlobs = 20_000;

    private static GlobPattern? TryGlob(string pattern) {
        if (GlobCache.TryGetValue(pattern, out var cached)) return cached;
        GlobPattern? glob;
        try { glob = new GlobPattern(pattern); } catch (ArgumentException) { glob = null; }
        if (GlobCache.Count >= MaxCachedGlobs) GlobCache.Clear();
        GlobCache[pattern] = glob;
        return glob;
    }
}
