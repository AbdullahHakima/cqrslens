namespace CqrsLens;

public sealed class WorkspaceSystemInfo {
    public List<string> Units { get; } = new();
    /// <summary>Two or more service units linked by evidence: a distributed system split across solutions.</summary>
    public bool Distributed { get; init; }
}
