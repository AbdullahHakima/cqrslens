namespace CqrsLens;

/// <summary>Architecture styles detected for one solution file when a repository holds several independent solutions.</summary>
public sealed class SolutionStyleInfo {
    /// <summary>Solution path relative to the scan root, with '/' separators.</summary>
    public required string Path { get; init; }
    /// <summary>Scanned projects the solution lists, sorted.</summary>
    public List<string> Projects { get; } = new();
    /// <summary>Runnable services (API or worker roles) among those projects.</summary>
    public int HostCount { get; init; }
    public List<string> Styles { get; } = new();
}
