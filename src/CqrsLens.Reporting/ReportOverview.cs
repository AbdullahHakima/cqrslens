namespace CqrsLens;

/// <summary>Shared counts, scan status and first review targets for human-readable reports.</summary>
internal sealed class ReportOverview {
    public IReadOnlyList<CheckFinding> Active { get; }
    public IReadOnlyList<CheckFinding> Known { get; }
    public bool Complete { get; }
    public int Errors { get; }
    public int Warnings => Active.Count - Errors;
    public string Counts { get; }
    public string Summary { get; }
    public const string Incomplete = "Scan incomplete. Review the scan diagnostics before relying on these results.";

    public ReportOverview(AnalysisResult result) : this(result.Checks, result.BaselineApplied, result.CanRunStrictChecks) { }

    public ReportOverview(IReadOnlyList<CheckFinding> checks, bool baselineApplied, bool complete = true) {
        Active = baselineApplied ? checks.Where(c => !c.IsKnown).ToList() : checks;
        Known = baselineApplied ? checks.Where(c => c.IsKnown).ToList() : [];
        Complete = complete;
        Errors = Active.Count(c => c.Severity == CheckSeverity.Error);
        Counts = baselineApplied ? $"{Errors} new error(s), {Warnings} new warning(s)" : $"{Errors} error(s), {Warnings} warning(s)";
        Summary = checks.Count == 0 ? (complete ? "All checks passed." : Incomplete)
            : baselineApplied ? $"{Counts}; {Known.Count} known finding(s) from the baseline." : Counts + ".";
    }

    public static bool DirectOnly(AnalysisResult result) => result.Requests.Count == 0 && result.Handlers.Count == 0 &&
        result.Behaviors.Count == 0 && result.SystemEntrypoints.Count > 0;

    public static IEnumerable<(string Label, int Count)> Metrics(AnalysisResult result) {
        var direct = DirectOnly(result);
        if (direct) {
            yield return ("System entrypoints", result.SystemEntrypoints.Count);
            yield return ("Integration flows", result.IntegrationFlows.Count);
            if (result.Validators.Count > 0) yield return ("Validators", result.Validators.Count);
        } else {
            yield return ("Requests (commands + queries)", result.Requests.Count);
            yield return ("Handlers", result.Handlers.Count);
            yield return ("Validators", result.Validators.Count);
            yield return ("Pipeline behaviors", result.Behaviors.Count);
        }
        if (!direct || result.DbContexts.Count > 0 || result.DataStores.Count == 0)
            yield return ("DbContexts", result.DbContexts.Count);
        if (result.DataStores.Count > result.DbContexts.Count ||
            result.DataStores.Any(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6))
            yield return ("Data stores", result.DataStores.Count);
        if (result.Notifications.Count > 0 || result.NotificationHandlers.Count > 0) {
            yield return ("Notifications (domain events)", result.Notifications.Count);
            yield return ("Notification handlers", result.NotificationHandlers.Count);
        }
        if (!direct && (result.SystemEntrypoints.Count > 0 || result.IntegrationFlows.Count > 0)) {
            yield return ("System entrypoints", result.SystemEntrypoints.Count);
            yield return ("Integration flows", result.IntegrationFlows.Count);
        }
    }

    public IEnumerable<(CheckSeverity Severity, int Count, string Code, string Action, string Example)> Priorities() {
        var groups = Active.GroupBy(c => (c.Severity, c.Code))
            .OrderByDescending(g => g.Key.Severity == CheckSeverity.Error)
            .ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Code, StringComparer.Ordinal);
        foreach (var group in groups.Take(3)) {
            var example = group.FirstOrDefault(c => c.Location is not null) ?? group.First();
            yield return (group.Key.Severity, group.Count(), group.Key.Code, ActionFor(group.Key.Code),
                example.Location?.ToString() ?? example.Target ?? example.ProjectName ?? "—");
        }
    }

    private static string ActionFor(string code) => code switch {
        ArchitectureChecker.MissingHandlerCode => "Look for a production handler for this request",
        ArchitectureChecker.MultipleHandlersCode => "Check which handler should own this request",
        ArchitectureChecker.CommandWithoutValidatorCode => "Check which command inputs need validation",
        ArchitectureChecker.UnreachableRequestCode => "Trace where production code sends this request",
        ArchitectureChecker.OrphanValidatorCode => "Check the request type this validator targets",
        ArchitectureChecker.OrphanNotificationCode => "Check which handler should receive this event",
        ArchitectureChecker.UnpublishedNotificationCode => "Trace where production code publishes this event",
        ArchitectureChecker.LayerViolationCode or ArchitectureChecker.ApplicationLayerViolationCode => "Review the dependency on an outer layer",
        ArchitectureChecker.CircularProjectDependencyCode => "Follow the project references that form the cycle",
        ArchitectureChecker.CircularServiceDependencyCode => "Follow the service dependencies that form the cycle",
        ArchitectureChecker.AmbiguousProjectNameCode => "Check which projects share the same name",
        _ => "Review the rule and its evidence in Architecture Checks"
    };
}
