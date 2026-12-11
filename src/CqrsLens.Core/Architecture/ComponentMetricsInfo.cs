namespace CqrsLens;

/// <summary>Size and coupling of one service, entity, aggregate root, endpoint class, controller or DbContext (P5.2).</summary>
public sealed class ComponentMetricsInfo {
    public required string Name { get; init; }
    public required string FullName { get; init; }
    public required ComponentKind Kind { get; init; }
    public string? ProjectName { get; init; }
    public SourceLocation? Location { get; init; }
    public required HandlerMetrics Metrics { get; set; }
}
