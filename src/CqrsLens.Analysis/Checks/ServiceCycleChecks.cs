namespace CqrsLens;

/// <summary>Detects unambiguous circular dependencies between scanned production services/classes from constructor dependencies and resolved service calls, excluding test projects and self-edges.</summary>
internal static class ServiceCycleChecks {
    private const int MaxCyclesPerScc = 20, MaxCycleLength = 25;
    internal static void Run(AnalysisResult result, List<CheckFinding> findings) {
        if (result.ServiceCallEdges.Count == 0 && result.ConstructorEdges.Count == 0) return;
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        var dbContexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var resolutionsBySig = new Dictionary<string, ServiceResolution>(StringComparer.Ordinal);
        var ambiguousSigs = new HashSet<string>(StringComparer.Ordinal);
        var uniqueByIfaceName = new Dictionary<string, ServiceResolution?>(StringComparer.Ordinal);
        var ambiguousIfaces = new HashSet<string>(StringComparer.Ordinal);
        var typeMetadata = new Dictionary<string, (string? ProjectName, SourceLocation? Location)>(StringComparer.Ordinal);
        foreach (var sr in result.ServiceResolutions) {
            if (!resolutionsBySig.TryGetValue(sr.Interface, out var prevSig)) resolutionsBySig[sr.Interface] = sr;
            else if (!string.Equals(prevSig.Implementation, sr.Implementation, StringComparison.Ordinal) || sr.IsAmbiguous || prevSig.IsAmbiguous) ambiguousSigs.Add(sr.Interface);
            if (!uniqueByIfaceName.TryGetValue(sr.InterfaceName, out var ex)) uniqueByIfaceName[sr.InterfaceName] = sr;
            else if (ex is not null) uniqueByIfaceName[sr.InterfaceName] = null;
            if (sr.IsAmbiguous || string.IsNullOrWhiteSpace(sr.Implementation)) {
                ambiguousSigs.Add(sr.Interface);
                if (!sr.Interface.Contains('<', StringComparison.Ordinal)) ambiguousIfaces.Add(sr.InterfaceName);
            }
            foreach (var c in sr.Candidates)
                if (c.DeclaredInScan && c.Location is not null) typeMetadata.TryAdd(c.Type, (InferProjectName(result, c.Location), c.Location));
        }
        foreach (var h in result.Handlers) typeMetadata.TryAdd(h.FullName, (h.ProjectName, h.Location));
        foreach (var nh in result.NotificationHandlers) typeMetadata.TryAdd(nh.FullName, (nh.ProjectName, nh.Location));
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var edgeInfo = new Dictionary<(string From, string To), (string? ProjectName, SourceLocation? Location)>();
        var dependencies = result.ServiceCallEdges.Select(e => (e.From, e.Via, e.To, e.ProjectName, e.Location))
            .Concat(result.ConstructorEdges);
        foreach (var edge in dependencies.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal)
                     .ThenBy(e => e.Via, StringComparer.Ordinal)) {
            if (string.IsNullOrWhiteSpace(edge.From) || string.IsNullOrWhiteSpace(edge.To)) continue;
            var fromProject = edge.ProjectName ?? InferProjectName(result, edge.Location) ?? (typeMetadata.TryGetValue(edge.From, out var fm) ? fm.ProjectName : null);
            if ((!string.IsNullOrWhiteSpace(fromProject) && testProjects.Contains(fromProject)) ||
                IsAmbiguousInterface(edge.Via, resolutionsBySig, uniqueByIfaceName, ambiguousSigs, ambiguousIfaces) ||
                !TryResolveTargetType(edge.To, resolutionsBySig, uniqueByIfaceName, ambiguousSigs, out var target) ||
                string.Equals(edge.From, target, StringComparison.Ordinal) || dbContexts.Contains(edge.From) || dbContexts.Contains(target) ||
                (typeMetadata.TryGetValue(target, out var tm) && !string.IsNullOrWhiteSpace(tm.ProjectName) && testProjects.Contains(tm.ProjectName)))
                continue;
            if (!adjacency.TryGetValue(edge.From, out var neighbors)) adjacency[edge.From] = neighbors = new List<string>();
            if (!neighbors.Contains(target, StringComparer.Ordinal)) { neighbors.Add(target); edgeInfo[(edge.From, target)] = (fromProject, edge.Location); }
            adjacency.TryAdd(target, new List<string>());
            typeMetadata.TryAdd(edge.From, (fromProject, edge.Location));
        }
        if (adjacency.Count < 2) return;
        foreach (var list in adjacency.Values) list.Sort(StringComparer.Ordinal);
        var reportedCycles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scc in ProjectLayerChecks.FindStronglyConnectedComponents(adjacency.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray(), adjacency, StringComparer.Ordinal))
        {
            if (scc.Count < 2) continue;
            scc.Sort(StringComparer.Ordinal);
            ProjectLayerChecks.EnumerateElementaryCycles(scc, adjacency, StringComparer.Ordinal, MaxCyclesPerScc, MaxCycleLength,
                ring => EmitServiceCycle(ring, edgeInfo, typeMetadata, reportedCycles, findings));
        }
    }
    private static bool IsAmbiguousInterface(string via, Dictionary<string, ServiceResolution> bySig, Dictionary<string, ServiceResolution?> byName,
        HashSet<string> ambigSigs, HashSet<string> ambigIfaces) {
        if (string.IsNullOrWhiteSpace(via)) return false;
        if (ambigSigs.Contains(via)) return true;
        if (bySig.TryGetValue(via, out var sigSr)) return sigSr.IsAmbiguous || string.IsNullOrWhiteSpace(sigSr.Implementation);
        if (ambigIfaces.Contains(via)) return true;
        return byName.TryGetValue(via, out var nameSr) && nameSr is not null && (nameSr.IsAmbiguous || string.IsNullOrWhiteSpace(nameSr.Implementation));
    }
    private static bool TryResolveTargetType(string rawTarget, Dictionary<string, ServiceResolution> bySig, Dictionary<string, ServiceResolution?> byName,
        HashSet<string> ambigSigs, out string resolved) {
        resolved = string.Empty;
        if (ambigSigs.Contains(rawTarget)) return false;
        if (bySig.TryGetValue(rawTarget, out var sigSr))
        { if (sigSr.IsAmbiguous || string.IsNullOrWhiteSpace(sigSr.Implementation)) return false; resolved = sigSr.Implementation; return true; }
        if (byName.TryGetValue(rawTarget, out var nameSr) && nameSr is not null)
        { if (nameSr.IsAmbiguous || string.IsNullOrWhiteSpace(nameSr.Implementation)) return false; resolved = nameSr.Implementation; return true; }
        resolved = rawTarget;
        return true;
    }
    private static string? InferProjectName(AnalysisResult result, SourceLocation? location) => location is null || string.IsNullOrEmpty(result.RootPath) ? null
           : ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, location.File.Replace('/', Path.DirectorySeparatorChar)))?.Name;
    private static void EmitServiceCycle(
        IReadOnlyList<string> ring, Dictionary<(string From, string To), (string? ProjectName, SourceLocation? Location)> edgeInfo,
        Dictionary<string, (string? ProjectName, SourceLocation? Location)> typeMetadata, HashSet<string> reportedCycles, List<CheckFinding> findings) {
        if (ring.Count < 2) return;
        var (canonical, cycleKey) = ProjectLayerChecks.CanonicalizeCycle(ring, StringComparer.Ordinal);
        if (!reportedCycles.Add(cycleKey)) return;
        string? projectName = null; SourceLocation? location = null;
        if (edgeInfo.TryGetValue((canonical[0], canonical[1]), out var firstEdge)) (projectName, location) = firstEdge;
        if ((projectName is null || location is null) && typeMetadata.TryGetValue(canonical[0], out var meta)) { projectName ??= meta.ProjectName; location ??= meta.Location; }
        findings.Add(new CheckFinding(CheckSeverity.Warning, ArchitectureChecker.CircularServiceDependencyCode,
            $"Circular service dependency detected: {cycleKey}. Extract a shared abstraction, introduce an event boundary, or invert one dependency to break the cycle.",
            Target: cycleKey, Location: location, ProjectName: projectName));
    }
}
