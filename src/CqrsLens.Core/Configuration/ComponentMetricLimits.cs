namespace CqrsLens;

/// <summary>Opt-in limits for one component group (P5.2). A limit left null runs no check.</summary>
public sealed record ComponentMetricLimits {
    public int? MaxLines { get; init; }
    public int? MaxConstructorDependencies { get; init; }
    public int? MaxFanOut { get; init; }
    public int? MaxCyclomaticComplexity { get; init; }
    public bool Any => MaxLines is not null || MaxConstructorDependencies is not null || MaxFanOut is not null || MaxCyclomaticComplexity is not null;
    public override string ToString() => $"{MaxLines}|{MaxConstructorDependencies}|{MaxFanOut}|{MaxCyclomaticComplexity}";
}
