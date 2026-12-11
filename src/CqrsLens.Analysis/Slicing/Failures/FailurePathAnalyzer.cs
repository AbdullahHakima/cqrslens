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

    private sealed record ClassSite(CSharpScanner.ClassDecl Decl, SourceFile File, SourceMask Mask);

    /// <summary>A non-validation pipeline behavior's raises and the requests it is limited to (P5.3 §1).</summary>
    private sealed record BehaviorRule(ClassSite Site, string? ProjectName, IReadOnlyList<FailureRaiseScanner.RaiseSite> Raises,
        string? Attribute, IReadOnlyList<string> Constraints);

    [GeneratedRegex(@"\.\s*(?<name>[A-Z]\w*)\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MemberCallRegex();

    [GeneratedRegex(@"(?<![\w.])(?:this\s*\.\s*)?(?<name>[A-Za-z_]\w*)\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LocalCallRegex();

    [GeneratedRegex(@"(?:\b(?:public|internal|protected|private)\s+)(?:(?:static|virtual|override|sealed|async|new|abstract|partial|extern|unsafe|readonly)\s+)*(?:[A-Za-z_][\w.]*(?:\s*<(?:[^<>;{}]|<[^<>;{}]*>)*>)?(?:\s*\[\s*\])*\??\s+)(?<name>[A-Z]\w*)\s*(?:<[^<>();]*>)?\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MethodDeclarationRegex();

    internal static void Analyze(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        AnalysisResult result, TypeHierarchy hierarchy) {
        FailureMappingScanner.Scan(parsedFiles, result);
        if (result.Requests.Count == 0) return;
        var classes = new Dictionary<string, List<ClassSite>>(StringComparer.Ordinal);
        foreach (var (file, scan, mask) in parsedFiles)
            foreach (var decl in scan.Classes)
                (classes.TryGetValue(decl.FullName, out var list) ? list : classes[decl.FullName] = new List<ClassSite>()).Add(new ClassSite(decl, file, mask));
        var handlersByFull = result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var edgesByFrom = result.ServiceCallEdges.GroupBy(e => e.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var domainMethods = IndexDomainMethods(parsedFiles, result, handlersByFull);
        var resolver = new StatusResolver(result, hierarchy, classes);
        var raises = new RaiseFinder(parsedFiles, result);
        var validationFailures = ValidationBehaviorFailures(result, classes);
        var behaviorRules = BehaviorRules(result, classes, raises);
        var reach = new ProjectReach(result.Projects);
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
                if (domainMethods.Count == 0 || depth > MaxDomainDepth) return;
                var called = new HashSet<string>(StringComparer.Ordinal);
                try {
                    for (var m = MemberCallRegex().Match(from.File.Code, start, end - start); m.Success; m = m.NextMatch())
                        if (from.Mask.IsCode(m.Index)) called.Add(m.Groups["name"].Value);
                } catch (RegexMatchTimeoutException) { return; }
                foreach (var name in called.Order(StringComparer.Ordinal)) {
                    // Fail-closed: follow only a method name that exactly one domain class declares.
                    if (!domainMethods.TryGetValue(name, out var owners) || owners.Count != 1) continue;
                    var owner = owners[0];
                    if (!visited.Add($"{owner.Decl.FullName}::{name}")) continue;
                    foreach (var (bodyStart, bodyEnd) in MethodBodiesWithLocalCalls(owner, name)) {
                        foreach (var raise in raises.Find(owner.Decl, owner.File, owner.Mask, bodyStart, bodyEnd))
                            Add(raise.Failure, raise.Kind, "domain", $"{owner.Decl.Name}.{name}", owner.File, raise.Index);
                        FollowDomain(owner, bodyStart, bodyEnd, depth + 1, visited);
                    }
                }
            }
        }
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
    private static List<(string Failure, string Kind)> ValidationBehaviorFailures(AnalysisResult result, Dictionary<string, List<ClassSite>> classes) {
        var failures = new List<(string Failure, string Kind)>();
        foreach (var (behavior, site) in BehaviorSites(result, classes)) {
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
        var sitesByFileAndName = classes.Values.SelectMany(v => v)
            .GroupBy(s => (s.File.Path, s.Decl.Name)).ToDictionary(g => g.Key, g => g.First());
        var seen = new HashSet<ClassSite>();
        foreach (var behavior in result.Behaviors) {
            if (behavior.Location is null) continue;
            var site = sitesByFileAndName.FirstOrDefault(kv => kv.Key.Name == behavior.Name &&
                SourceLocation.Create(kv.Key.Path, result.RootPath, kv.Value.File.Code, 0)?.File == behavior.Location.File).Value;
            if (site is not null && seen.Add(site)) yield return (behavior, site);
        }
    }

    /// <summary>
    /// Raises of each non-validation behavior (authorization, ...) and its scope. Constructor guards and argument checks on
    /// <c>next</c>/<c>request</c> are not per-request failures; a rethrow (<c>throw;</c>) is not a raise.
    /// </summary>
    private static List<BehaviorRule> BehaviorRules(AnalysisResult result, Dictionary<string, List<ClassSite>> classes, RaiseFinder raiseFinder) {
        var rules = new List<BehaviorRule>();
        foreach (var (behavior, site) in BehaviorSites(result, classes)) {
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
                var site = new ClassSite(decl, file, mask);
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
    private sealed class StatusResolver(AnalysisResult result, TypeHierarchy hierarchy, Dictionary<string, List<ClassSite>> classes) {
        private readonly Dictionary<string, List<ExceptionMappingInfo>> _mappings = result.ExceptionMappings
            .GroupBy(m => m.Failure, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        private readonly ProjectReach _reach = new(result.Projects);

        internal void Resolve(FailurePathInfo path, CqrsRequest request) {
            var keys = path.Kind == "result" ? [path.Failure] : ExceptionAncestry(path.Failure);
            foreach (var key in keys) {
                if (!_mappings.TryGetValue(key, out var candidates)) continue;
                var reachable = candidates.Where(c => _reach.Reaches(c.ProjectName, request.ProjectName)).ToList();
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
            var chain = new List<string> { exception };
            if (!classes.Keys.Any(k => k.EndsWith("." + exception, StringComparison.Ordinal) || k == exception)) return chain;
            var current = classes.FirstOrDefault(kv => kv.Key.EndsWith("." + exception, StringComparison.Ordinal) || kv.Key == exception).Value?[0].Decl;
            for (var depth = 0; current is not null && depth < 8; depth++) {
                var baseName = CSharpScanner.SplitTopLevel(current.BaseList).FirstOrDefault();
                if (baseName is null) break;
                var (name, args) = CSharpScanner.ParseTypeReference(baseName);
                var simple = CSharpScanner.SimpleName(name);
                if (!simple.EndsWith("Exception", StringComparison.Ordinal) || simple == "Exception" || chain.Contains(simple)) break;
                chain.Add(simple);
                current = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
            }
            return chain;
        }
    }
}
