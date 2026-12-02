namespace CqrsLens;

/// <summary>Builds a deterministic TDD strategy and collaborator boundary map for one CQRS slice or operation.</summary>
internal static class AgentSliceTestPlanGenerator {
    internal const int MaxScenarios = 20;

    internal sealed record SliceTestTarget(string FullName, string? Project, JsonLocation? Location);
    internal sealed record SliceTestEvidence(string Kind, string Target, string? Project, JsonLocation? Location);
    internal sealed record SliceTestSuggestion(string Boundary, string Level, string Target, string Purpose, IReadOnlyList<SliceTestEvidence> Evidence);
    internal sealed record SliceTestStep(string Stage, string Instruction);
    internal sealed record SliceTestCollaborator(
        string DeclaredType, string? ResolvedType, string ResolutionSource, IReadOnlyList<string> CalledMethods, string RecommendedDouble);
    internal sealed record SliceTestScenarioMapping(string ScenarioName, string RecommendedBoundary, string Level, string Confidence, string Rationale);

    internal sealed record SliceTestPlan(string Request, string Status, IReadOnlyList<SliceTestScenario> Scenarios,
        IReadOnlyList<SliceTestTarget> Candidates, IReadOnlyList<SliceTestSuggestion> SuggestedTests,
        IReadOnlyList<SliceTestEvidence> ExistingTestDispatches, IReadOnlyList<string> OpenQuestions,
        IReadOnlyList<SliceTestStep> Steps, IReadOnlyList<SliceTestPayloadField>? Payload = null,
        IReadOnlyList<SliceTestCollaborator>? Collaborators = null, IReadOnlyList<string>? ActiveBehaviors = null,
        IReadOnlyList<TestProjectInfo>? TestProjects = null, IReadOnlyList<TestMethodReference>? DiscoveredTests = null,
        IReadOnlyList<SliceTestScenarioMapping>? ScenarioMappings = null);

