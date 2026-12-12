namespace CqrsLens;

public sealed class WorkspaceSolutionInfo {
    /// <summary>Solution path relative to the scan root, '/'-separated.</summary>
    public required string Path { get; init; }
    public required WorkspaceSolutionRole Role { get; init; }
    /// <summary>The unit a <see cref="WorkspaceSolutionRole.Unit"/> solution belongs to.</summary>
    public string? Unit { get; init; }
    /// <summary>For a duplicate or subset: the solution it repeats or is contained in. For an aggregate: the solutions it covers.</summary>
    public List<string> Of { get; } = new();
    public int ProjectCount { get; init; }
}
