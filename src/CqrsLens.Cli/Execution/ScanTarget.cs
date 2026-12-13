namespace CqrsLens;

/// <summary>
/// What a scan path resolves to: the folder to scan, the folder whose <c>.cqrslens.json</c> applies, and, for a solution or
/// project file, the exact project files in scope (null means every project under <see cref="Root"/>).
/// </summary>
internal sealed record ScanTarget(string Root, string ConfigRoot, IReadOnlySet<string>? ProjectScope) {
    /// <summary>The solution files of a multi-solution scan, in the order given; null for a single path.</summary>
    public IReadOnlyList<string>? WorkspaceSolutions { get; init; }
    internal string? SelectedSolutionDirectory { get; init; }

    /// <summary>A stable key for the project scope, used by caches; "*" for a folder scan.</summary>
    public string ScopeKey => (ProjectScope is null ? "*" : string.Join(";", ProjectScope.OrderBy(p => p, StringComparer.Ordinal))) +
        (WorkspaceSolutions is null ? "" : "|W:" + string.Join(";", WorkspaceSolutions)) +
        (SelectedSolutionDirectory is null ? "" : "|D:" + SelectedSolutionDirectory);
}
