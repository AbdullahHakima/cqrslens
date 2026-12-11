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
    public bool Any => MaxHandlerLines is not null || MaxConstructorDependencies is not null || MaxFanOut is not null || MaxCyclomaticComplexity is not null;
    public override string ToString() => $"{MaxHandlerLines}|{MaxConstructorDependencies}|{MaxFanOut}|{MaxCyclomaticComplexity}";
}
