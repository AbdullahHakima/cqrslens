namespace CqrsLens;

/// <summary>Shared rows and wording for handler metrics (R3) across the Markdown, HTML and agent outputs.</summary>
internal static class HandlerMetricsView {
    internal const int MaxRows = 20;

    internal sealed record Row(string Name, string FullName, HandlerMetrics Metrics, SourceLocation? Location, IReadOnlyList<string> Breaches);

    /// <summary>Production handlers with metrics, most complex first, then longest. Test-project handlers are fixtures and are left out.</summary>
    internal static List<Row> Rows(AnalysisResult result) {
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        return result.Handlers.Select(h => (h.Name, h.FullName, h.Metrics, h.Location, h.ProjectName))
            .Concat(result.NotificationHandlers.Select(h => (h.Name, h.FullName, h.Metrics, h.Location, h.ProjectName)))
            .Where(h => h.Metrics is not null && (h.ProjectName is null || !testProjects.Contains(h.ProjectName)))
            .DistinctBy(h => (h.FullName, h.Location))
            .Select(h => new Row(h.Name, h.FullName, h.Metrics!, h.Location, Breaches(h.Metrics!, result.MetricThresholds)))
            .OrderByDescending(r => r.Metrics.CyclomaticComplexity).ThenByDescending(r => r.Metrics.Lines)
            .ThenBy(r => r.FullName, StringComparer.Ordinal).ToList();
    }

    /// <summary>Names of the configured limits this handler exceeds.</summary>
    internal static IReadOnlyList<string> Breaches(HandlerMetrics metrics, MetricThresholds thresholds) {
        var breaches = new List<string>();
        if (metrics.Lines > thresholds.MaxHandlerLines) breaches.Add("lines");
        if (metrics.ConstructorDependencies > thresholds.MaxConstructorDependencies) breaches.Add("dependencies");
        if (metrics.FanOut > thresholds.MaxFanOut) breaches.Add("fan-out");
        if (metrics.CyclomaticComplexity > thresholds.MaxCyclomaticComplexity) breaches.Add("complexity");
        return breaches;
    }

    /// <summary>"maxHandlerLines 150 · maxCyclomaticComplexity 10", or null when no limit is configured.</summary>
    internal static string? DescribeThresholds(MetricThresholds t) {
        var parts = new List<string>();
        if (t.MaxHandlerLines is { } lines) parts.Add($"lines ≤ {lines}");
        if (t.MaxConstructorDependencies is { } deps) parts.Add($"constructor dependencies ≤ {deps}");
        if (t.MaxFanOut is { } fanOut) parts.Add($"fan-out ≤ {fanOut}");
        if (t.MaxCyclomaticComplexity is { } cc) parts.Add($"complexity ≤ {cc}");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>"42 lines · 3 constructor dependencies · fan-out 5 · complexity 4 (Handle)"; Roslyn mode adds "(+7 framework)" to the fan-out.</summary>
    internal static string Summary(HandlerMetrics m) =>
        $"{m.Lines} lines · {m.ConstructorDependencies} constructor dependencies · fan-out {FanOut(m)} · complexity {m.CyclomaticComplexity}" +
        (m.MostComplexMember is null ? "" : $" ({m.MostComplexMember})");

    /// <summary>"5", or "5 (+7 framework)" when Roslyn mode measured framework types.</summary>
    internal static string FanOut(HandlerMetrics m) => m.FrameworkFanOut is { } framework ? $"{m.FanOut} (+{framework} framework)" : $"{m.FanOut}";

    /// <summary>"4 (Handle)", or "4" for a type without members.</summary>
    internal static string Complexity(HandlerMetrics m) =>
        m.MostComplexMember is null ? $"{m.CyclomaticComplexity}" : $"{m.CyclomaticComplexity} ({m.MostComplexMember})";
}
