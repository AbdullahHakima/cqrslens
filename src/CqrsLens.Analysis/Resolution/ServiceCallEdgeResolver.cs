using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Stage 2 service resolution: method-body call edges between handlers/services and injected members.</summary>
internal static partial class ServiceCallEdgeResolver {
    [GeneratedRegex(@"(?<![\w.@])(?:this\s*\.\s*)?(?<receiver>@?[A-Za-z_]\w*)\s*[!?]?\s*\.\s*(?<method>[A-Za-z_]\w*)\s*(?:<[^;{}()]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InvocationRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WsRegex();
    public static void Build(SystemEntrypointDiscovery.Context context) {
        if (context.Classes.Count == 0) return;
        var result = context.Result;
        var classByFull = context.ClassByFullName;
        var sources = new HashSet<string>(result.Handlers.Select(h => h.FullName).Concat(result.NotificationHandlers.Select(h => h.FullName)), StringComparer.Ordinal);
        if (context.ResolutionBySignature.Count > 0) {
            HashSet<string> injectedSigs = new(StringComparer.Ordinal), injectedIds = new(StringComparer.Ordinal);
            foreach (var decl in context.Classes) {
                foreach (var dep in context.Dependencies(decl)) {
                    var (id, sig) = ResolveIfaceKey(dep, decl, context.Hierarchy);
                    if (id.Length == 0) continue;
                    injectedIds.Add(id);
                    injectedSigs.Add(sig);
                }
            }
            foreach (var res in context.ResolutionBySignature.Values)
                if (res.Implementation is not null && classByFull.ContainsKey(res.Implementation) &&
                    (res.IsOpenGeneric ? injectedIds.Contains(res.Identity) : injectedSigs.Contains(res.Interface)))
                    sources.Add(res.Implementation);
        }
        sources.RemoveWhere(n => !classByFull.ContainsKey(n));
        if (sources.Count == 0) return;
        var edges = new Dictionary<(string From, string Via, string Method, string To), ServiceCallEdge>();
        foreach (var decl in context.Classes)
            if (sources.Contains(decl.FullName)) ScanClass(context, edges, decl);
        result.ServiceCallEdges.AddRange(edges.Values.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.Via, StringComparer.Ordinal)
            .ThenBy(e => e.Method, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal));
    }
    private static (string Id, string Sig) ResolveIfaceKey(string dep, CSharpScanner.ClassDecl decl, TypeHierarchy hierarchy) {
        var (name, args) = CSharpScanner.ParseTypeReference(dep);
        if (name.Length == 0) return ("", "");
        var id = hierarchy.ResolveInterfaceReference(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out _)
                 ?? (args.Count > 0 ? CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(name), args.Count) : CSharpScanner.SimpleName(name));
        return (id, ServiceResolutionIndexBuilder.Signature(id, args.Count, args, false));
    }
    private static void ScanClass(SystemEntrypointDiscovery.Context context,
        Dictionary<(string From, string Via, string Method, string To), ServiceCallEdge> edges, CSharpScanner.ClassDecl decl) {
        var parsed = context.FileByClass[decl];
        var result = context.Result;
        var members = new List<(string Type, string Name)>();
        ReceiverTypeMapBuilder.ExtractParameters(decl, parsed.File.Code, parsed.Mask, parsed.Scan.Classes, members);
        if (members.Count == 0) return;
        var ctorTypes = members.Select(m => WsRegex().Replace(m.Type, "")).ToHashSet(StringComparer.Ordinal);
        var targets = new Dictionary<string, (string Via, string To)>(StringComparer.Ordinal);
        foreach (var type in ctorTypes.OrderBy(t => t, StringComparer.Ordinal)) {
            if (!TryResolveTarget(type, decl, context, out var via, out var to) || to == decl.FullName) continue;
            targets.Add(type, (via, to));
            result.ConstructorEdges.Add((decl.FullName, via, to, parsed.File.ProjectName,
                SourceLocation.Create(parsed.File.Path, result.RootPath, parsed.File.Code, decl.NameIndex)));
        }
        if (targets.Count == 0) return;
        ReceiverTypeMapBuilder.CollectClassLevelDeclarations(decl, parsed.File.Code, parsed.Mask, parsed.Scan.Classes, members);
        foreach (var p in decl.Properties) {
            var nt = WsRegex().Replace(p.Type, "");
            if (p.Name.Length > 0 && !members.Contains((nt, p.Name))) members.Add((nt, p.Name));
        }
        var typeByMember = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (t, n) in members) {
            var nt = WsRegex().Replace(t, "");
            if (n.Length > 0 && t.Length > 0 && ctorTypes.Contains(nt)) typeByMember.TryAdd(n, nt);
        }
        if (typeByMember.Count == 0) return;
        var code = parsed.File.Code;
        var (bodyStart, bodyEnd) = (Math.Clamp(decl.BodySpan.Start, 0, code.Length), Math.Clamp(decl.BodySpan.End, Math.Clamp(decl.BodySpan.Start, 0, code.Length), code.Length));
        if (bodyEnd <= bodyStart) return;
        foreach (var m in DeepSliceSyntax.SafeMatches(InvocationRegex(), parsed.Mask.CodeOnly(bodyStart, bodyEnd - bodyStart))) {
            var abs = bodyStart + m.Index;
            if (!ReferenceEquals(DeepSliceSyntax.InnermostClass(parsed.Scan.Classes, abs), decl)) continue;
            if (!typeByMember.TryGetValue(m.Groups["receiver"].Value.TrimStart('@'), out var memberType)) continue;
            var method = m.Groups["method"].Value;
            if (method.Length == 0 || !targets.TryGetValue(memberType, out var target)) continue;
            var (via, to) = target;
            edges.TryAdd((decl.FullName, via, method, to), new ServiceCallEdge {
                From = decl.FullName, Via = via, Method = method, To = to,
                ProjectName = parsed.File.ProjectName, Location = SourceLocation.Create(parsed.File.Path, result.RootPath, code, abs),
            });
        }
    }
    private static bool TryResolveTarget(string memberType, CSharpScanner.ClassDecl decl, SystemEntrypointDiscovery.Context context,
        out string via, out string to) {
        var hierarchy = context.Hierarchy;
        via = to = "";
        var (name, args) = CSharpScanner.ParseTypeReference(memberType);
        if (name.Length == 0) return false;
        var (id, sig) = ResolveIfaceKey(memberType, decl, hierarchy);
        if (context.ResolutionBySignature.TryGetValue(sig, out var res) || context.OpenResolutionByIdentity.TryGetValue(id, out res)) {
            if (res.Implementation is null || context.DbContextsByFullName.ContainsKey(res.Implementation)) return false;
            (via, to) = (res.InterfaceName, res.Implementation);
            return true;
        }
        var classDecl = hierarchy.TryResolveClass(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out _);
        if (classDecl is null || context.DbContextsByFullName.ContainsKey(classDecl.FullName)) return false;
        via = to = classDecl.FullName;
        return true;
    }
}
