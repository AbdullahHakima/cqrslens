namespace CqrsLens;

/// <summary>Commit history of a folder: per file, the commits and authors that touched it in the window.</summary>
public sealed class GitChurn {
    /// <summary>Scan-root relative path (forward slashes) to the commits that touched it.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> CommitsByFile { get; init; } = new Dictionary<string, IReadOnlySet<string>>();
    public IReadOnlyDictionary<string, string> AuthorByCommit { get; init; } = new Dictionary<string, string>();
    public int CommitCount => AuthorByCommit.Count;
    public bool IsShallow { get; init; }
}
