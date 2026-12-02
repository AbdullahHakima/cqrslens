using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Propagates touched DbSet/entity labels to handlers across multi-hop unambiguous DI service and repository chains (max depth 4), computing class entity effects and deps lazily on demand.</summary>
internal static class TransitiveEntityLineageResolver {
    private const int MaxServiceHops = 4;
    public static void Resolve(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, TypeHierarchy? hierarchy = null)
    {
        if (result.DbContexts.Count == 0 || (result.Handlers.Count == 0 && result.NotificationHandlers.Count == 0)) return;
        var mappings = HandlerSliceAnalyzer.BuildDbSetMappings(result, parsedFiles);
        if (mappings.DbSetsByProperty.Count == 0 && mappings.DbSetsByEntity.Count == 0) return;
        var (resBySig, openById) = HandlerDbContextResolver.IndexResolutions(result.ServiceResolutions);
        var (classes, interfaces, classByFull, entryByClass) = HandlerDbContextResolver.IndexParsedTypes(parsedFiles);
        hierarchy ??= new TypeHierarchy(classes, interfaces);
        var handlerFullNames = result.Handlers.Select(h => h.FullName).Concat(result.NotificationHandlers.Select(nh => nh.FullName)).ToHashSet(StringComparer.Ordinal);
        var dbContextFullNames = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var depsCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var entitiesCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var emptyRepoEntities = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> GetDeps(CSharpScanner.ClassDecl decl) {
            if (depsCache.TryGetValue(decl.FullName, out var cached)) return cached;
            var deps = new List<string>();
            if (entryByClass.TryGetValue(decl, out var entry)) ReceiverTypeMapBuilder.Extract(decl, entry.File.Code, entry.Mask, entry.Scan.Classes, deps);
            return depsCache[decl.FullName] = deps;
        }
        List<string> GetDirectEntities(CSharpScanner.ClassDecl decl) {
            if (entitiesCache.TryGetValue(decl.FullName, out var cached)) return cached;
            var touched = new List<string>();
            if (decl.IsAbstract || handlerFullNames.Contains(decl.FullName) || dbContextFullNames.Contains(decl.FullName) || !entryByClass.TryGetValue(decl, out var entry))
                return entitiesCache[decl.FullName] = touched;
            var (file, scan, mask) = entry;
            void AddRepoMatches(string text) {
                foreach (var m in SafeMatches(GenericRepositoryRegex(), text)) {
                    var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                    if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, mappings.DbSetsByEntity) && mappings.DbSetsByEntity.TryGetValue(entitySimple, out var label))
                        AddUnique(touched, label);
                }
            }
            foreach (var typeRef in GetDeps(decl).Concat(CSharpScanner.SplitTopLevel(decl.BaseList))) AddRepoMatches(typeRef);
            if (decl.TypeParameters.Count == 0 && SafeMatch(NamedRepositoryRegex(), decl.Name) is { Success: true } named &&
                mappings.DbSetsByEntity.TryGetValue(named.Groups["entity"].Value, out var namedLabel))
                AddUnique(touched, namedLabel);
            var (bodyStart, bodyEnd) = (decl.BodySpan.Start, Math.Min(file.Code.Length, decl.BodySpan.End));
            if (bodyEnd > bodyStart) {
                var bodySpan = file.Code.AsSpan(bodyStart, bodyEnd - bodyStart);
                if (HandlerSliceAnalyzer.MightTouchDbSetInSpan(bodySpan, mappings.DbSetsByProperty, mappings.DbSetsByEntity)) {
                    var bodyText = mask.CodeOnly(bodyStart, bodyEnd - bodyStart);
                    Dictionary<string, string>? receiverTypes = null;
                    bool CheckReceiver(int abs) => ReferenceEquals(InnermostClass(scan.Classes, abs), decl) &&
                        ReceiverTypeMapBuilder.IsDbContextReceiver(ReceiverTypeMapBuilder.GetReceiverIdentifier(file.Code, abs),
                            receiverTypes ??= ReceiverTypeMapBuilder.Build(decl, file.Code, mask, scan.Classes, mappings.DbSetsByProperty, mappings.DbContextTypeNames, emptyRepoEntities),
                            mappings.DbContextTypeNames);
                    foreach (var m in SafeMatches(MemberAccessRegex(), bodyText))
                        if (mappings.DbSetsByProperty.TryGetValue(m.Groups["prop"].Value, out var label) && CheckReceiver(bodyStart + m.Index))
                            AddUnique(touched, label);
                    if (bodySpan.Contains("Set<", StringComparison.Ordinal)) {
                        foreach (var m in SafeMatches(DbContextSetMethodRegex(), bodyText)) {
                            if (!CheckReceiver(bodyStart + m.Index)) continue;
                            var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                            if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, mappings.DbSetsByEntity) && mappings.DbSetsByEntity.TryGetValue(entitySimple, out var label))
                                AddUnique(touched, label);
                        }
                    }
                }
            }
            return entitiesCache[decl.FullName] = touched;
        }
        var changed = false;
        foreach (var h in result.Handlers) {
            classByFull.TryGetValue(h.FullName, out var decl);
            if (EnrichHandlerTargets(h.Dependencies, decl, h.Namespace, h.TouchedEntities, hierarchy, resBySig, openById, classByFull, GetDeps, GetDirectEntities, mappings.DbSetsByEntity)) changed = true;
        }
        foreach (var nh in result.NotificationHandlers) {
            classByFull.TryGetValue(nh.FullName, out var decl);
            if (EnrichHandlerTargets(nh.Dependencies, decl, nh.Namespace, nh.TouchedEntities, hierarchy, resBySig, openById, classByFull, GetDeps, GetDirectEntities, mappings.DbSetsByEntity)) changed = true;
        }
        if (changed) HandlerSliceAnalyzer.RollupEffects(result);
    }
    private static bool EnrichHandlerTargets(
        IReadOnlyList<string> rootDependencies, CSharpScanner.ClassDecl? rootDecl, string rootNamespace, List<string> touchedEntities,
        TypeHierarchy hierarchy, IReadOnlyDictionary<string, ServiceResolution> resBySig, IReadOnlyDictionary<string, ServiceResolution> openById,
        IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classByFull, Func<CSharpScanner.ClassDecl, List<string>> getDeps,
        Func<CSharpScanner.ClassDecl, List<string>> getDirectEntities, Dictionary<string, string> dbSetsByEntity) {
        if (rootDependencies.Count == 0) return false;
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
                var target = HandlerDbContextResolver.LookupInterfaceResolution(dep, curNs, usings, containing, hierarchy, resBySig, openById) is { } res
                    ? (res.Implementation is not null && classByFull.TryGetValue(res.Implementation, out var impl) ? impl : null)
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
            var svcDeps = getDeps(svc);
            if (svcDeps.Count > 0) Process(svcDeps, svc, svc.Namespace, svc.Usings, svc.ContainingTypes, depth + 1);
        }
        return added;
    }
}
