namespace CqrsLens;

/// <summary>
/// Builds <see cref="AnalysisResult.Workspace"/>: the solutions of a multi-solution workspace, their roles, the deployable units
/// they form, and the evidence that links units across solutions (docs/design/cross-solution-microservices.md). Every input is a
/// solution file, a project evaluation or an already-computed system fact, so text and Roslyn modes agree by construction.
/// </summary>
internal static class WorkspaceTopologyBuilder {
    internal const string MicroservicesStyle = "Microservices / Distributed";
    private static readonly HashSet<string> SolutionExtensions = new(StringComparer.OrdinalIgnoreCase) { ".sln", ".slnx" };
    private static readonly HashSet<string> BusMarkers = new(StringComparer.Ordinal) { "MassTransit", "NServiceBus", "Rebus", "Brighter" };

    internal sealed record Solution(string Path, string FullPath, HashSet<ProjectInfo> Projects);

    internal sealed class Unit {
        public required string Name { get; set; }
        public List<Solution> Solutions { get; } = new();
        public HashSet<ProjectInfo> Projects { get; } = new();
        public WorkspaceUnitKind Kind { get; set; }
    }

    /// <summary>Pins links to projects and units; counts every refusal.</summary>
    internal sealed class Linker {
        private readonly AnalysisResult _result;
        private readonly Dictionary<string, List<ProjectInfo>> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ProjectInfo, List<Unit>> _unitsByProject = new();
        private readonly Dictionary<(WorkspaceLinkKind, string, string, string, string, string), WorkspaceLinkInfo> _links = new();
        public SortedDictionary<string, int> Refused { get; } = new(StringComparer.Ordinal);

        public Linker(AnalysisResult result, IReadOnlyList<Unit> units) {
            _result = result;
            foreach (var p in result.Projects) (_byName.TryGetValue(p.Name, out var l) ? l : (_byName[p.Name] = new())).Add(p);
            foreach (var u in units) foreach (var p in u.Projects) (_unitsByProject.TryGetValue(p, out var l) ? l : (_unitsByProject[p] = new())).Add(u);
        }

        public IEnumerable<WorkspaceLinkInfo> Links => _links.Values;
        public void Refuse(string reason) => Refused[reason] = Refused.GetValueOrDefault(reason) + 1;

        /// <summary>The project that owns a location (by path), when it has the expected name.</summary>
        public ProjectInfo? OwnerOf(SourceLocation? location, string? expectedName) {
            if (location is null || string.IsNullOrEmpty(location.File)) return null;
            var full = Path.Combine(_result.RootPath, location.File.Replace('/', Path.DirectorySeparatorChar));
            var owner = ProjectLocator.FindOwningProject(_result.Projects, full);
            return owner is not null && (expectedName is null || string.Equals(owner.Name, expectedName, StringComparison.OrdinalIgnoreCase)) ? owner : null;
        }

        /// <summary>
        /// The project a name refers to, seen from <paramref name="anchorDirectory"/>: the only project with that name, else the one whose
        /// directory shares the strictly longest path prefix with the anchor. A tie returns null and counts as <c>ambiguous-project</c>.
        /// </summary>
        public ProjectInfo? Resolve(string name, string anchorDirectory) {
            if (!_byName.TryGetValue(name, out var candidates)) return null;
            if (candidates.Count == 1) return candidates[0];
            var picked = PickNearest(candidates, anchorDirectory);
            if (picked is null) Refuse("ambiguous-project");
            return picked;
        }

        public Unit? UnitOf(ProjectInfo project, bool countRefusal = true) {
            if (!_unitsByProject.TryGetValue(project, out var units)) { if (countRefusal) Refuse("project-in-no-solution"); return null; }
            if (units.Count == 1) return units[0];
            if (countRefusal) Refuse("shared-project");
            return null;
        }

        /// <summary>Records a link when both projects sit in exactly one unit each and the units differ.</summary>
        public bool TryLink(WorkspaceLinkKind kind, ProjectInfo from, ProjectInfo to, string label, SourceLocation? location) {
            var fromUnit = UnitOf(from); var toUnit = UnitOf(to);
            if (fromUnit is null || toUnit is null || ReferenceEquals(fromUnit, toUnit)) return false;
            var key = (kind, fromUnit.Name, toUnit.Name, from.FilePath, to.FilePath, label);
            _links.TryAdd(key, new WorkspaceLinkInfo {
                Kind = kind, FromUnit = fromUnit.Name, ToUnit = toUnit.Name, FromProject = from.Name, ToProject = to.Name, Label = label, Location = location,
            });
            return true;
        }
    }

