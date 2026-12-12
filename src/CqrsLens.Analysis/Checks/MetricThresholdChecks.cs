namespace CqrsLens;

/// <summary>Opt-in checks that compare handler and component metrics with the limits configured in .cqrslens.json.</summary>
public static class MetricThresholdChecks {
    public const string HandlerTooLongCode = "HandlerTooLong";
    public const string HandlerTooManyDependenciesCode = "HandlerTooManyDependencies";
    public const string HandlerHighFanOutCode = "HandlerHighFanOut";
    public const string HandlerTooComplexCode = "HandlerTooComplex";
    public const string ComponentTooLongCode = "ComponentTooLong";
    public const string ComponentTooManyDependenciesCode = "ComponentTooManyDependencies";
    public const string ComponentHighFanOutCode = "ComponentHighFanOut";
    public const string ComponentTooComplexCode = "ComponentTooComplex";
    public static readonly string[] Codes = [HandlerTooLongCode, HandlerTooManyDependenciesCode, HandlerHighFanOutCode, HandlerTooComplexCode,
        ComponentTooLongCode, ComponentTooManyDependenciesCode, ComponentHighFanOutCode, ComponentTooComplexCode];

    public static List<CheckFinding> Run(AnalysisResult result, MetricThresholds thresholds) {
        var findings = new List<CheckFinding>();
        if (!thresholds.Any) return findings;
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        var handlers = result.Handlers.Select(h => (h.FullName, h.Metrics, h.Location, h.ProjectName))
            .Concat(result.NotificationHandlers.Select(h => (h.FullName, h.Metrics, h.Location, h.ProjectName)));
        foreach (var (fullName, metrics, location, project) in handlers) {
            if (metrics is null || (project is not null && testProjects.Contains(project))) continue;
            void Check(int? limit, int value, string code, string what) {
                if (limit is { } max && value > max)
                    findings.Add(new CheckFinding(CheckSeverity.Warning, code, $"Handler `{fullName}` {what} (limit {max}).",
                        Target: fullName, Location: location, ProjectName: project));
            }
            Check(thresholds.MaxHandlerLines, metrics.Lines, HandlerTooLongCode, $"has {metrics.Lines} lines of code");
            Check(thresholds.MaxConstructorDependencies, metrics.ConstructorDependencies, HandlerTooManyDependenciesCode,
                $"takes {metrics.ConstructorDependencies} constructor dependencies");
            Check(thresholds.MaxFanOut, metrics.FanOut, HandlerHighFanOutCode, $"uses {metrics.FanOut} source types");
            Check(thresholds.MaxCyclomaticComplexity, metrics.CyclomaticComplexity, HandlerTooComplexCode,
                $"has cyclomatic complexity {metrics.CyclomaticComplexity} in `{metrics.MostComplexMember}`");
        }
        foreach (var component in result.ComponentMetrics) {
            if (thresholds.LimitsFor(component.Kind) is not { } limits || (component.ProjectName is not null && testProjects.Contains(component.ProjectName))) continue;
            var metrics = component.Metrics;
            var label = $"{KindLabel(component.Kind)} `{component.FullName}`";
            void Check(int? limit, int value, string code, string what) {
                if (limit is { } max && value > max)
                    findings.Add(new CheckFinding(CheckSeverity.Warning, code, $"{label} {what} (limit {max}).",
                        Target: component.FullName, Location: component.Location, ProjectName: component.ProjectName));
            }
            Check(limits.MaxLines, metrics.Lines, ComponentTooLongCode, $"has {metrics.Lines} lines of code");
            Check(limits.MaxConstructorDependencies, metrics.ConstructorDependencies, ComponentTooManyDependenciesCode,
                $"takes {metrics.ConstructorDependencies} constructor parameters");
            Check(limits.MaxFanOut, metrics.FanOut, ComponentHighFanOutCode, $"uses {metrics.FanOut} source types");
            Check(limits.MaxCyclomaticComplexity, metrics.CyclomaticComplexity, ComponentTooComplexCode,
                $"has cyclomatic complexity {metrics.CyclomaticComplexity} in `{metrics.MostComplexMember}`");
        }
        // Duplicate shapes (the same handler recorded twice) must not double-report.
        return findings.DistinctBy(f => (f.Code, f.Target, f.Location)).ToList();
    }

    /// <summary>"Service", "Aggregate root", … as the first words of a finding.</summary>
    public static string KindLabel(ComponentKind kind) => kind switch {
        ComponentKind.DbContext => "DbContext", ComponentKind.Controller => "Controller", ComponentKind.Endpoint => "Endpoint class",
        ComponentKind.AggregateRoot => "Aggregate root", ComponentKind.Entity => "Entity", ComponentKind.Service => "Service",
        _ => kind.ToString(),
    };
}
