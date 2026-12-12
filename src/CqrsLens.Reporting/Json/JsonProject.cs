namespace CqrsLens;

internal sealed class JsonProject {
    public string Name { get; set; } = ""; public string Layer { get; set; } = "";
    // Optional in schema v1: legacy snapshots did not include the scan-relative .csproj path.
    public string? Path { get; set; }
    public List<string> References { get; set; } = new(); public List<string> Packages { get; set; } = new();
}
