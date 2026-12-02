using System.Text;

namespace CqrsLens;

/// <summary>Compares a saved architecture design with facts from the static scan.</summary>
public static class SliceDesignEvaluator {
    internal const string Matched = "matched", Mismatch = "mismatch", Missing = "missing", NotDeterminable = "not_determinable";

    private sealed record LinkedHandlerContext(IReadOnlyList<HandlerInfo> Handlers, HandlerInfo? UniqueHandler, bool AllResolved);
    private sealed record UniversalTarget(bool IsService, SystemEntrypointInfo? Entrypoint, string FullName, string ObservedKind, string? ProjectName, SourceLocation? Location);
    private sealed record ServiceCandidateNode(string FullName, ProjectInfo? Owner, SourceLocation? Location);
    private sealed record SetCheckMessages(string ResolveMsg, string UnexpectedMsg, string EmptyInconclusiveMsg, string EmptyMatchedMsg, string AllMatchedMsg, string MissingInconclusiveMsg, string DiffMsg, string NoneMsg);
    private static readonly Dictionary<string, string> ClrAliases = new(StringComparer.Ordinal) {
        ["System.Boolean"] = "bool", ["Boolean"] = "bool", ["System.Byte"] = "byte", ["Byte"] = "byte",
        ["System.SByte"] = "sbyte", ["SByte"] = "sbyte", ["System.Int16"] = "short", ["Int16"] = "short",
        ["System.UInt16"] = "ushort", ["UInt16"] = "ushort", ["System.Int32"] = "int", ["Int32"] = "int",
        ["System.UInt32"] = "uint", ["UInt32"] = "uint", ["System.Int64"] = "long", ["Int64"] = "long",
        ["System.UInt64"] = "ulong", ["UInt64"] = "ulong", ["System.Single"] = "float", ["Single"] = "float",
        ["System.Double"] = "double", ["Double"] = "double", ["System.Decimal"] = "decimal", ["Decimal"] = "decimal",
        ["System.Char"] = "char", ["Char"] = "char", ["System.String"] = "string", ["String"] = "string", ["System.Object"] = "object", ["Object"] = "object",
    };
    public static void Validate(SliceDesign design) {
        ArgumentNullException.ThrowIfNull(design);
        if (design.SchemaVersion != SliceDesign.CurrentSchemaVersion)
            throw new ArgumentException($"Unsupported slice design version {design.SchemaVersion}.");
        ArgumentException.ThrowIfNullOrWhiteSpace(design.Project, "project");
        ArgumentException.ThrowIfNullOrWhiteSpace(design.Request, "request");
        if (design.Kind is not ("Command" or "Query" or "Request" or "Endpoint" or "Grpc" or "Worker" or "Consumer" or "Service"))
            throw new ArgumentException("The slice kind must be Command, Query, Request, Endpoint, Grpc, Worker, Consumer, or Service.");
        ValidateOptionalString(design.ResponseType, "responseType");
        if (design.ResponseType == "void") throw new ArgumentException("Use null as the response type for a request with no response.");
        ValidateOptionalString(design.Handler, "handler");
        ValidateOptionalString(design.Validator, "validator");
        if (design.Endpoint is { } endpoint) {
            ArgumentException.ThrowIfNullOrWhiteSpace(endpoint.Method, "endpoint.method");
            if (endpoint.Method.Any(char.IsWhiteSpace)) throw new ArgumentException("The endpoint method must be a single method or trigger token.");
            if (string.IsNullOrWhiteSpace(endpoint.Route)) throw new ArgumentException("The endpoint route must not be blank.");
            if (endpoint.Method.Trim().ToUpperInvariant() is not ("GRPC" or "WORKER" or "CONSUME") && !endpoint.Route.StartsWith('/'))
                throw new ArgumentException("The endpoint route must start with '/'.");
        }
        if (design.Scenarios is not { Count: >= 1 and <= SliceDesign.MaxScenarios })
            throw new ArgumentException($"Provide between 1 and {SliceDesign.MaxScenarios} scenarios.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in design.Scenarios) {
            if (s is null || string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Given) || string.IsNullOrWhiteSpace(s.When) || string.IsNullOrWhiteSpace(s.Then))
                throw new ArgumentException("Each scenario requires non-empty name, given, when, and then values.");
            if (!names.Add(s.Name.Trim())) throw new ArgumentException($"The scenario name '{s.Name}' is repeated.");
        }
        if (design.Properties is { } properties) {
            var propNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in properties) {
                if (p is null || string.IsNullOrWhiteSpace(p.Name)) throw new ArgumentException("Each declared property requires a non-empty name.");
                ValidateOptionalString(p.Type, "properties[].type");
                if (!propNames.Add(p.Name.Trim())) throw new ArgumentException($"The property name '{p.Name}' is repeated.");
            }
        }
        ValidateStringList(design.Publishes, "publishes");
        ValidateStringList(design.Dispatches, "dispatches");
        ValidateStringList(design.Persistence?.DbContexts, "persistence.dbContexts");
        ValidateStringList(design.Persistence?.Entities, "persistence.entities");
        ValidateStringList(design.Dependencies, "dependencies");
        ValidateStringList(design.ForbiddenDependencies, "forbiddenDependencies");
    }
    public static SliceDesignEvaluation Evaluate(AnalysisResult result, SliceDesign design) {
        ArgumentNullException.ThrowIfNull(result);
        Validate(design);
        return design.IsCqrsKind ? EvaluateCqrs(result, design) : EvaluateUniversal(result, design);
    }
    private static SliceDesignEvaluation EvaluateCqrs(AnalysisResult result, SliceDesign design) {
        var absenceStatus = CanConfirmAbsence(result) ? Missing : NotDeterminable;
        var checks = new List<SliceDesignCheck>();
        var project = CheckProject(result, design.Project, checks);
        var requestCandidates = result.Requests.Where(r => r.FullName == design.Request).ToArray();
        var request = CheckRequest(result, design, project, requestCandidates, absenceStatus, checks);
        checks.Add(CheckRequestValue("kind", design.Kind, request?.Kind, request));
        checks.Add(CheckRequestValue("responseType", design.ResponseType ?? "void", request?.ResponseType ?? "void", request));
        if (design.Handler is not null)
            checks.Add(CheckLink("handler", design.Handler, request, request?.Handlers, absenceStatus, result.Handlers.Select(h => (h.FullName, h.Location))));
        if (design.Validator is not null)
            checks.Add(CheckLink("validator", design.Validator, request, request?.Validators, absenceStatus, result.Validators.Select(v => (v.FullName, v.Location))));
        if (design.Endpoint is not null)
            checks.Add(CheckCqrsEndpoint(result, design.Request, design.Endpoint, request is not null, requestCandidates.Length > 1, absenceStatus));
        if (design.Properties is not null || design.Publishes is not null || design.Dispatches is not null ||
            design.Persistence?.DbContexts is not null || design.Persistence?.Entities is not null ||
            design.Dependencies is not null || design.ForbiddenDependencies is not null) {
            var hc = ResolveLinkedHandlers(result, request);
            if (design.Properties is { } props) checks.Add(CheckProperties(request, props, absenceStatus));
            if (design.Publishes is { } pubs) checks.Add(CheckCqrsPublishes(result, request, hc, pubs));
            if (design.Dispatches is { } disps) checks.Add(CheckCqrsDispatches(result, request, hc, disps));
            if (design.Persistence?.DbContexts is { } dbs) checks.Add(CheckCqrsDbContexts(result, request, hc, dbs));
            if (design.Persistence?.Entities is { } ents) checks.Add(CheckCqrsEntities(result, request, hc, ents));
            if (design.Dependencies is { } deps) checks.Add(CheckCqrsDependencies(result, request, hc, deps));
            if (design.ForbiddenDependencies is { } forb) checks.Add(CheckCqrsForbidden(result, request, hc, forb));
        }
        return FinalizeEval(design, checks);
    }
    private static SliceDesignEvaluation FinalizeEval(SliceDesign design, List<SliceDesignCheck> checks)
        => new(new[] { Mismatch, Missing, NotDeterminable, Matched }.First(c => checks.Any(ch => ch.Status == c)), design, checks);
    private static ProjectInfo? CheckProject(AnalysisResult result, string expected, List<SliceDesignCheck> checks) {
        var path = expected.Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        var projects = result.Projects.Where(p => p.Name.Equals(expected, StringComparison.OrdinalIgnoreCase) || string.Equals(ProjectLocation(result, p)?.File, path, StringComparison.Ordinal)).ToArray();
        var locations = projects.Select(p => ProjectLocation(result, p)).ToArray();
        var observed = locations.Select((l, i) => l?.File ?? projects[i].Name);
        if (projects.Length == 1) { checks.Add(Check("project", Matched, expected, observed, "The project was found in the scan.", locations)); return projects[0]; }
        checks.Add(projects.Length == 0 ? Check("project", Missing, expected, [], "The project was not found in the scan.")
            : Check("project", NotDeterminable, expected, observed, "Multiple projects match. Use a root-relative project file path.", locations));
        return null;
    }
    private static CqrsRequest? CheckRequest(AnalysisResult result, SliceDesign design, ProjectInfo? project, CqrsRequest[] candidates, string absenceStatus, List<SliceDesignCheck> checks)
    {
        if (candidates.Length == 0) { checks.Add(Check("request", absenceStatus, design.Request, [], "The request was not found in the scanned model." + AbsenceNote(absenceStatus))); return null; }
        var owners = candidates.Select(r => ResolveOwner(result, r.Location, r.ProjectName)).ToArray();
        var owned = candidates.Where((_, idx) => project is not null && owners[idx] == project).ToArray();
        var other = owners.OfType<ProjectInfo>().Select(o => ProjectLocation(result, o)?.File ?? o.Name);
        var ev = candidates.Select(r => r.Location).ToArray();
        if (owned.Length == 1 && owners.All(o => o is not null)) { checks.Add(Check("request", Matched, design.Request, [owned[0].FullName], "The request was found in the selected project.", owned[0].Location)); return owned[0]; }
        if (project is not null && owned.Length == 0 && owners.All(o => o is not null)) { checks.Add(Check("request", Mismatch, design.Request, other, "The request was found in another project.", ev)); return null; }
        checks.Add(Check("request", NotDeterminable, design.Request, other, "The scan could not identify one declaration in the selected project.", ev));
        return null;
    }
    private static ProjectInfo? ResolveOwner(AnalysisResult result, SourceLocation? loc, string? projectName, bool allowMissingProjectName = false) {
        if (loc is not null && !string.IsNullOrEmpty(result.RootPath)) {
            var owner = ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar)));
            if (owner is not null) {
                var dir = Path.TrimEndingDirectorySeparator(owner.DirectoryPath);
                return result.Projects.Count(p => string.Equals(Path.TrimEndingDirectorySeparator(p.DirectoryPath), dir, StringComparison.OrdinalIgnoreCase)) > 1 ? null : owner;
            }
        }
        if (allowMissingProjectName && string.IsNullOrWhiteSpace(projectName)) return null;
        var named = result.Projects.Where(p => p.Name.Equals(projectName, StringComparison.OrdinalIgnoreCase)).ToArray();
        return named.Length == 1 ? named[0] : null;
    }
    private static SourceLocation? ProjectLocation(AnalysisResult result, ProjectInfo p) => SourceLocation.FromLine(p.FilePath, result.RootPath, 1, 1);
    private static SliceDesignCheck CheckRequestValue(string field, string expected, string? observed, CqrsRequest? request)
        => request is null ? Check(field, NotDeterminable, expected, [], "Resolve the request before comparing this field.")
         : observed is null ? Check(field, NotDeterminable, expected, [], "The scanner did not report a value.", request.Location)
         : Check(field, (field == "responseType" ? TypesMatch(expected, observed) : expected == observed) ? Matched : Mismatch, expected, [observed], "The value is compared with the scanner's request label.", request.Location);
    private static SliceDesignCheck CheckLink(string field, string expected, CqrsRequest? request, List<string>? links, string absenceStatus, IEnumerable<(string FullName, SourceLocation? Location)> shapes)
    {
        if (request is null || links is null) return Check(field, NotDeterminable, expected, [], "Resolve the request before comparing this link.");
        var relevant = shapes.Where(s => s.FullName == expected || links.Contains(s.FullName, StringComparer.Ordinal)).ToArray();
        var evidence = relevant.Select(s => s.Location).Prepend(request.Location).ToArray();
        if (links.Contains(expected, StringComparer.Ordinal)) {
            if (relevant.Count(s => s.FullName == expected) != 1) return Check(field, NotDeterminable, expected, links, "The link does not resolve to one scanned declaration.", evidence);
            if (field == "handler" && links.Distinct(StringComparer.Ordinal).Skip(1).Any()) return Check(field, Mismatch, expected, links, "The request has additional linked handlers.", evidence);
            return Check(field, Matched, expected, links, "The scan links this declaration to the request.", evidence);
        }
        if (absenceStatus == NotDeterminable) return Check(field, absenceStatus, expected, links, "The expected link was not observed." + AbsenceNote(absenceStatus), evidence);
        return links.Count > 0 ? Check(field, Mismatch, expected, links, "The scan links different declarations to the request.", evidence)
                               : Check(field, Missing, expected, links, "The scan found no link to this request.", evidence);
    }
    private static SliceDesignCheck CheckCqrsEndpoint(AnalysisResult result, string request, SliceDesignEndpoint endpoint, bool requestResolved, bool duplicateRequestName, string absenceStatus)
    {
        var expected = $"{endpoint.Method.ToUpperInvariant()} {endpoint.Route}";
        SliceDesignCheck Outcome(string status, string msg, EndpointInfo[] cands) => Check("endpoint", status, expected,
            cands.Select(c => $"{c.DisplayLabel} → {c.TargetRequestFullName ?? c.TargetRequestName}"), msg, cands.Select(c => c.Location).ToArray());
        var observedRoute = result.Endpoints.Where(c => c.HttpMethod.Equals(endpoint.Method, StringComparison.OrdinalIgnoreCase) && c.Route.Equals(endpoint.Route, StringComparison.Ordinal)).ToArray();
        var reqEndpoints = result.Endpoints.Where(c => c.TargetRequestFullName == request).ToArray();
        var explicitMatches = observedRoute.Where(c => !c.IsInferred && c.TargetRequestFullName == request).ToArray();
        if (explicitMatches.Length > 0)
            return !requestResolved || duplicateRequestName
                ? Outcome(NotDeterminable, "The route is observed, but its link cannot be attributed to the selected request.", explicitMatches)
                : Outcome(Matched, "The scan links the declared route and method to the request.", explicitMatches);
        var unclear = observedRoute.Where(c => c.IsInferred || string.IsNullOrEmpty(c.TargetRequestFullName)).ToArray();
        if (unclear.Length > 0) return Outcome(NotDeterminable, "The route or its target was inferred or unresolved.", unclear);
        if (observedRoute.Length > 0) return Outcome(Mismatch, "The scan links this route and method to a different request.", observedRoute);
        if (absenceStatus == NotDeterminable) return Outcome(NotDeterminable, "The route was not observed." + AbsenceNote(absenceStatus), reqEndpoints);
        if (reqEndpoints.Length == 0) return Outcome(Missing, "The scan found no association for the planned route and method.", []);
        return !requestResolved || duplicateRequestName || reqEndpoints.All(c => c.IsInferred)
            ? Outcome(NotDeterminable, "The scan lacks a uniquely attributed declared route for this request.", reqEndpoints)
            : Outcome(Mismatch, "The scan links the request to a different declared route or method.", reqEndpoints);
    }
    private static bool CanConfirmAbsence(AnalysisResult result)
        => !result.HasSourceFilters && result.CanRunStrictChecks && !result.Diagnostics.Any(d => d.Code is AnalysisResult.AmbiguousContractCode or AnalysisResult.UnresolvedContractCode);
    internal static string AbsenceNote(string status) => status == NotDeterminable ? " Source filters or scan diagnostics may hide the expected evidence." : "";
    internal static SliceDesignCheck Check(string field, string status, string expected, IEnumerable<string> observed, string message, params SourceLocation?[] locations)
        => new(field, status, expected, observed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), message,
               locations.OfType<SourceLocation>().Distinct().OrderBy(l => l.File, StringComparer.Ordinal).ThenBy(l => l.Line).ThenBy(l => l.Column).ToArray());
    private static void ValidateOptionalString(string? value, string field) { if (value is not null) ArgumentException.ThrowIfNullOrWhiteSpace(value, field); }
    private static void ValidateStringList(IReadOnlyList<string>? values, string fieldName) {
        if (values is null) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values) {
            if (string.IsNullOrWhiteSpace(v)) throw new ArgumentException($"Entries in '{fieldName}' must not be blank.");
            if (!seen.Add(v.Trim())) throw new ArgumentException($"Duplicate entry '{v}' in '{fieldName}'.");
        }
    }
    private static LinkedHandlerContext ResolveLinkedHandlers(AnalysisResult result, CqrsRequest? request) {
        if (request is null) return new([], null, false);
        var resolved = new List<HandlerInfo>();
        var allResolved = true;
        foreach (var hName in request.Handlers.Distinct(StringComparer.Ordinal)) {
            var isSimple = !hName.Contains('.', StringComparison.Ordinal);
            var matches = result.Handlers.Where(h => string.Equals(h.FullName, hName, StringComparison.Ordinal) || (isSimple && string.Equals(h.Name, hName, StringComparison.Ordinal))).ToArray();
            if (matches.Length == 1) resolved.Add(matches[0]); else allResolved = false;
        }
        return new(resolved, request.Handlers.Count == 1 && resolved.Count == 1 && allResolved ? resolved[0] : null, allResolved);
    }
    private static string FormatExpected(IReadOnlyList<string> expected) => expected.Count == 0 ? "(none)" : string.Join(", ", expected.Select(s => s.Trim()));
    private static SliceDesignCheck CompareExpectedSet(
        string field, bool resolved, IReadOnlyList<string> expected, IReadOnlyList<string> observed, bool inconclusive,
        Func<string, string, bool> matchFn, SetCheckMessages msgs, params SourceLocation?[] evidence) {
        var label = FormatExpected(expected);
        if (!resolved) return Check(field, NotDeterminable, label, [], msgs.ResolveMsg);
        if (expected.Count == 0)
            return observed.Count > 0 ? Check(field, Mismatch, label, observed, msgs.UnexpectedMsg, evidence)
                 : inconclusive ? Check(field, NotDeterminable, label, observed, msgs.EmptyInconclusiveMsg, evidence)
                 : Check(field, Matched, label, observed, msgs.EmptyMatchedMsg, evidence);
        if (expected.All(exp => observed.Any(obs => matchFn(obs, exp.Trim())))) return Check(field, Matched, label, observed, msgs.AllMatchedMsg, evidence);
        if (inconclusive) return Check(field, NotDeterminable, label, observed, msgs.MissingInconclusiveMsg, evidence);
        return observed.Count > 0 ? Check(field, Mismatch, label, observed, msgs.DiffMsg, evidence)
                                  : Check(field, Missing, label, observed, msgs.NoneMsg, evidence);
    }
    private static SliceDesignCheck CheckForbiddenSet(string fieldLabel, bool resolved, string resolveMsg, IReadOnlyList<string> forbidden,
        List<(string Name, string Display, SourceLocation? Location)> candidates, bool inconclusive, string matchedMsg, params SourceLocation?[] locations) {
        if (!resolved) return Check("forbiddenDependencies", NotDeterminable, fieldLabel, [], resolveMsg);
        var violations = candidates.Where(c => forbidden.Any(f => MatchesForbidden(c.Name, f.Trim()))).ToArray();
        if (violations.Length > 0)
            return Check("forbiddenDependencies", Mismatch, fieldLabel, violations.Select(v => v.Display),
                matchedMsg.Contains("slice", StringComparison.Ordinal) ? "The slice references one or more forbidden dependencies."
                    : "The linked handler references one or more forbidden dependencies.", violations.Select(v => v.Location).ToArray());
        var observedAll = candidates.Select(c => c.Display).ToArray();
        return inconclusive
            ? Check("forbiddenDependencies", NotDeterminable, fieldLabel, observedAll, "The scan cannot conclusively confirm the absence of forbidden dependencies." + AbsenceNote(NotDeterminable), locations)
            : Check("forbiddenDependencies", Matched, fieldLabel, observedAll, matchedMsg, locations);
    }
    private static SliceDesignCheck CheckProperties(CqrsRequest? request, IReadOnlyList<SliceDesignProperty> expected, string absenceStatus) {
        var label = expected.Count == 0 ? "(none)" : string.Join(", ", expected.Select(p => p.Type is null ? p.Name.Trim() : $"{p.Name.Trim()}: {p.Type.Trim()}"));
        if (request is null) return Check("properties", NotDeterminable, label, [], "Resolve the request before comparing properties.");
        var observed = request.Properties.Select(p => $"{p.Name}: {p.Type}").ToArray();
        if (expected.Count == 0)
            return request.Properties.Count > 0 ? Check("properties", Mismatch, label, observed, "The request declares properties not expected by the design.", request.Location)
                 : Check("properties", absenceStatus == NotDeterminable ? NotDeterminable : Matched, label, observed,
                     absenceStatus == NotDeterminable ? "The request declares no properties, but scan completeness cannot confirm absence." + AbsenceNote(absenceStatus) : "The request declares no properties, matching the design.", request.Location);
        bool hasMismatch = false, hasMissing = false;
        foreach (var exp in expected) {
            var m = request.Properties.FirstOrDefault(p => string.Equals(p.Name, exp.Name.Trim(), StringComparison.Ordinal));
            if (m is null) hasMissing = true;
            else if (exp.Type is not null && !TypesMatch(exp.Type, m.Type)) hasMismatch = true;
        }
        return hasMismatch ? Check("properties", Mismatch, label, observed, "One or more declared property types do not match the request declaration.", request.Location)
             : hasMissing ? Check("properties", absenceStatus, label, observed, "One or more declared properties were not observed on the request." + AbsenceNote(absenceStatus), request.Location)
             : Check("properties", Matched, label, observed, "All declared properties match the scanned request.", request.Location);
    }
    private static SliceDesignCheck CheckCqrsPublishes(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> expected) {
        if (req is null) return CompareExpectedSet("publishes", false, expected, [], false, NamesMatch, new("Resolve the request before comparing published notifications.", "", "", "", "", "", "", ""));
        var observed = req.PublishedNotifications.Concat(hc.UniqueHandler?.PublishedNotifications ?? (IEnumerable<string>)[]).Distinct(StringComparer.Ordinal).ToList();
        var evidence = new List<SourceLocation?> { req.Location, hc.UniqueHandler?.Location };
        evidence.AddRange(result.Notifications.Where(n => observed.Any(o => NamesMatch(o, n.FullName))).Select(n => n.Location));
        var inc = !CanConfirmAbsence(result) || result.UnresolvedDispatches.Any(u => !u.IsTestProject) || (req.Handlers.Count > 0 && hc.UniqueHandler is null);
        return CompareExpectedSet("publishes", true, expected, observed, inc, NamesMatch,
            new("", "The slice publishes notifications not expected by the design.",
                "No published notifications were observed, but unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice publishes no notifications, matching the design.", "All declared published notifications were observed.",
                "One or more expected notifications were not observed, and unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice publishes different notifications than declared.", "No matching published notification was observed in the scan."),
            evidence.ToArray());
    }
    private static SliceDesignCheck CheckCqrsDispatches(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> expected) {
        if (req is null) return CompareExpectedSet("dispatches", false, expected, [], false, NamesMatch, new("Resolve the request before comparing dispatched requests.", "", "", "", "", "", "", ""));
        var observed = req.DispatchedRequests.Concat(hc.Handlers.SelectMany(h => h.DispatchedRequests)).Distinct(StringComparer.Ordinal).ToList();
        var evidence = new List<SourceLocation?> { req.Location };
        evidence.AddRange(hc.Handlers.Select(h => h.Location));
        evidence.AddRange(result.Requests.Where(r => observed.Any(o => NamesMatch(o, r.FullName))).Select(r => r.Location));
        var inc = !CanConfirmAbsence(result) || result.UnresolvedDispatches.Any(u => !u.IsTestProject) || (req.Handlers.Count > 0 && !hc.AllResolved);
        return CompareExpectedSet("dispatches", true, expected, observed, inc, NamesMatch, new("", "The slice dispatches requests not expected by the design.",
                "No dispatched requests were observed, but unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice dispatches no nested requests, matching the design.", "All declared dispatched requests were observed.",
                "One or more expected dispatched requests were not observed, and unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice dispatches different requests than declared.", "No matching dispatched request was observed in the scan."), evidence.ToArray());
    }
    private static SliceDesignCheck CheckCqrsDbContexts(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> expected) {
        if (req is null) return CompareExpectedSet("persistence.dbContexts", false, expected, [], false, NamesMatch, new("Resolve the request before comparing DbContext usage.", "", "", "", "", "", "", ""));
        var hNames = hc.Handlers.Select(h => h.FullName).ToHashSet(StringComparer.Ordinal);
        var direct = result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && hNames.Contains(e.From)).ToArray();
        var resolved = result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && hNames.Contains(e.From)).ToArray();
        var observed = direct.Select(e => e.To).Concat(resolved.Select(e => e.To)).Distinct(StringComparer.Ordinal).ToList();
        var evidence = new List<SourceLocation?> { req.Location };
        evidence.AddRange(hc.Handlers.Select(h => h.Location));
        evidence.AddRange(direct.Select(e => e.Location));
        evidence.AddRange(resolved.Select(e => e.Location));
        var ambig = hc.Handlers.Any(h => h.Dependencies.Any(dep => MatchingServiceResolutions(result, dep).Any(sr => sr.IsAmbiguous)));
        var inc = !CanConfirmAbsence(result) || (req.Handlers.Count > 0 && !hc.AllResolved) || ambig;
        return CompareExpectedSet("persistence.dbContexts", true, expected, observed, inc || (expected.Count == 0 && req.Handlers.Count == 0), NamesMatch,
            new("", "The slice accesses DbContext(s) not expected by the design.",
                "No DbContext usage was observed, but missing handlers or scan diagnostics prevent confirming absence.",
                "No DbContext usage was observed, matching the design.", "All declared DbContexts are linked to the slice handler(s).",
                "One or more expected DbContexts were not observed." + AbsenceNote(NotDeterminable),
                "The slice uses different DbContext(s) than declared.", "No matching DbContext edge was observed for the slice."), evidence.ToArray());
    }
    private static SliceDesignCheck CheckCqrsEntities(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> expected) {
        if (req is null) return CompareExpectedSet("persistence.entities", false, expected, [], false, MatchesEntity, new("Resolve the request before comparing touched entities.", "", "", "", "", "", "", ""));
        var observed = req.TouchedEntities.Concat(hc.Handlers.SelectMany(h => h.TouchedEntities)).Distinct(StringComparer.Ordinal).ToList();
        var evidence = new List<SourceLocation?> { req.Location }; evidence.AddRange(hc.Handlers.Select(h => h.Location));
        var inc = !CanConfirmAbsence(result) || (req.Handlers.Count > 0 && !hc.AllResolved);
        return CompareExpectedSet("persistence.entities", true, expected, observed, inc, MatchesEntity,
            new("", "The slice touches entities not expected by the design.",
                "No touched entities were observed, but scan diagnostics prevent confirming absence.",
                "No touched entities were observed, matching the design.", "All declared touched entities were observed in the slice.",
                "One or more expected entities were not observed." + AbsenceNote(NotDeterminable),
                "The slice touches different entities than declared.", "No matching touched entity was observed in the slice."), evidence.ToArray());
    }
    private static SliceDesignCheck CheckCqrsDependencies(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> expected) {
        if (req is null) return CompareExpectedSet("dependencies", false, expected, [], false, (o, e) => NamesMatch(o, e) || TypesMatch(e, o), new("Resolve the request before comparing handler dependencies.", "", "", "", "", "", "", ""));
        var observed = new List<string>();
        void AddObs(string s) { if (!observed.Contains(s, StringComparer.Ordinal)) observed.Add(s); }
        var evidence = new List<SourceLocation?> { req.Location }; evidence.AddRange(hc.Handlers.Select(h => h.Location));
        foreach (var h in hc.Handlers)
            foreach (var dep in h.Dependencies) { AddObs(dep); foreach (var sr in MatchingServiceResolutions(result, dep)) if (sr.Implementation is not null) AddObs(sr.Implementation); }
        var hNames = hc.Handlers.Select(h => h.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var (via, to, loc) in result.ServiceCallEdges.Where(e => hNames.Contains(e.From)).Select(e => (e.Via, e.To, e.Location))
                     .Concat(result.ResolvedEdges.Where(e => hNames.Contains(e.From)).Select(e => (e.Via, e.To, e.Location))))
        { AddObs(via); AddObs(to); evidence.Add(loc); }
        var inc = !CanConfirmAbsence(result) || (req.Handlers.Count > 0 && !hc.AllResolved);
        return CompareExpectedSet("dependencies", true, expected, observed, inc || (expected.Count == 0 && req.Handlers.Count == 0), (o, e) => NamesMatch(o, e) || TypesMatch(e, o),
            new("", "The linked handler(s) declare dependencies not expected by the design.",
                "No dependencies were observed, but missing handlers or scan diagnostics prevent confirming absence.",
                "The linked handler declares no dependencies, matching the design.", "All declared dependencies were observed on the linked handler(s).",
                "One or more expected dependencies were not observed." + AbsenceNote(NotDeterminable),
                "The linked handler(s) declare different dependencies than expected.", "No matching dependencies were observed on the slice."),
            evidence.ToArray());
    }
    private static SliceDesignCheck CheckCqrsForbidden(AnalysisResult result, CqrsRequest? req, LinkedHandlerContext hc, IReadOnlyList<string> forbidden) {
        var label = FormatExpected(forbidden);
        if (req is null) return Check("forbiddenDependencies", NotDeterminable, label, [], "Resolve the request before checking forbidden dependencies.");
        var cands = new List<(string Name, string Display, SourceLocation? Location)>();
        var locs = new List<SourceLocation?> { req.Location };
        foreach (var h in hc.Handlers) {
            locs.Add(h.Location);
            foreach (var dep in h.Dependencies) {
                cands.Add((dep, dep, h.Location));
                foreach (var sr in MatchingServiceResolutions(result, dep))
                    if (sr.Implementation is not null) cands.Add((sr.Implementation, $"{dep} -> {sr.Implementation}", h.Location));
            }
            foreach (var e in result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext && string.Equals(e.From, h.FullName, StringComparison.Ordinal)))
                cands.Add((e.To, e.To, e.Location ?? h.Location));
            foreach (var e in result.ServiceCallEdges.Where(e => string.Equals(e.From, h.FullName, StringComparison.Ordinal)))
            { cands.Add((e.Via, $"{e.Via}.{e.Method}", e.Location ?? h.Location)); cands.Add((e.To, $"{e.To}.{e.Method}", e.Location ?? h.Location)); }
            foreach (var e in result.ResolvedEdges.Where(e => string.Equals(e.From, h.FullName, StringComparison.Ordinal)))
            { cands.Add((e.Via, e.Via, e.Location ?? h.Location)); cands.Add((e.To, e.To, e.Location ?? h.Location)); }
        }
        return CheckForbiddenSet(label, true, "", forbidden, cands, req.Handlers.Count == 0 || !hc.AllResolved || !CanConfirmAbsence(result),
            "No forbidden dependencies were observed on the linked handler.", locs.ToArray());
    }
    private static IEnumerable<ServiceResolution> MatchingServiceResolutions(AnalysisResult result, string dependency) {
        var (depName, depArgs) = CSharpSyntax.ParseTypeReference(dependency);
        if (depName.Length == 0) yield break;
        foreach (var sr in result.ServiceResolutions) {
            if (!NamesMatch(sr.Interface, dependency) && !NamesMatch(sr.InterfaceName, depName)) continue;
            if (depArgs.Count > 0 && sr.Arity > 0 && depArgs.Count != sr.Arity) continue;
            if (depArgs.Count > 0 && sr.Arguments.Count == depArgs.Count && !depArgs.Select((a, i) => TypesMatch(a, sr.Arguments[i])).All(x => x)) continue;
            yield return sr;
        }
    }
    private static bool MatchesEntity(string observedLabel, string expected) {
        if (string.Equals(observedLabel, expected, StringComparison.Ordinal)) return true;
        int open = observedLabel.IndexOf('('), close = observedLabel.LastIndexOf(')');
        return NamesMatch(open >= 0 && close > open + 1 ? observedLabel[(open + 1)..close].Trim() : observedLabel.Trim(), expected);
    }
    private static bool MatchesForbidden(string candidate, string forbidden) {
        if (string.Equals(candidate, forbidden, StringComparison.Ordinal)) return true;
        var (baseName, _) = CSharpSyntax.ParseTypeReference(candidate);
        if (baseName.Length == 0) return false;
        return forbidden.EndsWith('.') ? baseName.StartsWith(forbidden, StringComparison.Ordinal) : NamesMatch(baseName, forbidden) || baseName.StartsWith(forbidden + ".", StringComparison.Ordinal);
    }
    private static bool NamesMatch(string stored, string expected)
        => string.Equals(stored, expected, StringComparison.Ordinal) || stored.EndsWith("." + expected, StringComparison.Ordinal) || expected.EndsWith("." + stored, StringComparison.Ordinal);
    private static bool TypesMatch(string expected, string observed) => TypesMatchNormalized(NormalizeType(expected), NormalizeType(observed));
    private static bool TypesMatchNormalized(string a, string b) {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a.StartsWith("global::", StringComparison.Ordinal)) a = a[8..];
        if (b.StartsWith("global::", StringComparison.Ordinal)) b = b[8..];
        if (a.EndsWith('?') != b.EndsWith('?')) return false;
        if (a.EndsWith('?')) { a = a[..^1]; b = b[..^1]; }
        if (a.EndsWith("[]", StringComparison.Ordinal) != b.EndsWith("[]", StringComparison.Ordinal)) return false;
        while (a.EndsWith("[]", StringComparison.Ordinal) && b.EndsWith("[]", StringComparison.Ordinal)) { a = a[..^2]; b = b[..^2]; }
        var (aName, aArgs) = CSharpSyntax.ParseTypeReference(a);
        var (bName, bArgs) = CSharpSyntax.ParseTypeReference(b);
        if (aArgs.Count != bArgs.Count) return false;
        if (aArgs.Count == 0) { aName = ClrAliases.GetValueOrDefault(aName, aName); bName = ClrAliases.GetValueOrDefault(bName, bName); }
        var outerMatches = string.Equals(aName, bName, StringComparison.Ordinal) ||
            ((!aName.Contains('.', StringComparison.Ordinal) || !bName.Contains('.', StringComparison.Ordinal)) &&
             string.Equals(CSharpSyntax.SimpleName(aName), CSharpSyntax.SimpleName(bName), StringComparison.Ordinal));
        return outerMatches && aArgs.Select((t, i) => TypesMatchNormalized(t, bArgs[i])).All(x => x);
    }
    private static string NormalizeType(string value) {
        var sb = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value.Trim()) {
            if (char.IsWhiteSpace(ch)) { pendingSpace = sb.Length > 0; continue; }
            if (ch is '<' or '>' or ',' or '?' or '[' or ']' or '.') { pendingSpace = false; sb.Append(ch); continue; }
            if (pendingSpace && sb.Length > 0 && sb[^1] is not ('<' or ',' or '[' or '.')) sb.Append(' ');
            pendingSpace = false; sb.Append(ch);
        }
        return sb.ToString();
    }
    private static SliceDesignEvaluation EvaluateUniversal(AnalysisResult result, SliceDesign design) {
        var absenceStatus = CanConfirmAbsence(result) ? Missing : NotDeterminable;
        var checks = new List<SliceDesignCheck>();
        var project = CheckProject(result, design.Project, checks);
        var target = design.Kind == "Service" ? CheckUniversalServiceTarget(result, design, project, absenceStatus, checks) : CheckUniversalEntrypointTarget(result, design, project, absenceStatus, checks);
        checks.Add(target is null ? Check("kind", NotDeterminable, design.Kind, [], "Resolve the target before comparing kind.")
                                  : Check("kind", design.Kind == target.ObservedKind ? Matched : Mismatch, design.Kind, [target.ObservedKind], "The value is compared with the scanner's operation kind.", target.Location));
        checks.Add(CheckUniversalResponseType(result, design, target));
        if (design.Handler is not null) checks.Add(CheckUniversalLink("handler", design.Handler, target, false, absenceStatus, result));
        if (design.Validator is not null) checks.Add(CheckUniversalLink("validator", design.Validator, target, true, absenceStatus, result));
        if (design.Endpoint is not null) checks.Add(CheckUniversalEndpoint(result, design.Endpoint, target, absenceStatus));
        if (design.Properties is { } props) checks.Add(CheckUniversalProperties(target, props, absenceStatus));
        if (design.Publishes is { } pubs) checks.Add(CheckUniversalPublishes(result, target, pubs));
        if (design.Dispatches is { } disps) checks.Add(CheckUniversalDispatches(result, target, disps));
        if (design.Persistence?.DbContexts is { } dbs) checks.Add(CheckUniversalDbContexts(result, target, dbs));
        if (design.Persistence?.Entities is { } ents) checks.Add(CheckUniversalEntities(result, target, ents));
        if (design.Dependencies is { } deps) checks.Add(CheckUniversalDependencies(result, target, deps));
        if (design.ForbiddenDependencies is { } forb) checks.Add(CheckUniversalForbidden(result, target, forb));
        return FinalizeEval(design, checks);
    }
    private static UniversalTarget? CheckUniversalEntrypointTarget(AnalysisResult result, SliceDesign design, ProjectInfo? project, string absenceStatus, List<SliceDesignCheck> checks)
    {
        var candidates = DeduplicateEntrypoints(result.SystemEntrypoints).Where(e => EntrypointMatches(e, design.Request)).ToArray();
        if (candidates.Length == 0) {
            var svcFallback = CollectServiceTargets(result).Where(s => string.Equals(s.FullName, design.Request, StringComparison.Ordinal)).ToArray();
            if (svcFallback.Length == 1 && project is not null && svcFallback[0].Owner == project) {
                var svc = svcFallback[0];
                checks.Add(Check("request", Matched, design.Request, [svc.FullName], "The target type was found in the selected project.", svc.Location));
                return new(true, null, svc.FullName, "Service", project.Name, svc.Location);
            }
            checks.Add(Check("request", absenceStatus, design.Request, [], "The target operation was not found in the scanned model." + AbsenceNote(absenceStatus)));
            return null;
        }
        var owners = candidates.Select(e => ResolveOwner(result, e.Location, e.ProjectName, allowMissingProjectName: true)).ToArray();
        var owned = candidates.Where((_, idx) => project is not null && owners[idx] == project).ToArray();
        if (owned.Length > 1 && design.Endpoint is { } epFilter) {
            var filtered = owned.Where(e => e.Method.Equals(epFilter.Method, StringComparison.OrdinalIgnoreCase) && e.RouteOrTrigger.Equals(epFilter.Route, StringComparison.Ordinal)).ToArray();
            if (filtered.Length == 1) owned = filtered;
        }
        var other = owners.OfType<ProjectInfo>().Select(o => ProjectLocation(result, o)?.File ?? o.Name);
        var ev = candidates.Select(e => e.Location).ToArray();
        if (owned.Length == 1 && owners.All(o => o is not null)) {
            var p = owned[0];
            var obsName = string.IsNullOrWhiteSpace(p.Name) ? p.DisplayLabel : p.Name;
            checks.Add(Check("request", Matched, design.Request, [obsName], "The target operation was found in the selected project.", p.Location));
            return new(false, p, obsName, MapEntrypointKind(p.Kind), project!.Name, p.Location);
        }
        checks.Add(Check("request", (project is not null && owned.Length == 0 && owners.All(o => o is not null)) ? Mismatch : NotDeterminable, design.Request, other,
            (project is not null && owned.Length == 0 && owners.All(o => o is not null)) ? "The target operation was found in another project." : "The scan could not identify one target declaration in the selected project.", ev));
        return null;
    }
    private static UniversalTarget? CheckUniversalServiceTarget(AnalysisResult result, SliceDesign design, ProjectInfo? project, string absenceStatus, List<SliceDesignCheck> checks)
    {
        var candidates = CollectServiceTargets(result).Where(s => string.Equals(s.FullName, design.Request, StringComparison.Ordinal)).ToArray();
        if (candidates.Length == 0) {
            var epFallback = DeduplicateEntrypoints(result.SystemEntrypoints).Where(e => EntrypointMatches(e, design.Request)).ToArray();
            if (epFallback.Length == 1 && project is not null && ResolveOwner(result, epFallback[0].Location, epFallback[0].ProjectName, allowMissingProjectName: true) == project)
            {
                var ep = epFallback[0];
                checks.Add(Check("request", Matched, design.Request, [ep.Name], "The target declaration was found in the selected project.", ep.Location));
                return new(false, ep, ep.Name, MapEntrypointKind(ep.Kind), project.Name, ep.Location);
            }
            checks.Add(Check("request", absenceStatus, design.Request, [], "The service class was not found in the scanned model." + AbsenceNote(absenceStatus)));
            return null;
        }
        var owned = candidates.Where(c => project is not null && c.Owner == project).ToArray();
        var other = candidates.Select(c => c.Owner).OfType<ProjectInfo>().Select(o => ProjectLocation(result, o)?.File ?? o.Name);
        var ev = candidates.Select(c => c.Location).ToArray();
        if (owned.Length == 1 && candidates.All(c => c.Owner is not null)) {
            var p = owned[0];
            checks.Add(Check("request", Matched, design.Request, [p.FullName], "The service class was found in the selected project.", p.Location));
            return new(true, null, p.FullName, "Service", p.Owner!.Name, p.Location);
        }
        checks.Add(Check("request", (project is not null && owned.Length == 0 && candidates.All(c => c.Owner is not null)) ? Mismatch : NotDeterminable, design.Request, other,
            (project is not null && owned.Length == 0 && candidates.All(c => c.Owner is not null)) ? "The service class was found in another project." : "The scan could not identify one service declaration in the selected project.", ev));
        return null;
    }
    private static SliceDesignCheck CheckUniversalResponseType(AnalysisResult result, SliceDesign design, UniversalTarget? target) {
        var expected = design.ResponseType ?? "void";
        if (target is null) return Check("responseType", NotDeterminable, expected, [], "Resolve the target before comparing responseType.");
        if (design.ResponseType is null) return Check("responseType", Matched, expected, ["void"], "No response type is declared for this operation.", target.Location);
        if (target.Entrypoint is { TargetRequests.Count: 1 } ep && result.Requests.FirstOrDefault(r => string.Equals(r.FullName, ep.TargetRequests[0], StringComparison.Ordinal)) is { } req)
        {
            var obs = req.ResponseType ?? "void";
            return Check("responseType", design.ResponseType == obs ? Matched : Mismatch, expected, [obs], "The value is compared with the linked CQRS request response type.", target.Location);
        }
        return Check("responseType", NotDeterminable, expected, [], "Non-CQRS operation scans do not capture return types; set responseType to null.", target.Location);
    }
    private static SliceDesignCheck CheckUniversalLink(string field, string expected, UniversalTarget? target, bool isValidator, string absenceStatus, AnalysisResult result)
    {
        if (target is null) return Check(field, NotDeterminable, expected, [], $"Resolve the target before comparing {field}.");
        if (target.Entrypoint is { TargetRequests.Count: > 0 } ep && result.Requests.FirstOrDefault(r => ep.TargetRequests.Contains(r.FullName, StringComparer.Ordinal)) is { } req)
            return CheckLink(field, expected, req, isValidator ? req.Validators : req.Handlers, absenceStatus,
                isValidator ? result.Validators.Select(v => (v.FullName, v.Location)) : result.Handlers.Select(h => (h.FullName, h.Location)));
        return Check(field, absenceStatus == NotDeterminable ? NotDeterminable : Missing, expected, [], $"Non-CQRS slices do not use a MediatR {field}; omit {field} or set it to null.", target.Location);
    }
    private static SliceDesignCheck CheckUniversalEndpoint(AnalysisResult result, SliceDesignEndpoint endpoint, UniversalTarget? target, string absenceStatus) {
        var expected = $"{endpoint.Method.ToUpperInvariant()} {endpoint.Route}";
        if (target is null) {
            var matching = DeduplicateEntrypoints(result.SystemEntrypoints).Where(e => e.Method.Equals(endpoint.Method, StringComparison.OrdinalIgnoreCase) && e.RouteOrTrigger.Equals(endpoint.Route, StringComparison.Ordinal)).ToArray();
            if (matching.Any(e => e.IsInferred)) return Check("endpoint", NotDeterminable, expected, matching.Select(e => e.DisplayLabel), "The route or trigger was inferred.", matching.Select(e => e.Location).ToArray());
            if (matching.Length > 0) return Check("endpoint", Mismatch, expected, matching.Select(e => $"{e.DisplayLabel} ({e.Name})"), "The scan links this route/trigger and method to a different operation.", matching.Select(e => e.Location).ToArray());
            return Check("endpoint", absenceStatus, expected, [], "The scan found no association for the planned route or trigger." + AbsenceNote(absenceStatus));
        }
        if (target.Entrypoint is not { } ep) return Check("endpoint", absenceStatus == NotDeterminable ? NotDeterminable : Missing, expected, [], "A Service slice does not expose a direct route or trigger.", target.Location);
        if (ep.IsInferred) return Check("endpoint", NotDeterminable, expected, [ep.DisplayLabel], "The route or trigger was inferred rather than explicitly declared.", ep.Location);
        return ep.Method.Equals(endpoint.Method, StringComparison.OrdinalIgnoreCase) && ep.RouteOrTrigger.Equals(endpoint.Route, StringComparison.Ordinal)
            ? Check("endpoint", Matched, expected, [ep.DisplayLabel], "The scan links the declared route/trigger and method to the operation.", ep.Location)
            : Check("endpoint", Mismatch, expected, [ep.DisplayLabel], "The scan links the operation to a different declared route/trigger or method.", ep.Location);
    }
    private static SliceDesignCheck CheckUniversalProperties(UniversalTarget? target, IReadOnlyList<SliceDesignProperty> expected, string absenceStatus) {
        var label = expected.Count == 0 ? "(none)" : string.Join(", ", expected.Select(p => p.Type is null ? p.Name.Trim() : $"{p.Name.Trim()}: {p.Type.Trim()}"));
        if (target is null) return Check("properties", NotDeterminable, label, [], "Resolve the target before comparing properties.");
        return expected.Count == 0 ? Check("properties", absenceStatus == NotDeterminable ? NotDeterminable : Matched, label, [],
                absenceStatus == NotDeterminable ? "Scan completeness cannot confirm absence of properties." + AbsenceNote(absenceStatus) : "No properties are declared, matching the design.", target.Location)
            : Check("properties", NotDeterminable, label, [], "Non-CQRS operation scans do not extract input DTO properties.", target.Location);
    }
    private static SliceDesignCheck CheckUniversalPublishes(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> expected) {
        if (target is null) return CompareExpectedSet("publishes", false, expected, [], false, NamesMatch, new("Resolve the target before comparing published events.", "", "", "", "", "", "", ""));
        var observed = new List<string>();
        if (target.Entrypoint is { } ep) observed.AddRange(ep.PublishedMessages);
        else {
            foreach (var s in result.DispatchCallSites.Where(s => !s.IsTestProject && s.TargetKind == DispatchTargetKind.Notification && string.Equals(s.SenderFullName, target.FullName, StringComparison.Ordinal)))
                DeepSliceSyntax.AddUnique(observed, s.TargetFullName);
            if (result.ServiceClassEffects.TryGetValue(target.FullName, out var eff)) foreach (var m in eff.PublishedMessages) DeepSliceSyntax.AddUnique(observed, m);
        }
        var inc = !CanConfirmAbsence(result) || result.UnresolvedDispatches.Any(u => !u.IsTestProject);
        return CompareExpectedSet("publishes", true, expected, observed, inc, NamesMatch, new("", "The slice publishes events not expected by the design.",
                "No published events were observed, but unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice publishes no events, matching the design.", "All declared published events were observed.",
                "One or more expected published events were not observed, and unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice publishes different events than declared.", "No matching published event was observed in the scan."), target.Location);
    }
    private static SliceDesignCheck CheckUniversalDispatches(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> expected) {
        if (target is null) return CompareExpectedSet("dispatches", false, expected, [], false, NamesMatch, new("Resolve the target before comparing dispatched requests.", "", "", "", "", "", "", ""));
        var observed = target.Entrypoint is { } ep ? ep.TargetRequests.ToList()
            : result.DispatchCallSites.Where(s => !s.IsTestProject && s.TargetKind == DispatchTargetKind.Request && string.Equals(s.SenderFullName, target.FullName, StringComparison.Ordinal)).Select(s => s.TargetFullName).Distinct(StringComparer.Ordinal).ToList();
        var inc = !CanConfirmAbsence(result) || result.UnresolvedDispatches.Any(u => !u.IsTestProject);
        return CompareExpectedSet("dispatches", true, expected, observed, inc, NamesMatch, new("", "The slice dispatches requests not expected by the design.",
                "No dispatched requests were observed, but unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice dispatches no nested requests, matching the design.", "All declared dispatched requests were observed.",
                "One or more expected dispatched requests were not observed, and unresolved dispatches or scan diagnostics prevent confirming absence.",
                "The slice dispatches different requests than declared.", "No matching dispatched request was observed in the scan."), target.Location);
    }
    private static SliceDesignCheck CheckUniversalDbContexts(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> expected) {
        if (target is null) return CompareExpectedSet("persistence.dbContexts", false, expected, [], false, NamesMatch, new("Resolve the target before comparing DbContext usage.", "", "", "", "", "", "", ""));
        var observed = new List<string>();
        var evidence = new List<SourceLocation?> { target.Location };
        var ambig = false;
        if (target.Entrypoint is { } ep) {
            observed.AddRange(ep.TouchedDbContexts.Distinct(StringComparer.Ordinal));
            ambig = ep.CalledServices.SelectMany(ExpandServicePair).Any(tok => MatchingServiceResolutions(result, tok).Any(sr => sr.IsAmbiguous));
        } else {
            foreach (var e in result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved && string.Equals(e.From, target.FullName, StringComparison.Ordinal)))
            { DeepSliceSyntax.AddUnique(observed, e.To); evidence.Add(e.Location); }
            if (result.ServiceClassEffects.TryGetValue(target.FullName, out var eff)) foreach (var db in eff.TouchedDbContexts) DeepSliceSyntax.AddUnique(observed, db);
        }
        return CompareExpectedSet("persistence.dbContexts", true, expected, observed, !CanConfirmAbsence(result) || ambig || target.IsService, NamesMatch,
            new("", "The slice accesses DbContext(s) not expected by the design.",
                "No DbContext usage was observed, but scan scope cannot conclusively confirm absence.",
                "No DbContext usage was observed, matching the design.", "All declared DbContexts are linked to the slice.",
                "One or more expected DbContexts were not observed." + AbsenceNote(NotDeterminable),
                "The slice uses different DbContext(s) than declared.", "No matching DbContext usage was observed for the slice."), evidence.ToArray());
    }
    private static SliceDesignCheck CheckUniversalEntities(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> expected) {
        if (target is null) return CompareExpectedSet("persistence.entities", false, expected, [], false, MatchesEntity, new("Resolve the target before comparing touched entities.", "", "", "", "", "", "", ""));
        var observed = target.Entrypoint is { } ep ? ep.TouchedEntities.Distinct(StringComparer.Ordinal).ToList()
            : result.ServiceClassEffects.TryGetValue(target.FullName, out var eff) ? eff.TouchedEntities.Distinct(StringComparer.Ordinal).ToList() : new List<string>();
        return CompareExpectedSet("persistence.entities", true, expected, observed, !CanConfirmAbsence(result) || target.IsService, MatchesEntity,
            new("", "The slice touches entities not expected by the design.", "No touched entities were observed, but scan scope cannot confirm absence.",
                "No touched entities were observed, matching the design.", "All declared touched entities were observed in the slice.",
                "One or more expected entities were not observed." + AbsenceNote(NotDeterminable),
                "The slice touches different entities than declared.", "No matching touched entity was observed in the slice."), target.Location);
    }
    private static SliceDesignCheck CheckUniversalDependencies(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> expected) {
        if (target is null) return CompareExpectedSet("dependencies", false, expected, [], false, (o, e) => NamesMatch(o, e) || TypesMatch(e, o), new("Resolve the target before comparing dependencies.", "", "", "", "", "", "", ""));
        var observed = new List<string>();
        var evidence = new List<SourceLocation?> { target.Location };
        void AddObs(string v) { if (!string.IsNullOrWhiteSpace(v)) DeepSliceSyntax.AddUnique(observed, v); }
        if (target.Entrypoint is { } ep) {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in ep.CalledServices) {
                AddObs(raw);
                foreach (var tok in ExpandServicePair(raw))
                { AddObs(tok); roots.Add(tok); foreach (var sr in MatchingServiceResolutions(result, tok)) if (sr.Implementation is not null) { AddObs(sr.Implementation); roots.Add(sr.Implementation); } }
            }
            foreach (var e in result.ServiceCallEdges.Where(e => roots.Contains(e.From))) { AddObs(e.Via); AddObs(e.To); evidence.Add(e.Location); }
        } else {
            foreach (var e in result.ServiceCallEdges.Where(e => string.Equals(e.From, target.FullName, StringComparison.Ordinal)))
            { AddObs(string.Equals(e.Via, e.To, StringComparison.Ordinal) ? e.To : $"{e.Via} -> {e.To}"); AddObs(e.Via); AddObs(e.To); evidence.Add(e.Location); }
            foreach (var e in result.ResolvedEdges.Where(e => string.Equals(e.From, target.FullName, StringComparison.Ordinal)))
            { AddObs(e.Via); AddObs(e.To); evidence.Add(e.Location); }
            if (result.ServiceClassEffects.TryGetValue(target.FullName, out var eff))
                foreach (var raw in eff.CalledServices) { AddObs(raw); foreach (var t in ExpandServicePair(raw)) AddObs(t); }
        }
        return CompareExpectedSet("dependencies", true, expected, observed, !CanConfirmAbsence(result), (o, e) => NamesMatch(o, e) || TypesMatch(e, o),
            new("", "The slice declares dependencies not expected by the design.",
                "No dependencies were observed, but scan diagnostics prevent confirming absence.",
                "The slice declares no dependencies, matching the design.", "All declared dependencies were observed on the slice.",
                "One or more expected dependencies were not observed." + AbsenceNote(NotDeterminable),
                "The slice declares different dependencies than expected.", "No matching dependencies were observed on the slice."), evidence.ToArray());
    }
    private static SliceDesignCheck CheckUniversalForbidden(AnalysisResult result, UniversalTarget? target, IReadOnlyList<string> forbidden) {
        var label = FormatExpected(forbidden);
        if (target is null) return Check("forbiddenDependencies", NotDeterminable, label, [], "Resolve the target before checking forbidden dependencies.");
        var cands = new List<(string Name, string Display, SourceLocation? Location)>();
        if (target.Entrypoint is { } ep) {
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in ep.CalledServices)
                foreach (var tok in ExpandServicePair(raw)) {
                    cands.Add((tok, raw, ep.Location)); roots.Add(tok);
                    foreach (var sr in MatchingServiceResolutions(result, tok))
                        if (sr.Implementation is not null) { cands.Add((sr.Implementation, $"{tok} -> {sr.Implementation}", ep.Location)); roots.Add(sr.Implementation); }
                }
            foreach (var db in ep.TouchedDbContexts) cands.Add((db, db, ep.Location));
            foreach (var e in result.ServiceCallEdges.Where(e => roots.Contains(e.From)))
            { cands.Add((e.Via, $"{e.Via}.{e.Method}", e.Location ?? ep.Location)); cands.Add((e.To, $"{e.To}.{e.Method}", e.Location ?? ep.Location)); }
        } else {
            foreach (var e in result.ServiceCallEdges.Where(e => string.Equals(e.From, target.FullName, StringComparison.Ordinal)))
            { cands.Add((e.Via, $"{e.Via}.{e.Method}", e.Location ?? target.Location)); cands.Add((e.To, $"{e.To}.{e.Method}", e.Location ?? target.Location)); }
            foreach (var e in result.ResolvedEdges.Where(e => string.Equals(e.From, target.FullName, StringComparison.Ordinal)))
            { cands.Add((e.Via, e.Via, e.Location ?? target.Location)); cands.Add((e.To, e.To, e.Location ?? target.Location)); }
            if (result.ServiceClassEffects.TryGetValue(target.FullName, out var eff)) {
                foreach (var raw in eff.CalledServices) foreach (var tok in ExpandServicePair(raw)) cands.Add((tok, raw, eff.Location ?? target.Location));
                foreach (var db in eff.TouchedDbContexts) cands.Add((db, db, eff.Location ?? target.Location));
            }
        }
        return CheckForbiddenSet(label, true, "", forbidden, cands, !CanConfirmAbsence(result), "No forbidden dependencies were observed on the slice.", target.Location);
    }
    private static IEnumerable<string> ExpandServicePair(string raw) {
        var arrow = raw.IndexOf(" -> ", StringComparison.Ordinal);
        if (arrow < 0) { yield return raw.Trim(); yield break; }
        var l = raw[..arrow].Trim(); if (l.Length > 0) yield return l;
        var r = raw[(arrow + 4)..].Trim(); if (r.Length > 0) yield return r;
    }
    private static List<SystemEntrypointInfo> DeduplicateEntrypoints(IReadOnlyList<SystemEntrypointInfo> eps) {
        var seen = new HashSet<(string Project, SystemEntrypointKind Kind, string Method, string Route, string Name)>();
        var list = new List<SystemEntrypointInfo>(eps.Count);
        foreach (var ep in eps) if (seen.Add((ep.ProjectName ?? "", ep.Kind, ep.Method, ep.RouteOrTrigger, ep.Name))) list.Add(ep);
        return list;
    }
    private static bool EntrypointMatches(SystemEntrypointInfo e, string target)
        => string.Equals(e.Name, target, StringComparison.Ordinal) || string.Equals(e.RouteOrTrigger, target, StringComparison.Ordinal) ||
           string.Equals(e.DisplayLabel, target, StringComparison.Ordinal) || string.Equals($"{e.Name} ({e.RouteOrTrigger})", target, StringComparison.Ordinal);
    private static string MapEntrypointKind(SystemEntrypointKind kind) => kind switch
    { SystemEntrypointKind.Grpc => "Grpc", SystemEntrypointKind.Worker => "Worker", SystemEntrypointKind.MessageConsumer => "Consumer", _ => "Endpoint" };
    private static List<ServiceCandidateNode> CollectServiceTargets(AnalysisResult result) {
        var dbContexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        var map = new Dictionary<string, ServiceCandidateNode>(StringComparer.Ordinal);
        void TryAdd(string? fullName, string? projectName, SourceLocation? loc) {
            if (string.IsNullOrWhiteSpace(fullName) || dbContexts.Contains(fullName)) return;
            var owner = ResolveOwner(result, loc, projectName, allowMissingProjectName: true);
            if ((owner is not null && testProjects.Contains(owner.Name)) || (!string.IsNullOrWhiteSpace(projectName) && testProjects.Contains(projectName))) return;
            if (!map.TryGetValue(fullName, out var ex)) map[fullName] = new(fullName, owner, loc);
            else if ((ex.Owner is null && owner is not null) || (ex.Location is null && loc is not null))
                map[fullName] = ex with { Owner = ex.Owner ?? owner, Location = ex.Location ?? loc };
        }
        foreach (var sr in result.ServiceResolutions) {
            if (sr.IsAmbiguous || string.IsNullOrWhiteSpace(sr.Implementation)) continue;
            var cand = sr.Candidates.FirstOrDefault(c => c.DeclaredInScan && string.Equals(c.Type, sr.Implementation, StringComparison.Ordinal));
            if (sr.Candidates.Count > 0 && cand is null) continue;
            TryAdd(sr.Implementation, null, cand?.Location);
        }
        foreach (var e in result.ServiceCallEdges) { TryAdd(e.From, e.ProjectName, e.Location); TryAdd(e.To, null, null); }
        foreach (var e in result.ResolvedEdges) TryAdd(e.From, e.ProjectName, e.Location);
        return map.Values.ToList();
    }
}
