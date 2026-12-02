namespace CqrsLens;

/// <summary>Evaluates planned project changes against the scan's project graph without mutating it.</summary>
public static class ArchitectureProposalEvaluator {
    public static ArchitectureProposalEvaluation Evaluate(AnalysisResult result, IReadOnlyList<ArchitectureProposalProject> projects, IReadOnlyList<ArchitectureProposalReference> references)
    {
        ArgumentNullException.ThrowIfNull(result); ArgumentNullException.ThrowIfNull(projects); ArgumentNullException.ThrowIfNull(references);
        var findings = new List<ArchitectureProposalFinding>();
        ArchitectureProposalEvaluation Finish(string status, IReadOnlyList<ArchitectureProposalProjectMetrics>? metrics = null, ArchitectureProposalBlastRadius? blast = null)
            => new(status, result.Projects.Count, projects.ToArray(), references.ToArray(), findings.ToArray(), Metrics: metrics, BlastRadius: blast);
        if (projects.Count == 0 && references.Count == 0) {
            findings.Add(new("EmptyProposal", "error", "The proposal has no changes.", "Add a planned project or a project reference change."));
            return Finish("invalid");
        }
        var projectsByName = ArchitectureChecker.BuildProjectNameIndex(result);
        var projectsByPath = result.Projects.Where(p => !string.IsNullOrEmpty(p.FilePath)).ToLookup(p => RelativeFile(p, result.RootPath)!, StringComparer.OrdinalIgnoreCase);
        var proposedProjectInfos = AddProposedProjects(projects, projectsByName, result.RootPath, findings);
        var changes = ResolveReferenceChanges(references, projectsByName, projectsByPath, result.RootPath, findings);
        if (findings.Any(f => f.Severity == "error")) return Finish("invalid");
        ProposalGraph beforeGraph = new(result.Projects, projectsByName), afterGraph = new(result.Projects, projectsByName);
        List<(ProjectInfo From, ProjectInfo To)> added = new(), removed = new();
        var conditionalWarned = new HashSet<(ProjectInfo Project, string Include, string Condition)>();
        if (changes.Count > 0) {
            foreach (var (edge, change) in changes) {
                var (from, to) = edge;
                var isAdd = change.Operation == "add";
                if (isAdd ? afterGraph.Add(from, to) : afterGraph.Remove(from, to)) {
                    (isAdd ? added : removed).Add(edge);
                    SurfaceConditionalReferences(from, change, projectsByName, result.RootPath, conditionalWarned, findings);
                    SurfaceConditionalReferences(to, change, projectsByName, result.RootPath, conditionalWarned, findings);
                }
                else findings.Add(new("UnchangedReference", "warning", $"Reference {change.From} -> {change.To} {(isAdd ? "already exists" : "is absent from the observed graph")}.",
                    "Confirm the current graph and omit the change if it is already in the desired state.", File: RelativeFile(from, result.RootPath), Reference: change));
            }
            var layerModelAsserted = result.HasConfiguredLayers || LayerModelConfidence.IsAsserted(result.Projects);
            var reportedTransitive = new HashSet<(ProjectInfo Inner, ProjectInfo Outer)>();
            foreach (var (from, to) in added) {
                var change = changes[(from, to)];
                CheckLayerRule(result, from, to, change, layerModelAsserted, findings);
                CheckForCycle(result, afterGraph, from, to, change, projectsByName, conditionalWarned, findings);
                CheckTransitiveLayerViolations(result, beforeGraph, afterGraph, from, to, change, layerModelAsserted, projectsByName, reportedTransitive, findings);
            }
        }
        var metrics = ComputeMetrics(projectsByName, proposedProjectInfos, beforeGraph, afterGraph, result.RootPath);
        var blast = ComputeBlastRadius(result, projectsByName, proposedProjectInfos, added, removed, beforeGraph);
        return Finish(findings.Any(f => f.Severity == "error") ? "conflicts" : findings.Count > 0 ? "review" : "checks_passed", metrics, blast);
    }
    private static HashSet<ProjectInfo> AddProposedProjects(
        IReadOnlyList<ArchitectureProposalProject> projects, Dictionary<string, List<ProjectInfo>> projectsByName, string rootPath, List<ArchitectureProposalFinding> findings)
    {
        var proposed = new HashSet<ProjectInfo>();
        foreach (var project in projects) {
            if (project is null || string.IsNullOrWhiteSpace(project.Name) || string.IsNullOrWhiteSpace(project.Layer))
            { findings.Add(new("InvalidProject", "error", "A proposed project needs a name and layer.", "Supply the intended project name and its architectural layer.")); continue; }
            var name = project.Name.Trim();
            if (projectsByName.TryGetValue(name, out var candidates))
            { findings.Add(new("DuplicateProject", "error", $"The name {name} is already in use.", "Use the existing project as a reference endpoint or choose a distinct project name.", Candidates: CandidateFiles(candidates, rootPath))); continue; }
            var layer = project.Layer.Trim();
            if (!LayerClassifier.LayerOrder.Contains(layer, StringComparer.OrdinalIgnoreCase) && !string.Equals(layer, "Other", StringComparison.OrdinalIgnoreCase))
                findings.Add(new("UnknownLayerName", "warning", $"Proposed project {name} uses unrecognized layer '{layer}'.",
                    $"Use a standard layer ({string.Join(", ", LayerClassifier.LayerOrder)}, or Other) so layer checks evaluate it accurately."));
            var info = new ProjectInfo { Name = name, Layer = layer, DirectoryPath = string.Empty, FilePath = string.Empty };
            projectsByName.Add(name, [info]);
            proposed.Add(info);
        }
        return proposed;
    }
    private static Dictionary<(ProjectInfo From, ProjectInfo To), ArchitectureProposalReference> ResolveReferenceChanges(
        IReadOnlyList<ArchitectureProposalReference> references, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName,
        ILookup<string, ProjectInfo> projectsByPath, string rootPath, List<ArchitectureProposalFinding> findings) {
        var changes = new Dictionary<(ProjectInfo From, ProjectInfo To), ArchitectureProposalReference>();
        foreach (var reference in references) {
            var operation = reference?.Operation?.Trim().ToLowerInvariant();
            if (reference is null || string.IsNullOrWhiteSpace(reference.From) || string.IsNullOrWhiteSpace(reference.To) || operation is not ("add" or "remove"))
            { findings.Add(new("InvalidReference", "error", "A reference needs both endpoints and a valid operation.", "Supply both project names and choose add or remove.", Reference: reference)); continue; }
            var from = ResolveProject(reference.From, reference, projectsByName, projectsByPath, rootPath, findings);
            var to = ResolveProject(reference.To, reference, projectsByName, projectsByPath, rootPath, findings);
            if (from is null || to is null) continue;
            var normalized = new ArchitectureProposalReference(ProjectIdentity(from, projectsByName, rootPath), ProjectIdentity(to, projectsByName, rootPath), operation);
            if (ReferenceEquals(from, to))
            { findings.Add(new("SelfProjectReference", "error", $"Project {normalized.From} cannot reference itself.", "Remove the self-reference; a project cannot depend on itself.", File: RelativeFile(from, rootPath), Reference: normalized)); continue; }
            if (!changes.TryAdd((from, to), normalized) && changes[(from, to)].Operation != operation)
                findings.Add(new("ConflictingReferenceChanges", "error", $"Reference {normalized.From} -> {normalized.To} is both added and removed.", "Choose the intended final state for the reference.", Reference: normalized));
        }
        return changes;
    }
    private static ProjectInfo? ResolveProject(
        string name, ArchitectureProposalReference reference, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName,
        ILookup<string, ProjectInfo> projectsByPath, string rootPath, List<ArchitectureProposalFinding> findings) {
        var project = name.Trim().Replace('\\', '/');
        if (project.StartsWith("./", StringComparison.Ordinal)) project = project[2..];
        var candidates = projectsByName.TryGetValue(name.Trim(), out var names) ? names : projectsByPath[project].ToList();
        if (candidates.Count == 1) return candidates[0];
        if (candidates.Count == 0)
            findings.Add(new("UnknownProject", "error", $"Project {name.Trim()} is outside the observed and proposed projects.", "Use a project name or root-relative project path from the scan, or declare it in the proposal.", Reference: reference));
        else
            findings.Add(new(ArchitectureChecker.AmbiguousProjectNameCode, "error", $"Multiple scanned projects match {name.Trim()}.", "Use a root-relative project path from the candidate list to identify the project.", Candidates: CandidateFiles(candidates, rootPath), Reference: reference));
        return null;
    }
    private static CheckSeverity? EffectiveLayerSeverity(AnalysisResult result, ProjectInfo inner, ProjectInfo outer, string code, bool asserted, bool includeTransitiveOverride = false)
    {
        var bothExplicit = string.IsNullOrEmpty(inner.FilePath) && string.IsNullOrEmpty(outer.FilePath);
        CheckSeverity? sev = asserted || bothExplicit ? CheckSeverity.Error : CheckSeverity.Warning;
        if (includeTransitiveOverride && result.LayerRuleOverrides.TryGetValue("TransitiveLayerViolation", out var tOv)) return tOv;
        return result.LayerRuleOverrides.TryGetValue(code, out var ov) ? ov : sev;
    }
    private static void CheckLayerRule(AnalysisResult result, ProjectInfo from, ProjectInfo to, ArchitectureProposalReference reference, bool asserted, List<ArchitectureProposalFinding> findings)
    {
        var location = RelativeFile(from, result.RootPath);
        if (TestProjectDiscovery.IsTestProject(to) && !TestProjectDiscovery.IsTestProject(from))
            findings.Add(new("ProductionReferenceToTests", "error", $"Production project {reference.From} would reference test project {reference.To}.",
                "Keep the dependency in the test project. Move shared production contracts to a production project.", File: location, Reference: reference));
        if (ProjectLayerChecks.GetLayerViolationCode(from.Layer, to.Layer) is { } code && EffectiveLayerSeverity(result, from, to, code, asserted) is { } sev)
            findings.Add(new(code, sev == CheckSeverity.Error ? "error" : "warning", $"{from.Layer} project {reference.From} would reference {to.Layer} project {reference.To}.",
                "Define a contract in the inner layer and implement it in the outer layer. Wire the implementation at the composition root.", File: location, Reference: reference));
    }
    private static void CheckForCycle(AnalysisResult result, ProposalGraph graph, ProjectInfo from, ProjectInfo to, ArchitectureProposalReference reference,
        IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, HashSet<(ProjectInfo Project, string Include, string Condition)> conditionalWarned, List<ArchitectureProposalFinding> findings)
    {
        var (path, unresolved, visited) = graph.FindPathWithVisited(to, from);
        foreach (var v in visited) SurfaceConditionalReferences(v, reference, projectsByName, result.RootPath, conditionalWarned, findings);
        if (path is not null) {
            var cycle = path.Prepend(from).Select(p => ProjectIdentity(p, projectsByName, result.RootPath)).ToArray();
            findings.Add(new(ArchitectureChecker.CircularProjectDependencyCode, "error", $"The proposed reference closes this cycle in the model. {string.Join(" -> ", cycle)}.",
                "Remove one dependency in this cycle or move the shared contract to a project both can reference.", File: RelativeFile(from, result.RootPath), DependencyPath: cycle, Reference: reference));
        } else if (unresolved is { } unknown)
            findings.Add(new("UnresolvedProjectReference", "warning", $"The cycle check reached {unknown.Source.Name}, which has an unresolved reference to {unknown.Reference}.",
                "Inspect the referenced project and rerun from a root that includes it when possible.", File: RelativeFile(unknown.Source, result.RootPath), Reference: reference));
    }
    private static void CheckTransitiveLayerViolations(
        AnalysisResult result, ProposalGraph beforeGraph, ProposalGraph afterGraph, ProjectInfo from, ProjectInfo to, ArchitectureProposalReference reference,
        bool asserted, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, HashSet<(ProjectInfo Inner, ProjectInfo Outer)> reportedTransitive, List<ArchitectureProposalFinding> findings)
    {
        foreach (var (inner, pathToFrom) in afterGraph.FindShortestPaths(from, reverse: true, null)) {
            if (!string.Equals(inner.Layer, "Domain", StringComparison.OrdinalIgnoreCase) && !string.Equals(inner.Layer, "Application", StringComparison.OrdinalIgnoreCase)) continue;
            var excluded = new HashSet<ProjectInfo>(pathToFrom);
            if (excluded.Contains(to)) continue;
            foreach (var (outer, pathFromTo) in afterGraph.FindShortestPaths(to, reverse: false, excluded)) {
                if (pathToFrom.Count + pathFromTo.Count < 3 || ProjectLayerChecks.GetLayerViolationCode(inner.Layer, outer.Layer) is not { } code || beforeGraph.CanReach(inner, outer)) continue;
                if (EffectiveLayerSeverity(result, inner, outer, code, asserted, includeTransitiveOverride: true) is not { } sev || !reportedTransitive.Add((inner, outer))) continue;
                var depPath = pathToFrom.Concat(pathFromTo).Select(p => ProjectIdentity(p, projectsByName, result.RootPath)).ToArray();
                findings.Add(new("TransitiveLayerViolation", sev == CheckSeverity.Error ? "error" : "warning",
                    $"{inner.Layer} project {ProjectIdentity(inner, projectsByName, result.RootPath)} would transitively reach {outer.Layer} project {ProjectIdentity(outer, projectsByName, result.RootPath)} via {string.Join(" -> ", depPath)}.",
                    "Introduce a contract in the inner layer and invert the outer dependency at the composition root.", File: RelativeFile(from, result.RootPath) ?? RelativeFile(inner, result.RootPath), DependencyPath: depPath, Reference: reference));
            }
        }
    }
    private static void SurfaceConditionalReferences(
        ProjectInfo project, ArchitectureProposalReference? reference, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, string rootPath,
        HashSet<(ProjectInfo Project, string Include, string Condition)> conditionalWarned, List<ArchitectureProposalFinding> findings) {
        foreach (var cond in project.ConditionalReferences)
            if (conditionalWarned.Add((project, cond.Include, cond.Condition)))
                findings.Add(new("ConditionalProjectReference", "warning",
                    $"Project {ProjectIdentity(project, projectsByName, rootPath)} has a conditional reference to {cond.ResolvedProjectName ?? cond.Include} (Condition: {cond.Condition}).",
                    "Verify how this MSBuild condition evaluates across build configurations because static proposal checks only traverse unconditional references.",
                    File: RelativeFile(project, rootPath), Reference: reference));
    }
    private static ArchitectureProposalProjectMetrics[] ComputeMetrics(
        IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, HashSet<ProjectInfo> proposed, ProposalGraph beforeGraph, ProposalGraph afterGraph, string rootPath)
    {
        static double Instability(int a, int e) => (a + e) == 0 ? 0.0 : Math.Round((double)e / (a + e), 3, MidpointRounding.AwayFromZero);
        return projectsByName.Values.SelectMany(l => l).Distinct()
            .Where(p => proposed.Contains(p) || beforeGraph.Incoming(p).Count != afterGraph.Incoming(p).Count || beforeGraph.Outgoing(p).Count != afterGraph.Outgoing(p).Count ||
                        !beforeGraph.Incoming(p).ToHashSet().SetEquals(afterGraph.Incoming(p)) || !beforeGraph.Outgoing(p).ToHashSet().SetEquals(afterGraph.Outgoing(p)))
            .Select(p => new ArchitectureProposalProjectMetrics(ProjectIdentity(p, projectsByName, rootPath), p.Layer,
                beforeGraph.Incoming(p).Count, afterGraph.Incoming(p).Count, beforeGraph.Outgoing(p).Count, afterGraph.Outgoing(p).Count,
                Instability(beforeGraph.Incoming(p).Count, beforeGraph.Outgoing(p).Count), Instability(afterGraph.Incoming(p).Count, afterGraph.Outgoing(p).Count)))
            .OrderBy(m => m.Project, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Project, StringComparer.Ordinal).ToArray();
    }
    private static ArchitectureProposalBlastRadius ComputeBlastRadius(
        AnalysisResult result, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, HashSet<ProjectInfo> proposed,
        IReadOnlyList<(ProjectInfo From, ProjectInfo To)> added, IReadOnlyList<(ProjectInfo From, ProjectInfo To)> removed, ProposalGraph beforeGraph) {
        var affected = new HashSet<ProjectInfo>(proposed);
        foreach (var (from, to) in added.Concat(removed)) {
            affected.Add(from); affected.Add(to);
            foreach (var dep in beforeGraph.GetTransitiveDependents(from)) affected.Add(dep);
        }
        bool Belongs(string? projName, SourceLocation? loc) {
            if (loc is not null && !string.IsNullOrEmpty(result.RootPath) &&
                ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar))) is { } owner)
                return affected.Contains(owner);
            return !string.IsNullOrWhiteSpace(projName) && affected.Any(p => string.Equals(p.Name, projName, StringComparison.OrdinalIgnoreCase));
        }
        var impactedRequests = result.Requests.Where(r => Belongs(r.ProjectName, r.Location)).ToArray();
        return new ArchitectureProposalBlastRadius(affected.Select(p => ProjectIdentity(p, projectsByName, result.RootPath)).Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ThenBy(n => n, StringComparer.Ordinal).ToArray(), impactedRequests.Length,
            result.Handlers.Count(h => Belongs(h.ProjectName, h.Location)), result.Validators.Count(v => Belongs(v.ProjectName, v.Location)),
            result.Endpoints.Count(e => Belongs(e.ProjectName, e.Location)), result.DbContexts.Count(d => Belongs(d.ProjectName, d.Location)),
            impactedRequests.Select(r => r.FullName).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).Take(10).ToArray());
    }
    private static string[] CandidateFiles(IEnumerable<ProjectInfo> projects, string rootPath)
        => projects.Select(p => RelativeFile(p, rootPath)).OfType<string>().Order(StringComparer.Ordinal).ToArray();
    private static string ProjectIdentity(ProjectInfo p, IReadOnlyDictionary<string, List<ProjectInfo>> byName, string rootPath)
        => byName[p.Name].Count > 1 ? RelativeFile(p, rootPath) ?? p.Name : p.Name;
    private static string? RelativeFile(ProjectInfo p, string rootPath) => SourceLocation.FromLine(p.FilePath, rootPath, 1, 1)?.File;

    private sealed class ProposalGraph {
        private readonly Dictionary<ProjectInfo, HashSet<ProjectInfo>> _out, _in; private readonly Dictionary<ProjectInfo, string> _unresolved = new();
        public ProposalGraph(IReadOnlyList<ProjectInfo> scannedProjects, IReadOnlyDictionary<string, List<ProjectInfo>> byName) {
            var all = byName.Values.SelectMany(l => l).Distinct().ToArray();
            _out = all.ToDictionary(p => p, _ => new HashSet<ProjectInfo>());
            _in = all.ToDictionary(p => p, _ => new HashSet<ProjectInfo>());
            var byPath = new Dictionary<string, ProjectInfo>(PathComparer.Ordinal);
            foreach (var p in scannedProjects) if (!string.IsNullOrEmpty(p.FilePath)) byPath.TryAdd(Path.GetFullPath(p.FilePath), p);
            foreach (var p in scannedProjects) {
                if (p.ReferenceIncludes.Count > 0)
                    foreach (var inc in p.ReferenceIncludes)
                        if (MsBuildProjectLoader.ResolvePath(p.DirectoryPath, inc) is { } path && byPath.TryGetValue(path, out var target)) Add(p, target);
                        else _unresolved.TryAdd(p, inc);
                else
                    foreach (var name in p.ReferenceNames)
                        if (byName.TryGetValue(name, out var cands) && cands.Count == 1 && !string.IsNullOrEmpty(cands[0].FilePath)) Add(p, cands[0]);
                        else _unresolved.TryAdd(p, name);
            }
        }
        public bool Add(ProjectInfo from, ProjectInfo to) => !ReferenceEquals(from, to) && _out[from].Add(to) && _in[to].Add(from);
        public bool Remove(ProjectInfo from, ProjectInfo to) => _out[from].Remove(to) && _in[to].Remove(from);
        public IReadOnlyCollection<ProjectInfo> Outgoing(ProjectInfo p) => _out[p];
        public IReadOnlyCollection<ProjectInfo> Incoming(ProjectInfo p) => _in[p];
        public bool CanReach(ProjectInfo start, ProjectInfo dest) {
            if (ReferenceEquals(start, dest)) return true;
            var visited = new HashSet<ProjectInfo> { start };
            var queue = new Queue<ProjectInfo>(); queue.Enqueue(start);
            while (queue.TryDequeue(out var cur))
                foreach (var next in _out[cur])
                    if (ReferenceEquals(next, dest)) return true; else if (visited.Add(next)) queue.Enqueue(next);
            return false;
        }
        public IReadOnlyList<ProjectInfo> GetTransitiveDependents(ProjectInfo target) {
            var visited = new HashSet<ProjectInfo> { target };
            var queue = new Queue<ProjectInfo>(); queue.Enqueue(target);
            while (queue.TryDequeue(out var cur))
                foreach (var caller in _in[cur]) if (visited.Add(caller)) queue.Enqueue(caller);
            visited.Remove(target);
            return visited.ToArray();
        }
        public IEnumerable<KeyValuePair<ProjectInfo, List<ProjectInfo>>> FindShortestPaths(ProjectInfo seed, bool reverse, IReadOnlySet<ProjectInfo>? excluded)
        {
            var paths = new Dictionary<ProjectInfo, List<ProjectInfo>>();
            if (excluded?.Contains(seed) == true) return paths;
            paths[seed] = [seed];
            var queue = new Queue<ProjectInfo>(); queue.Enqueue(seed);
            var adj = reverse ? _in : _out;
            while (queue.TryDequeue(out var cur)) {
                var curPath = paths[cur];
                foreach (var next in adj[cur].OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, StringComparer.Ordinal)) {
                    if (excluded?.Contains(next) == true || paths.ContainsKey(next)) continue;
                    var np = reverse ? new List<ProjectInfo>(curPath.Count + 1) { next } : new List<ProjectInfo>(curPath);
                    if (reverse) np.AddRange(curPath); else np.Add(next);
                    paths[next] = np; queue.Enqueue(next);
                }
            }
            return paths.OrderBy(kv => kv.Key.Name, StringComparer.OrdinalIgnoreCase).ThenBy(kv => kv.Key.FilePath, StringComparer.Ordinal);
        }
        public (IReadOnlyList<ProjectInfo>? Path, (ProjectInfo Source, string Reference)? Unresolved, IReadOnlyCollection<ProjectInfo> Visited) FindPathWithVisited(ProjectInfo start, ProjectInfo dest)
        {
            var visited = new Dictionary<ProjectInfo, ProjectInfo?> { [start] = null };
            var queue = new Queue<ProjectInfo>(); queue.Enqueue(start);
            (ProjectInfo Source, string Reference)? unresolved = null;
            while (queue.TryDequeue(out var cur)) {
                if (cur == dest) {
                    var path = new List<ProjectInfo>();
                    for (ProjectInfo? step = cur; step is not null; step = visited[step]) path.Add(step);
                    path.Reverse();
                    return (path, unresolved, visited.Keys);
                }
                if (unresolved is null && _unresolved.TryGetValue(cur, out var r)) unresolved = (cur, r);
                foreach (var next in _out[cur].OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, StringComparer.Ordinal))
                    if (visited.TryAdd(next, cur)) queue.Enqueue(next);
            }
            return (null, unresolved, visited.Keys);
        }
    }
}