    private sealed record ScenarioRule(string Boundary, string Level, string Reason,
        string[] Prefixes, string[] Words, string[] OrdinalWords, string[] Substrings, bool CheckRoute = false);
    private static readonly ScenarioRule[] ScenarioRules = [
        new("validation", "unit", "Scenario describes validation or input rejection rules and the slice has a linked validator.",
            ["validat", "invalid", "reject"], ["required", "empty", "missing", "format", "range", "validation"], [], ["bad input", "error for"]),
        new("http", "integration", "Scenario exercises HTTP routing, binding, or status codes and the slice exposes an endpoint.",
            [], ["http", "https", "endpoint", "route", "controller", "api", "unauthorized", "forbidden", "200", "201", "204", "400", "401", "403", "404", "409", "422", "500"],
            ["GET", "POST", "PUT", "DELETE", "PATCH"], ["status code", "query string"], CheckRoute: true),
        new("grpc", "integration", "Scenario exercises gRPC RPC contracts or ServerCallContext metadata and the slice exposes a gRPC boundary.",
            [], ["grpc", "rpc", "proto", "protobuf", "servercallcontext", "metadata"], [], []),
        new("host", "integration", "Scenario exercises background worker or message consumer host execution and the slice exposes a hosted boundary.",
            [], ["worker", "background", "hosted", "consumer", "queue", "retry", "job", "cron"], [], []),
        new("notification", "integration", "Scenario asserts notification publication or consumer delivery and the slice publishes notifications.",
            ["notif", "publish", "emit", "subscriber", "consumer"], ["broadcast", "email"], [], ["domain event", "integration event"]),
        new("persistence", "integration", "Scenario depends on stored or retrieved persistence state and the slice has a persistence boundary.",
            ["persist", "retriev"], ["database", "dbcontext", "save", "saved", "saves", "saving", "store", "stored", "stores", "entity", "entities", "table", "repository", "transaction", "sql", "queried"],
            [], ["ef core"]),];
    private static readonly SliceTestStep[] FixedSteps = [
        new("red", "Inspect existing tests and their assertions. Test dispatches are navigation hints. Add or refine one scenario test and verify it fails for the behavior you intend to change."),
        new("green", "Make the smallest production change that satisfies the failing assertion, then rerun the focused test."),
        new("refactor", "Improve names and boundaries while keeping the scenario passing, then run the affected test suite."),];
    internal static SliceTestPlan Generate(AnalysisResult result, string requestName, IReadOnlyList<SliceTestScenario> scenarios) {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestName);
        ArgumentNullException.ThrowIfNull(scenarios);
        if (scenarios.Count is < 1 or > MaxScenarios)
            throw new ArgumentException($"Provide between 1 and {MaxScenarios} behavior scenarios.", nameof(scenarios));
        foreach (var s in scenarios)
            if (s is null || string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Given) || string.IsNullOrWhiteSpace(s.When) || string.IsNullOrWhiteSpace(s.Then))
                throw new ArgumentException("Each scenario requires non-empty name, given, when, and then values.", nameof(scenarios));
        var name = requestName.Trim();
        var matches = result.Requests
            .Where(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || r.FullName.Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.FullName, StringComparer.Ordinal).ThenBy(r => r.ProjectName, StringComparer.Ordinal)
            .ThenBy(r => r.Location?.File, StringComparer.Ordinal).ThenBy(r => r.Location?.Line).ToArray();
        var plan = new SliceTestPlan(name, "proposed", scenarios.ToArray(),
            matches.Select(r => new SliceTestTarget(r.FullName, r.ProjectName, Location(r.Location))).ToArray(), [], [], [], []);
        if (matches.Length > 1)
            return plan with { Status = "ambiguous", OpenQuestions = ["Which request owns the behavior? Use a full type name or scan the owning project when full names are duplicated."] };
        if (matches.Length == 1) return PlanExisting(result, matches[0], plan);
        if (TryPlanEntrypoint(result, name, plan, out var epPlan)) return epPlan;
        if (TryPlanService(result, name, plan, out var svcPlan)) return svcPlan;
        if (!result.CanRunStrictChecks) {
            var codes = string.Join(", ", result.Diagnostics.Select(d => d.Code).Distinct(StringComparer.Ordinal));
            return plan with { Status = "unresolved", OpenQuestions = [$"Can the owning source be scanned successfully? Review these diagnostics before deciding whether the request is new: {codes}."] };
        }
        return plan with {
            SuggestedTests = [new("request-behavior", "unit", name, "Choose the smallest public behavior boundary and turn each agreed scenario into a test for its observable outcome.", [])],
            OpenQuestions = ["The request was not found in the scanned model. Which project owns it, and what public behavior contract should its tests exercise?"],
            Steps = FixedSteps, ActiveBehaviors = GetActiveBehaviors(result), TestProjects = TestProjectDiscovery.DiscoverTestProjects(result),
            ScenarioMappings = MapScenarios(scenarios, new HashSet<string>(StringComparer.Ordinal) { "request-behavior" }),
        };
    }
    private static SliceTestPlan PlanExisting(AnalysisResult result, CqrsRequest request, SliceTestPlan plan) {
        var suggestions = new List<SliceTestSuggestion>();
        var questions = new List<string>();
        var handlers = ResolveLinked(result.Handlers, request.Handlers, h => h.FullName);
        var reqEv = Evidence("request", request.FullName, request.ProjectName, request.Location);
        HandlerInfo? uniqueHandler = null;
        if (request.Handlers.Count == 1 && handlers.Length == 1) {
            uniqueHandler = handlers[0];
            suggestions.Add(new("request-behavior", "unit", uniqueHandler.FullName,
                "Exercise the linked handler and assert the scenario's observable result or side effect. Substitute collaborators outside the unit boundary.",
                [reqEv, Evidence("handler", uniqueHandler.FullName, uniqueHandler.ProjectName, uniqueHandler.Location)]));
        } else {
            questions.Add("Which handler owns the behavior? The scan does not identify one unambiguous handler for this request.");
            suggestions.Add(new("request-behavior", "unit", request.FullName, "Choose the smallest owning behavior boundary before implementing the scenarios.", [reqEv]));
        }
        AddSuggestion(suggestions, request.FullName, "validation", "unit",
            "Test the linked validator for any stated input rules. Derive invalid examples and expected errors from the agreed behavior and validator source.",
            ResolveLinked(result.Validators, request.Validators, v => v.FullName).Select(v => Evidence("validator", v.FullName, v.ProjectName, v.Location)));
        var endpoints = result.Endpoints.Where(e => string.Equals(e.TargetRequestFullName, request.FullName, StringComparison.Ordinal)).ToArray();
        AddSuggestion(suggestions, request.FullName, "http", "integration",
            "Use a test host for scenarios that depend on HTTP binding, status, authorization, or middleware. Confirm the contract in endpoint source before writing assertions.",
            endpoints.Select(e => Evidence(e.IsInferred ? "inferred-endpoint" : "endpoint", e.IsInferred ? e.Name : e.DisplayLabel, e.ProjectName, e.Location)));
        var linkedHandlers = handlers.Select(h => h.FullName).ToHashSet(StringComparer.Ordinal);
        AddSuggestion(suggestions, request.FullName, "persistence", "integration",
            "When the scenario depends on stored or retrieved state, test against the configured provider and assert the agreed state or result at the persistence boundary.",
            result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && linkedHandlers.Contains(e.From)).Select(e => Evidence("db-context", e.To, e.ProjectName, e.Location))
                .Concat(result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && linkedHandlers.Contains(e.From)).Select(e => Evidence("di-resolved-db-context", e.To, e.ProjectName, e.Location)))
                .Concat(handlers.SelectMany(h => h.TouchedEntities.Select(entity => Evidence("db-set-touch", entity, h.ProjectName, h.Location)))));
        var published = request.PublishedNotifications.Concat(handlers.SelectMany(h => h.PublishedNotifications));
        AddSuggestion(suggestions, request.FullName, "notification", "integration",
            "Test publication and consumer behavior when the scenario depends on notification delivery. Confirm the event contract and registration in source.",
            ResolveLinked(result.Notifications, published, n => n.FullName).Select(n => Evidence("notification", n.FullName, n.ProjectName, n.Location)));
        var testDispatches = result.DispatchCallSites
            .Where(s => s.IsTestProject && s.TargetKind == DispatchTargetKind.Request && string.Equals(s.TargetFullName, request.FullName, StringComparison.Ordinal))
            .Select(s => Evidence("test-dispatch", s.SenderFullName ?? s.TargetFullName, s.ProjectName, s.Location)).ToArray();
        if (!result.CanRunStrictChecks) questions.Add("Could scan diagnostics affect this slice? Inspect the source before relying on missing links.");
        var testProjects = TestProjectDiscovery.DiscoverTestProjects(result);
        AddTestProjectCoverageQuestion(questions, testProjects, request.ProjectName);
        var payload = request.Properties.Select(p => new SliceTestPayloadField(p.Name, p.Type)).ToArray();
        var collaborators = uniqueHandler is not null
            ? BuildCollaboratorsCore(result, uniqueHandler.Dependencies, [uniqueHandler.FullName], uniqueHandler.Namespace, uniqueHandler.ImportedNamespaces, request.ProjectName, testProjects)
            : [];
        var discoveredTests = TestProjectDiscovery.FindTestReferencesForSlice(result, request);
        return FinalizePlan(result, plan, suggestions, questions, collaborators, testProjects, discoveredTests, testDispatches, payload);
    }
    private static bool TryPlanEntrypoint(AnalysisResult result, string name, SliceTestPlan plan, out SliceTestPlan resolvedPlan) {
        if (result.SystemEntrypoints.Count == 0) { resolvedPlan = plan; return false; }
        var eps = result.SystemEntrypoints;
        var matched = eps.Where(ep => ep.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || ep.DisplayLabel.Equals(name, StringComparison.OrdinalIgnoreCase) || ep.RouteOrTrigger.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matched.Length == 0) { var sfx = "." + name; matched = eps.Where(ep => ep.Name.EndsWith(sfx, StringComparison.OrdinalIgnoreCase)).ToArray(); }
        if (matched.Length == 0) { var pfx = name + "."; var mid = "." + name + "."; matched = eps.Where(ep => ep.Name.StartsWith(pfx, StringComparison.OrdinalIgnoreCase) || ep.Name.Contains(mid, StringComparison.OrdinalIgnoreCase)).ToArray(); }
        if (matched.Length == 0) { resolvedPlan = plan; return false; }
        matched = matched.OrderBy(ep => ep.Name, StringComparer.Ordinal).ThenBy(ep => ep.DisplayLabel, StringComparer.Ordinal)
            .ThenBy(ep => ep.ProjectName, StringComparer.Ordinal).ThenBy(ep => ep.Location?.File, StringComparer.Ordinal).ThenBy(ep => ep.Location?.Line).ToArray();
        if (matched.Length > 1) {
            resolvedPlan = plan with {
                Status = "ambiguous", Candidates = matched.Select(ep => new SliceTestTarget(
                    !string.IsNullOrWhiteSpace(ep.DisplayLabel) && !string.Equals(ep.DisplayLabel, ep.Name, StringComparison.OrdinalIgnoreCase) ? $"{ep.Name} ({ep.DisplayLabel})" : ep.Name,
                    ep.ProjectName, Location(ep.Location))).ToArray(),
                OpenQuestions = ["Which operation owns the behavior? Use a full operation name (such as Class.Method) or exact route/trigger when multiple operations match."],
            };
            return true;
        }
        var ep = matched[0];
        var suggestions = new List<SliceTestSuggestion>();
        var questions = new List<string>();
        var epEv = Evidence("entrypoint", ep.DisplayLabel, ep.ProjectName, ep.Location);
        var primary = ep.CalledServices.Count == 1 ? ep.CalledServices[0] : ep.Name;
        var unitEv = new List<SliceTestEvidence> { epEv };
        unitEv.AddRange(ep.CalledServices.Distinct(StringComparer.Ordinal).Select(s => Evidence("service", s, ep.ProjectName, ep.Location)));
        AddSuggestion(suggestions, primary, "request-behavior", "unit",
            "Exercise the operation or its primary service with test doubles for external collaborators and assert the observable result or side effect.", unitEv);
        var (bKind, bPurpose) = ep.Kind switch {
            SystemEntrypointKind.Http or SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage => ("http", "Use a test host for scenarios that depend on HTTP routing, binding, status codes, or authorization. Confirm the contract in endpoint source before writing assertions."),
            SystemEntrypointKind.Grpc => ("grpc", "Exercise the gRPC service method via a test host or ServerCallContext double to verify request metadata, status codes, and payload mapping."),
            _ => ("host", "Exercise the background worker or message consumer in a test host with stubbed external dependencies to verify execution, retries, and side effects."),
        };
        AddSuggestion(suggestions, ep.Name, bKind, "integration", bPurpose, [epEv]);
        AddSuggestion(suggestions, ep.Name, "persistence", "integration",
            "When the scenario depends on stored or retrieved state, test against the configured provider and assert the agreed state or result at the persistence boundary.",
            ep.TouchedDbContexts.Distinct(StringComparer.Ordinal).Select(c => Evidence("db-context", c, ep.ProjectName, ep.Location))
                .Concat(ep.TouchedDataStores.Distinct(StringComparer.Ordinal).Select(d => Evidence("data-store", d, ep.ProjectName, ep.Location)))
                .Concat(ep.TouchedEntities.Distinct(StringComparer.Ordinal).Select(e => Evidence("db-set-touch", e, ep.ProjectName, ep.Location))));
        AddSuggestion(suggestions, ep.Name, "notification", "integration",
            "Test message publication and downstream consumer contracts when the scenario depends on event delivery.",
            ep.PublishedMessages.Distinct(StringComparer.Ordinal).Select(m => Evidence("published-message", m, ep.ProjectName, ep.Location)));
        if (!result.CanRunStrictChecks) questions.Add("Could scan diagnostics affect this operation? Inspect the source before relying on missing links.");
        var testProjects = TestProjectDiscovery.DiscoverTestProjects(result);
        AddTestProjectCoverageQuestion(questions, testProjects, ep.ProjectName);
        var dot = ep.Name.LastIndexOf('.');
        var ownerNames = dot > 0 ? new List<string> { ep.Name, ep.Name[..dot] } : new List<string> { ep.Name };
        var collaborators = BuildCollaboratorsCore(result, ep.CalledServices.Concat(ep.TouchedDbContexts).Distinct(StringComparer.Ordinal).ToArray(),
            ownerNames, dot > 0 ? ep.Name[..dot] : null, [], ep.ProjectName, testProjects);
        var discoveredTests = FindTargetTests(result, ownerNames.Concat(ep.CalledServices), ep.ProjectName);
        resolvedPlan = FinalizePlan(result, plan, suggestions, questions, collaborators, testProjects, discoveredTests, [], null);
        return true;
    }
    private static bool TryPlanService(AnalysisResult result, string name, SliceTestPlan plan, out SliceTestPlan resolvedPlan) {
        if (result.ServiceResolutions.Count == 0) { resolvedPlan = plan; return false; }
        var valid = result.ServiceResolutions.Where(r => !r.IsAmbiguous && !string.IsNullOrWhiteSpace(r.Implementation)).ToArray();
        var implMatches = valid.Where(r => r.Implementation!.Equals(name, StringComparison.OrdinalIgnoreCase) || CSharpScanner.SimpleName(r.Implementation!).Equals(name, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.Implementation!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        if (implMatches.Length == 0)
            implMatches = valid.Where(r => r.Interface.Equals(name, StringComparison.OrdinalIgnoreCase) || r.InterfaceName.Equals(name, StringComparison.OrdinalIgnoreCase) || CSharpScanner.SimpleName(r.InterfaceName).Equals(name, StringComparison.OrdinalIgnoreCase))
                .GroupBy(r => r.Implementation!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        if (implMatches.Length == 0) { resolvedPlan = plan; return false; }
        if (implMatches.Length > 1) {
            resolvedPlan = plan with {
                Status = "ambiguous", Candidates = implMatches.Select(g => new SliceTestTarget(g.Key, ResolveServiceProjectName(result, g.Key),
                    Location(g.SelectMany(r => r.Candidates).FirstOrDefault(c => string.Equals(c.Type, g.Key, StringComparison.Ordinal))?.Location))).ToArray(),
                OpenQuestions = ["Multiple concrete services matched. Use the full service type name to target one implementation."],
            };
            return true;
        }
        var impl = implMatches[0].Key;
        var matchedRes = implMatches[0].ToArray();
        var suggestions = new List<SliceTestSuggestion>();
        var questions = new List<string>();
        var implLoc = matchedRes.SelectMany(r => r.Candidates).FirstOrDefault(c => string.Equals(c.Type, impl, StringComparison.Ordinal))?.Location;
        var proj = ResolveServiceProjectName(result, impl);
        var outgoing = result.ServiceCallEdges.Where(e => string.Equals(e.From, impl, StringComparison.Ordinal)).ToArray();
        var unitEv = new List<SliceTestEvidence> { Evidence("service", impl, proj, implLoc) };
        unitEv.AddRange(outgoing.Select(e => Evidence("service-call", $"{e.To}.{e.Method}", e.ProjectName ?? proj, e.Location)));
        AddSuggestion(suggestions, impl, "request-behavior", "unit", "Exercise the concrete service directly with substituted collaborators and assert its return values and side effects.", unitEv);
        var ifaces = matchedRes.SelectMany(r => new[] { r.InterfaceName, r.Interface }).Where(s => !string.IsNullOrWhiteSpace(s)).ToHashSet(StringComparer.Ordinal);
        ifaces.Add(impl);
        var callingEps = result.SystemEntrypoints.Where(ep => ep.CalledServices.Any(s => ifaces.Contains(s) || string.Equals(CSharpScanner.SimpleName(s), CSharpScanner.SimpleName(impl), StringComparison.Ordinal))).ToArray();
        AddSuggestion(suggestions, impl, "http", "integration", "Use a test host for scenarios entering through an HTTP endpoint calling this service.",
            callingEps.Where(ep => ep.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage).Select(ep => Evidence("entrypoint", ep.DisplayLabel, ep.ProjectName, ep.Location)));
        AddSuggestion(suggestions, impl, "grpc", "integration", "Exercise the gRPC endpoint calling this service via a test host or ServerCallContext double.",
            callingEps.Where(ep => ep.Kind == SystemEntrypointKind.Grpc).Select(ep => Evidence("entrypoint", ep.DisplayLabel, ep.ProjectName, ep.Location)));
        AddSuggestion(suggestions, impl, "host", "integration", "Exercise the background worker or message consumer invoking this service in a test host.",
            callingEps.Where(ep => ep.Kind is SystemEntrypointKind.Worker or SystemEntrypointKind.MessageConsumer).Select(ep => Evidence("entrypoint", ep.DisplayLabel, ep.ProjectName, ep.Location)));
        result.ServiceClassEffects.TryGetValue(impl, out var svcEff);
        AddSuggestion(suggestions, impl, "persistence", "integration",
            "When the scenario depends on stored or retrieved state, test against the configured provider and assert the agreed state or result at the persistence boundary.",
            result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && string.Equals(e.From, impl, StringComparison.Ordinal)).Select(e => Evidence("db-context", e.To, e.ProjectName, e.Location))
                .Concat(result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && string.Equals(e.From, impl, StringComparison.Ordinal)).Select(e => Evidence("di-resolved-db-context", e.To, e.ProjectName, e.Location)))
                .Concat((svcEff?.TouchedDbContexts ?? []).Select(c => Evidence("db-context", c, proj, implLoc)))
                .Concat((svcEff?.TouchedDataStores ?? []).Select(d => Evidence("data-store", d, proj, implLoc)))
                .Concat((svcEff?.TouchedEntities ?? []).Select(e => Evidence("db-set-touch", e, proj, implLoc))));
        if (svcEff is { PublishedMessages.Count: > 0 })
            AddSuggestion(suggestions, impl, "notification", "integration", "Test published message emission and downstream consumer contracts when the scenario depends on event delivery.",
                svcEff.PublishedMessages.Distinct(StringComparer.Ordinal).Select(m => Evidence("published-message", m, proj, implLoc)));
        if (!result.CanRunStrictChecks) questions.Add("Could scan diagnostics affect this service? Inspect the source before relying on missing links.");
        var testProjects = TestProjectDiscovery.DiscoverTestProjects(result);
        AddTestProjectCoverageQuestion(questions, testProjects, proj);
        var deps = outgoing.Select(e => e.Via)
            .Concat(result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && string.Equals(e.From, impl, StringComparison.Ordinal)).Select(e => e.To))
            .Concat(result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && string.Equals(e.From, impl, StringComparison.Ordinal)).Select(e => e.Via))
            .Concat(svcEff?.CalledServices ?? []).Concat(svcEff?.TouchedDbContexts ?? []).Distinct(StringComparer.Ordinal).ToArray();
        var dot = impl.LastIndexOf('.');
        var collaborators = BuildCollaboratorsCore(result, deps, [impl], dot > 0 ? impl[..dot] : null, [], proj, testProjects);
        var discoveredTests = FindTargetTests(result, ifaces, proj);
        resolvedPlan = FinalizePlan(result, plan, suggestions, questions, collaborators, testProjects, discoveredTests, [], null);
        return true;
    }
    private static SliceTestPlan FinalizePlan(AnalysisResult result, SliceTestPlan plan, List<SliceTestSuggestion> suggestions, List<string> questions,
        IReadOnlyList<SliceTestCollaborator> collaborators, IReadOnlyList<TestProjectInfo> testProjects,
        IReadOnlyList<TestMethodReference> discoveredTests, IReadOnlyList<SliceTestEvidence> existingDispatches, IReadOnlyList<SliceTestPayloadField>? payload)
        => plan with {
            Status = "existing", SuggestedTests = suggestions, ExistingTestDispatches = existingDispatches, OpenQuestions = questions,
            Steps = FixedSteps, Payload = payload, Collaborators = collaborators, ActiveBehaviors = GetActiveBehaviors(result),
            TestProjects = testProjects, DiscoveredTests = discoveredTests,
            ScenarioMappings = MapScenarios(plan.Scenarios, suggestions.Select(s => s.Boundary).ToHashSet(StringComparer.Ordinal)),
        };
    private static string? ResolveServiceProjectName(AnalysisResult result, string impl) {
        if (result.ServiceClassEffects.TryGetValue(impl, out var eff) && !string.IsNullOrWhiteSpace(eff.ProjectName)) return eff.ProjectName;
        var fromEdges =
            result.ServiceCallEdges.FirstOrDefault(e => string.Equals(e.From, impl, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.ProjectName))?.ProjectName
            ?? result.ServiceCallEdges.FirstOrDefault(e => string.Equals(e.To, impl, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.ProjectName))?.ProjectName
            ?? result.FlowEdges.FirstOrDefault(e => string.Equals(e.From, impl, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.ProjectName))?.ProjectName
            ?? result.ResolvedEdges.FirstOrDefault(e => string.Equals(e.From, impl, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.ProjectName))?.ProjectName
            ?? result.SystemEntrypoints.FirstOrDefault(ep => ep.CalledServices.Contains(impl, StringComparer.Ordinal) && !string.IsNullOrWhiteSpace(ep.ProjectName))?.ProjectName;
        if (!string.IsNullOrWhiteSpace(fromEdges)) return fromEdges;
        if (!string.IsNullOrEmpty(result.RootPath)) {
            var loc = result.ServiceResolutions.SelectMany(r => r.Candidates).FirstOrDefault(c => c.DeclaredInScan && c.Location is not null && string.Equals(c.Type, impl, StringComparison.Ordinal))?.Location;
            if (loc is not null) return ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar)))?.Name;
        }
        return null;
    }
    private static IReadOnlyList<TestMethodReference> FindTargetTests(AnalysisResult result, IEnumerable<string> targetNames, string? projectName) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<TestMethodReference>();
        foreach (var cand in targetNames) {
            if (string.IsNullOrWhiteSpace(cand)) continue;
            foreach (var tr in TestProjectDiscovery.FindTestReferencesForTarget(result, cand, projectName))
                if (seen.Add($"{tr.ProjectName}|{tr.File}|{tr.Line}|{tr.MethodName}|{tr.TargetFullName}|{tr.ReferenceKind}")) list.Add(tr);
        }
        list.Sort(static (a, b) => {
            var c = StringComparer.Ordinal.Compare(a.ProjectName, b.ProjectName);
            if (c != 0) return c;
            c = StringComparer.Ordinal.Compare(a.File, b.File);
            if (c != 0) return c;
            c = a.Line.CompareTo(b.Line);
            return c != 0 ? c : StringComparer.Ordinal.Compare(a.MethodName, b.MethodName);
        });
        return list;
    }
    private static void AddTestProjectCoverageQuestion(List<string> questions, IReadOnlyList<TestProjectInfo> testProjects, string? projectName) {
        if (string.IsNullOrWhiteSpace(projectName) || testProjects.Any(tp => tp.ReferencedProductionProjects.Contains(projectName, StringComparer.OrdinalIgnoreCase)))
            return;
        questions.Add(projectName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
            ? $"No test project currently references `{projectName}`. Add or reference a test project covering `{projectName}`."
            : $"No test project currently references `{projectName}`. Consider creating or referencing `{projectName}.Tests`.");
    }
    private static IReadOnlyList<string> GetActiveBehaviors(AnalysisResult result)
        => BehaviorOrdering.Registered(result.Behaviors).SelectMany(g => g.Behaviors).Select(b => b.Name).ToArray();
    private static IReadOnlyList<SliceTestCollaborator> BuildCollaboratorsCore(
        AnalysisResult result, IReadOnlyList<string> dependencies, IReadOnlyList<string> ownerFullNames,
        string? ownerNamespace, IReadOnlyList<string> importedNamespaces, string? projectName, IReadOnlyList<TestProjectInfo> testProjects) {
        if (dependencies.Count == 0) return [];
        var owners = ownerFullNames.ToHashSet(StringComparer.Ordinal);
        var scopedMocks = string.IsNullOrWhiteSpace(projectName) ? [] : testProjects.Where(tp => tp.ReferencedProductionProjects.Contains(projectName, StringComparer.OrdinalIgnoreCase)).ToArray();
        var mockingLibraries = (scopedMocks.Length > 0 ? scopedMocks : testProjects).SelectMany(tp => tp.MockingLibraries)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        var dbFull = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var dbSimple = result.DbContexts.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var resolvedDbIfaces = result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && owners.Contains(e.From)).Select(e => e.Via).ToHashSet(StringComparer.Ordinal);
        var knownImpls = result.ServiceResolutions.Where(r => !string.IsNullOrWhiteSpace(r.Implementation)).Select(r => r.Implementation!).ToHashSet(StringComparer.Ordinal);
        var collaborators = new List<SliceTestCollaborator>(dependencies.Count);
        foreach (var declared in dependencies) {
            var (depName, depArgs) = CSharpScanner.ParseTypeReference(declared);
            var depSimple = CSharpScanner.SimpleName(depName);
            var res = ResolveServiceCore(result.ServiceResolutions, ownerNamespace, importedNamespaces, declared, depName, depSimple, depArgs);
            string? resolvedType = null;
            string resSource = "unresolved";
            if (res is not null) {
                resolvedType = res.Implementation;
                resSource = res.IsAmbiguous ? "ambiguous" : res.Source switch {
                    ServiceResolutionSource.Declaration => "declaration", ServiceResolutionSource.Registration => "registration",
                    ServiceResolutionSource.Both => "both", _ => "none",
                };
            } else if (TryResolveConcreteDbContext(result.DbContexts, depName, depSimple, out var dbCtx)) {
                resolvedType = dbCtx.FullName;
                resSource = "concrete";
            } else if (ownerFullNames.Count > 0 &&
                     result.ServiceCallEdges.Where(e => string.Equals(e.From, ownerFullNames[0], StringComparison.Ordinal) && string.Equals(e.Via, e.To, StringComparison.Ordinal) &&
                         (string.Equals(e.Via, depName, StringComparison.Ordinal) || string.Equals(CSharpScanner.SimpleName(e.Via), depSimple, StringComparison.Ordinal)))
                         .Select(e => e.To).Distinct(StringComparer.Ordinal).ToArray() is [var concreteEdge]) {
                resolvedType = concreteEdge;
                resSource = "concrete";
            } else if (!IsLikelyInterfaceName(depSimple) && knownImpls.Contains(depName)) { resolvedType = depName; resSource = "concrete"; }
            var called = result.ServiceCallEdges.Where(e => owners.Contains(e.From) && (string.Equals(e.Via, depName, StringComparison.Ordinal) ||
                             string.Equals(CSharpScanner.SimpleName(e.Via), depSimple, StringComparison.Ordinal) ||
                             (res is not null && (string.Equals(e.Via, res.InterfaceName, StringComparison.Ordinal) || string.Equals(e.Via, res.Interface, StringComparison.Ordinal))) ||
                             (resolvedType is not null && string.Equals(e.To, resolvedType, StringComparison.Ordinal))))
                .Select(e => e.Method).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToArray();
            var isDb = dbFull.Contains(depName) || dbSimple.Contains(depSimple) || (resolvedType is not null && dbFull.Contains(resolvedType)) ||
                       (res is not null && resolvedDbIfaces.Contains(res.InterfaceName)) ||
                       resolvedDbIfaces.Contains(depName) || CSharpSyntax.IsDbContextBase(depSimple);
            var doubleKind = isDb ? "real-or-test-container" : res is not null || IsLikelyInterfaceName(depSimple)
                    ? (mockingLibraries.Count > 0 ? $"fake-or-stub ({string.Join(", ", mockingLibraries)})" : "fake-or-stub") : "real";
            collaborators.Add(new(declared, resolvedType, resSource, called, doubleKind));
        }
        return collaborators;
    }
    private static bool TryResolveConcreteDbContext(IReadOnlyList<DbContextInfo> contexts, string depName, string depSimple, out DbContextInfo matched) {
        if (contexts.Where(c => string.Equals(c.FullName, depName, StringComparison.Ordinal)).ToArray() is [var full]) { matched = full; return true; }
        if (contexts.Where(c => string.Equals(c.Name, depSimple, StringComparison.Ordinal)).ToArray() is [var simple]) { matched = simple; return true; }
        matched = null!;
        return false;
    }
    private static ServiceResolution? ResolveServiceCore(IReadOnlyList<ServiceResolution> resolutions, string? ownerNs, IReadOnlyList<string> imports,
        string declaredType, string depName, string depSimple, List<string> depArgs) {
        if (resolutions.Count == 0 || depName.Length == 0) return null;
        var exact = resolutions.Where(r => string.Equals(r.Interface, declaredType, StringComparison.Ordinal) || (string.Equals(r.InterfaceName, depName, StringComparison.Ordinal) && ArgumentsMatch(r, depArgs))).ToList();
        if (exact.Count == 1) return exact[0];
        var simple = resolutions.Where(r => string.Equals(CSharpScanner.SimpleName(r.InterfaceName), depSimple, StringComparison.Ordinal) && ArgumentsMatch(r, depArgs)).ToList();
        if (simple.Count == 0) return null;
        if (simple.Count == 1) return simple[0];
        var scoped = new List<ServiceResolution>();
        if (!string.IsNullOrEmpty(ownerNs)) {
            foreach (var c in simple) if (string.Equals(c.InterfaceName, $"{ownerNs}.{depName}", StringComparison.Ordinal)) scoped.Add(c);
            if (scoped.Count == 1) return scoped[0];
        }
        scoped.Clear();
        foreach (var ns in imports.Distinct(StringComparer.Ordinal))
            foreach (var c in simple)
                if (string.Equals(c.InterfaceName, $"{ns}.{depName}", StringComparison.Ordinal) && !scoped.Contains(c)) scoped.Add(c);
        return scoped.Count == 1 ? scoped[0] : null;
    }
    private static bool ArgumentsMatch(ServiceResolution res, List<string> depArgs) {
        if (res.Arity != depArgs.Count) return false;
        if (depArgs.Count == 0 || res.IsOpenGeneric) return true;
        if (res.Arguments.Count != depArgs.Count) return false;
        for (var i = 0; i < depArgs.Count; i++)
            if (!string.Equals(CSharpScanner.SimpleName(CSharpScanner.ParseTypeReference(depArgs[i]).Name),
                    CSharpScanner.SimpleName(CSharpScanner.ParseTypeReference(res.Arguments[i]).Name), StringComparison.Ordinal))
                return false;
        return true;
    }
    private static IReadOnlyList<SliceTestScenarioMapping> MapScenarios(IReadOnlyList<SliceTestScenario> scenarios, IReadOnlySet<string> available) {
        var mappings = new List<SliceTestScenarioMapping>(scenarios.Count);
        foreach (var s in scenarios) {
            var text = $"{s.Name} {s.Given} {s.When} {s.Then}";
            var hints = ScenarioRules.Where(r => MatchesRule(text, r)).ToList();
            var hit = hints.FirstOrDefault(h => available.Contains(h.Boundary));
            if (hit is not null) mappings.Add(new(s.Name, hit.Boundary, hit.Level, "heuristic", hit.Reason));
            else if (hints.Count > 0)
                mappings.Add(new(s.Name, "request-behavior", "unit", "heuristic",
                    $"Scenario mentions {hints[0].Boundary} terms, but no {hints[0].Boundary} boundary was observed in the static slice; mapping to request-behavior."));
            else
                mappings.Add(new(s.Name, "request-behavior", "unit", "heuristic", "Maps to the core request/handler behavior boundary based on the scenario outcome."));
        }
        return mappings;
    }
    private static bool MatchesRule(string text, ScenarioRule rule) {
        foreach (var p in rule.Prefixes) if (ContainsToken(text, p, StringComparison.OrdinalIgnoreCase, whole: false)) return true;
        foreach (var w in rule.Words) if (ContainsToken(text, w, StringComparison.OrdinalIgnoreCase, whole: true)) return true;
        foreach (var ow in rule.OrdinalWords) if (ContainsToken(text, ow, StringComparison.Ordinal, whole: true)) return true;
        foreach (var sub in rule.Substrings) if (text.Contains(sub, StringComparison.OrdinalIgnoreCase)) return true;
        if (rule.CheckRoute)
            for (var i = 0; i + 1 < text.Length; i++)
                if (text[i] == '/' && char.IsLetter(text[i + 1]) && (i == 0 || char.IsWhiteSpace(text[i - 1]))) return true;
        return false;
    }
    private static bool ContainsToken(string text, string token, StringComparison cmp, bool whole) {
        for (var i = 0; i < text.Length; i += token.Length) {
            i = text.IndexOf(token, i, cmp);
            if (i < 0) return false;
            var leftOk = i == 0 || !IsWordChar(text[i - 1]);
            var rightOk = !whole || i + token.Length >= text.Length || !IsWordChar(text[i + token.Length]);
            if (leftOk && rightOk) return true;
        }
        return false;
    }
    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    private static bool IsLikelyInterfaceName(string s) => s.Length > 1 && s[0] == 'I' && char.IsUpper(s[1]);
    private static T[] ResolveLinked<T>(IEnumerable<T> declarations, IEnumerable<string> links, Func<T, string> fullName) {
        var linked = links.ToHashSet(StringComparer.Ordinal);
        return declarations.Where(d => linked.Contains(fullName(d))).GroupBy(fullName, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
    }
    private static void AddSuggestion(List<SliceTestSuggestion> suggestions, string target, string boundary, string level, string purpose, IEnumerable<SliceTestEvidence> evidence)
    {
        var sources = evidence.OrderBy(e => e.Target, StringComparer.Ordinal).ThenBy(e => e.Location?.File, StringComparer.Ordinal).ThenBy(e => e.Location?.Line).ToArray();
        if (sources.Length > 0) suggestions.Add(new(boundary, level, target, purpose, sources));
    }
    private static SliceTestEvidence Evidence(string kind, string target, string? project, SourceLocation? loc) => new(kind, target, project, Location(loc));
    private static JsonLocation? Location(SourceLocation? loc) => loc is null ? null : new JsonLocation { File = loc.File, Line = loc.Line, Column = loc.Column };
}
