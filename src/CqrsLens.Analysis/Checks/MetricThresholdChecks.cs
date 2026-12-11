namespace CqrsLens;

/// <summary>Opt-in checks that compare handler metrics with the limits configured in .cqrslens.json.</summary>
public static class MetricThresholdChecks {
    public const string HandlerTooLongCode = "HandlerTooLong";
    public const string HandlerTooManyDependenciesCode = "HandlerTooManyDependencies";
    public const string HandlerHighFanOutCode = "HandlerHighFanOut";
    public const string HandlerTooComplexCode = "HandlerTooComplex";
    public static readonly string[] Codes = [HandlerTooLongCode, HandlerTooManyDependenciesCode, HandlerHighFanOutCode, HandlerTooComplexCode];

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
        // Duplicate shapes (the same handler recorded twice) must not double-report.
        return findings.DistinctBy(f => (f.Code, f.Target, f.Location)).ToList();
    }
}
