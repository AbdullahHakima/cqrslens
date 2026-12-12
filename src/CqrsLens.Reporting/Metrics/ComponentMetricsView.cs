namespace CqrsLens;

/// <summary>Shared rows and wording for component metrics (P5.2) across the Markdown, HTML and agent outputs.</summary>
internal static class ComponentMetricsView {
    internal const int MaxRows = 20;

    internal sealed record Row(ComponentMetricsInfo Component, IReadOnlyList<string> Breaches) {
        public string KindLabel => MetricThresholdChecks.KindLabel(Component.Kind);
    }

    /// <summary>Production components, most complex first, then longest. Test-project types are left out, as for handlers.</summary>
    internal static List<Row> Rows(AnalysisResult result, string? project = null) {
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        return result.ComponentMetrics
            .Where(c => c.ProjectName is null || !testProjects.Contains(c.ProjectName))
            .Where(c => project is null || string.Equals(c.ProjectName, project, StringComparison.OrdinalIgnoreCase))
            .Select(c => new Row(c, Breaches(c, result.MetricThresholds)))
            .OrderByDescending(r => r.Component.Metrics.CyclomaticComplexity).ThenByDescending(r => r.Component.Metrics.Lines)
            .ThenBy(r => r.Component.FullName, StringComparer.Ordinal).ToList();
    }

    /// <summary>Names of the configured limits of the component's group that it exceeds.</summary>
    internal static IReadOnlyList<string> Breaches(ComponentMetricsInfo component, MetricThresholds thresholds) {
        var breaches = new List<string>();
        if (thresholds.LimitsFor(component.Kind) is not { } limits) return breaches;
        var m = component.Metrics;
        if (m.Lines > limits.MaxLines) breaches.Add("lines");
        if (m.ConstructorDependencies > limits.MaxConstructorDependencies) breaches.Add("dependencies");
        if (m.FanOut > limits.MaxFanOut) breaches.Add("fan-out");
        if (m.CyclomaticComplexity > limits.MaxCyclomaticComplexity) breaches.Add("complexity");
        return breaches;
    }

    /// <summary>"service: lines ≤ 300 · fan-out ≤ 20; dbContext: lines ≤ 500", or null when no component limit is configured.</summary>
    internal static string? DescribeThresholds(MetricThresholds t) {
        var groups = new List<string>();
        void Add(string group, ComponentMetricLimits? limits) {
            if (limits is null || !limits.Any) return;
            var parts = new List<string>();
            if (limits.MaxLines is { } lines) parts.Add($"lines ≤ {lines}");
            if (limits.MaxConstructorDependencies is { } deps) parts.Add($"constructor dependencies ≤ {deps}");
            if (limits.MaxFanOut is { } fanOut) parts.Add($"fan-out ≤ {fanOut}");
            if (limits.MaxCyclomaticComplexity is { } cc) parts.Add($"complexity ≤ {cc}");
            groups.Add($"{group}: {string.Join(" · ", parts)}");
        }
        Add("service", t.Service);
        Add("entity", t.Entity);
        Add("endpoint", t.Endpoint);
        Add("dbContext", t.DbContext);
        return groups.Count == 0 ? null : string.Join("; ", groups);
    }
}
