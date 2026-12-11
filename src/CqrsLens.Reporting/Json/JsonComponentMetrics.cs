namespace CqrsLens;

/// <summary>One <c>componentMetrics[]</c> entry: a measured service, entity, aggregate root, endpoint class, controller or DbContext.</summary>
internal sealed class JsonComponentMetrics {
    public string Name { get; set; } = ""; public string FullName { get; set; } = "";
    public string Kind { get; set; } = ""; public string? Project { get; set; }
    public JsonLocation? Location { get; set; } public JsonHandlerMetrics Metrics { get; set; } = new();

    internal static string KindName(ComponentKind kind) => kind switch {
        ComponentKind.DbContext => "dbContext", ComponentKind.Controller => "controller", ComponentKind.Endpoint => "endpoint",
        ComponentKind.AggregateRoot => "aggregateRoot", ComponentKind.Entity => "entity", ComponentKind.Service => "service",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
