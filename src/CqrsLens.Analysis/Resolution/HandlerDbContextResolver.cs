namespace CqrsLens;

/// <summary>Resolves handler -> DbContext dependencies across DI abstractions, IDbContextFactory&lt;T&gt;, open generics, and bounded multi-hop chains (fail-closed on ambiguity).</summary>
internal static class HandlerDbContextResolver {
    private const int MaxServiceHops = 4;
    private readonly record struct DependencyStepResult(DbContextInfo? Context, CSharpScanner.ClassDecl? NextClass, string? HopLabel, bool IncludeHopInChain);
    public static void Build(SystemEntrypointDiscovery.Context context) {
        var result = context.Result;
        if (result.DbContexts.Count == 0 || (result.Handlers.Count == 0 && result.NotificationHandlers.Count == 0)) return;
        var contextsByFull = context.DbContextsByFullName;
        var contextBySimple = new Dictionary<string, DbContextInfo?>(StringComparer.Ordinal);
        foreach (var ctx in contextsByFull.Values)
            if (!contextBySimple.TryAdd(ctx.Name, ctx)) contextBySimple[ctx.Name] = null;
        var hierarchy = context.Hierarchy;
        var classByFull = context.ClassByFullName;
        var edges = new List<ResolvedEdge>();
        foreach (var (fullName, ns, deps) in result.Handlers.Select(h => (h.FullName, h.Namespace, (IReadOnlyList<string>)h.Dependencies))
                     .Concat(result.NotificationHandlers.Select(nh => (nh.FullName, nh.Namespace, (IReadOnlyList<string>)nh.Dependencies)))) {
            classByFull.TryGetValue(fullName, out var handlerDecl);
            var (curNs, usings, containing) = (handlerDecl?.Namespace ?? ns, handlerDecl?.Usings ?? (IReadOnlyList<UsingDirective>)Array.Empty<UsingDirective>(), handlerDecl?.ContainingTypes ?? (IReadOnlyList<string>)Array.Empty<string>());
            var directContexts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dep in deps)
                if (ResolveDirectContext(dep, curNs, usings, containing, hierarchy, contextsByFull, contextBySimple) is { } dctx)
                    directContexts.Add(dctx.FullName);
            var queue = new Queue<(CSharpScanner.ClassDecl Class, List<string> Chain, int Depth)>();
            var queued = new HashSet<string>(StringComparer.Ordinal);
            void HandleStep(DependencyStepResult step, List<string>? prevChain, int depth) {
                if (step.Context is { } hit) {
                    if (depth > 0 && directContexts.Contains(hit.FullName)) return;
                    var fullChain = prevChain is null ? new List<string>() : new List<string>(prevChain);
                    if ((prevChain is null || step.IncludeHopInChain) && step.HopLabel is not null) fullChain.Add(step.HopLabel);
                    if (fullChain.Count > 0)
                        edges.Add(new ResolvedEdge { Kind = FlowEdgeKind.HandlerToDbContextResolved, From = fullName, Via = fullChain[0], ViaChain = fullChain.Count > 1 ? fullChain : null, To = hit.FullName, ProjectName = hit.ProjectName, Location = hit.Location });
                } else if (depth < MaxServiceHops && step.NextClass is { } next && queued.Add(next.FullName)) {
                    var nextChain = prevChain is null ? new List<string>() : new List<string>(prevChain);
                    if (step.HopLabel is not null) nextChain.Add(step.HopLabel);
                    nextChain.Add(next.FullName);
                    queue.Enqueue((next, nextChain, depth + 1));
                }
            }
            foreach (var dep in deps) HandleStep(ResolveStep(dep, curNs, usings, containing, 0, context, contextBySimple), null, 0);
            while (queue.Count > 0) {
                var (svc, chain, depth) = queue.Dequeue();
                foreach (var dep in context.Dependencies(svc))
                    HandleStep(ResolveStep(dep, svc.Namespace, svc.Usings, svc.ContainingTypes, depth, context, contextBySimple), chain, depth);
            }
        }
        result.ResolvedEdges.AddRange(edges.GroupBy(e => (e.Kind, e.From, e.To))
            .Select(g => g.OrderBy(e => e.ViaChain?.Count ?? 1).ThenBy(e => e.Via, StringComparer.Ordinal)
                .ThenBy(e => e.ViaChain is null ? "" : string.Join("->", e.ViaChain), StringComparer.Ordinal).First())
            .OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.Via, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal));
    }
    internal static (Dictionary<string, ServiceResolution> BySig, Dictionary<string, ServiceResolution> OpenById) IndexResolutions(IReadOnlyList<ServiceResolution> resolutions)
    {
        var bySig = new Dictionary<string, ServiceResolution>(StringComparer.Ordinal);
        var open = new Dictionary<string, ServiceResolution>(StringComparer.Ordinal);
        foreach (var r in resolutions) { bySig.TryAdd(r.Interface, r); if (r.IsOpenGeneric) open.TryAdd(r.Identity, r); }
        return (bySig, open);
    }
    private static DependencyStepResult ResolveStep(string dep, string curNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing, int depth,
        SystemEntrypointDiscovery.Context context, IReadOnlyDictionary<string, DbContextInfo?> contextBySimple) {
        var hierarchy = context.Hierarchy;
        var contextsByFull = context.DbContextsByFullName;
        var resBySig = context.ResolutionBySignature;
        var openById = context.OpenResolutionByIdentity;
        var (name, args) = CSharpScanner.ParseTypeReference(dep);
        if (name.Length == 0) return default;
        var simple = CSharpScanner.SimpleName(name);
        if (simple is "IDbContextFactory" or "DbContextFactory" && args.Count == 1) {
            var innerCtx = ResolveDirectContext(args[0], curNs, usings, containing, hierarchy, contextsByFull, contextBySimple);
            if (innerCtx is null && LookupInterfaceResolution(args[0], curNs, usings, containing, hierarchy, resBySig, openById)?.Implementation is { } imp)
                contextsByFull.TryGetValue(imp, out innerCtx);
            return innerCtx is not null ? new(innerCtx, null, $"{simple}<{innerCtx.Name}>", true) : default;
        }
        if (LookupInterfaceResolution(dep, curNs, usings, containing, hierarchy, resBySig, openById) is { } res)
            return res.Implementation is null ? default :
                   contextsByFull.TryGetValue(res.Implementation, out var ctx) ? new(ctx, null, res.InterfaceName, true) :
                   context.ClassByFullName.TryGetValue(res.Implementation, out var impl) ? new(null, impl, res.InterfaceName, false) : default;
        var decl = hierarchy.TryResolveClass(name, curNs, usings, containing, args.Count, out _);
        return decl is null ? default :
               contextsByFull.TryGetValue(decl.FullName, out var directCtx) ? (depth > 0 ? new(directCtx, null, directCtx.FullName, false) : default) :
               new(null, decl, null, false);
    }
    internal static ServiceResolution? LookupInterfaceResolution(
        string typeRef, string curNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing,
        TypeHierarchy hierarchy, IReadOnlyDictionary<string, ServiceResolution> resBySig, IReadOnlyDictionary<string, ServiceResolution> openById) {
        var (name, args) = CSharpScanner.ParseTypeReference(typeRef);
        if (name.Length == 0) return null;
        var identity = hierarchy.ResolveInterfaceReference(name, curNs, usings, containing, args.Count, out var ambig);
        if (ambig.Count > 0) return null;
        identity ??= args.Count > 0 ? CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(name), args.Count) : CSharpScanner.SimpleName(name);
        var sig = ServiceResolutionIndexBuilder.Signature(identity, args.Count, args, isOpen: false);
        return resBySig.TryGetValue(sig, out var res) ? res : args.Count > 0 && openById.TryGetValue(identity, out var openRes) ? openRes : null;
    }
    private static DbContextInfo? ResolveDirectContext(string typeRef, string curNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing,
        TypeHierarchy hierarchy, IReadOnlyDictionary<string, DbContextInfo> contextsByFull, IReadOnlyDictionary<string, DbContextInfo?> contextBySimple) {
        var (name, args) = CSharpScanner.ParseTypeReference(typeRef);
        if (name.Length == 0) return null;
        var decl = hierarchy.TryResolveClass(name, curNs, usings, containing, args.Count, out var ambig);
        if (ambig.Count > 0) return null;
        return decl is not null && contextsByFull.TryGetValue(decl.FullName, out var resolved) ? resolved
            : contextBySimple.TryGetValue(CSharpScanner.SimpleName(name), out var bySimple) ? bySimple : null;
    }
}
