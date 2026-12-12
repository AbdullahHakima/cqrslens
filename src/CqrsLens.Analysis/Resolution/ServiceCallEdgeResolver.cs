using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Stage 2 service resolution: method-body call edges between handlers/services and injected members.</summary>
internal static partial class ServiceCallEdgeResolver {
    [GeneratedRegex(@"(?<![\w.@])(?:this\s*\.\s*)?(?<receiver>@?[A-Za-z_]\w*)\s*[!?]?\s*\.\s*(?<method>[A-Za-z_]\w*)\s*(?:<[^;{}()]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InvocationRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WsRegex();
    public static void Build(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, TypeHierarchy? hierarchy = null)
    {
        if (parsedFiles.Count == 0) return;
        var (classes, interfaces, classByFull, _) = HandlerDbContextResolver.IndexParsedTypes(parsedFiles);
        if (classes.Count == 0) return;
        hierarchy ??= new TypeHierarchy(classes, interfaces);
        var (resBySig, openById) = HandlerDbContextResolver.IndexResolutions(result.ServiceResolutions);
        var contexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var sources = new HashSet<string>(result.Handlers.Select(h => h.FullName).Concat(result.NotificationHandlers.Select(h => h.FullName)), StringComparer.Ordinal);
        if (resBySig.Count > 0 || openById.Count > 0) {
            HashSet<string> injectedSigs = new(StringComparer.Ordinal), injectedIds = new(StringComparer.Ordinal);
            var deps = new List<string>();
            foreach (var (file, scan, mask) in parsedFiles) {
                foreach (var decl in scan.Classes) {
                    deps.Clear();
                    ReceiverTypeMapBuilder.Extract(decl, file.Code, mask, scan.Classes, deps);
                    foreach (var dep in deps) {
                        var (id, sig, _) = ResolveIfaceKey(dep, decl, hierarchy);
                        if (id.Length > 0) { injectedIds.Add(id); injectedSigs.Add(sig); }
                    }
                }
            }
            foreach (var res in resBySig.Values)
                if (res.Implementation is not null && classByFull.ContainsKey(res.Implementation) &&
                    (res.IsOpenGeneric ? injectedIds.Contains(res.Identity) : injectedSigs.Contains(res.Interface)))
                    sources.Add(res.Implementation);
        }
        sources.RemoveWhere(n => !classByFull.ContainsKey(n));
        if (sources.Count == 0) return;
        var edges = new Dictionary<(string From, string Via, string Method, string To), ServiceCallEdge>();
        foreach (var parsed in parsedFiles)
            foreach (var decl in parsed.Scan.Classes)
                if (sources.Contains(decl.FullName)) ScanClass(parsed, hierarchy, resBySig, openById, contexts, result, edges, decl);
        result.ServiceCallEdges.AddRange(edges.Values.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.Via, StringComparer.Ordinal)
            .ThenBy(e => e.Method, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal));
    }
    private static (string Id, string Sig, List<string> Args) ResolveIfaceKey(string dep, CSharpScanner.ClassDecl decl, TypeHierarchy hierarchy) {
        var (name, args) = CSharpScanner.ParseTypeReference(dep);
        if (name.Length == 0) return ("", "", args);
        var id = hierarchy.ResolveInterfaceReference(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out _)
                 ?? (args.Count > 0 ? CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(name), args.Count) : CSharpScanner.SimpleName(name));
        return (id, ServiceResolutionIndexBuilder.Signature(id, args.Count, args, false), args);
    }
    private static void ScanClass((SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask) parsed, TypeHierarchy hierarchy,
        IReadOnlyDictionary<string, ServiceResolution> resBySig, IReadOnlyDictionary<string, ServiceResolution> openById,
        IReadOnlySet<string> contexts, AnalysisResult result, Dictionary<(string From, string Via, string Method, string To), ServiceCallEdge> edges, CSharpScanner.ClassDecl decl)
    {
        var members = new List<(string Type, string Name)>();
        ReceiverTypeMapBuilder.ExtractParameters(decl, parsed.File.Code, parsed.Mask, parsed.Scan.Classes, members);
        if (members.Count == 0) return;
        var ctorTypes = members.Select(m => WsRegex().Replace(m.Type, "")).ToHashSet(StringComparer.Ordinal);
        foreach (var type in ctorTypes.OrderBy(t => t, StringComparer.Ordinal)) {
            if (!TryResolveTarget(type, decl, hierarchy, resBySig, openById, contexts, out var via, out var to) || to == decl.FullName) continue;
            result.ConstructorEdges.Add((decl.FullName, via, to, parsed.File.ProjectName,
                SourceLocation.Create(parsed.File.Path, result.RootPath, parsed.File.Code, decl.NameIndex)));
        }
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
            if (method.Length == 0 || !TryResolveTarget(memberType, decl, hierarchy, resBySig, openById, contexts, out var via, out var to) || to == decl.FullName) continue;
            edges.TryAdd((decl.FullName, via, method, to), new ServiceCallEdge {
                From = decl.FullName, Via = via, Method = method, To = to,
                ProjectName = parsed.File.ProjectName, Location = SourceLocation.Create(parsed.File.Path, result.RootPath, code, abs),
            });
        }
    }
    private static bool TryResolveTarget(string memberType, CSharpScanner.ClassDecl decl, TypeHierarchy hierarchy,
        IReadOnlyDictionary<string, ServiceResolution> resBySig, IReadOnlyDictionary<string, ServiceResolution> openById,
        IReadOnlySet<string> contexts, out string via, out string to) {
        via = to = "";
        var (name, args) = CSharpScanner.ParseTypeReference(memberType);
        if (name.Length == 0) return false;
        var (id, sig, _) = ResolveIfaceKey(memberType, decl, hierarchy);
        if (resBySig.TryGetValue(sig, out var res) || openById.TryGetValue(id, out res)) {
            if (res.Implementation is null || contexts.Contains(res.Implementation)) return false;
            (via, to) = (res.InterfaceName, res.Implementation);
            return true;
        }
        var classDecl = hierarchy.TryResolveClass(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out _);
        if (classDecl is null || contexts.Contains(classDecl.FullName)) return false;
        via = to = classDecl.FullName;
        return true;
    }
}