    /// <param name="explicitSolutions">Full paths of the solutions the user named; null means every solution under the root.</param>
    internal static void Build(SystemEntrypointDiscovery.Context context, IReadOnlyList<string>? explicitSolutions) {
        var result = context.Result;
        result.Workspace = null;
        var solutions = ReadSolutions(result, explicitSolutions);
        if (solutions.Count < 2) return;
        var profiles = new Dictionary<string, ServiceProfileInfo>(PathComparer.Ordinal);
        foreach (var p in result.ServiceProfiles) if (p.ProjectFilePath is { } f) profiles.TryAdd(Path.GetFullPath(f), p);
        ServiceRuntimeRole? RoleOf(ProjectInfo p) => profiles.TryGetValue(Path.GetFullPath(p.FilePath), out var sp) ? sp.RuntimeRole : null;
        bool IsHost(ProjectInfo p) => RoleOf(p) is ServiceRuntimeRole.Api or ServiceRuntimeRole.Worker or ServiceRuntimeRole.Ui;
        bool IsTest(ProjectInfo p) => RoleOf(p) == ServiceRuntimeRole.Tests || context.IsTestProject(p);

        var topology = new WorkspaceTopologyInfo();
        var roles = AssignRoles(solutions, IsHost, out var of);
        var units = FormUnits(solutions.Where(s => roles[s] == WorkspaceSolutionRole.Unit).ToList(), IsHost);
        foreach (var unit in units) {
            var nonTest = unit.Projects.Where(p => !IsTest(p)).ToList();
            unit.Kind = nonTest.Any(IsHost) ? WorkspaceUnitKind.Service
                : nonTest.Any(p => RoleOf(p) == ServiceRuntimeRole.Orchestrator) ? WorkspaceUnitKind.Orchestration
                : nonTest.Count > 0 ? WorkspaceUnitKind.Library : WorkspaceUnitKind.Tests;
        }
        NameUnits(units);
        var unitBySolution = units.SelectMany(u => u.Solutions.Select(s => (s, u))).ToDictionary(x => x.s, x => x.u);
        foreach (var s in solutions) {
            var info = new WorkspaceSolutionInfo {
                Path = s.Path, Role = roles[s], ProjectCount = s.Projects.Count, Unit = unitBySolution.TryGetValue(s, out var u) ? u.Name : null,
            };
            if (of.TryGetValue(s, out var targets)) info.Of.AddRange(targets.Select(t => t.Path));
            topology.Solutions.Add(info);
        }
        var projectUnitCount = new Dictionary<ProjectInfo, int>();
        foreach (var unit in units) foreach (var p in unit.Projects) projectUnitCount[p] = projectUnitCount.GetValueOrDefault(p) + 1;
        foreach (var unit in units.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)) {
            var info = new WorkspaceUnitInfo { Name = unit.Name, Kind = unit.Kind };
            info.Solutions.AddRange(unit.Solutions.Select(s => s.Path));
            info.Hosts.AddRange(SortedNames(unit.Projects.Where(p => !IsTest(p) && IsHost(p))));
            info.Projects.AddRange(SortedNames(unit.Projects));
            info.SharedProjects.AddRange(SortedNames(unit.Projects.Where(p => projectUnitCount[p] > 1)));
            topology.Units.Add(info);
        }

