namespace CqrsLens;

/// <summary>Drafts a schema-valid v1 <see cref="SliceDesign"/> from scanned CQRS or universal system facts.</summary>
public static class SliceDesignDrafter {
    private sealed record ServiceTarget(string FullName, string SimpleName, string? ProjectName, SourceLocation? Location);
    public static SliceDesignDraft Draft(AnalysisResult result, string requestName) {
        ArgumentNullException.ThrowIfNull(result); ArgumentException.ThrowIfNullOrWhiteSpace(requestName);
        var query = requestName.Trim();
        var scanGaps = CollectScanGaps(result);
        var matches = MatchByFullOrSimple(result.Requests, r => r.FullName, r => r.Name, query, OrderRequests);
        if (matches.Length > 1) return Ambiguous(query, scanGaps, "Multiple requests", "an exact full type name", matches.Select(r => (r.FullName, r.ProjectName, r.Location)));
        if (matches.Length == 1) return DraftResolved(result, matches[0], scanGaps);
        var epMatches = FindMatchingEntrypoints(result, query);
        if (epMatches.Length > 1)
            return new("ambiguous", query, null, scanGaps, ["Multiple system entrypoints match '" + query + "'. Retry with an exact entrypoint name or route/trigger from Candidates."],
                epMatches.Select(e => $"{e.DisplayLabel} ({e.Name}, {e.ProjectName ?? e.Location?.File ?? "unknown"})").ToArray());
        if (epMatches.Length == 1) return DraftResolvedEntrypoint(result, epMatches[0], scanGaps);
        var svcMatches = FindMatchingServices(result, query);
        if (svcMatches.Length > 1) return Ambiguous(query, scanGaps, "Multiple services", "an exact full service type name", svcMatches.Select(s => (s.FullName, s.ProjectName, s.Location)));
        if (svcMatches.Length == 1) return DraftResolvedService(result, svcMatches[0], scanGaps);
        return !result.CanRunStrictChecks
            ? new("unresolved", query, null, scanGaps, ["Scan diagnostics prevented complete discovery. Resolve scan errors before assuming this target is missing."], [])
            : NotFound(result, query, scanGaps);
    }
    private static SliceDesignDraft NotFound(AnalysisResult result, string query, List<string> scanGaps) {
        var suggestions = NameSuggester.Suggest(query, result.Requests.Select(r => r.FullName)
            .Concat(result.SystemEntrypoints.Select(e => e.Name)).Concat(result.DbContexts.Select(c => c.FullName)));
        var hint = suggestions.Count == 0 ? "" : $" Did you mean: {string.Join(", ", suggestions)}?";
        return new("not_found", query, null, scanGaps,
            [$"Target '{query}' was not found as a request, system entrypoint, or service in the scanned model.{hint} Verify the name or author a greenfield SliceDesign manually."],
            suggestions.ToArray());
    }
    private static SliceDesignDraft Ambiguous(string query, List<string> gaps, string noun, string retryHint, IEnumerable<(string Full, string? Proj, SourceLocation? Loc)> items)
    {
        var arr = items.ToArray();
        var dup = arr.GroupBy(x => x.Full, StringComparer.Ordinal).Any(g => g.Count() > 1);
        return new("ambiguous", query, null, gaps, [$"{noun} match '{query}'. Retry with {retryHint} from Candidates."],
            arr.Select(x => dup ? $"{x.Full} ({x.Proj ?? x.Loc?.File ?? "unknown"})" : x.Full).ToArray());
    }
    private static T[] MatchByFullOrSimple<T>(IEnumerable<T> items, Func<T, string> full, Func<T, string> simple, string query, Func<T[], T[]> order) {
        var all = items as T[] ?? items.ToArray();
        foreach (var (getter, cmp) in new (Func<T, string>, StringComparison)[]
                 { (full, StringComparison.Ordinal), (full, StringComparison.OrdinalIgnoreCase) }) {
            var hits = all.Where(x => string.Equals(getter(x), query, cmp)).ToArray();
            if (hits.Length > 0) return order(hits);
        }
        if (!query.Contains('.', StringComparison.Ordinal)) {
            foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase }) {
                var hits = all.Where(x => string.Equals(simple(x), query, cmp)).ToArray();
                if (hits.Length > 0) return order(hits);
            }
        }
        return [];
    }
    private static SystemEntrypointInfo[] FindMatchingEntrypoints(AnalysisResult result, string query) {
        if (result.SystemEntrypoints.Count == 0) return [];
        var distinct = DeduplicateEntrypoints(result.SystemEntrypoints);
        foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase }) {
            var hits = distinct.Where(e => string.Equals(e.Name, query, cmp) || string.Equals(e.RouteOrTrigger, query, cmp) ||
                string.Equals(e.DisplayLabel, query, cmp) || string.Equals($"{e.Name} ({e.RouteOrTrigger})", query, cmp)).ToArray();
            if (hits.Length > 0) return OrderEntrypoints(hits);
        }
        if (!query.Contains(' ', StringComparison.Ordinal) && !query.StartsWith('/')) {
            var hits = distinct.Where(e => e.Name.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) || string.Equals(CSharpScanner.SimpleName(e.RouteOrTrigger), query, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hits.Length > 0) return OrderEntrypoints(hits);
        }
        return [];
    }
    private static List<SystemEntrypointInfo> DeduplicateEntrypoints(IReadOnlyList<SystemEntrypointInfo> entrypoints) {
        var seen = new HashSet<(string Project, SystemEntrypointKind Kind, string Method, string Route, string Name)>();
        var list = new List<SystemEntrypointInfo>(entrypoints.Count);
        foreach (var ep in OrderEntrypoints(entrypoints)) if (seen.Add((ep.ProjectName ?? "", ep.Kind, ep.Method, ep.RouteOrTrigger, ep.Name))) list.Add(ep);
        return list;
    }
    private static SystemEntrypointInfo[] OrderEntrypoints(IEnumerable<SystemEntrypointInfo> eps)
        => eps.OrderBy(e => e.ProjectName, StringComparer.Ordinal).ThenBy(e => e.Kind).ThenBy(e => e.Method, StringComparer.Ordinal)
              .ThenBy(e => e.RouteOrTrigger, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.Ordinal)
              .ThenBy(e => e.Location?.File, StringComparer.Ordinal).ThenBy(e => e.Location?.Line).ToArray();
    private static ServiceTarget[] FindMatchingServices(AnalysisResult result, string query) {
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        var dbContexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var byFull = new Dictionary<string, ServiceTarget>(StringComparer.Ordinal);
        void TryAdd(string? fullName, string? projectName, SourceLocation? loc) {
            if (string.IsNullOrWhiteSpace(fullName) || dbContexts.Contains(fullName)) return;
            var inferred = projectName ?? InferProjectName(result, loc);
            if (!string.IsNullOrWhiteSpace(inferred) && testProjects.Contains(inferred)) return;
            if (!byFull.TryGetValue(fullName, out var ex)) byFull[fullName] = new(fullName, CSharpScanner.SimpleName(fullName), inferred, loc);
            else if ((ex.ProjectName is null && inferred is not null) || (ex.Location is null && loc is not null))
                byFull[fullName] = ex with { ProjectName = ex.ProjectName ?? inferred, Location = ex.Location ?? loc };
        }
        foreach (var sr in result.ServiceResolutions) {
            if (sr.IsAmbiguous || string.IsNullOrWhiteSpace(sr.Implementation)) continue;
            var dc = sr.Candidates.FirstOrDefault(c => c.DeclaredInScan && string.Equals(c.Type, sr.Implementation, StringComparison.Ordinal));
            if (sr.Candidates.Count > 0 && dc is null) continue;
            TryAdd(sr.Implementation, InferProjectName(result, dc?.Location), dc?.Location);
        }
        foreach (var e in result.ServiceCallEdges) { TryAdd(e.From, e.ProjectName, e.Location); TryAdd(e.To, null, null); }
        foreach (var e in result.ResolvedEdges) TryAdd(e.From, e.ProjectName, e.Location);
        var excluded = new HashSet<string>(result.Requests.Select(r => r.FullName).Concat(result.Handlers.Select(h => h.FullName))
            .Concat(result.NotificationHandlers.Select(nh => nh.FullName)).Concat(result.Notifications.Select(n => n.FullName)).Concat(result.Validators.Select(v => v.FullName)), StringComparer.Ordinal);
        foreach (var (name, eff) in result.ServiceClassEffects) if (!excluded.Contains(name)) TryAdd(name, eff.ProjectName, eff.Location);
        return byFull.Count == 0 ? [] : MatchByFullOrSimple(byFull.Values, s => s.FullName, s => s.SimpleName, query,
            arr => arr.OrderBy(s => s.FullName, StringComparer.Ordinal).ThenBy(s => s.ProjectName, StringComparer.Ordinal).ThenBy(s => s.Location?.File, StringComparer.Ordinal).ToArray());
    }
    private static CqrsRequest[] OrderRequests(CqrsRequest[] reqs)
        => reqs.OrderBy(r => r.FullName, StringComparer.Ordinal).ThenBy(r => r.ProjectName, StringComparer.Ordinal)
               .ThenBy(r => r.Location?.File, StringComparer.Ordinal).ThenBy(r => r.Location?.Line).ToArray();
    private static List<string> CollectScanGaps(AnalysisResult result) {
        var gaps = new List<string>();
        if (!result.CanRunStrictChecks)
            gaps.Add($"Incomplete scan diagnostics detected ({string.Join(", ", result.Diagnostics.Select(d => d.Code).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal))}); drafted slice facts may be incomplete.");
        if (result.HasSourceFilters) gaps.Add("Scan ran with include/exclude source filters; omitted files may hide slice links.");
        var prodUnresolved = result.UnresolvedDispatches.Count(u => !u.IsTestProject);
        if (prodUnresolved > 0) gaps.Add($"Scan contains {prodUnresolved} unresolved dispatch call site(s); published notifications or dispatched requests may be incomplete.");
        return gaps;
    }
    private static SliceDesignDraft ValidateAndFinish(SliceDesign design, List<string> gaps, List<string> openQuestions, string canonical) {
        openQuestions.Add("Replace the DRAFT starter scenario with concrete Given/When/Then behavioral acceptance criteria.");
        openQuestions.Add("Specify any ForbiddenDependencies rules (e.g. outer layers or infrastructure namespaces) if architectural boundaries apply.");
        SliceDesignEvaluator.Validate(design);
        return new("drafted", canonical, design, gaps, openQuestions, [canonical]);
    }
    private static SliceDesignPersistence? MakePersistence(IEnumerable<string> dbContextsRaw, IEnumerable<string> entityLabels) {
        var dbs = DeduplicateCaseInsensitive(dbContextsRaw);
        var ents = DeduplicateCaseInsensitive(entityLabels.Select(ExtractEntityName));
        return dbs.Count == 0 && ents.Count == 0 ? null : new(dbs.Count > 0 ? dbs : null, ents.Count > 0 ? ents : null);
    }
    private static List<string>? OptList(IEnumerable<string> items) { var l = DeduplicateCaseInsensitive(items); return l.Count > 0 ? l : null; }
    private static SliceDesignDraft DraftResolved(AnalysisResult result, CqrsRequest request, List<string> gaps) {
        var oq = new List<string>();
        var project = ResolveProjectIdentifier(result, request.ProjectName, request.Location, gaps, oq);
        var kind = request.Kind is "Command" or "Query" or "Request" ? request.Kind : "Request";
        var responseType = string.IsNullOrWhiteSpace(request.ResponseType) || string.Equals(request.ResponseType, "void", StringComparison.Ordinal) ? null : request.ResponseType.Trim();
        var resolvedHandler = ResolveSingleLink("handler", request.Name, request.Handlers, result.Handlers, h => h.FullName, h => h.Name, gaps, oq);
        var validatorName = ResolveSingleLink("validator", request.Name, request.Validators, result.Validators, v => v.FullName, v => v.Name, gaps, oq,
            warnMissing: string.Equals(kind, "Command", StringComparison.Ordinal) ? "Command has no linked validator." : null)?.FullName;
        var properties = request.Properties.Count > 0
            ? request.Properties.Where(p => !string.IsNullOrWhiteSpace(p.Name)).GroupBy(p => p.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => { var f = g.First(); return new SliceDesignProperty(f.Name.Trim(), string.IsNullOrWhiteSpace(f.Type) ? null : f.Type.Trim()); }).ToArray() : null;
        var dbs = resolvedHandler is null ? Enumerable.Empty<string>()
            : result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && string.Equals(e.From, resolvedHandler.FullName, StringComparison.Ordinal)).Select(e => e.To)
              .Concat(result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && string.Equals(e.From, resolvedHandler.FullName, StringComparison.Ordinal)).Select(e => e.To));
        var starter = new SliceDesignScenario($"DRAFT: {request.Name} expected behavior", $"A valid {request.Name} request and required dependencies",
            $"{request.Name} is processed by the slice", responseType is null ? "The expected state change completes (DRAFT placeholder: refine with concrete assertions)" : $"Returns {responseType} matching expected behavior (DRAFT placeholder: refine with concrete assertions)");
        var design = new SliceDesign(SliceDesign.CurrentSchemaVersion, project, request.FullName, kind, responseType, resolvedHandler?.FullName, validatorName,
            ResolveEndpoint(result, request, gaps, oq), [starter], properties,
            OptList(request.PublishedNotifications.Concat(resolvedHandler?.PublishedNotifications ?? (IEnumerable<string>)[])),
            OptList(request.DispatchedRequests.Concat(resolvedHandler?.DispatchedRequests ?? (IEnumerable<string>)[])),
            MakePersistence(dbs, request.TouchedEntities.Concat(resolvedHandler?.TouchedEntities ?? (IEnumerable<string>)[])),
            resolvedHandler is null ? null : OptList(resolvedHandler.Dependencies), null);
        return ValidateAndFinish(design, gaps, oq, request.FullName);
    }
    private static SliceDesignDraft DraftResolvedEntrypoint(AnalysisResult result, SystemEntrypointInfo ep, List<string> gaps) {
        var oq = new List<string>();
        var project = ResolveProjectIdentifier(result, ep.ProjectName, ep.Location, gaps, oq);
        var kind = ep.Kind switch { SystemEntrypointKind.Grpc => "Grpc", SystemEntrypointKind.Worker => "Worker", SystemEntrypointKind.MessageConsumer => "Consumer", _ => "Endpoint" };
        var target = ResolveCanonicalEntrypointTarget(result, ep);
        var starter = new SliceDesignScenario($"DRAFT: {target} expected behavior", $"Required inputs and dependencies for {target}", $"{target} executes",
            "The expected operation outcome and side effects complete (DRAFT placeholder: refine with concrete assertions)");
        var design = new SliceDesign(SliceDesign.CurrentSchemaVersion, project, target, kind, null, null, null,
            BuildUniversalEndpoint(ep, gaps), [starter], null, OptList(ep.PublishedMessages), OptList(ep.TargetRequests),
            MakePersistence(ep.TouchedDbContexts, ep.TouchedEntities), OptList(ep.CalledServices), null);
        return ValidateAndFinish(design, gaps, oq, target);
    }
    private static SliceDesignDraft DraftResolvedService(AnalysisResult result, ServiceTarget svc, List<string> gaps) {
        var oq = new List<string>();
        var project = ResolveProjectIdentifier(result, svc.ProjectName, svc.Location, gaps, oq);
        result.ServiceClassEffects.TryGetValue(svc.FullName, out var eff);
        var dbs = result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && string.Equals(e.From, svc.FullName, StringComparison.Ordinal)).Select(e => e.To).Concat(eff?.TouchedDbContexts ?? (IEnumerable<string>)[]);
        var deps = result.ServiceCallEdges.Where(e => string.Equals(e.From, svc.FullName, StringComparison.Ordinal)).Select(e => string.Equals(e.Via, e.To, StringComparison.Ordinal) ? e.To : $"{e.Via} -> {e.To}")
            .Concat(result.ResolvedEdges.Where(e => string.Equals(e.From, svc.FullName, StringComparison.Ordinal)).Select(e => e.Via)).Concat(eff?.CalledServices ?? (IEnumerable<string>)[]);
        var pubs = result.DispatchCallSites.Where(s => !s.IsTestProject && s.TargetKind == DispatchTargetKind.Notification && string.Equals(s.SenderFullName, svc.FullName, StringComparison.Ordinal)).Select(s => s.TargetFullName).Concat(eff?.PublishedMessages ?? (IEnumerable<string>)[]);
        var disps = result.DispatchCallSites.Where(s => !s.IsTestProject && s.TargetKind == DispatchTargetKind.Request && string.Equals(s.SenderFullName, svc.FullName, StringComparison.Ordinal)).Select(s => s.TargetFullName);
        var starter = new SliceDesignScenario($"DRAFT: {svc.SimpleName} expected behavior", $"Required dependencies for {svc.SimpleName}", $"{svc.SimpleName} performs its operation",
            "The expected service behavior completes (DRAFT placeholder: refine with concrete assertions)");
        var design = new SliceDesign(SliceDesign.CurrentSchemaVersion, project, svc.FullName, "Service", null, null, null, null,
            [starter], null, OptList(pubs), OptList(disps), MakePersistence(dbs, eff?.TouchedEntities ?? (IEnumerable<string>)[]), OptList(deps), null);
        return ValidateAndFinish(design, gaps, oq, svc.FullName);
    }
    private static T? ResolveSingleLink<T>(string role, string reqName, List<string> links, IEnumerable<T> pool, Func<T, string> full, Func<T, string> simple, List<string> gaps, List<string> oq, string? warnMissing = null) where T : class
    {
        if (links.Count == 0) { if (warnMissing is not null) gaps.Add(warnMissing); else if (role == "handler") gaps.Add("Missing handler: no handler is linked to this request."); return null; }
        if (links.Count > 1) { gaps.Add($"Multiple {role}s ({links.Count}) are linked to this request; {role} left null in draft."); oq.Add($"Confirm which {role} {(role == "handler" ? "owns" : "should be listed for")} {reqName}: {string.Join(", ", links)}."); return null; }
        var target = links[0];
        var isSimple = !target.Contains('.', StringComparison.Ordinal);
        var matches = pool.Where(x => string.Equals(full(x), target, StringComparison.Ordinal) || (isSimple && string.Equals(simple(x), target, StringComparison.Ordinal))).ToArray();
        if (matches.Length == 1) return matches[0];
        gaps.Add($"Linked {role} '{target}' matched {matches.Length} declaration(s) in the scan; {role} left null in draft.");
        return null;
    }
    private static string ResolveCanonicalEntrypointTarget(AnalysisResult result, SystemEntrypointInfo ep) {
        var sameProj = DeduplicateEntrypoints(result.SystemEntrypoints).Where(e => string.Equals(e.ProjectName, ep.ProjectName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (ep.Name is not ("MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch") && !string.IsNullOrWhiteSpace(ep.Name) && sameProj.Count(e => string.Equals(e.Name, ep.Name, StringComparison.Ordinal)) <= 1) return ep.Name;
        if (!string.IsNullOrWhiteSpace(ep.DisplayLabel) && sameProj.Count(e => string.Equals(e.DisplayLabel, ep.DisplayLabel, StringComparison.Ordinal)) <= 1) return ep.DisplayLabel;
        return string.IsNullOrWhiteSpace(ep.RouteOrTrigger) ? ep.Name : $"{ep.Name} ({ep.RouteOrTrigger})";
    }
    private static SliceDesignEndpoint? BuildUniversalEndpoint(SystemEntrypointInfo ep, List<string> gaps) {
        if (ep.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage) {
            if (ep.IsInferred) { gaps.Add($"Inferred-only endpoint omitted from draft ({ep.DisplayLabel}); confirm the concrete method and route in source."); return null; }
            return !string.IsNullOrWhiteSpace(ep.Method) && !ep.Method.Any(char.IsWhiteSpace) && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && ep.RouteOrTrigger.StartsWith('/')
                ? new(ep.Method.ToUpperInvariant(), ep.RouteOrTrigger) : null;
        }
        return ep.Kind == SystemEntrypointKind.Grpc && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) ? new("GRPC", ep.RouteOrTrigger) : null;
    }
    private static string ResolveProjectIdentifier(AnalysisResult result, string? projectName, SourceLocation? loc, List<string> gaps, List<string> oq) {
        ProjectInfo? owner = loc is not null && !string.IsNullOrEmpty(result.RootPath)
            ? ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar))) : null;
        if (owner is null && !string.IsNullOrWhiteSpace(projectName)) {
            var named = result.Projects.Where(p => string.Equals(p.Name, projectName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (named.Length == 1) owner = named[0];
        }
        if (owner is not null)
            return result.Projects.Count(p => string.Equals(p.Name, owner.Name, StringComparison.OrdinalIgnoreCase)) > 1 && SourceLocation.FromLine(owner.FilePath, result.RootPath, 1, 1)?.File is { } rel
                ? rel : owner.Name;
        if (!string.IsNullOrWhiteSpace(projectName)) return projectName.Trim();
        gaps.Add("Owning project could not be resolved for this target.");
        oq.Add("Which .NET project owns this slice?");
        return "UnknownProject";
    }
    private static SliceDesignEndpoint? ResolveEndpoint(AnalysisResult result, CqrsRequest request, List<string> gaps, List<string> oq) {
        var allowSimple = result.Requests.Count(r => string.Equals(r.Name, request.Name, StringComparison.Ordinal)) == 1;
        var matching = result.Endpoints.Where(e =>
            !string.IsNullOrEmpty(e.TargetRequestFullName) ? string.Equals(e.TargetRequestFullName, request.FullName, StringComparison.Ordinal) :
            !string.IsNullOrEmpty(e.TargetRequestNamespace) ? string.Equals(e.TargetRequestNamespace, request.Namespace, StringComparison.Ordinal) && string.Equals(e.TargetRequestName, request.Name, StringComparison.Ordinal) :
            allowSimple && string.Equals(e.TargetRequestName, request.Name, StringComparison.Ordinal)).ToArray();
        var expl = matching.Where(e => !e.IsInferred && !string.IsNullOrWhiteSpace(e.HttpMethod) && !e.HttpMethod.Any(char.IsWhiteSpace) && !string.IsNullOrWhiteSpace(e.Route) && e.Route.StartsWith('/'))
            .OrderBy(e => e.Route, StringComparer.Ordinal).ThenBy(e => e.HttpMethod, StringComparer.Ordinal).ToArray();
        if (expl.Length == 1) return new(expl[0].HttpMethod.ToUpperInvariant(), expl[0].Route);
        if (expl.Length > 1) { oq.Add($"Multiple explicit endpoints dispatch this request ({string.Join(", ", expl.Select(e => e.DisplayLabel))}); selected {expl[0].DisplayLabel}."); return new(expl[0].HttpMethod.ToUpperInvariant(), expl[0].Route); }
        var inferred = matching.Where(e => e.IsInferred).ToArray();
        if (inferred.Length > 0) gaps.Add($"Inferred-only endpoint(s) omitted from draft ({string.Join(", ", inferred.Select(e => e.DisplayLabel))}); confirm the concrete HTTP method and route in source.");
        else oq.Add("No HTTP endpoint dispatches this request in the scan; confirm whether it is internal-only.");
        return null;
    }
    private static string? InferProjectName(AnalysisResult result, SourceLocation? loc)
        => loc is null || string.IsNullOrEmpty(result.RootPath) ? null : ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar)))?.Name;
    private static string ExtractEntityName(string label) {
        int open = label.IndexOf('('), close = label.LastIndexOf(')');
        return open >= 0 && close > open + 1 ? label[(open + 1)..close].Trim() : label.Trim();
    }
    private static List<string> DeduplicateCaseInsensitive(IEnumerable<string> values) {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var raw in values) { var t = raw.Trim(); if (t.Length > 0 && seen.Add(t)) list.Add(t); }
        list.Sort(StringComparer.Ordinal);
        return list;
    }
}
