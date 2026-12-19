using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Propagates touched DbSet/entity labels to handlers across multi-hop unambiguous DI service and repository chains (max depth 4), computing class entity effects and deps lazily on demand.</summary>
internal static class TransitiveEntityLineageResolver {
    private const int MaxServiceHops = 4;
    public static void Resolve(SystemEntrypointDiscovery.Context context, HandlerSliceAnalyzer.DbSetMappings mappings) {
        var result = context.Result;
        if (result.DbContexts.Count == 0 || (result.Handlers.Count == 0 && result.NotificationHandlers.Count == 0)) return;
        if (mappings.DbSetsByProperty.Count == 0 && mappings.DbSetsByEntity.Count == 0) return;
        var handlerFullNames = result.Handlers.Select(h => h.FullName).Concat(result.NotificationHandlers.Select(nh => nh.FullName)).ToHashSet(StringComparer.Ordinal);
        var entitiesCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var emptyRepoEntities = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> GetDirectEntities(CSharpScanner.ClassDecl decl) {
            if (entitiesCache.TryGetValue(decl.FullName, out var cached)) return cached;
            var touched = new List<string>();
            if (decl.IsAbstract || handlerFullNames.Contains(decl.FullName) || context.DbContextsByFullName.ContainsKey(decl.FullName) || !context.FileByClass.TryGetValue(decl, out var entry))
                return entitiesCache[decl.FullName] = touched;
            var (file, scan, mask) = entry;
            void AddRepoMatches(string text) {
                foreach (var m in SafeMatches(GenericRepositoryRegex(), text)) {
                    var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                    if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, mappings.DbSetsByEntity) && mappings.DbSetsByEntity.TryGetValue(entitySimple, out var label))
                        AddUnique(touched, label);
                }
            }
            foreach (var typeRef in context.Dependencies(decl).Concat(CSharpScanner.SplitTopLevel(decl.BaseList))) AddRepoMatches(typeRef);
            if (decl.TypeParameters.Count == 0 && SafeMatch(NamedRepositoryRegex(), decl.Name) is { Success: true } named &&
                mappings.DbSetsByEntity.TryGetValue(named.Groups["entity"].Value, out var namedLabel))
                AddUnique(touched, namedLabel);
            HandlerSliceAnalyzer.ScanRepositoryTouches(file, scan, mask, decl, mappings, emptyRepoEntities, touched, mappedOnly: true);
            return entitiesCache[decl.FullName] = touched;
        }
        var changed = false;
        foreach (var (name, ns, dependencies, touched) in result.Handlers.Select(h => (h.FullName, h.Namespace, h.Dependencies, h.TouchedEntities))
            .Concat(result.NotificationHandlers.Select(h => (h.FullName, h.Namespace, h.Dependencies, h.TouchedEntities)))) {
            context.ClassByFullName.TryGetValue(name, out var decl);
            changed |= EnrichHandlerTargets(dependencies, decl, ns, touched, context, GetDirectEntities);
        }
        if (changed) HandlerSliceAnalyzer.RollupEffects(result);
    }
    private static bool EnrichHandlerTargets(
        IReadOnlyList<string> rootDependencies, CSharpScanner.ClassDecl? rootDecl, string rootNamespace, List<string> touchedEntities,
        SystemEntrypointDiscovery.Context context, Func<CSharpScanner.ClassDecl, List<string>> getDirectEntities) {
        if (rootDependencies.Count == 0) return false;
        var dbSetsByEntity = context.DbSetsByEntity;
        var hierarchy = context.Hierarchy;
        var added = false;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(CSharpScanner.ClassDecl Class, int Depth)>();
        void Process(IReadOnlyList<string> deps, CSharpScanner.ClassDecl? scopeDecl, string curNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing, int nextDepth)
        {
            foreach (var dep in deps) {
                if (scopeDecl is not null) {
                    foreach (var m in SafeMatches(GenericRepositoryRegex(), dep)) {
                        var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                        if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, scopeDecl, dbSetsByEntity) &&
                            dbSetsByEntity.TryGetValue(entitySimple, out var label) && !touchedEntities.Contains(label, StringComparer.Ordinal))
                        { touchedEntities.Add(label); added = true; }
                    }
                }
                var (name, args) = CSharpScanner.ParseTypeReference(dep);
                if (name.Length == 0) continue;
                var target = HandlerDbContextResolver.LookupInterfaceResolution(dep, curNs, usings, containing, hierarchy, context.ResolutionBySignature, context.OpenResolutionByIdentity) is { } res
                    ? (res.Implementation is not null && context.ClassByFullName.TryGetValue(res.Implementation, out var impl) ? impl : null)
                    : hierarchy.TryResolveClass(name, curNs, usings, containing, args.Count, out _);
                if (target is null || !visited.Add(target.FullName)) continue;
                foreach (var label in getDirectEntities(target))
                    if (!touchedEntities.Contains(label, StringComparer.Ordinal)) { touchedEntities.Add(label); added = true; }
                if (nextDepth <= MaxServiceHops) queue.Enqueue((target, nextDepth));
            }
        }
        Process(rootDependencies, rootDecl, rootNamespace, (IReadOnlyList<UsingDirective>?)rootDecl?.Usings ?? Array.Empty<UsingDirective>(), (IReadOnlyList<string>?)rootDecl?.ContainingTypes ?? Array.Empty<string>(), 1);
        while (queue.Count > 0) {
            var (svc, depth) = queue.Dequeue();
            var svcDeps = context.Dependencies(svc);
            if (svcDeps.Count > 0) Process(svcDeps, svc, svc.Namespace, svc.Usings, svc.ContainingTypes, depth + 1);
        }
        return added;
    }
}