        var linker = new Linker(result, units);
        LinkIntegrationFlows(result, linker);
        LinkAspireOrchestration(context, linker);
        LinkConsumedContracts(result, linker, unit => unit.Kind == WorkspaceUnitKind.Service);
        foreach (var extra in ExtraLinkSources) extra(context, linker);
        topology.Links.AddRange(linker.Links.OrderBy(l => l.Kind).ThenBy(l => l.FromUnit, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.ToUnit, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.FromProject, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.ToProject, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Label, StringComparer.Ordinal)
            .ThenBy(l => l.Location?.File ?? "", StringComparer.Ordinal).ThenBy(l => l.Location?.Line ?? 0));
        foreach (var (reason, count) in linker.Refused) topology.RefusedLinks[reason] = count;
        BuildSystems(topology);
        result.Workspace = topology;
        if (topology.IsDistributed && !result.ArchitectureStyles.Contains(MicroservicesStyle)) result.ArchitectureStyles.Insert(0, MicroservicesStyle);
    }

    /// <summary>Link sources added by later steps (compose files, proto contracts); each reads only its own inputs.</summary>
    private static readonly Action<SystemEntrypointDiscovery.Context, Linker>[] ExtraLinkSources = [WorkspaceComposeLinks.Link, WorkspaceGrpcLinks.Link];

    internal static List<Solution> ReadSolutions(AnalysisResult result, IReadOnlyList<string>? explicitSolutions) {
        var list = new List<Solution>();
        if (string.IsNullOrWhiteSpace(result.RootPath) || !Directory.Exists(result.RootPath) || result.Projects.Count == 0) return list;
        var byPath = new Dictionary<string, ProjectInfo>(PathComparer.Ordinal);
        foreach (var p in result.Projects) byPath.TryAdd(Path.GetFullPath(p.FilePath), p);
        var files = explicitSolutions is not null
            ? explicitSolutions.Select(Path.GetFullPath).Where(f => SolutionExtensions.Contains(Path.GetExtension(f))).Distinct(PathComparer.Ordinal)
            : ScanFiles.For(result).Matching(SolutionExtensions);
        foreach (var file in files.OrderBy(f => Path.GetRelativePath(result.RootPath, f).Replace(Path.DirectorySeparatorChar, '/'), StringComparer.OrdinalIgnoreCase)) {
            SolutionScope scope;
            try { scope = SolutionFileReader.Read(file); } catch (InvalidDataException) { continue; }
            var projects = scope.ProjectPaths.Select(p => byPath.GetValueOrDefault(Path.GetFullPath(p))).OfType<ProjectInfo>().ToHashSet();
            if (projects.Count == 0) continue;
            list.Add(new Solution(Path.GetRelativePath(result.RootPath, file).Replace(Path.DirectorySeparatorChar, '/'), Path.GetFullPath(file), projects));
        }
        return list;
    }

    /// <summary>Duplicates first (same project set as an earlier solution), then aggregates (cover two solutions with disjoint hosts),
    /// then subsets (strictly inside one non-aggregate solution); everything else is a unit member.</summary>
    internal static Dictionary<Solution, WorkspaceSolutionRole> AssignRoles(IReadOnlyList<Solution> solutions, Func<ProjectInfo, bool> isHost,
        out Dictionary<Solution, List<Solution>> of) {
        of = new Dictionary<Solution, List<Solution>>();
        var roles = new Dictionary<Solution, WorkspaceSolutionRole>();
        var firstBySet = new Dictionary<string, Solution>(StringComparer.Ordinal);
        var distinct = new List<Solution>();
        foreach (var s in solutions) {
            var key = string.Join(";", s.Projects.Select(p => Path.GetFullPath(p.FilePath)).Order(StringComparer.Ordinal));
            if (firstBySet.TryGetValue(key, out var first)) { roles[s] = WorkspaceSolutionRole.Duplicate; of[s] = [first]; continue; }
            firstBySet[key] = s; distinct.Add(s);
        }
        var hosts = distinct.ToDictionary(s => s, s => s.Projects.Where(isHost).ToHashSet());
        var aggregates = new HashSet<Solution>();
        foreach (var s in distinct) {
            var inner = distinct.Where(t => !ReferenceEquals(t, s) && t.Projects.IsProperSubsetOf(s.Projects) && hosts[t].Count > 0).ToList();
            var covered = new List<Solution>();
            for (var i = 0; i < inner.Count; i++)
                for (var j = i + 1; j < inner.Count; j++)
                    if (!hosts[inner[i]].Overlaps(hosts[inner[j]])) {
                        if (!covered.Contains(inner[i])) covered.Add(inner[i]);
                        if (!covered.Contains(inner[j])) covered.Add(inner[j]);
                    }
            if (covered.Count < 2) continue;
            aggregates.Add(s); roles[s] = WorkspaceSolutionRole.Aggregate; of[s] = covered;
        }
        foreach (var s in distinct) {
            if (aggregates.Contains(s)) continue;
            var container = distinct.Where(t => !ReferenceEquals(t, s) && !aggregates.Contains(t) && s.Projects.IsProperSubsetOf(t.Projects))
                .OrderBy(t => t.Projects.Count).ThenBy(t => t.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (container is not null) { roles[s] = WorkspaceSolutionRole.Subset; of[s] = [container]; continue; }
            roles[s] = WorkspaceSolutionRole.Unit;
        }
        return roles;
    }

    /// <summary>Unit-member solutions that share a runnable host are one deployable unit (union-find, in path order).</summary>
    internal static List<Unit> FormUnits(IReadOnlyList<Solution> members, Func<ProjectInfo, bool> isHost) {
        var parent = Enumerable.Range(0, members.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        var hostOwner = new Dictionary<ProjectInfo, int>();
        for (var i = 0; i < members.Count; i++)
            foreach (var host in members[i].Projects.Where(isHost))
                if (hostOwner.TryGetValue(host, out var j)) { var (a, b) = (Find(i), Find(j)); if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b); }
                else hostOwner[host] = i;
        var units = new Dictionary<int, Unit>();
        for (var i = 0; i < members.Count; i++) {
            var root = Find(i);
            if (!units.TryGetValue(root, out var unit)) units[root] = unit = new Unit { Name = "" };
            unit.Solutions.Add(members[i]);
            unit.Projects.UnionWith(members[i].Projects);
        }
        return units.Values.ToList();
    }

    /// <summary>A unit is named after its first solution's file name; when two units would share a name, both use the solution path
    /// without extension instead.</summary>
    private static void NameUnits(List<Unit> units) {
        static string Stem(Solution s) => Path.GetFileNameWithoutExtension(s.Path);
        var counts = units.GroupBy(u => Stem(u.Solutions[0]), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var u in units) {
            var first = u.Solutions[0];
            u.Name = counts[Stem(first)] == 1 ? Stem(first) : first.Path[..^Path.GetExtension(first.Path).Length];
        }
    }

    private static void LinkIntegrationFlows(AnalysisResult result, Linker linker) {
        foreach (var flow in result.IntegrationFlows) {
            var kind = flow.Kind switch {
                IntegrationFlowKind.IntegrationEvent => WorkspaceLinkKind.IntegrationEvent, IntegrationFlowKind.HttpClient => WorkspaceLinkKind.HttpClient,
                IntegrationFlowKind.GrpcClient => WorkspaceLinkKind.GrpcClient, IntegrationFlowKind.AspireReference => WorkspaceLinkKind.AspireReference,
                _ => WorkspaceLinkKind.SharedDbContext,
            };
            var from = linker.OwnerOf(flow.Location, flow.FromProject);
            if (from is null) {
                // Without a location the source name is only trusted when it is unique.
                from = linker.Resolve(flow.FromProject, result.RootPath);
                if (from is null) continue;
            }
            var to = linker.Resolve(flow.ToProject, from.DirectoryPath);
            if (to is null) continue; // an infrastructure resource ("pg (PostgreSQL)") or an ambiguous name
            linker.TryLink(kind, from, to, flow.Label, flow.Location);
        }
    }

    /// <summary>One AppHost that adds projects from other units deploys them together: link the AppHost's unit to each of them.</summary>
    private static void LinkAspireOrchestration(SystemEntrypointDiscovery.Context context, Linker linker) {
        foreach (var (projectName, resourceName, location) in context.AspireProjectCalls) {
            if (linker.OwnerOf(location, null) is not { } appHost) continue;
            if (linker.Resolve(projectName, appHost.DirectoryPath) is not { } target) continue;
            linker.TryLink(WorkspaceLinkKind.AspireOrchestration, appHost, target, resourceName, location);
        }
    }

    /// <summary>
    /// A bus consumer in one service unit of a message declared in a project of another service unit, compiled against it through a
    /// package built from that project (<see cref="ProjectInfo.PublishedPackageId"/>) or a project reference. Without either reference
    /// the type match is not trusted (<c>unreferenced-contract</c>).
    /// </summary>
    private static void LinkConsumedContracts(AnalysisResult result, Linker linker, Func<Unit, bool> isServiceUnit) {
        var handlersByFullName = new Dictionary<string, List<SourceLocation?>>(StringComparer.Ordinal);
        foreach (var h in result.NotificationHandlers) (handlersByFullName.TryGetValue(h.FullName, out var l) ? l : (handlersByFullName[h.FullName] = new())).Add(h.Location);
        foreach (var h in result.Handlers) (handlersByFullName.TryGetValue(h.FullName, out var l) ? l : (handlersByFullName[h.FullName] = new())).Add(h.Location);
        var byPath = new Dictionary<string, ProjectInfo>(PathComparer.Ordinal);
        foreach (var p in result.Projects) byPath.TryAdd(Path.GetFullPath(p.FilePath), p);
        var messages = result.Notifications.Where(n => n.ViaMarker is { } m && BusMarkers.Contains(m)).Select(n => (n.FullName, n.Name, n.Location, (IReadOnlyList<string>)n.Handlers))
            .Concat(result.Requests.Where(r => r.ViaMarker is { } m && BusMarkers.Contains(m)).Select(r => (r.FullName, r.Name, r.Location, (IReadOnlyList<string>)r.Handlers)));
        foreach (var (_, name, location, handlers) in messages) {
            if (linker.OwnerOf(location, null) is not { } declaring || linker.UnitOf(declaring, countRefusal: false) is not { } producerUnit || !isServiceUnit(producerUnit)) continue;
            foreach (var handlerName in handlers.Distinct(StringComparer.Ordinal)) {
                if (!handlersByFullName.TryGetValue(handlerName, out var locations)) continue;
                var owners = locations.Select(l => linker.OwnerOf(l, null)).OfType<ProjectInfo>().Distinct().ToList();
                var consumer = owners.Count == 1 ? owners[0] : PickNearest(owners, declaring.DirectoryPath);
                if (consumer is null) { if (owners.Count > 1) linker.Refuse("ambiguous-project"); continue; }
                if (linker.UnitOf(consumer, countRefusal: false) is not { } consumerUnit || ReferenceEquals(consumerUnit, producerUnit) || !isServiceUnit(consumerUnit)) continue;
                var viaPackage = consumer.PackageReferences.Contains(declaring.PublishedPackageId, StringComparer.OrdinalIgnoreCase);
                var viaProject = !viaPackage && ReferencesTransitively(consumer, declaring, byPath);
                if (!viaPackage && !viaProject) { linker.Refuse("unreferenced-contract"); continue; }
                var handlerLocation = locations.FirstOrDefault(l => ReferenceEquals(linker.OwnerOf(l, null), consumer));
                linker.TryLink(viaPackage ? WorkspaceLinkKind.ContractPackage : WorkspaceLinkKind.ContractProject, declaring, consumer, name, handlerLocation);
            }
        }
    }

    internal static bool ReferencesTransitively(ProjectInfo from, ProjectInfo target, IReadOnlyDictionary<string, ProjectInfo> byPath) {
        var seen = new HashSet<ProjectInfo> { from };
        var queue = new Queue<ProjectInfo>([from]);
        var targetPath = Path.GetFullPath(target.FilePath);
        while (queue.Count > 0) {
            var p = queue.Dequeue();
            foreach (var include in p.ReferenceIncludes) {
                string full;
                try { full = Path.GetFullPath(Path.Combine(p.DirectoryPath, include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar))); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (PathComparer.Ordinal.Equals(full, targetPath)) return true;
                if (byPath.TryGetValue(full, out var next) && seen.Add(next)) queue.Enqueue(next);
            }
        }
        return false;
    }

    /// <summary>The candidate whose directory shares the strictly longest path prefix (in segments) with the anchor; null on a tie.</summary>
    internal static ProjectInfo? PickNearest(IReadOnlyList<ProjectInfo> candidates, string anchorDirectory) {
        var anchor = Segments(anchorDirectory);
        ProjectInfo? best = null; int bestScore = -1; var tie = false;
        foreach (var c in candidates) {
            var segs = Segments(c.DirectoryPath);
            var n = 0;
            while (n < anchor.Length && n < segs.Length && PathComparer.Ordinal.Equals(anchor[n], segs[n])) n++;
            if (n > bestScore) { best = c; bestScore = n; tie = false; }
            else if (n == bestScore) tie = true;
        }
        return tie ? null : best;
        static string[] Segments(string path) => Path.GetFullPath(path).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Connected components over units through links; a component with two or more service units is distributed.</summary>
    private static void BuildSystems(WorkspaceTopologyInfo topology) {
        var names = topology.Units.Select(u => u.Name).ToList();
        var index = names.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i, StringComparer.OrdinalIgnoreCase);
        var parent = Enumerable.Range(0, names.Count).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        foreach (var link in topology.Links) {
            var (a, b) = (Find(index[link.FromUnit]), Find(index[link.ToUnit]));
            if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
        }
        foreach (var group in Enumerable.Range(0, names.Count).GroupBy(Find).OrderBy(g => g.Key)) {
            var members = group.Select(i => topology.Units[i]).ToList();
            var services = members.Count(u => u.Kind == WorkspaceUnitKind.Service);
            if (services == 0) continue;
            var system = new WorkspaceSystemInfo { Distributed = services >= 2 };
            system.Units.AddRange(members.Select(u => u.Name));
            topology.Systems.Add(system);
        }
    }

    private static IEnumerable<string> SortedNames(IEnumerable<ProjectInfo> projects)
        => projects.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
}
