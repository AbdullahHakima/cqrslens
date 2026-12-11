namespace CqrsLens;

public sealed class WorkspaceUnitInfo {
    /// <summary>The solution file name without extension; qualified by its folder when two units would share a name.</summary>
    public required string Name { get; init; }
    public required WorkspaceUnitKind Kind { get; init; }
    public List<string> Solutions { get; } = new();
    /// <summary>Runnable projects (API, worker or UI roles), sorted.</summary>
    public List<string> Hosts { get; } = new();
    /// <summary>Every scanned project the unit's solutions list, sorted.</summary>
    public List<string> Projects { get; } = new();
    /// <summary>Projects this unit lists that another unit lists too (a shared kernel or contracts library), sorted.</summary>
    public List<string> SharedProjects { get; } = new();
}
