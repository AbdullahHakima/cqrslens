namespace CqrsLens;

public sealed class WorkspaceLinkInfo {
    public required WorkspaceLinkKind Kind { get; init; }
    public required string FromUnit { get; init; } public required string ToUnit { get; init; }
    public required string FromProject { get; init; } public required string ToProject { get; init; }
    /// <summary>What the link carries: a message type, client, proto service, compose service or package id.</summary>
    public required string Label { get; init; }
    public SourceLocation? Location { get; init; }
}
