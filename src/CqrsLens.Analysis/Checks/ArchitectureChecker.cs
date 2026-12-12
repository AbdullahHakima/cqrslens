namespace CqrsLens;

/// <summary>Post-analysis architecture checks (missing/multiple handlers, layer violations, circular project/service dependencies, validator hygiene, and dead-flow signals).</summary>
public static class ArchitectureChecker {
    public const string MissingHandlerCode = "MissingHandler"; public const string MultipleHandlersCode = "MultipleHandlers";
    public const string LayerViolationCode = "LayerViolation"; public const string ApplicationLayerViolationCode = "ApplicationLayerViolation";
    public const string CircularProjectDependencyCode = "CircularProjectDependency";
    public const string CommandWithoutValidatorCode = "CommandWithoutValidator"; public const string OrphanValidatorCode = "OrphanValidator";
    public const string OrphanNotificationCode = "OrphanNotification"; public const string AmbiguousProjectNameCode = "AmbiguousProjectName";
    public const string UnreachableRequestCode = "UnreachableRequest"; public const string UnpublishedNotificationCode = "UnpublishedNotification";
    public const string CircularServiceDependencyCode = "CircularServiceDependency";
    public static List<CheckFinding> RunChecks(AnalysisResult result) {
        var findings = new List<CheckFinding>();
        var projectsByName = BuildProjectNameIndex(result);
        ReportAmbiguousNames(result, projectsByName, findings);
        var testProjects = CollectTestProjects(result);
        RunRequestHandlerChecks(result, testProjects, findings);
        ProjectLayerChecks.Run(result, projectsByName, findings);
        RunRequestValidatorChecks(result, testProjects, findings);
        RunNotificationChecks(result, testProjects, findings);
        RunFlowReachabilityChecks(result, testProjects, findings);
        ServiceCycleChecks.Run(result, findings);
        SortFindings(findings);
        return findings;
    }

