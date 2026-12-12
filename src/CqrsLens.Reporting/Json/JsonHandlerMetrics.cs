namespace CqrsLens;

internal sealed class JsonHandlerMetrics {
    public int Lines { get; set; } public int ConstructorDependencies { get; set; }
    public int FanOut { get; set; } public int CyclomaticComplexity { get; set; }
    public string? MostComplexMember { get; set; }

    /// <summary>Roslyn mode only; omitted in text mode.</summary>
    public int? FrameworkFanOut { get; set; }

    internal static JsonHandlerMetrics? From(HandlerMetrics? m) => m is null ? null : new JsonHandlerMetrics {
        Lines = m.Lines, ConstructorDependencies = m.ConstructorDependencies, FanOut = m.FanOut,
        CyclomaticComplexity = m.CyclomaticComplexity, MostComplexMember = m.MostComplexMember, FrameworkFanOut = m.FrameworkFanOut,
    };
}
