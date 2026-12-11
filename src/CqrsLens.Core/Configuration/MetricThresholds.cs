namespace CqrsLens;

/// <summary>
/// Optional handler metric limits from .cqrslens.json. Each configured value turns on one check; a null value runs no
/// check, so upgrading never adds findings to an existing baseline.
/// </summary>
public sealed record MetricThresholds {
    public static readonly MetricThresholds None = new();
    public int? MaxHandlerLines { get; init; }
    public int? MaxConstructorDependencies { get; init; }
    public int? MaxFanOut { get; init; }
    public int? MaxCyclomaticComplexity { get; init; }
    /// <summary>Limits for services (P5.2); null runs no check.</summary>
    public ComponentMetricLimits? Service { get; init; }

    /// <summary>Limits for entities and aggregate roots.</summary>
    public ComponentMetricLimits? Entity { get; init; }

    /// <summary>Limits for endpoint classes and controllers.</summary>
    public ComponentMetricLimits? Endpoint { get; init; }

    /// <summary>Limits for DbContexts.</summary>
    public ComponentMetricLimits? DbContext { get; init; }

    public bool AnyHandlerLimit => MaxHandlerLines is not null || MaxConstructorDependencies is not null || MaxFanOut is not null || MaxCyclomaticComplexity is not null;
    public bool AnyComponentLimit => Service?.Any == true || Entity?.Any == true || Endpoint?.Any == true || DbContext?.Any == true;
    public bool Any => AnyHandlerLimit || AnyComponentLimit;

    /// <summary>The limits that apply to a component of this kind, or null when its group has none.</summary>
    public ComponentMetricLimits? LimitsFor(ComponentKind kind) => kind switch {
        ComponentKind.Service => Service,
        ComponentKind.Entity or ComponentKind.AggregateRoot => Entity,
        ComponentKind.Endpoint or ComponentKind.Controller => Endpoint,
        ComponentKind.DbContext => DbContext,
        _ => null,
    };

    /// <summary>Part of the analysis cache key: every limit must appear here, or a changed limit would serve stale checks.</summary>
    public override string ToString() =>
        $"{MaxHandlerLines}|{MaxConstructorDependencies}|{MaxFanOut}|{MaxCyclomaticComplexity}|s:{Service}|e:{Entity}|p:{Endpoint}|d:{DbContext}";
}
