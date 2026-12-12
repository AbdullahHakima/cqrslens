namespace CqrsLens;

/// <summary>Validated .cqrslens.json values.</summary>
public sealed record CqrsLensSettings(string? ConfigPath, AnalysisMode? AnalysisMode, IReadOnlySet<string> Markers,
    IReadOnlySet<string> HandlerMarkers, IReadOnlyList<string> Include, IReadOnlyList<string> Exclude, IReadOnlyDictionary<string, string> LayerOverrides,
    IReadOnlyDictionary<string, CheckSeverity?> RuleSeverities, DiagramRenderMode? RenderMode = null,
    string? Watermark = null, CqrsMapSplitMode? CqrsMapSplit = null) {
    /// <summary>User-defined dependency and convention rules.</summary>
    public IReadOnlyList<ArchitectureRule> ArchitectureRules { get; init; } = [];

    /// <summary>Handler metric limits; each configured limit turns on one check.</summary>
    public MetricThresholds MetricThresholds { get; init; } = MetricThresholds.None;
    public static readonly CqrsLensSettings Empty = new(null, null, new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal), Array.Empty<string>(),
        Array.Empty<string>(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<string, CheckSeverity?>(StringComparer.OrdinalIgnoreCase), null);
}