    /// <summary>Applies .cqrslens.json rule severities; null means the rule is off.</summary>
    public static List<CheckFinding> ApplyRuleSeverities(IEnumerable<CheckFinding> findings, IReadOnlyDictionary<string, CheckSeverity?> overrides) {
        var filtered = new List<CheckFinding>();
        foreach (var finding in findings) {
            var severity = finding.Severity;
            if (overrides.TryGetValue(finding.Code, out var configured)) {
                if (configured is null) continue;
                severity = configured.Value;
            }
            filtered.Add(finding with { Severity = severity });
        }
        SortFindings(filtered);
        return filtered;
    }
    public static bool HasErrors(IEnumerable<CheckFinding> findings) => findings.Any(f => f.Severity == CheckSeverity.Error);
    internal static Dictionary<string, List<ProjectInfo>> BuildProjectNameIndex(AnalysisResult result)
        => result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    internal static HashSet<string> CollectTestProjects(AnalysisResult result) {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in result.Projects)
            if (string.Equals(p.Layer, "Tests", StringComparison.OrdinalIgnoreCase) || TestProjectDiscovery.IsTestProject(p)) names.Add(p.Name);
        foreach (var tp in TestProjectDiscovery.DiscoverTestProjects(result)) names.Add(tp.Name);
        foreach (var sp in result.ServiceProfiles)
            if (sp.RuntimeRole == ServiceRuntimeRole.Tests) names.Add(sp.ProjectName);
        return names;
    }
    private static void ReportAmbiguousNames(AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, List<CheckFinding> findings)
    {
        var layerRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameOnlyRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in result.Projects) {
            if (string.Equals(p.Layer, "Domain", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Layer, "Application", StringComparison.OrdinalIgnoreCase))
                layerRefs.UnionWith(p.ReferenceNames);
            if (p.ReferenceIncludes.Count == 0) nameOnlyRefs.UnionWith(p.ReferenceNames);
        }
        foreach (var (name, projects) in projectsByName.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)) {
            if (projects.Count < 2 || !(layerRefs.Contains(name) || nameOnlyRefs.Contains(name))) continue;
            var skipped = nameOnlyRefs.Contains(name) ? "cycle checks skip name-only references to it" : "layer checks skip references to it";
            findings.Add(new CheckFinding(CheckSeverity.Warning, AmbiguousProjectNameCode,
                $"Project name `{name}` is used by {projects.Count} projects; {skipped}.",
                Target: name, Location: SourceLocation.FromLine(projects[0].FilePath, result.RootPath, 1, 1), ProjectName: name));
        }
    }
    /// <summary>
    /// Shapes declared in test projects are fixtures (test doubles, deliberately unhandled requests);
    /// request/notification hygiene checks describe production code only.
    /// </summary>
    private static bool IsInTestProject(string? projectName, IReadOnlySet<string> testProjects)
        => projectName is not null && testProjects.Contains(projectName);
    private static void RunRequestHandlerChecks(AnalysisResult result, IReadOnlySet<string> testProjects, List<CheckFinding> findings) {
        var testHandlers = result.Handlers.Where(h => IsInTestProject(h.ProjectName, testProjects))
            .Select(h => h.FullName).ToHashSet(StringComparer.Ordinal);
        var handlerProjects = result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ProjectName, StringComparer.Ordinal);
        foreach (var r in result.Requests) {
            if (IsInTestProject(r.ProjectName, testProjects)) continue;
            var handlers = r.Handlers.Where(h => !testHandlers.Contains(h)).ToList();
            if (handlers.Count == 0 && r.Handlers.Count == 0)
                findings.Add(new CheckFinding(CheckSeverity.Error, MissingHandlerCode, $"Request `{r.FullName}` has no handler.", Target: r.FullName, Location: r.Location, ProjectName: r.ProjectName));
            else if (handlers.Count == 0)
                findings.Add(new CheckFinding(CheckSeverity.Error, MissingHandlerCode, $"Request `{r.FullName}` has no production handler; only test-project handler(s) were found ({string.Join(", ", r.Handlers)}).", Target: r.FullName, Location: r.Location, ProjectName: r.ProjectName));
            else if (handlers.Count > 1 && !IsCompetingBusConsumers(r, handlers, handlerProjects))
                findings.Add(new CheckFinding(CheckSeverity.Error, MultipleHandlersCode, $"Request `{r.FullName}` has {handlers.Count} handlers ({string.Join(", ", handlers)}); a request should have a single handler.", Target: r.FullName, Location: r.Location, ProjectName: r.ProjectName));
        }
    }
    /// <summary>Bus commands handled on separate endpoints (projects) are competing consumers by design, not duplicate handlers.</summary>
    private static bool IsCompetingBusConsumers(CqrsRequest request, List<string> handlers, Dictionary<string, string?> handlerProjects)
        => IsBusMessage(request.ViaMarker) &&
           handlers.Select(h => handlerProjects.GetValueOrDefault(h) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() == handlers.Count;
    private static bool IsBusMessage(string? viaMarker) => viaMarker is not null && MessageBusConventions.BusMarkers.Contains(viaMarker);
    private const string ExternalProducerNote = " Bus messages are often produced by another service; if so, this warning can be baselined.";
    private static void RunRequestValidatorChecks(AnalysisResult result, IReadOnlySet<string> testProjects, List<CheckFinding> findings) {
        // Bus messages are validated at the producing edge or by bus filters, not by FluentValidation on the message.
        foreach (var r in result.Requests)
            if (r.Kind == "Command" && r.Validators.Count == 0 && !IsBusMessage(r.ViaMarker) && !IsInTestProject(r.ProjectName, testProjects))
                findings.Add(new CheckFinding(CheckSeverity.Warning, CommandWithoutValidatorCode, $"Command `{r.FullName}` has no validator.", Target: r.FullName, Location: r.Location, ProjectName: r.ProjectName));
        if (result.Validators.Count == 0 || result.Requests.Count == 0) return;
        var linked = new HashSet<string>(result.Requests.SelectMany(r => r.Validators), StringComparer.OrdinalIgnoreCase);
        var bySimple = result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        foreach (var v in result.Validators) {
            if (IsInTestProject(v.ProjectName, testProjects) || linked.Contains(v.FullName) || result.NonConcreteRequestNames.Contains(v.TargetType)) continue;
            if (bySimple.TryGetValue(v.TargetType, out var matching) && matching.Length > 1 &&
                (string.IsNullOrEmpty(v.TargetNamespace) || matching.Any(r => string.Equals(r.Namespace, v.TargetNamespace, StringComparison.Ordinal))))
                continue;
            var targetDisplay = string.IsNullOrEmpty(v.TargetNamespace) ? v.TargetType : $"{v.TargetNamespace}.{v.TargetType}";
            findings.Add(new CheckFinding(CheckSeverity.Warning, OrphanValidatorCode,
                $"Validator `{v.FullName}` targets `{targetDisplay}`, which does not match any discovered CQRS request.",
                Target: v.FullName, Location: v.Location, ProjectName: v.ProjectName));
        }
    }
    private static void RunNotificationChecks(AnalysisResult result, IReadOnlySet<string> testProjects, List<CheckFinding> findings) {
        foreach (var n in result.Notifications)
            if (n.Handlers.Count == 0 && !IsInTestProject(n.ProjectName, testProjects))
                findings.Add(new CheckFinding(CheckSeverity.Warning, OrphanNotificationCode, $"Notification `{n.FullName}` has no handler.", Target: n.FullName, Location: n.Location, ProjectName: n.ProjectName));
    }
    private static void RunFlowReachabilityChecks(AnalysisResult result, IReadOnlySet<string> testProjects, List<CheckFinding> findings) {
        if (!result.FlowAnalyzed || (result.Requests.Count == 0 && result.Notifications.Count == 0)) return;
        HashSet<string> prodReq = new(StringComparer.Ordinal), testReq = new(StringComparer.Ordinal),
                        prodNotif = new(StringComparer.Ordinal), testNotif = new(StringComparer.Ordinal);
        foreach (var site in result.DispatchCallSites)
            (site.IsTestProject ? (site.TargetKind == DispatchTargetKind.Request ? testReq : testNotif)
                : (site.TargetKind == DispatchTargetKind.Request ? prodReq : prodNotif)).Add(site.TargetFullName);
        foreach (var ep in result.Endpoints)
            if (!string.IsNullOrEmpty(ep.TargetRequestFullName))
                ((ep.ProjectName is not null && testProjects.Contains(ep.ProjectName)) ? testReq : prodReq).Add(ep.TargetRequestFullName);
        var unresolved = result.UnresolvedDispatches.Count(u => !u.IsTestProject);
        var unresolvedNote = unresolved == 0 ? "" : $" {unresolved} unresolved dispatch call(s) in the solution could not be resolved and are not counted as call sites.";
        foreach (var r in result.Requests)
            if (r.Handlers.Count > 0 && !prodReq.Contains(r.FullName) && !IsInTestProject(r.ProjectName, testProjects))
                findings.Add(new CheckFinding(CheckSeverity.Warning, UnreachableRequestCode,
                    $"Request `{r.FullName}` has {r.Handlers.Count} handler(s) but no production call site." + (testReq.Contains(r.FullName) ? " Only test-project call site(s) were found." : "") + unresolvedNote +
                    (IsBusMessage(r.ViaMarker) ? ExternalProducerNote : ""),
                    Target: r.FullName, Location: r.Location, ProjectName: r.ProjectName));
        foreach (var n in result.Notifications)
            if (n.Handlers.Count > 0 && !prodNotif.Contains(n.FullName) && !IsInTestProject(n.ProjectName, testProjects))
                findings.Add(new CheckFinding(CheckSeverity.Warning, UnpublishedNotificationCode,
                    $"Notification `{n.FullName}` has {n.Handlers.Count} handler(s) but no production publisher." + (testNotif.Contains(n.FullName) ? " Only test-project publisher(s) were found." : "") + unresolvedNote +
                    (IsBusMessage(n.ViaMarker) ? ExternalProducerNote : ""),
                    Target: n.FullName, Location: n.Location, ProjectName: n.ProjectName));
    }
    private static void SortFindings(List<CheckFinding> findings) => findings.Sort((a, b) => {
            var bySeverity = b.Severity.CompareTo(a.Severity);
            if (bySeverity != 0) return bySeverity;
            var byCode = string.Compare(a.Code, b.Code, StringComparison.Ordinal);
            return byCode != 0 ? byCode : string.Compare(a.Message, b.Message, StringComparison.Ordinal);
        });
}
