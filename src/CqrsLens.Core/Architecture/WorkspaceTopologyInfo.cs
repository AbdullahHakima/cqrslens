namespace CqrsLens;

/// <summary>
/// How the solutions of a multi-solution workspace relate: which are services, which are duplicates, subsets or umbrella
/// views, and which services are linked by evidence across solutions (docs/design/cross-solution-microservices.md).
/// </summary>
public sealed class WorkspaceTopologyInfo {
    /// <summary>Every solution read, sorted by path.</summary>
    public List<WorkspaceSolutionInfo> Solutions { get; } = new();
    /// <summary>Deployable boundaries: one or more solutions that share a runnable host. Sorted by name.</summary>
    public List<WorkspaceUnitInfo> Units { get; } = new();
    /// <summary>Evidence linking two units, sorted by kind, units, projects and label.</summary>
    public List<WorkspaceLinkInfo> Links { get; } = new();
    /// <summary>Connected groups of linked units that contain at least one service.</summary>
    public List<WorkspaceSystemInfo> Systems { get; } = new();
    /// <summary>Links not drawn because an endpoint could not be pinned to one project, by reason.</summary>
    public SortedDictionary<string, int> RefusedLinks { get; } = new(StringComparer.Ordinal);

    /// <summary>True when at least one system links two or more service units.</summary>
    public bool IsDistributed => Systems.Any(s => s.Distributed);
}
