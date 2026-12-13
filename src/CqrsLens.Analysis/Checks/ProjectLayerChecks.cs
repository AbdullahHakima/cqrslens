namespace CqrsLens;

/// <summary>Reports Clean Architecture layer violations and circular project dependencies, and provides the shared Tarjan SCC + bounded Johnson elementary-cycle engine.</summary>
internal static class ProjectLayerChecks {
    private static readonly string[] OuterLayers = { "Infrastructure", "Api", "Web", "UI" };
    private const int MaxCyclesPerScc = 50, MaxCycleLength = 50;
    internal static string? GetLayerViolationCode(string fromLayer, string toLayer) => string.Equals(fromLayer, "Domain", StringComparison.OrdinalIgnoreCase)
            ? (OuterLayers.Contains(toLayer, StringComparer.OrdinalIgnoreCase) || string.Equals(toLayer, "Application", StringComparison.OrdinalIgnoreCase) ? ArchitectureChecker.LayerViolationCode : null)
            : (string.Equals(fromLayer, "Application", StringComparison.OrdinalIgnoreCase) && OuterLayers.Contains(toLayer, StringComparer.OrdinalIgnoreCase) ? ArchitectureChecker.ApplicationLayerViolationCode : null);
    internal static IReadOnlyDictionary<string, CheckSeverity?> CaptureLayerRuleOverrides(IReadOnlyDictionary<string, CheckSeverity?> overrides) {
        var snapshot = new Dictionary<string, CheckSeverity?>(StringComparer.Ordinal);
        foreach (var code in new[] { ArchitectureChecker.LayerViolationCode, ArchitectureChecker.ApplicationLayerViolationCode })
            if (overrides.TryGetValue(code, out var severity)) snapshot.Add(code, severity);
        return snapshot;
    }
    internal static void Run(AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, List<CheckFinding> findings) {
        ReportLayerViolations(result, projectsByName, findings);
        ReportCircularDependencies(result, projectsByName, findings);
    }
    private static void ReportLayerViolations(AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, List<CheckFinding> findings)
    {
        var violationSeverity = (result.HasConfiguredLayers || LayerModelConfidence.IsAsserted(result.Projects)) ? CheckSeverity.Error : CheckSeverity.Warning;
        foreach (var project in result.Projects) {
            if (!string.Equals(project.Layer, "Domain", StringComparison.OrdinalIgnoreCase) && !string.Equals(project.Layer, "Application", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var reference in project.ReferenceNames)
                if (projectsByName.TryGetValue(reference, out var targets) && targets.Count == 1 && GetLayerViolationCode(project.Layer, targets[0].Layer) is { } code)
                    findings.Add(new CheckFinding(violationSeverity, code,
                        $"{(code == ArchitectureChecker.LayerViolationCode ? "Domain" : "Application")} project `{project.Name}` references {targets[0].Layer} project `{targets[0].Name}`.",
                        Target: $"{project.Name} -> {targets[0].Name}", Location: SourceLocation.FromLine(project.FilePath, result.RootPath, 1, 1), ProjectName: project.Name));
        }
    }
    private static void ReportCircularDependencies(AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, List<CheckFinding> findings)
    {
        var graph = new ProjectCycleGraph(result, projectsByName);
        var reportedCycles = new HashSet<string>(ProjectCycleGraph.Comparer);
        void Emit(IReadOnlyList<string> ring) => EmitProjectCycle(ring, result, graph.Projects, reportedCycles, findings);
        var components = ProjectComponents(graph, v => Emit([v]), out var adjacency);
        foreach (var scc in components)
            if (scc.Count > 1)
                EnumerateElementaryCycles(scc, adjacency, ProjectCycleGraph.Comparer, MaxCyclesPerScc, MaxCycleLength, Emit);
    }

    private static List<List<string>> ProjectComponents(ProjectCycleGraph graph, Action<string> onSelfReference,
        out Dictionary<string, List<string>> adjacency) {
        var vertices = graph.Projects.Keys.OrderBy(k => k, ProjectCycleGraph.Comparer).ToArray();
        adjacency = new Dictionary<string, List<string>>(vertices.Length, ProjectCycleGraph.Comparer);
        foreach (var v in vertices) {
            var neighbors = graph.Targets(graph.Projects[v]);
            if (neighbors.Remove(v)) onSelfReference(v);
            adjacency[v] = neighbors.OrderBy(n => n, ProjectCycleGraph.Comparer).ToList();
        }
        var components = FindStronglyConnectedComponents(vertices, adjacency, ProjectCycleGraph.Comparer);
        foreach (var scc in components)
            if (scc.Count > 1) scc.Sort(ProjectCycleGraph.Comparer);
        return components;
    }

    // Use the entire resolved graph, not the bounded set of reported cycles. A member may
    // participate only in loops beyond the cap. A self-reference is its own group only in isolation.
    internal static IEnumerable<(IReadOnlyList<string> Members, string[] Example)> CyclicProjectGroups(AnalysisResult result) {
        var graph = new ProjectCycleGraph(result, ArchitectureChecker.BuildProjectNameIndex(result));
        var self = new HashSet<string>(ProjectCycleGraph.Comparer);
        var components = ProjectComponents(graph, v => self.Add(v), out var adjacency);
        foreach (var scc in components.Where(c => c.Count > 1 || self.Contains(c[0])).OrderBy(c => c[0], ProjectCycleGraph.Comparer)) {
            var ring = scc.Count == 1 ? scc :
                ShortestCycleThrough(scc[0], adjacency, ProjectCycleGraph.Comparer, scc.ToHashSet(ProjectCycleGraph.Comparer).Contains);
            if (ring is null) continue;
            yield return (scc, ring.Append(ring[0]).Select(key => graph.Projects[key].RelativePath(result.RootPath) ?? key).ToArray());
        }
    }

    private static void EmitProjectCycle(IReadOnlyList<string> ring, AnalysisResult result, IReadOnlyDictionary<string, ProjectInfo> projects,
        HashSet<string> reportedCycles, List<CheckFinding> findings) {
        if (ring.Count == 0) return;
        var (canonical, cycleKey) = CanonicalizeCycle(ring, ProjectCycleGraph.Comparer);
        if (!reportedCycles.Add(cycleKey)) return;
        var owner = projects[canonical[0]];
        findings.Add(new CheckFinding(CheckSeverity.Error, ArchitectureChecker.CircularProjectDependencyCode,
            $"Circular project dependency detected: {cycleKey}.", Target: cycleKey,
            Location: SourceLocation.FromLine(owner.FilePath, result.RootPath, 1, 1), ProjectName: owner.Name));
    }
    internal static (List<string> Canonical, string Key) CanonicalizeCycle(IReadOnlyList<string> ring, StringComparer comparer) {
        var minIndex = 0;
        for (var i = 1; i < ring.Count; i++) if (comparer.Compare(ring[i], ring[minIndex]) < 0) minIndex = i;
        var canonical = new List<string>(ring.Count + 1);
        for (var i = 0; i < ring.Count; i++) canonical.Add(ring[(minIndex + i) % ring.Count]);
        canonical.Add(canonical[0]);
        return (canonical, string.Join(" -> ", canonical));
    }
    internal static List<List<string>> FindStronglyConnectedComponents(string[] vertices, Dictionary<string, List<string>> adjacency, StringComparer comparer) {
        var nextIndex = 0;
        Dictionary<string, int> indices = new(vertices.Length, comparer), lowLink = new(vertices.Length, comparer);
        HashSet<string> onStack = new(comparer);
        Stack<string> tarjanStack = new();
        Stack<(string Node, int EdgeIndex)> callStack = new();
        List<List<string>> result = new();
        foreach (var root in vertices) {
            if (indices.ContainsKey(root)) continue;
            indices[root] = lowLink[root] = nextIndex++;
            tarjanStack.Push(root); onStack.Add(root); callStack.Push((root, 0));
            while (callStack.Count > 0) {
                var (v, edgeIdx) = callStack.Pop();
                var neighbors = adjacency[v];
                if (edgeIdx < neighbors.Count) {
                    callStack.Push((v, edgeIdx + 1));
                    var w = neighbors[edgeIdx];
                    if (!indices.TryGetValue(w, out var wIndex)) {
                        indices[w] = lowLink[w] = nextIndex++;
                        tarjanStack.Push(w); onStack.Add(w); callStack.Push((w, 0));
                    } else if (onStack.Contains(w) && wIndex < lowLink[v]) lowLink[v] = wIndex;
                    continue;
                }
                if (lowLink[v] == indices[v]) {
                    var component = new List<string>();
                    string w;
                    do { w = tarjanStack.Pop(); onStack.Remove(w); component.Add(w); } while (!comparer.Equals(w, v));
                    result.Add(component);
                }
                if (callStack.Count > 0 && lowLink[v] < lowLink[callStack.Peek().Node]) lowLink[callStack.Peek().Node] = lowLink[v];
            }
        }
        return result;
    }
    internal static void EnumerateElementaryCycles(List<string> scc, Dictionary<string, List<string>> adjacency, StringComparer comparer,
        int maxCyclesPerScc, int maxCycleLength, Action<IReadOnlyList<string>> onCycle) {
        var rank = new Dictionary<string, int>(scc.Count, comparer);
        for (var i = 0; i < scc.Count; i++) rank[scc[i]] = i;
        var sccCycles = 0;
        var path = new List<string>();
        var blocked = new HashSet<string>(comparer);
        var blockedMap = new Dictionary<string, HashSet<string>>(comparer);
        void Unblock(string u) {
            blocked.Remove(u);
            if (!blockedMap.TryGetValue(u, out var dependents) || dependents.Count == 0) return;
            var copy = dependents.ToArray();
            dependents.Clear();
            foreach (var dep in copy) if (blocked.Contains(dep)) Unblock(dep);
        }
        (bool FoundCycle, bool HitDepthLimit) Circuit(string v, string start, int startRank) {
            bool foundCycle = false, hitDepthLimit = false;
            path.Add(v); blocked.Add(v);
            foreach (var w in adjacency[v]) {
                if (sccCycles >= maxCyclesPerScc) break;
                if (!rank.TryGetValue(w, out var wRank) || wRank < startRank) continue;
                if (comparer.Equals(w, start)) { onCycle(path); sccCycles++; foundCycle = true; }
                else if (!blocked.Contains(w)) {
                    if (path.Count < maxCycleLength) { var (cc, cl) = Circuit(w, start, startRank); foundCycle |= cc; hitDepthLimit |= cl; }
                    else hitDepthLimit = true;
                }
            }
            // CE-3.9 fix: unblock when a depth-limited branch aborts without cycling so shorter alternate paths through w remain discoverable.
            if (foundCycle || hitDepthLimit) Unblock(v);
            else {
                foreach (var w in adjacency[v]) {
                    if (!rank.TryGetValue(w, out var wRank) || wRank < startRank) continue;
                    if (!blockedMap.TryGetValue(w, out var deps)) blockedMap[w] = deps = new HashSet<string>(comparer);
                    deps.Add(v);
                }
            }
            path.RemoveAt(path.Count - 1);
            return (foundCycle, hitDepthLimit);
        }
        for (var startIndex = 0; startIndex < scc.Count && sccCycles < maxCyclesPerScc; startIndex++) {
            path.Clear(); blocked.Clear(); blockedMap.Clear();
            Circuit(scc[startIndex], scc[startIndex], startIndex);
        }
        // Every nontrivial SCC is cyclic. Bound enumeration, but never discard the only
        // evidence. One breadth-first traversal recovers a real cycle through the first vertex.
        if (sccCycles == 0 && scc.Count > 1 && maxCyclesPerScc > 0 &&
            ShortestCycleThrough(scc[0], adjacency, comparer, rank.ContainsKey) is { } ring)
            onCycle(ring);
    }

    // The returned ring does not repeat the start vertex, matching the enumeration callback.
    private static List<string>? ShortestCycleThrough(string start, Dictionary<string, List<string>> adjacency,
        StringComparer comparer, Func<string, bool> inComponent) {
        var path = ShortestPath(start, start, adjacency, comparer, inComponent);
        path?.RemoveAt(path.Count - 1);
        return path;
    }

    // Positive-length path, including both endpoints. The caller supplies ordered edges for stable ties.
    internal static List<string>? ShortestPath(string start, string target, Dictionary<string, List<string>> adjacency,
        StringComparer comparer, Func<string, bool> inComponent) {
        var parents = new Dictionary<string, string>(comparer) { [start] = start };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.TryDequeue(out var node)) {
            foreach (var next in adjacency[node]) {
                if (!inComponent(next)) continue;
                if (comparer.Equals(next, target)) {
                    var path = new List<string> { target, node };
                    while (!comparer.Equals(path[^1], start)) path.Add(parents[path[^1]]);
                    path.Reverse();
                    return path;
                }
                if (parents.TryAdd(next, node)) queue.Enqueue(next);
            }
        }
        return null;
    }
}
