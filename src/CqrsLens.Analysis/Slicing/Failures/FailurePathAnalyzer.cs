using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// R8: fills <see cref="CqrsRequest.FailurePaths"/> and <see cref="AnalysisResult.ExceptionMappings"/>. Runs on the
/// shared parsed workspace after service-call resolution, so text and Roslyn modes agree. Design:
/// docs/design/failure-paths.md.
/// </summary>
internal static partial class FailurePathAnalyzer {
    private const int MaxServiceDepth = 3;

    /// <summary>Domain calls are followed from the handler or a service, then once more from the followed method (P5.3 §3).</summary>
    private const int MaxDomainDepth = 2;

    private sealed record ClassSite(CSharpScanner.ClassDecl Decl, SourceFile File, SourceMask Mask, List<CSharpScanner.ClassDecl> FileClasses);

    /// <summary>A non-validation pipeline behavior's raises and the requests it is limited to (P5.3 §1).</summary>
    private sealed record BehaviorRule(ClassSite Site, string? ProjectName, IReadOnlyList<FailureRaiseScanner.RaiseSite> Raises,
        string? Attribute, IReadOnlyList<string> Constraints);

    [GeneratedRegex(@"\.\s*(?<name>[A-Z]\w*)\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MemberCallRegex();

    [GeneratedRegex(@"(?<![\w.])(?:this\s*\.\s*)?(?<name>[A-Za-z_]\w*)\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LocalCallRegex();

    [GeneratedRegex(@"(?:\b(?:public|internal|protected|private)\s+)(?:(?:static|virtual|override|sealed|async|new|abstract|partial|extern|unsafe|readonly)\s+)*(?:[A-Za-z_][\w.]*(?:\s*<(?:[^<>;{}]|<(?:[^<>;{}]|<[^<>;{}]*>)*>)*>)?(?:\s*\[\s*\])*\??\s+)(?<name>[A-Z]\w*)\s*(?:<[^<>();]*>)?\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MethodDeclarationRegex();

    [GeneratedRegex(@"(?<![\w])Map(?:Get|Post|Put|Delete|Patch|Methods)?\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MapCallRegex();

    [GeneratedRegex(@"^\s*(?:[A-Za-z_]\w*\s*\.\s*)*(?<name>[A-Za-z_]\w*)\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MethodGroupRegex();

    /// <summary>An error status an endpoint returns itself (P5.3 §2).</summary>
    private sealed record EndpointStatus(string Via, ClassSite Site, EndpointStatusScanner.StatusSite Status);

    internal static void Analyze(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        AnalysisResult result, TypeHierarchy hierarchy) {
        FailureMappingScanner.Scan(parsedFiles, result);
        if (result.Requests.Count == 0) return;
        var classes = new Dictionary<string, List<ClassSite>>(StringComparer.Ordinal);
        // Raise sites use simple exception names. Keep the first declaration in scan order, just
        // as the old full-name suffix search did, even when several projects define the same name.
        var exceptions = new Dictionary<string, CSharpScanner.ClassDecl>(StringComparer.Ordinal);
        foreach (var (file, scan, mask) in parsedFiles)
            foreach (var decl in scan.Classes) {
                var fullName = decl.FullName;
                (classes.TryGetValue(fullName, out var list) ? list : classes[fullName] = []).Add(new ClassSite(decl, file, mask, scan.Classes));
                if (decl.Name.EndsWith("Exception", StringComparison.Ordinal)) exceptions.TryAdd(decl.Name, decl);
            }
        var handlersByFull = result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var edgesByFrom = result.ServiceCallEdges.GroupBy(e => e.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var domainMethods = IndexDomainMethods(parsedFiles, result, handlersByFull);
        var domainCalls = domainMethods.Count == 0 ? null : new DomainCallResolver(parsedFiles, hierarchy, RoslynSemanticContext.Peek(result));
        var reach = new ProjectReach(result.Projects);
        var resolver = new StatusResolver(result, hierarchy, exceptions, reach);
        var raises = new RaiseFinder(parsedFiles, result);
        var behaviors = BehaviorSites(result, classes).ToList();
        var validationFailures = ValidationBehaviorFailures(behaviors);
        var behaviorRules = BehaviorRules(behaviors, raises);
        var endpointStatuses = EndpointStatuses(result, classes);
        foreach (var request in result.Requests) {
            var paths = new List<FailurePathInfo>();
            var seen = new HashSet<(string, string, string, string?)>();
            var domainVisited = new HashSet<string>(StringComparer.Ordinal);
            void Add(string failure, string kind, string origin, string? via, SourceFile file, int index) {
                if (!seen.Add((failure, kind, origin, via))) return;
                paths.Add(new FailurePathInfo {
                    Failure = failure, Kind = kind, Origin = origin, Via = via,
                    Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, index),
                });
            }
            foreach (var validator in request.Validators) {
                var site = PickClass(classes, validator, null);
                if (site is null) continue;
                // What the validation pipeline behavior throws (eShop wraps failures in OrderingDomainException);
                // FluentValidation's ValidationException when no behavior throws.
                foreach (var (failure, raisedAs) in validationFailures)
                    Add(failure, raisedAs == "result" ? "result" : "validation", "validator", site.Decl.Name, site.File, site.Decl.NameIndex);
            }
            foreach (var handlerName in request.Handlers) {
                if (!handlersByFull.TryGetValue(handlerName, out var handlers)) continue;
                var site = PickClass(classes, handlerName, handlers[0].ProjectName);
                if (site is null) continue;
                var (bodyStart, bodyEnd) = Body(site);
                foreach (var raise in raises.Find(site.Decl, site.File, site.Mask, bodyStart, bodyEnd)) {
                    // Constructor guards (`?? throw new ArgumentNullException(nameof(repo))`) fail at DI resolution, not per request.
                    if (string.Equals(DeepSliceSyntax.FindEnclosingMember(site.File.Code, site.Mask, site.Decl, raise.Index), site.Decl.Name, StringComparison.Ordinal)) continue;
                    Add(raise.Failure, raise.Kind, "handler", null, site.File, raise.Index);
                }
                FollowServices(handlerName, bodyStart, bodyEnd, site.File, depth: 1, new HashSet<string>(StringComparer.Ordinal));
                FollowDomain(site, bodyStart, bodyEnd, depth: 1, domainVisited);
            }
            AddBehaviorFailures(request);
            foreach (var path in paths) resolver.Resolve(path, request);
            if (endpointStatuses.TryGetValue(request.FullName, out var statuses))
                foreach (var (via, site, status) in statuses) {
                    if (!seen.Add((status.Failure, "status", "endpoint", $"{via}#{status.StatusCode}"))) continue;
                    paths.Add(new FailurePathInfo {
                        Failure = status.Failure, Kind = "status", Origin = "endpoint", Via = via,
                        StatusCode = status.StatusCode, StatusSource = FailureStatusSources.Direct,
                        Location = SourceLocation.Create(site.File.Path, result.RootPath, site.File.Code, status.Index),
                    });
                }
            request.FailurePaths.AddRange(paths);

            void AddBehaviorFailures(CqrsRequest target) {
                if (behaviorRules.Count == 0 || PickClass(classes, target.FullName, target.ProjectName) is not { } requestSite) return;
                HashSet<string>? attributes = null, typeNames = null;
                foreach (var rule in behaviorRules) {
                    // A behavior in another solution of a multi-solution repo never runs for this request.
                    if (rule.ProjectName is not null && target.ProjectName is not null &&
                        !reach.Reaches(rule.ProjectName, target.ProjectName) && !reach.Reaches(target.ProjectName, rule.ProjectName)) continue;
                    if (rule.Attribute is { } attribute &&
                        !(attributes ??= PipelineBehaviorScope.DeclaredAttributes(requestSite.File.Code, requestSite.Mask, requestSite.Decl)).Contains(attribute)) continue;
                    if (rule.Constraints.Count > 0 && !rule.Constraints.All((typeNames ??= PipelineBehaviorScope.TypeNames(requestSite.Decl, hierarchy)).Contains)) continue;
                    foreach (var raise in rule.Raises) Add(raise.Failure, raise.Kind, "behavior", rule.Site.Decl.Name, rule.Site.File, raise.Index);
                }
            }

            void FollowServices(string fromClass, int spanStart, int spanEnd, SourceFile spanFile, int depth, HashSet<string> visited) {
                if (depth > MaxServiceDepth || !edgesByFrom.TryGetValue(fromClass, out var edges)) return;
                foreach (var edge in edges) {
                    if (!InSpan(edge.Location, spanFile, spanStart, spanEnd, result.RootPath) || !visited.Add($"{edge.To}::{edge.Method}")) continue;
                    var target = PickClass(classes, edge.To, edge.ProjectName);
                    if (target is null) continue;
                    var via = $"{target.Decl.Name}.{edge.Method}";
                    foreach (var (start, end) in MethodBodiesWithLocalCalls(target, edge.Method)) {
                        foreach (var raise in raises.Find(target.Decl, target.File, target.Mask, start, end))
                            Add(raise.Failure, raise.Kind, "service", via, target.File, raise.Index);
                        FollowServices(edge.To, start, end, target.File, depth + 1, visited);
                        FollowDomain(target, start, end, depth: 1, domainVisited);
                    }
                }
            }

            void FollowDomain(ClassSite from, int start, int end, int depth, HashSet<string> visited) {
                if (domainCalls is null || depth > MaxDomainDepth) return;
                var calls = new List<(string Name, int Dot, int NameIndex)>();
                try {
                    for (var m = MemberCallRegex().Match(from.File.Code, start, end - start); m.Success; m = m.NextMatch())
                        if (from.Mask.IsCode(m.Index)) calls.Add((m.Groups["name"].Value, m.Index, m.Groups["name"].Index));
                } catch (RegexMatchTimeoutException) { return; }
                foreach (var group in calls.GroupBy(c => c.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)) {
                    var name = group.Key;
                    if (!domainMethods.TryGetValue(name, out var owners)) continue;
                    // P6.3: follow the domain class the receiver's type says is called, and nothing when that is not known for certain.
                    var targets = new List<ClassSite>();
                    foreach (var (_, dot, nameIndex) in group) {
                        if (domainCalls.ReceiverTypeChain(from.Decl, from.FileClasses, from.File, from.Mask, dot, nameIndex) is not { } chain) continue;
                        foreach (var type in chain) {
                            var matches = owners.Where(o => string.Equals(o.Decl.FullName, type, StringComparison.Ordinal)).ToList();
                            if (matches.Count == 0) continue;
                            // The same full name declared in two projects is ambiguous; partial parts of one class are not.
                            if (matches.Select(o => o.File.ProjectName ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                                foreach (var match in matches) if (!targets.Contains(match)) targets.Add(match);
                            break;
                        }
                    }
                    foreach (var owner in targets) {
                        if (!visited.Add($"{owner.Decl.FullName}::{name}::{owner.File.Path}")) continue;
                        foreach (var (bodyStart, bodyEnd) in MethodBodiesWithLocalCalls(owner, name)) {
                            foreach (var raise in raises.Find(owner.Decl, owner.File, owner.Mask, bodyStart, bodyEnd))
                                Add(raise.Failure, raise.Kind, "domain", $"{owner.Decl.Name}.{name}", owner.File, raise.Index);
                            FollowDomain(owner, bodyStart, bodyEnd, depth + 1, visited);
                        }
                    }
                }
            }
        }
    }

    /// <summary>Request full name → the error statuses returned by the endpoints that dispatch it.</summary>
    private static Dictionary<string, List<EndpointStatus>> EndpointStatuses(AnalysisResult result, Dictionary<string, List<ClassSite>> classes) {
        var byRequest = new Dictionary<string, List<EndpointStatus>>(StringComparer.Ordinal);
        var targets = new List<(string Via, SourceLocation Location, IReadOnlyList<string> Requests)>();
        foreach (var endpoint in result.Endpoints)
            if (endpoint.Location is not null && endpoint.TargetRequestFullName is not null) targets.Add((endpoint.Name, endpoint.Location, [endpoint.TargetRequestFullName]));
        foreach (var entry in result.SystemEntrypoints)
            if (entry.Kind == SystemEntrypointKind.Http && entry.Location is not null && entry.TargetRequests.Count > 0) targets.Add((entry.Name, entry.Location, entry.TargetRequests));
        if (targets.Count == 0) return byRequest;
        var sitesByFile = classes.Values.SelectMany(v => v)
            .GroupBy(s => s.File.Path, StringComparer.Ordinal)
            .Select(g => (Relative: SourceLocation.Create(g.Key, result.RootPath, g.First().File.Code, 0)?.File, Sites: g.ToList()))
            .Where(g => g.Relative is not null)
            .GroupBy(g => g.Relative!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Sites, StringComparer.Ordinal);
        var byLine = new Dictionary<(string, int), List<EndpointStatus>>();
        foreach (var (via, location, requests) in targets) {
            if (!byLine.TryGetValue((location.File, location.Line), out var statuses))
                byLine[(location.File, location.Line)] = statuses = sitesByFile.TryGetValue(location.File, out var sites) ? ScanEndpoint(via, location.Line, sites) : [];
            foreach (var request in requests) {
                var list = byRequest.TryGetValue(request, out var existing) ? existing : byRequest[request] = new List<EndpointStatus>();
                foreach (var status in statuses) if (!list.Contains(status)) list.Add(status);
            }
        }
        return byRequest;
    }

    private static List<EndpointStatus> ScanEndpoint(string via, int line, List<ClassSite> sites) {
        var file = sites[0].File;
        var code = file.Code;
        var lineStart = 0;
        for (var current = 1; current < line && lineStart >= 0; current++) lineStart = code.IndexOf('\n', lineStart) is var nl && nl >= 0 ? nl + 1 : -1;
        if (lineStart < 0) return [];
        var lineEnd = code.IndexOf('\n', lineStart) is var end && end >= 0 ? end : code.Length;
        var site = sites.Where(s => s.Decl.DeclarationIndex <= lineEnd && s.Decl.BodySpan.End >= lineStart).MaxBy(s => s.Decl.DeclarationIndex);
        if (site is null) return [];
        var isController = site.Decl.Name.EndsWith("Controller", StringComparison.Ordinal) ||
                           site.Decl.BaseRawNames.Any(b => b is "Controller" or "ControllerBase" || b.EndsWith("Controller", StringComparison.Ordinal));
        var handleBodies = MethodBodies(site, "HandleAsync").Concat(MethodBodies(site, "ExecuteAsync")).ToList();
        var statuses = new List<EndpointStatus>();
        foreach (var (start, stop) in EndpointSpans(via, site, sites, lineStart, lineEnd, handleBodies))
            foreach (var status in EndpointStatusScanner.Scan(code, site.Mask, start, stop, isController, isFastEndpoint: handleBodies.Count > 0))
                statuses.Add(new EndpointStatus(via, site, status));
        return statuses;
    }

    /// <summary>
    /// The endpoint's own code: an inline lambda or method group on its <c>Map*</c> line, the method declared on its line, or a
    /// FastEndpoints class's <c>HandleAsync</c>/<c>ExecuteAsync</c> when the line is the class or its <c>Configure()</c>.
    /// </summary>
    private static List<(int Start, int End)> EndpointSpans(string via, ClassSite site, List<ClassSite> sites, int lineStart, int lineEnd,
        List<(int Start, int End)> handleBodies) {
        var code = site.File.Code;
        var mask = site.Mask;
        try {
            for (var m = MapCallRegex().Match(code, lineStart, lineEnd - lineStart); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index)) continue;
                var open = m.Index + m.Length - 1;
                var close = DeepSliceSyntax.FindMatchingParen(code, mask, open);
                if (close < 0) continue;
                var lastStart = LastTopLevelArgumentStart(code, mask, open, close);
                var last = mask.CodeOnly(lastStart, close - lastStart);
                if (last.Contains("=>", StringComparison.Ordinal)) return [(lastStart, close)];
                if (MethodGroupRegex().Match(last) is { Success: true } group)
                    return sites.Select(s => MethodBodies(s, group.Groups["name"].Value)).FirstOrDefault(b => b.Any())?.ToList() ?? [];
            }
            // The method declared on the endpoint's line (minimal-API handler methods, controller actions).
            var method = via[(via.LastIndexOf('.') + 1)..];
            // A FastEndpoints endpoint is named after its class: its (primary) constructor is not the endpoint's code.
            if (string.Equals(method, site.Decl.Name, StringComparison.Ordinal)) return handleBodies;
            // The line may be the first attribute of the declaration (`[HttpPut("{id}")]`): look up to the body.
            var headerEnd = HeaderEnd(code, mask, lineStart, Body(site).End);
            for (var m = LocalCallRegex().Match(code, lineStart, Math.Max(lineEnd, headerEnd) - lineStart); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index) || !string.Equals(m.Groups["name"].Value, method, StringComparison.Ordinal)) continue;
                var close = DeepSliceSyntax.FindMatchingParen(code, mask, m.Index + m.Length - 1);
                if (close < 0) continue;
                var (_, bodyEnd) = Body(site);
                return [(close + 1, DeepSliceSyntax.FindMethodEnd(code, mask, close + 1, bodyEnd))];
            }
        } catch (RegexMatchTimeoutException) { return []; }
        // FastEndpoints: the route is set in Configure() or the location is the class itself.
        return handleBodies;
    }

    /// <summary>The first <c>{</c>, <c>;</c> or <c>=&gt;</c> in code at or after <paramref name="start"/>.</summary>
    private static int HeaderEnd(string code, SourceMask mask, int start, int limit) {
        for (var i = start; i < limit; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] is '{' or ';' || (code[i] == '=' && i + 1 < limit && code[i + 1] == '>')) return i;
        }
        return limit;
    }

    private static int LastTopLevelArgumentStart(string code, SourceMask mask, int open, int close) {
        var depth = 0;
        var start = open + 1;
        for (var i = open + 1; i < close; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(' or '[' or '{': depth++; break;
                case ')' or ']' or '}': depth--; break;
                case ',' when depth == 0: start = i + 1; break;
            }
        }
        return start;
    }

    private static ClassSite? PickClass(Dictionary<string, List<ClassSite>> classes, string fullName, string? projectName) {
        if (!classes.TryGetValue(fullName, out var sites)) return null;
        return sites.FirstOrDefault(s => string.Equals(s.File.ProjectName, projectName, StringComparison.OrdinalIgnoreCase)) ?? sites[0];
    }

    private static (int Start, int End) Body(ClassSite site) =>
        (site.Decl.BodySpan.Start, Math.Min(site.File.Code.Length, site.Decl.BodySpan.End));

    private static bool InSpan(SourceLocation? location, SourceFile file, int start, int end, string rootPath) {
        if (location is null) return false;
        var startLoc = SourceLocation.Create(file.Path, rootPath, file.Code, start);
        var endLoc = SourceLocation.Create(file.Path, rootPath, file.Code, Math.Max(start, end - 1));
        return startLoc is not null && endLoc is not null && string.Equals(startLoc.File, location.File, StringComparison.Ordinal) &&
               location.Line >= startLoc.Line && location.Line <= endLoc.Line;
    }

    /// <summary>Bodies of the methods named <paramref name="method"/> declared directly in the class (overloads included).</summary>
    private static IEnumerable<(int Start, int End)> MethodBodies(ClassSite site, string method) {
        var (start, end) = Body(site);
        var code = site.File.Code;
        var bodies = new List<(int, int)>();
        try {
            for (var m = MethodDeclarationRegex().Match(code, start, end - start); m.Success; m = m.NextMatch()) {
                if (!site.Mask.IsCode(m.Index) || !string.Equals(m.Groups["name"].Value, method, StringComparison.Ordinal)) continue;
                var openParen = m.Index + m.Length - 1;
                var closeParen = DeepSliceSyntax.FindMatchingParen(code, site.Mask, openParen);
                if (closeParen < 0) continue;
                bodies.Add((closeParen + 1, DeepSliceSyntax.FindMethodEnd(code, site.Mask, closeParen + 1, end)));
            }
        } catch (RegexMatchTimeoutException) { }
        return bodies;
    }

    /// <summary>
    /// The method's bodies plus the bodies of same-class methods they call (<c>StatusChangeException(...)</c>), two levels
    /// deep, so a throw moved into a private helper is still found.
    /// </summary>
    private static List<(int Start, int End)> MethodBodiesWithLocalCalls(ClassSite site, string method) {
        var bodies = new List<(int Start, int End)>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { method };
        var frontier = MethodBodies(site, method).ToList();
        for (var depth = 0; depth <= 2 && frontier.Count > 0; depth++) {
            bodies.AddRange(frontier);
            var next = new List<(int Start, int End)>();
            foreach (var (start, end) in frontier) {
                try {
                    for (var m = LocalCallRegex().Match(site.File.Code, start, end - start); m.Success; m = m.NextMatch()) {
                        var name = m.Groups["name"].Value;
                        if (!site.Mask.IsCode(m.Index) || !visited.Add(name)) continue;
                        next.AddRange(MethodBodies(site, name));
                    }
                } catch (RegexMatchTimeoutException) { }
            }
            frontier = next;
        }
        return bodies;
    }

    /// <summary>Exceptions a validation pipeline behavior throws; FluentValidation's <c>ValidationException</c> when none does.</summary>
    private static List<(string Failure, string Kind)> ValidationBehaviorFailures(List<(BehaviorInfo Behavior, ClassSite Site)> behaviors) {
        var failures = new List<(string Failure, string Kind)>();
        foreach (var (behavior, site) in behaviors) {
            if (!behavior.Name.Contains("Validat", StringComparison.Ordinal)) continue;
            var (start, end) = Body(site);
            // A thrown exception (MediatR templates, eShop) or a returned failure result (ErrorOr's Error.Validation).
            foreach (var raise in FailureRaiseScanner.Scan(site.File.Code, site.Mask, start, end))
                if (!raise.Failure.StartsWith("Argument", StringComparison.Ordinal) && !failures.Contains((raise.Failure, raise.Kind)))
                    failures.Add((raise.Failure, raise.Kind));
        }
        if (failures.Count == 0) failures.Add(("ValidationException", "exception"));
        return failures;
    }

    private static IEnumerable<(BehaviorInfo Behavior, ClassSite Site)> BehaviorSites(AnalysisResult result, Dictionary<string, List<ClassSite>> classes) {
        if (result.Behaviors.Count == 0) yield break;
        var names = result.Behaviors.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var sites = new Dictionary<(string File, string Name), ClassSite>();
        foreach (var site in classes.Values.SelectMany(v => v))
            if (names.Contains(site.Decl.Name) && SourceLocation.FromLine(site.File.Path, result.RootPath, 1, 1) is { } at)
                sites.TryAdd((at.File, site.Decl.Name), site);
        var seen = new HashSet<ClassSite>();
        foreach (var behavior in result.Behaviors)
            if (behavior.Location is { } at && sites.TryGetValue((at.File, behavior.Name), out var site) && seen.Add(site))
                yield return (behavior, site);
    }

    /// <summary>
    /// Raises of each non-validation behavior (authorization, ...) and its scope. Constructor guards and argument checks on
    /// <c>next</c>/<c>request</c> are not per-request failures; a rethrow (<c>throw;</c>) is not a raise.
    /// </summary>
    private static List<BehaviorRule> BehaviorRules(List<(BehaviorInfo Behavior, ClassSite Site)> behaviors, RaiseFinder raiseFinder) {
        var rules = new List<BehaviorRule>();
        foreach (var (behavior, site) in behaviors) {
            if (behavior.Name.Contains("Validat", StringComparison.Ordinal)) continue;
            var (start, end) = Body(site);
            var raises = raiseFinder.Find(site.Decl, site.File, site.Mask, start, end)
                .Where(r => !r.Failure.StartsWith("Argument", StringComparison.Ordinal) &&
                            !string.Equals(DeepSliceSyntax.FindEnclosingMember(site.File.Code, site.Mask, site.Decl, r.Index), site.Decl.Name, StringComparison.Ordinal))
                .ToList();
            if (raises.Count == 0) continue;
            rules.Add(new BehaviorRule(site, behavior.ProjectName ?? site.File.ProjectName, raises,
                PipelineBehaviorScope.GatingAttribute(site.File.Code, site.Mask, start, end),
                PipelineBehaviorScope.RequestConstraints(site.File.Code, site.Mask, site.Decl)));
        }
        return rules;
    }

    /// <summary>Method name → the domain classes that declare it (Domain-layer projects, excluding handlers).</summary>
    private static Dictionary<string, List<ClassSite>> IndexDomainMethods(
        IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result,
        Dictionary<string, List<HandlerInfo>> handlersByFull) {
        var domainProjects = result.Projects.Where(p => string.Equals(p.Layer, "Domain", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<string, List<ClassSite>>(StringComparer.Ordinal);
        if (domainProjects.Count == 0) return index;
        foreach (var (file, scan, mask) in parsedFiles) {
            if (file.ProjectName is null || !domainProjects.Contains(file.ProjectName)) continue;
            foreach (var decl in scan.Classes) {
                if (handlersByFull.ContainsKey(decl.FullName)) continue;
                var site = new ClassSite(decl, file, mask, scan.Classes);
                var (start, end) = Body(site);
                var names = new HashSet<string>(StringComparer.Ordinal);
                try {
                    for (var m = MethodDeclarationRegex().Match(file.Code, start, end - start); m.Success; m = m.NextMatch())
                        if (mask.IsCode(m.Index) && ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) names.Add(m.Groups["name"].Value);
                } catch (RegexMatchTimeoutException) { }
                foreach (var name in names)
                    (index.TryGetValue(name, out var list) ? list : index[name] = new List<ClassSite>()).Add(site);
            }
        }
        return index;
    }

    /// <summary>Decides the HTTP status of a failure path: source mapping first, then library convention, else unmapped.</summary>
    private sealed class StatusResolver(AnalysisResult result, TypeHierarchy hierarchy,
        Dictionary<string, CSharpScanner.ClassDecl> exceptions, ProjectReach reach) {
        private readonly Dictionary<string, List<ExceptionMappingInfo>> _mappings = result.ExceptionMappings
            .GroupBy(m => m.Failure, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _ancestry = new(StringComparer.Ordinal);

        internal void Resolve(FailurePathInfo path, CqrsRequest request) {
            var keys = path.Kind == "result" ? [path.Failure] : ExceptionAncestry(path.Failure);
            foreach (var key in keys) {
                if (!_mappings.TryGetValue(key, out var candidates)) continue;
                var reachable = candidates.Where(c => reach.Reaches(c.ProjectName, request.ProjectName)).ToList();
                var chosen = reachable.Count > 0 ? reachable : candidates;
                var codes = chosen.Select(c => c.StatusCode).Distinct().ToList();
                path.StatusSource = FailureStatusSources.Mapped;
                if (codes.Count == 1) { path.StatusCode = codes[0]; path.MappingLocation = chosen[0].Location; }
                return;
            }
            foreach (var key in keys) {
                if (FailureStatusConventions.Convention(key) is not { } convention) continue;
                path.StatusCode = convention; path.StatusSource = FailureStatusSources.Convention;
                return;
            }
            path.StatusSource = FailureStatusSources.Unmapped;
            path.StatusCode = path.Kind == "result" ? null : 500;
        }

        /// <summary>The exception and its base classes declared in source, nearest first.</summary>
        private List<string> ExceptionAncestry(string exception) {
            if (_ancestry.TryGetValue(exception, out var cached)) return cached;
            var chain = new List<string> { exception };
            exceptions.TryGetValue(exception, out var current);
            for (var depth = 0; current is not null && depth < 8; depth++) {
                var baseName = CSharpScanner.SplitTopLevel(current.BaseList).FirstOrDefault();
                if (baseName is null) break;
                var (name, args) = CSharpScanner.ParseTypeReference(baseName);
                var simple = CSharpScanner.SimpleName(name);
                if (!simple.EndsWith("Exception", StringComparison.Ordinal) || simple == "Exception" || chain.Contains(simple)) break;
                chain.Add(simple);
                current = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
            }
            return _ancestry[exception] = chain;
        }
    }
}
