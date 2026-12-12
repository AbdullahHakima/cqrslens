namespace CqrsLens;

/// <summary>Slices ranked by churn × handler size, or by size alone when history is unavailable.</summary>
public sealed record HotspotReport(string Since, string ChurnSource, string? Reason, bool Shallow, int CommitsRead, IReadOnlyList<SliceHotspot> Hotspots) {
    public const string SourceGit = "git";
    public const string SourceUnavailable = "unavailable";
}
