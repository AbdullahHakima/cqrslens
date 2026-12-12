namespace CqrsLens;

/// <summary>The C# projects a solution file lists, and the directory a scan of that solution should start from.</summary>
/// <param name="SolutionPath">Full path of the <c>.sln</c>, <c>.slnx</c> or <c>.slnf</c> file.</param>
/// <param name="RootPath">Deepest directory containing the solution and every listed project.</param>
/// <param name="ProjectPaths">Full paths of the listed <c>.csproj</c> files that exist on disk.</param>
/// <param name="MissingProjectPaths">Listed <c>.csproj</c> paths that do not exist on disk.</param>
public sealed record SolutionScope(string SolutionPath, string RootPath, IReadOnlyList<string> ProjectPaths, IReadOnlyList<string> MissingProjectPaths);
