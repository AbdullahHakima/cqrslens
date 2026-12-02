namespace CqrsLens;

/// <summary>Traces bidirectional dependency impact across projects, CQRS slices, DI registrations, service call edges, DbContexts, entities, and static test references.</summary>
public static class ChangeImpactAnalyzer {
    private static readonly string[] ValidTargetKinds =
        ["project", "entity", "dbcontext", "datastore", "service", "notification", "handler", "request", "entrypoint", "event"];

    private sealed record ImpactNode(string Id, string Kind, string Name, string FullName, string? ProjectName, SourceLocation? Location) {
        internal string DisplayPathLabel => $"{Kind}:{FullName}";
        internal ChangeImpactTarget ToTarget() => new(Name, Kind, FullName, ProjectName, Location);
    }

    private sealed record ImpactEdge(ImpactNode Source, ImpactNode Target, string Reason);
    public static ChangeImpactReport Analyze(AnalysisResult result, string target, string? targetKind = null, int maxDepth = 5) {
        ArgumentNullException.ThrowIfNull(result); ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var clampedDepth = Math.Clamp(maxDepth, 1, 10);
        var query = target.Trim();
        var normalizedKind = NormalizeTargetKind(targetKind);
        var blindSpots = CollectBlindSpots(result);
        var allTestRefs = TestProjectDiscovery.FindAllTestReferences(result);
        var graph = ImpactGraph.Build(result);
        var matches = graph.FindTargets(query, normalizedKind);
        if (matches.Count == 0) return new("not_found", "partial", clampedDepth, null, [], [], [], [], [], blindSpots);
        if (matches.Count > 1)
            return new("ambiguous", "partial", clampedDepth, null,
                matches.Select(n => n.ToTarget()).OrderBy(t => t.Kind, StringComparer.Ordinal).ThenBy(t => t.FullName ?? t.Name, StringComparer.Ordinal).ToArray(),
                [], [], [], [], blindSpots);
        var rootNode = matches[0];
        var impacted = Traverse(graph, rootNode, clampedDepth);
        var impactedRequests = CollectImpactedRequests(result, rootNode, impacted);
        var impactedTargetNames = CollectTestTargetNames(result, rootNode, impacted, impactedRequests);
        var matchedTestRefs = allTestRefs.Where(tr => MatchesAnyTarget(tr.TargetFullName, impactedTargetNames)).ToList();
        var universalTargets = new List<(string TargetName, string? ProjectName)>();
        void MaybeAddUni(string kind, string name, string fullName, string? proj) { if (kind is "entrypoint" or "service") universalTargets.Add((kind == "entrypoint" ? name : fullName, proj)); }
        if (rootNode.Kind is "entrypoint" or "service" or "event") universalTargets.Add((rootNode.Kind == "entrypoint" ? rootNode.Name : rootNode.FullName, rootNode.ProjectName));
        foreach (var item in impacted) MaybeAddUni(item.Kind, item.Name, item.FullName, item.ProjectName);
        if (universalTargets.Count > 0) {
            var seenRefs = new HashSet<TestMethodReference>(matchedTestRefs);
            foreach (var (targetName, projName) in universalTargets.Distinct())
                if (!string.IsNullOrWhiteSpace(targetName))
                    foreach (var tr in TestProjectDiscovery.FindTestReferencesForTarget(result, targetName, projName))
                        if (seenRefs.Add(tr)) matchedTestRefs.Add(tr);
        }
        var existingTestRefs = matchedTestRefs
            .OrderBy(tr => tr.ProjectName, StringComparer.Ordinal).ThenBy(tr => tr.File, StringComparer.Ordinal).ThenBy(tr => tr.Line)
            .ThenBy(tr => tr.ClassName, StringComparer.Ordinal).ThenBy(tr => tr.MethodName, StringComparer.Ordinal)
            .ThenBy(tr => tr.TargetFullName, StringComparer.Ordinal).ThenBy(tr => tr.TargetKind, StringComparer.Ordinal).ThenBy(tr => tr.ReferenceKind, StringComparer.Ordinal)
            .ToArray();
        return new("analyzed", blindSpots.Length > 0 ? "partial" : "high", clampedDepth, rootNode.ToTarget(), [rootNode.ToTarget()],
            impacted, CollectAffectedProjects(rootNode, impacted), existingTestRefs, CollectUncoveredHotspots(impactedRequests, allTestRefs), blindSpots);
    }
    private static string? NormalizeTargetKind(string? targetKind) {
        if (string.IsNullOrWhiteSpace(targetKind)) return null;
        var norm = targetKind.Trim().ToLowerInvariant();
        if (!ValidTargetKinds.Contains(norm, StringComparer.Ordinal))
            throw new ArgumentException($"Unsupported targetKind '{targetKind}'. Expected one of: {string.Join(", ", ValidTargetKinds)}.", nameof(targetKind));
        return norm;
    }
    private static List<ChangeImpactItem> Traverse(ImpactGraph graph, ImpactNode root, int maxDepth) {
        var discovered = new Dictionary<string, ChangeImpactItem>(StringComparer.Ordinal);
        Queue<(ImpactNode Node, int Depth, List<string> Path)> revQ = new(), fwdQ = new();
        HashSet<string> revVisited = new(StringComparer.Ordinal) { root.Id }, fwdVisited = new(StringComparer.Ordinal) { root.Id };
        revQ.Enqueue((root, 0, [root.DisplayPathLabel]));
        fwdQ.Enqueue((root, 0, [root.DisplayPathLabel]));
        if (root.Kind == "project") {
            foreach (var owned in graph.GetProjectOwnedNodes(root)) {
                if (!revVisited.Add(owned.Id)) continue;
                fwdVisited.Add(owned.Id);
                var path = new List<string> { root.DisplayPathLabel, owned.DisplayPathLabel };
                discovered.TryAdd(owned.Id, new(owned.Kind, owned.Name, owned.FullName, owned.ProjectName, "downstream", 1, "declared in target project", path, owned.Location));
                if (maxDepth > 1) { revQ.Enqueue((owned, 1, path)); fwdQ.Enqueue((owned, 1, path)); }
            }
        }
        void Walk(Queue<(ImpactNode Node, int Depth, List<string> Path)> q, HashSet<string> vis, bool reverse) {
            while (q.TryDequeue(out var cur)) {
                if (cur.Depth >= maxDepth) continue;
                foreach (var edge in reverse ? graph.GetIncoming(cur.Node) : graph.GetOutgoing(cur.Node)) {
                    var next = reverse ? edge.Source : edge.Target;
                    if (!vis.Add(next.Id)) continue;
                    var nextDepth = cur.Depth + 1;
                    var nextPath = new List<string>(cur.Path.Count + 1);
                    if (reverse) { nextPath.Add(next.DisplayPathLabel); nextPath.AddRange(cur.Path); }
                    else { nextPath.AddRange(cur.Path); nextPath.Add(next.DisplayPathLabel); }
                    if (!discovered.TryGetValue(next.Id, out var ex) || nextDepth < ex.Depth)
                        discovered[next.Id] = new(next.Kind, next.Name, next.FullName, next.ProjectName, reverse ? "upstream" : "downstream", nextDepth, edge.Reason, nextPath, next.Location);
                    q.Enqueue((next, nextDepth, nextPath));
                }
            }
        }
        Walk(revQ, revVisited, true);
        Walk(fwdQ, fwdVisited, false);
        return discovered.Values.OrderBy(i => i.Depth).ThenBy(i => i.Direction, StringComparer.Ordinal).ThenBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.FullName, StringComparer.Ordinal).ToList();
    }
    private static List<CqrsRequest> CollectImpactedRequests(AnalysisResult result, ImpactNode root, IReadOnlyList<ChangeImpactItem> impacted) {
        var names = new HashSet<string>(impacted.Where(i => i.Kind == "request").Select(i => i.FullName), StringComparer.Ordinal);
        if (root.Kind == "request") names.Add(root.FullName);
        return result.Requests.Where(r => names.Contains(r.FullName)).OrderBy(r => r.FullName, StringComparer.Ordinal).ToList();
    }
    private static HashSet<string> CollectTestTargetNames(AnalysisResult result, ImpactNode root, IReadOnlyList<ChangeImpactItem> impacted, IReadOnlyList<CqrsRequest> impactedRequests)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void AddNode(string kind, string full) { if (kind is "request" or "handler" or "notificationHandler" or "validator" or "service" or "dbcontext" or "notification") names.Add(full); }
        AddNode(root.Kind, root.FullName);
        foreach (var i in impacted) AddNode(i.Kind, i.FullName);
        foreach (var req in impactedRequests) { names.Add(req.FullName); foreach (var x in req.Handlers.Concat(req.Validators)) names.Add(x); }
        if (root.Kind == "project") {
            foreach (var r in result.Requests.Where(r => string.Equals(r.ProjectName, root.Name, StringComparison.OrdinalIgnoreCase))) names.Add(r.FullName);
            foreach (var h in result.Handlers.Where(h => string.Equals(h.ProjectName, root.Name, StringComparison.OrdinalIgnoreCase))) names.Add(h.FullName);
            foreach (var v in result.Validators.Where(v => string.Equals(v.ProjectName, root.Name, StringComparison.OrdinalIgnoreCase))) names.Add(v.FullName);
        }
        return names;
    }
    private static bool MatchesAnyTarget(string testTargetFull, HashSet<string> targetNames) => targetNames.Contains(testTargetFull) ||
           (!testTargetFull.Contains('.', StringComparison.Ordinal) && targetNames.Any(n => string.Equals(CSharpSyntax.SimpleName(n), testTargetFull, StringComparison.Ordinal)));
    private static string[] CollectUncoveredHotspots(IReadOnlyList<CqrsRequest> impactedRequests, IReadOnlyList<TestMethodReference> allTestRefs) {
        var hotspots = new List<string>();
        foreach (var req in impactedRequests) {
            var targets = new HashSet<string>(req.Handlers.Concat(req.Validators), StringComparer.Ordinal) { req.FullName };
            if (!allTestRefs.Any(tr => MatchesAnyTarget(tr.TargetFullName, targets)))
                hotspots.Add($"Untested request: {req.FullName} (0 static test references)");
            if (string.Equals(req.Kind, "Command", StringComparison.Ordinal) && req.Validators.Count == 0)
                hotspots.Add($"Unvalidated command: {req.FullName} (Command has no linked validator)");
        }
        return hotspots.Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToArray();
    }
    private static string[] CollectAffectedProjects(ImpactNode root, IReadOnlyList<ChangeImpactItem> impacted) {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddProj(string kind, string name, string? proj) { if (kind == "project") projects.Add(name); else if (!string.IsNullOrWhiteSpace(proj)) projects.Add(proj); }
        AddProj(root.Kind, root.Name, root.ProjectName);
        foreach (var i in impacted) AddProj(i.Kind, i.Name, i.ProjectName);
        return projects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ThenBy(p => p, StringComparer.Ordinal).ToArray();
    }
    private static ChangeImpactBlindSpot[] CollectBlindSpots(AnalysisResult result) {
        var spots = new List<ChangeImpactBlindSpot>();
        var seen = new HashSet<(string Code, string Message)>(BlindSpotKeyComparer.Instance);
        void AddSpot(ChangeImpactBlindSpot s) { if (seen.Add((s.Code, s.Message))) spots.Add(s); }
        if (result.HasSourceFilters) AddSpot(new("SourceFiltersActive", "Scan ran with include/exclude source filters; callers or dependencies in excluded files may be missing."));
        if (!result.CanRunStrictChecks)
            AddSpot(new("IncompleteScan", $"Scan recorded error/incomplete diagnostics ({string.Join(", ", result.Diagnostics.Select(d => d.Code).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal))}); dependency edges may be incomplete."));
        var testProjNames = ArchitectureChecker.CollectTestProjects(result);
        foreach (var u in result.UnresolvedDispatches.OrderBy(u => u.Location?.File, StringComparer.Ordinal).ThenBy(u => u.Location?.Line).ThenBy(u => u.Method, StringComparer.Ordinal).ThenBy(u => u.ReceiverName, StringComparer.Ordinal))
            if (!u.IsTestProject && (string.IsNullOrWhiteSpace(u.ProjectName) || !testProjNames.Contains(u.ProjectName)))
                AddSpot(new("UnresolvedDispatch", $"Unresolved {u.Method} dispatch on `{(string.IsNullOrWhiteSpace(u.ReceiverName) ? "unknown receiver" : u.ReceiverName)}` cannot be traced statically.", u.ProjectName, u.Location));
        foreach (var p in result.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) {
            var loc = SourceLocation.FromLine(p.FilePath, result.RootPath, 1, 1);
            foreach (var c in p.ConditionalReferences)
                AddSpot(new("ConditionalProjectReference", $"Project {p.Name} has a conditional reference to {c.ResolvedProjectName ?? c.Include} (Condition: {c.Condition}).", p.Name, loc));
        }
        return spots.ToArray();
    }

    private sealed class BlindSpotKeyComparer : IEqualityComparer<(string Code, string Message)> {
        internal static readonly BlindSpotKeyComparer Instance = new();
        public bool Equals((string Code, string Message) x, (string Code, string Message) y)
            => string.Equals(x.Code, y.Code, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Message, y.Message, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Code, string Message) o)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(o.Code), StringComparer.OrdinalIgnoreCase.GetHashCode(o.Message));
    }

    private sealed class KindIndex {
        public readonly Dictionary<string, ImpactNode> ByFull = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<ImpactNode>> BySimple = new(StringComparer.Ordinal);
        public ImpactNode? Resolve(string name) => ByFull.TryGetValue(name, out var ex) ? ex : BySimple.TryGetValue(CSharpScanner.SimpleName(name), out var list) && list.Count == 1 ? list[0] : null;
    }

    private sealed class ImpactGraph {
        private readonly Dictionary<string, ImpactNode> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<ImpactEdge>> _out = new(StringComparer.Ordinal), _in = new(StringComparer.Ordinal);
        private readonly HashSet<(string FromId, string ToId, string Reason)> _seenEdges = new();
        private readonly Dictionary<string, ImpactNode> _projectsByKey = new(StringComparer.OrdinalIgnoreCase), _storesByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<ImpactNode>> _projectsByName = new(StringComparer.OrdinalIgnoreCase), _entrypointAliases = new(StringComparer.OrdinalIgnoreCase), _ownedByProject = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<SystemEntrypointInfo, ImpactNode> _epNodes = new();
        private readonly KindIndex _requests = new(), _handlers = new(), _notifHandlers = new(), _validators = new(), _notifs = new(), _dbContexts = new(), _entities = new(), _services = new(), _events = new();
        internal static ImpactGraph Build(AnalysisResult result) { var g = new ImpactGraph(); g.Populate(result); return g; }
        internal IReadOnlyList<ImpactNode> FindTargets(string query, string? targetKind) {
            var candidates = _nodes.Values.Where(n => targetKind is null
                ? n.Kind is "project" or "entity" or "dbcontext" or "datastore" or "service" or "notification" or "handler" or "request" or "entrypoint" or "event"
                : targetKind == "handler" ? n.Kind is "handler" or "notificationHandler" : n.Kind == targetKind).ToArray();
            static ImpactNode[] DedupAuto(ImpactNode[] m, string? kind)
                => kind is null && m.Length > 1 && m.Any(x => x.Kind == "notification") && m.Any(x => x.Kind == "event") && m.All(x => x.Kind is "notification" or "event")
                   ? m.Where(x => x.Kind == "notification").ToArray() : m;
            foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase }) {
                var full = candidates.Where(n => string.Equals(n.FullName, query, cmp)).ToArray();
                if (full.Length > 0) return DedupAuto(full, targetKind);
            }
            if (!query.Contains('.', StringComparison.Ordinal))
                foreach (var cmp in new[] { StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase }) {
                    var name = candidates.Where(n => string.Equals(n.Name, query, cmp)).ToArray();
                    if (name.Length > 0) return DedupAuto(name, targetKind);
                }
            if (targetKind is null or "entrypoint" && _entrypointAliases.TryGetValue(query, out var aliases) && aliases.Count > 0) {
                var exact = aliases.Where(n => string.Equals(n.Name, query, StringComparison.Ordinal) || string.Equals(n.FullName, query, StringComparison.Ordinal)).ToArray();
                return exact.Length > 0 ? exact : aliases.ToArray();
            }
            return [];
        }
        internal IReadOnlyList<ImpactEdge> GetOutgoing(ImpactNode node) => _out.TryGetValue(node.Id, out var list) ? list : [];
        internal IReadOnlyList<ImpactEdge> GetIncoming(ImpactNode node) => _in.TryGetValue(node.Id, out var list) ? list : [];
        internal IReadOnlyList<ImpactNode> GetProjectOwnedNodes(ImpactNode p) => _ownedByProject.TryGetValue(p.Id, out var list) ? list : [];
        private void Populate(AnalysisResult result) {
            var dupNames = result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var p in result.Projects) {
                var loc = SourceLocation.FromLine(p.FilePath, result.RootPath, 1, 1);
                var node = AddNode("project", p.Name, dupNames.Contains(p.Name) ? loc?.File ?? p.Name : p.Name, p.Name, loc);
                _projectsByKey[node.FullName] = node;
                if (!string.IsNullOrEmpty(p.FilePath)) _projectsByKey[Path.GetFullPath(p.FilePath)] = node;
                AddToIndex(_projectsByName, p.Name, node);
            }
            ImpactNode Register(KindIndex idx, string kind, string name, string full, string? proj, SourceLocation? loc) {
                var n = AddNode(kind, name, full, proj, loc);
                idx.ByFull.TryAdd(full, n);
                AddToIndex(idx.BySimple, name, n);
                TrackOwned(result, n);
                return n;
            }
            foreach (var r in result.Requests) Register(_requests, "request", r.Name, r.FullName, r.ProjectName, r.Location);
            foreach (var h in result.Handlers) Register(_handlers, "handler", h.Name, h.FullName, h.ProjectName, h.Location);
            foreach (var nh in result.NotificationHandlers) Register(_notifHandlers, "notificationHandler", nh.Name, nh.FullName, nh.ProjectName, nh.Location);
            foreach (var v in result.Validators) Register(_validators, "validator", v.Name, v.FullName, v.ProjectName, v.Location);
            foreach (var n in result.Notifications) Register(_notifs, "notification", n.Name, n.FullName, n.ProjectName, n.Location);
            foreach (var db in result.DbContexts) {
                var node = Register(_dbContexts, "dbcontext", db.Name, db.FullName, db.ProjectName, db.Location);
                foreach (var ent in db.Entities) AddEdge(node, ResolveOrAdd(_entities, "entity", ent.Name, ent.FullName, ent.ProjectName ?? db.ProjectName, ent.Location, result), "exposes entity");
                foreach (var set in db.DbSets) AddEdge(node, ResolveOrAdd(_entities, "entity", CSharpScanner.SimpleName(set.Entity), set.Entity, db.ProjectName, db.Location, result), $"exposes DbSet {set.Property}");
            }
            foreach (var store in result.DataStores.Where(s => s.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6)) {
                var node = AddNode("datastore", store.Name, store.Name, store.ProjectName, store.Location);
                _storesByName.TryAdd(store.Name, node);
                TrackOwned(result, node);
                foreach (var ent in store.Entities)
                    if (CSharpScanner.SimpleName(ent) is { Length: > 0 } s && !string.IsNullOrWhiteSpace(s))
                        AddEdge(node, ResolveOrAdd(_entities, "entity", s, ent, store.ProjectName, store.Location, result), "exposes entity");
            }
            foreach (var lbl in result.Requests.SelectMany(r => r.TouchedEntities).Concat(result.Handlers.SelectMany(h => h.TouchedEntities))
                         .Concat(result.NotificationHandlers.SelectMany(nh => nh.TouchedEntities)).Concat(result.SystemEntrypoints.SelectMany(e => e.TouchedEntities))
                         .Concat(result.ServiceClassEffects.Values.SelectMany(s => s.TouchedEntities)))
                if (ExtractEntityName(lbl) is { Length: > 0 } eName && !string.IsNullOrWhiteSpace(eName))
                    ResolveOrAdd(_entities, "entity", CSharpScanner.SimpleName(eName), eName, null, null, result);
            foreach (var ep in result.Endpoints)
                TrackOwned(result, AddNode("endpoint", ep.DisplayLabel, $"{ep.DisplayLabel} ({ep.Name})", ep.ProjectName, ep.Location));
            foreach (var sr in result.ServiceResolutions) {
                var iface = EnsureService(sr.InterfaceName, InferProjectName(result, sr.InterfaceLocation), sr.InterfaceLocation, result);
                if (!string.IsNullOrWhiteSpace(sr.Implementation)) {
                    var impLoc = sr.Candidates.FirstOrDefault(c => string.Equals(c.Type, sr.Implementation, StringComparison.Ordinal))?.Location;
                    AddEdge(iface, ResolveExistingTarget(sr.Implementation) ?? EnsureService(sr.Implementation, InferProjectName(result, impLoc), impLoc, result), "DI resolved implementation");
                }
            }
            foreach (var e in result.ServiceCallEdges) {
                ImpactNode fn = ResolveExistingTarget(e.From) ?? EnsureService(e.From, e.ProjectName ?? InferProjectName(result, e.Location), e.Location, result),
                           vn = ResolveExistingTarget(e.Via) ?? EnsureService(e.Via, null, null, result),
                           tn = ResolveExistingTarget(e.To) ?? EnsureService(e.To, null, null, result);
                AddEdge(fn, vn, $"calls {e.Method}");
                if (!ReferenceEquals(vn, tn)) AddEdge(vn, tn, "DI resolved target");
            }
            foreach (var e in result.ResolvedEdges) {
                ImpactNode fn = ResolveExistingTarget(e.From) ?? EnsureService(e.From, null, null, result),
                           vn = ResolveExistingTarget(e.Via) ?? EnsureService(e.Via, null, null, result),
                           tn = ResolveExistingTarget(e.To) ?? EnsureService(e.To, e.ProjectName, e.Location, result);
                AddEdge(fn, vn, "injects interface");
                if (!ReferenceEquals(vn, tn)) AddEdge(vn, tn, "DI resolved DbContext");
            }
            RegisterSystemEntrypointsAndEvents(result);
            LinkProjectReferences(result);
            LinkCqrsAndFlow(result);
            LinkServiceDependenciesAndCalls(result);
            LinkServiceClassEffects(result);
            LinkSystemEntrypointsAndIntegrationFlows(result);
        }
        private void LinkProjectReferences(AnalysisResult result) {
            var byPath = result.Projects.Where(p => !string.IsNullOrEmpty(p.FilePath)).GroupBy(p => Path.GetFullPath(p.FilePath), PathComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), PathComparer.Ordinal);
            foreach (var p in result.Projects) {
                if (!TryGetProjectNode(p, out var from)) continue;
                if (p.ReferenceIncludes.Count > 0) {
                    foreach (var inc in p.ReferenceIncludes)
                        if (MsBuildProjectLoader.ResolvePath(p.DirectoryPath, inc) is { } path && byPath.TryGetValue(path, out var t) && TryGetProjectNode(t, out var to))
                            AddEdge(from, to, "references project");
                }
                else foreach (var r in p.ReferenceNames) if (_projectsByName.TryGetValue(r, out var t) && t.Count == 1) AddEdge(from, t[0], "references project");
            }
        }
        private void LinkCqrsAndFlow(AnalysisResult result) {
            var dupReqs = result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var ep in result.Endpoints) {
                if (!_nodes.TryGetValue($"endpoint\u0000{ep.DisplayLabel} ({ep.Name})", out var epNode)) continue;
                var target = !string.IsNullOrEmpty(ep.TargetRequestFullName) ? result.Requests.FirstOrDefault(r => string.Equals(r.FullName, ep.TargetRequestFullName, StringComparison.Ordinal))
                    : !string.IsNullOrEmpty(ep.TargetRequestNamespace) ? result.Requests.FirstOrDefault(r => string.Equals(r.Namespace, ep.TargetRequestNamespace, StringComparison.Ordinal) && string.Equals(r.Name, ep.TargetRequestName, StringComparison.Ordinal))
                    : !dupReqs.Contains(ep.TargetRequestName) ? result.Requests.FirstOrDefault(r => string.Equals(r.Name, ep.TargetRequestName, StringComparison.Ordinal)) : null;
                if (target is not null && _requests.ByFull.TryGetValue(target.FullName, out var rn)) AddEdge(epNode, rn, "dispatches request");
            }
            void LinkFlowLists(ImpactNode src, IEnumerable<string> pubs, IEnumerable<string> disps, IEnumerable<string> ents) {
                foreach (var p in pubs) if (_notifs.Resolve(p) is { } n) AddEdge(src, n, "publishes notification");
                foreach (var d in disps) if (_requests.Resolve(d) is { } r) AddEdge(src, r, "dispatches request");
                foreach (var l in ents) if (_entities.Resolve(ExtractEntityName(l)) is { } e) AddEdge(src, e, "touches entity");
            }
            foreach (var r in result.Requests) {
                var rn = _requests.ByFull[r.FullName];
                foreach (var h in r.Handlers) if (_handlers.Resolve(h) is { } hn) AddEdge(rn, hn, "handled by");
                foreach (var v in r.Validators) if (_validators.Resolve(v) is { } vn) AddEdge(vn, rn, "validates request");
                LinkFlowLists(rn, r.PublishedNotifications, r.DispatchedRequests, r.TouchedEntities);
                foreach (var p in r.Properties) LinkTypeTokensToEntities(rn, p.Type, "references entity in property");
                if (!string.IsNullOrWhiteSpace(r.ResponseType)) LinkTypeTokensToEntities(rn, r.ResponseType, "returns entity");
            }
            foreach (var h in result.Handlers) LinkFlowLists(_handlers.ByFull[h.FullName], h.PublishedNotifications, h.DispatchedRequests, h.TouchedEntities);
            foreach (var n in result.Notifications) {
                var nn = _notifs.ByFull[n.FullName];
                foreach (var nh in n.Handlers) if (_notifHandlers.Resolve(nh) is { } nhn) AddEdge(nn, nhn, "handled by notification handler");
            }
            foreach (var nh in result.NotificationHandlers) {
                var nhn = _notifHandlers.ByFull[nh.FullName];
                if (_notifs.Resolve(nh.NotificationName) is { } nn) AddEdge(nn, nhn, "handled by notification handler");
                LinkFlowLists(nhn, nh.PublishedNotifications, nh.DispatchedRequests, nh.TouchedEntities);
            }
            foreach (var e in result.FlowEdges) {
                var fn = _handlers.Resolve(e.From) ?? _notifHandlers.Resolve(e.From);
                if (fn is null) continue;
                if (e.Kind == FlowEdgeKind.HandlerToDbContext && _dbContexts.Resolve(e.To) is { } db) AddEdge(fn, db, "uses DbContext");
                else if (e.Kind == FlowEdgeKind.HandlerToNotification && _notifs.Resolve(e.To) is { } nf) AddEdge(fn, nf, "publishes notification");
                else if (e.Kind == FlowEdgeKind.HandlerToRequest && _requests.Resolve(e.To) is { } rq) AddEdge(fn, rq, "dispatches request");
            }
            foreach (var s in result.DispatchCallSites) {
                if (s.IsTestProject || string.IsNullOrWhiteSpace(s.SenderFullName) || ResolveExistingTarget(s.SenderFullName) is not { } sn) continue;
                if (s.TargetKind == DispatchTargetKind.Request && _requests.ByFull.TryGetValue(s.TargetFullName, out var rq)) AddEdge(sn, rq, "dispatches request");
                else if (s.TargetKind == DispatchTargetKind.Notification && _notifs.ByFull.TryGetValue(s.TargetFullName, out var nf)) AddEdge(sn, nf, "publishes notification");
            }
        }
        private void LinkServiceDependenciesAndCalls(AnalysisResult result) {
            void LinkDeps(ImpactNode owner, IReadOnlyList<string> deps) {
                foreach (var d in deps) {
                    var (name, _) = CSharpSyntax.ParseTypeReference(d);
                    if (name.Length == 0) continue;
                    if (_dbContexts.Resolve(name) is { } db) AddEdge(owner, db, "injects DbContext");
                    else if (_services.Resolve(name) is { } svc) AddEdge(owner, svc, "injects dependency");
                }
            }
            foreach (var h in result.Handlers) LinkDeps(_handlers.ByFull[h.FullName], h.Dependencies);
            foreach (var nh in result.NotificationHandlers) LinkDeps(_notifHandlers.ByFull[nh.FullName], nh.Dependencies);
        }
        private void RegisterSystemEntrypointsAndEvents(AnalysisResult result) {
            foreach (var f in result.IntegrationFlows.Where(f => f.Kind == IntegrationFlowKind.IntegrationEvent))
                if ((string.IsNullOrWhiteSpace(f.MessageType) ? f.Label : f.MessageType!) is { Length: > 0 } ev && !string.IsNullOrWhiteSpace(ev))
                    ResolveOrAdd(_events, "event", CSharpScanner.SimpleName(ev), ev, f.FromProject, f.Location, result);
            var seen = new HashSet<(string Project, SystemEntrypointKind Kind, string Method, string Route, string Name)>();
            var unique = result.SystemEntrypoints.Where(ep => seen.Add((ep.ProjectName ?? "", ep.Kind, ep.Method, ep.RouteOrTrigger, ep.Name))).ToList();
            var baseCounts = unique.GroupBy(EntrypointBaseName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var ep in unique) {
                var baseName = EntrypointBaseName(ep);
                var full = baseCounts[baseName] > 1 ? MakeUniqueEntrypointFullName(ep, baseName) : baseName;
                var node = AddNode("entrypoint", baseName, full, ep.ProjectName, ep.Location);
                _epNodes[ep] = node; TrackOwned(result, node);
                foreach (var a in new[] { baseName, full, ep.Name, ep.DisplayLabel })
                    if (!string.IsNullOrWhiteSpace(a)) AddToIndex(_entrypointAliases, a.Trim(), node);
                if (ep.Kind != SystemEntrypointKind.MessageConsumer) { if (!string.IsNullOrWhiteSpace(ep.RouteOrTrigger)) AddToIndex(_entrypointAliases, ep.RouteOrTrigger.Trim(), node); }
                else if (!string.IsNullOrWhiteSpace(ep.RouteOrTrigger)) ResolveOrAdd(_events, "event", CSharpScanner.SimpleName(ep.RouteOrTrigger), ep.RouteOrTrigger, ep.ProjectName, ep.Location, result);
                RegisterMessages(ep.PublishedMessages, ep.ProjectName, ep.Location, result);
            }
            foreach (var eff in result.ServiceClassEffects.Values) RegisterMessages(eff.PublishedMessages, eff.ProjectName, eff.Location, result);
        }
        private void RegisterMessages(IEnumerable<string> msgs, string? proj, SourceLocation? loc, AnalysisResult result) {
            foreach (var msg in msgs)
                if (!string.IsNullOrWhiteSpace(msg) && _events.Resolve(msg) is null && _notifs.Resolve(msg) is null)
                    ResolveOrAdd(_events, "event", CSharpScanner.SimpleName(msg), msg, proj, loc, result);
        }
        private void LinkServiceClassEffects(AnalysisResult result) {
            if (result.ServiceClassEffects.Count == 0) return;
            var epOwners = new HashSet<(string Proj, string Name)>();
            foreach (var ep in result.SystemEntrypoints)
                if (!string.IsNullOrWhiteSpace(ep.Name) && !ep.Name.Contains(' ', StringComparison.Ordinal)) {
                    var proj = ep.ProjectName ?? "";
                    epOwners.Add((proj, ep.Name));
                    var dot = ep.Name.LastIndexOf('.');
                    if (dot > 0 && dot < ep.Name.Length - 1) epOwners.Add((proj, ep.Name[..dot]));
                }
            foreach (var (name, eff) in result.ServiceClassEffects.OrderBy(kv => kv.Key, StringComparer.Ordinal)) {
                if (_handlers.ByFull.ContainsKey(name) || _notifHandlers.ByFull.ContainsKey(name) || _dbContexts.ByFull.ContainsKey(name) ||
                    _requests.ByFull.ContainsKey(name) || _notifs.ByFull.ContainsKey(name) || _validators.ByFull.ContainsKey(name)) continue;
                var proj = eff.ProjectName ?? "";
                if (!_services.ByFull.ContainsKey(name) && (epOwners.Contains((proj, name)) || epOwners.Contains((proj, CSharpScanner.SimpleName(name))))) continue;
                var svcNode = ResolveExistingTarget(name) ?? EnsureService(name, eff.ProjectName, eff.Location, result);
                LinkCalledServices(svcNode, eff.ProjectName, eff.CalledServices, result);
                LinkPersistenceAndMessages(svcNode, eff.TouchedDbContexts, eff.TouchedDataStores, eff.TouchedEntities, eff.PublishedMessages);
            }
        }
        private void LinkCalledServices(ImpactNode owner, string? fbProj, IReadOnlyList<string> called, AnalysisResult result) {
            foreach (var raw in called) {
                var arrow = raw.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow >= 0) {
                    string iface = raw[..arrow].Trim(), impl = raw[(arrow + 4)..].Trim();
                    ImpactNode iNode = ResolveExistingTarget(iface) ?? EnsureService(iface, null, null, result);
                    result.ServiceClassEffects.TryGetValue(impl, out var eff);
                    ImpactNode mNode = ResolveExistingTarget(impl) ?? EnsureService(impl, eff?.ProjectName ?? fbProj, eff?.Location, result);
                    AddEdge(owner, iNode, "calls service");
                    if (!ReferenceEquals(iNode, mNode)) AddEdge(iNode, mNode, "DI resolved implementation");
                } else if (!string.IsNullOrWhiteSpace(raw)) {
                    var t = raw.Trim();
                    result.ServiceClassEffects.TryGetValue(t, out var eff);
                    AddEdge(owner, ResolveExistingTarget(t) ?? EnsureService(t, eff?.ProjectName ?? fbProj, eff?.Location, result), "calls service");
                }
            }
        }
        private void LinkPersistenceAndMessages(ImpactNode owner, IReadOnlyList<string> dbs, IReadOnlyList<string> stores, IReadOnlyList<string> ents, IReadOnlyList<string> pubs)
        {
            foreach (var db in dbs) if (_dbContexts.Resolve(db) is { } dn) AddEdge(owner, dn, "uses DbContext");
            foreach (var ds in stores) if (_storesByName.TryGetValue(ds, out var sn)) AddEdge(owner, sn, "uses data store");
            foreach (var e in ents) if (ExtractEntityName(e) is { Length: > 0 } es && !string.IsNullOrWhiteSpace(es) && _entities.Resolve(es) is { } en) AddEdge(owner, en, "touches entity");
            foreach (var m in pubs)
                if (!string.IsNullOrWhiteSpace(m)) {
                    if (_events.Resolve(m) is { } ev) AddEdge(owner, ev, "publishes event");
                    else if (_notifs.Resolve(m) is { } nf) AddEdge(owner, nf, "publishes notification");
                }
        }
        private void LinkSystemEntrypointsAndIntegrationFlows(AnalysisResult result) {
            foreach (var (ep, epNode) in _epNodes) {
                foreach (var r in ep.TargetRequests) if (_requests.Resolve(r) is { } rn) AddEdge(epNode, rn, "dispatches request");
                if (ep.Kind == SystemEntrypointKind.MessageConsumer && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && _events.Resolve(ep.RouteOrTrigger) is { } ev) AddEdge(ev, epNode, "consumed by");
                if (ep.ExecutionStyle == SystemExecutionStyle.Cqrs && ep.TargetRequests.Count > 0) continue;
                LinkCalledServices(epNode, ep.ProjectName, ep.CalledServices, result);
                LinkPersistenceAndMessages(epNode, ep.TouchedDbContexts, ep.TouchedDataStores, ep.TouchedEntities, ep.PublishedMessages);
            }
            foreach (var f in result.IntegrationFlows) {
                ImpactNode? fromProj = string.IsNullOrWhiteSpace(f.FromProject) || !_projectsByName.TryGetValue(f.FromProject, out var fp) || fp.Count != 1 ? null : fp[0],
                            toProj = string.IsNullOrWhiteSpace(f.ToProject) || !_projectsByName.TryGetValue(f.ToProject, out var tp) || tp.Count != 1 ? null : tp[0];
                if (f.Kind == IntegrationFlowKind.IntegrationEvent) {
                    var evName = string.IsNullOrWhiteSpace(f.MessageType) ? f.Label : f.MessageType!;
                    var evNode = !string.IsNullOrWhiteSpace(evName) ? _events.Resolve(evName) : null;
                    if (evNode is not null) { if (fromProj is not null) AddEdge(fromProj, evNode, "publishes integration event"); if (toProj is not null) AddEdge(evNode, toProj, "consumes integration event"); }
                    else if (fromProj is not null && toProj is not null) AddEdge(fromProj, toProj, $"publishes integration event ({f.Label})");
                    continue;
                }
                if (fromProj is null || toProj is null) continue;
                AddEdge(fromProj, toProj, f.Kind switch {
                    IntegrationFlowKind.AspireReference => $"Aspire reference ({f.Label})", IntegrationFlowKind.HttpClient => $"calls via HttpClient ({f.Label})",
                    IntegrationFlowKind.GrpcClient => $"calls via gRPC ({f.Label})", IntegrationFlowKind.SharedDbContext => $"shares DbContext ({f.MessageType ?? f.Label})", _ => f.Label
                });
                if (f.Kind == IntegrationFlowKind.SharedDbContext && !string.IsNullOrWhiteSpace(f.MessageType) && _dbContexts.Resolve(f.MessageType) is { } sdb)
                { AddEdge(fromProj, sdb, "uses DbContext"); AddEdge(toProj, sdb, "uses DbContext"); }
            }
        }
        private static string EntrypointBaseName(SystemEntrypointInfo ep) => ep.Name is "MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch" || string.IsNullOrWhiteSpace(ep.Name) ? ep.DisplayLabel : ep.Name;
        private string MakeUniqueEntrypointFullName(SystemEntrypointInfo ep, string baseName) {
            var c = !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && !string.Equals(ep.RouteOrTrigger, baseName, StringComparison.Ordinal) ? $"{baseName} :: {ep.DisplayLabel}" : $"{baseName} :: {ep.ProjectName ?? "unknown"}";
            return !_nodes.ContainsKey($"entrypoint\u0000{c}") ? c : $"{c} [{ep.ProjectName ?? "unknown"}]";
        }
        private void LinkTypeTokensToEntities(ImpactNode owner, string typeText, string reason) {
            for (int i = 0, start = -1; i <= typeText.Length; i++) {
                if (i < typeText.Length && (char.IsLetterOrDigit(typeText[i]) || typeText[i] == '_')) { if (start < 0) start = i; continue; }
                if (start >= 0) { if (_entities.Resolve(typeText[start..i]) is { } en) AddEdge(owner, en, reason); start = -1; }
            }
        }
        private ImpactNode EnsureService(string fullOrSimple, string? proj, SourceLocation? loc, AnalysisResult result)
            => ResolveOrAdd(_services, "service", CSharpScanner.SimpleName(fullOrSimple), fullOrSimple, proj, loc, result);
        private ImpactNode ResolveOrAdd(KindIndex idx, string kind, string simple, string full, string? proj, SourceLocation? loc, AnalysisResult result) {
            if (idx.Resolve(full) is { } ex) return ex;
            var node = AddNode(kind, simple, full, proj, loc);
            idx.ByFull.TryAdd(full, node);
            AddToIndex(idx.BySimple, simple, node);
            TrackOwned(result, node);
            return node;
        }
        private ImpactNode? ResolveExistingTarget(string full)
            => _handlers.ByFull.GetValueOrDefault(full) ?? _notifHandlers.ByFull.GetValueOrDefault(full) ?? _dbContexts.ByFull.GetValueOrDefault(full)
               ?? _requests.ByFull.GetValueOrDefault(full) ?? _notifs.ByFull.GetValueOrDefault(full) ?? _services.ByFull.GetValueOrDefault(full);
        private static string? InferProjectName(AnalysisResult result, SourceLocation? loc)
            => loc is null || string.IsNullOrEmpty(result.RootPath) ? null : ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar)))?.Name;
        private void TrackOwned(AnalysisResult result, ImpactNode node) {
            var owner = node.Location is not null && !string.IsNullOrEmpty(result.RootPath)
                ? ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, node.Location.File.Replace('/', Path.DirectorySeparatorChar))) : null;
            if (owner is not null && TryGetProjectNode(owner, out var pn)) { AddToIndex(_ownedByProject, pn.Id, node); return; }
            if (!string.IsNullOrWhiteSpace(node.ProjectName) && _projectsByName.TryGetValue(node.ProjectName, out var list) && list.Count == 1) AddToIndex(_ownedByProject, list[0].Id, node);
        }
        private bool TryGetProjectNode(ProjectInfo p, out ImpactNode node)
            => (!string.IsNullOrEmpty(p.FilePath) && _projectsByKey.TryGetValue(Path.GetFullPath(p.FilePath), out node!)) || _projectsByKey.TryGetValue(p.Name, out node!);
        private ImpactNode AddNode(string kind, string name, string full, string? proj, SourceLocation? loc) {
            var id = $"{kind}\u0000{full}";
            if (_nodes.TryGetValue(id, out var ex)) return ex;
            var n = new ImpactNode(id, kind, name, full, proj, loc);
            _nodes[id] = n; _out[id] = new(); _in[id] = new();
            return n;
        }
        private void AddEdge(ImpactNode src, ImpactNode dst, string reason) {
            if (ReferenceEquals(src, dst) || !_seenEdges.Add((src.Id, dst.Id, reason))) return;
            var e = new ImpactEdge(src, dst, reason);
            _out[src.Id].Add(e); _in[dst.Id].Add(e);
        }
        private static void AddToIndex(Dictionary<string, List<ImpactNode>> idx, string key, ImpactNode n) {
            if (!idx.TryGetValue(key, out var list)) idx[key] = list = new();
            if (!list.Contains(n)) list.Add(n);
        }
        private static string ExtractEntityName(string label)
        { int open = label.IndexOf('('), close = label.LastIndexOf(')'); return open >= 0 && close > open + 1 ? label[(open + 1)..close].Trim() : label.Trim(); }
    }
}
