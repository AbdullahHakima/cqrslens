using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Discovers cross-project integration flows across integration events, Aspire wiring, HTTP/gRPC clients, and shared DbContexts.</summary>
internal static partial class IntegrationFlowDiscovery {
    [GeneratedRegex(@"(?:(?:\bvar|\bI?ResourceBuilder\s*<[^>]*>)\s+(?<var>[A-Za-z_]\w*)\s*=\s*)?(?<receiver>[A-Za-z_]\w*)\s*\.\s*Add(?:Dotnet)?Project\s*(?:<\s*(?<projType>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>)?\s*\(\s*(?:name\s*:\s*)?@?""(?<resName>[^""]+)""(?:\s*,\s*(?:projectPath\s*:\s*)?@?""(?<projPath>[^""]+)"")?", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AspireAddProjectRegex();

    [GeneratedRegex(@"(?:\bvar\s+)?(?<var>[A-Za-z_]\w*)\s*=\s*(?<receiver>[A-Za-z_]\w*)\s*\.\s*Add(?<kind>Postgres|PostgresDatabase|Npgsql|SqlServer|MySql|Sqlite|MongoDB|Redis|Garnet|Valkey|RabbitMQ|Kafka|AzureServiceBus|ServiceBus|AzureStorage|Storage|AzureBlobStorage|AzureQueueStorage|AzureCosmosDB|CosmosDB|Keycloak|Seq|MailDev|Orleans|Elasticsearch|Qdrant|Milvus|ConnectionString|Parameter|Container|Executable|NpmApp|Dockerfile|Database)\s*(?:<[^>]*>)?\s*\(\s*@?""(?<resName>[^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AspireAddResourceRegex();

    [GeneratedRegex(@"\.\s*AddDatabase\s*\(\s*@?""(?<dbName>[^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ChainedAddDatabaseRegex();

    [GeneratedRegex(@"\.\s*WithReference\s*\(\s*(?<arg>[^)]+?)\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AspireWithReferenceRegex();

    [GeneratedRegex(@"\.\s*(?<kind>AddHttpClient|AddGrpcClient)\s*(?:<\s*(?<targs>[^;{}()]+?)\s*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ClientRegistrationRegex();

    [GeneratedRegex(@"""(?<scheme>[a-zA-Z][a-zA-Z0-9+.-]*)://(?<host>[A-Za-z0-9_.-]+)(?::\d+)?(?:/[^""]*)?""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ServiceUriRegex();

    [GeneratedRegex(@"^@?""(?<name>[^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex LeadingStringLiteralRegex();
    private static readonly string[] ConsumerInterfaces = ["IIntegrationEventHandler", "IConsumer", "IHandleMessages", "IEventHandler"];
    private static readonly HashSet<string> LoopbackHosts = new(StringComparer.OrdinalIgnoreCase)
        { "localhost", "127.0.0.1", "0.0.0.0", "::1", "[::1]", "example.com", "api.example.com" };

    private sealed record ConsumerTarget(string ProjectName, string DeclFullName, string SimpleName, string? ResolvedFullName, bool IsTopic);
    private sealed record ProjectVar(string ProjectName, string ResourceName);
    private sealed record InfraVar(string DisplayName, string ResourceName, string Tech);
    public static void Discover(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        AnalysisResult result, TypeHierarchy? hierarchy = null) => Discover(SystemEntrypointDiscovery.CreateContext(parsedFiles, result, hierarchy));
    internal static void Discover(SystemEntrypointDiscovery.Context context) {
        var flows = new List<IntegrationFlowEdge>();
        DiscoverIntegrationEventFlows(context, flows);
        var aspireResourceToProject = DiscoverAspireReferenceFlows(context, flows);
        DiscoverClientFlows(context, aspireResourceToProject, flows);
        DiscoverSharedDbContextFlows(context, flows);
        // Project names repeat across copies of one system (book chapters, before/after exercises); the owning project file of the
        // source location keeps one edge per copy, so the workspace topology can pin each to its own solution.
        var deduped = new Dictionary<(IntegrationFlowKind Kind, string From, string To, string Label, string? Msg, string? Owner), IntegrationFlowEdge>();
        var ownerCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? OwnerOf(SourceLocation? location) {
            if (location is null || string.IsNullOrEmpty(location.File)) return null;
            if (ownerCache.TryGetValue(location.File, out var cached)) return cached;
            var full = Path.Combine(context.Result.RootPath, location.File.Replace('/', Path.DirectorySeparatorChar));
            return ownerCache[location.File] = ProjectLocator.FindOwningProject(context.Result.Projects, full)?.FilePath;
        }
        foreach (var edge in flows) deduped.TryAdd((edge.Kind, edge.FromProject, edge.ToProject, edge.Label, edge.MessageType, OwnerOf(edge.Location)), edge);
        context.Result.IntegrationFlows.AddRange(deduped.Values.OrderBy(f => f.Kind).ThenBy(f => f.FromProject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.ToProject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Label, StringComparer.Ordinal).ThenBy(f => f.MessageType ?? "", StringComparer.Ordinal));
    }
    private static void DiscoverIntegrationEventFlows(SystemEntrypointDiscovery.Context context, List<IntegrationFlowEdge> flows) {
        var consumers = CollectConsumerTargets(context);
        if (consumers.Count == 0) return;
        Dictionary<string, List<ConsumerTarget>> byFull = new(StringComparer.Ordinal),
            bySimple = new(StringComparer.Ordinal), byTopic = new(StringComparer.Ordinal);
        static void AddIndex(Dictionary<string, List<ConsumerTarget>> dict, string key, ConsumerTarget c)
            => (dict.TryGetValue(key, out var l) ? l : (dict[key] = new())).Add(c);
        foreach (var c in consumers) {
            if (c.IsTopic) { AddIndex(byTopic, c.SimpleName, c); continue; }
            if (!string.IsNullOrEmpty(c.ResolvedFullName)) AddIndex(byFull, c.ResolvedFullName, c);
            AddIndex(bySimple, c.SimpleName, c);
        }
        foreach (var hit in context.GetPublishedEvents()) {
            if (string.IsNullOrWhiteSpace(hit.ProjectName)) continue;
            // A generic envelope (EventEnvelope<CartFinalized>) names its wrapper, not its payload: matching on the wrapper's
            // simple name would wire every handler of any envelope, so the publish stays unlinked.
            if (!hit.IsTopic && hit.TypeArgumentCount > 0) continue;
            var matched = hit.IsTopic ? (byTopic.TryGetValue(hit.EventSimpleName, out var t) ? t : null)
                : (!string.IsNullOrEmpty(hit.ResolvedFullName) && byFull.TryGetValue(hit.ResolvedFullName, out var ex) && ex.Count > 0 ? ex
                    : (bySimple.TryGetValue(hit.EventSimpleName, out var sm) && sm.Count > 0 ? sm : null));
            if (matched is not { Count: > 0 }) continue;
            var cross = matched.Where(c => !string.Equals(c.ProjectName, hit.ProjectName, StringComparison.OrdinalIgnoreCase)).ToList();
            var targets = cross.Count > 0 ? cross : matched.Where(c => !string.Equals(c.DeclFullName, hit.SenderFullName, StringComparison.Ordinal)).ToList();
            foreach (var target in targets) {
                flows.Add(new IntegrationFlowEdge {
                    Kind = IntegrationFlowKind.IntegrationEvent, FromProject = hit.ProjectName, ToProject = target.ProjectName,
                    Label = hit.EventSimpleName, MessageType = hit.ResolvedFullName ?? hit.EventSimpleName, Location = hit.Location,
                });
            }
        }
    }
    private static List<ConsumerTarget> CollectConsumerTargets(SystemEntrypointDiscovery.Context context) {
        var list = new List<ConsumerTarget>();
        var seen = new HashSet<(string Project, string DeclFullName, string Simple, bool IsTopic)>();
        foreach (var ep in context.Result.SystemEntrypoints) {
            if (ep.Kind != SystemEntrypointKind.MessageConsumer || string.IsNullOrWhiteSpace(ep.ProjectName) || string.IsNullOrWhiteSpace(ep.RouteOrTrigger))
                continue;
            var isTopic = ep.Name.Contains('.', StringComparison.Ordinal);
            var classSimple = isTopic ? ep.Name[..ep.Name.IndexOf('.')] : ep.Name;
            var declFullName = ep.Name;
            string? resolvedMsg = null;
            if (!isTopic && context.ClassesBySimpleName.TryGetValue(classSimple, out var candidates) &&
                candidates.FirstOrDefault(c => context.FileByClass.TryGetValue(c, out var e) &&
                    string.Equals(e.File.ProjectName, ep.ProjectName, StringComparison.OrdinalIgnoreCase)) is { } owner) {
                declFullName = owner.FullName;
                resolvedMsg = ResolveConsumedMessageFullName(context, owner, ep.RouteOrTrigger);
            }
            if (seen.Add((ep.ProjectName, declFullName, ep.RouteOrTrigger, isTopic)))
                list.Add(new ConsumerTarget(ep.ProjectName, declFullName, ep.RouteOrTrigger, resolvedMsg, isTopic));
        }
        return list;
    }
    private static string? ResolveConsumedMessageFullName(SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl consumerDecl, string simpleTarget)
    {
        foreach (var root in ConsumerInterfaces)
            foreach (var args in CSharpScanner.ExtractAllGenericArguments(consumerDecl.BaseList, root)) {
                if (args.Count < 1) continue;
                var (name, typeArgs) = CSharpScanner.ParseTypeReference(args[0]);
                if (!string.Equals(CSharpScanner.SimpleName(name), simpleTarget, StringComparison.Ordinal)) continue;
                if (context.Hierarchy.TryResolveClass(name, consumerDecl.Namespace, consumerDecl.Usings, consumerDecl.ContainingTypes, typeArgs.Count, out _) is { } resolved)
                    return resolved.FullName;
            }
        return null;
    }
    private static Dictionary<string, string> DiscoverAspireReferenceFlows(SystemEntrypointDiscovery.Context context, List<IntegrationFlowEdge> flows) {
        var aspireResourceToProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, _, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || !IsAspireFile(context, file, mask)) continue;
            var fileDir = Path.GetDirectoryName(file.Path) ?? context.Result.RootPath;
            var projectVars = new Dictionary<string, ProjectVar>(StringComparer.Ordinal);
            var infraVars = new Dictionary<string, InfraVar>(StringComparer.Ordinal);
            var resToInfra = new Dictionary<string, InfraVar>(StringComparer.OrdinalIgnoreCase);
            var resToProj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projectCalls = new List<(int Index, string ProjectName, string ResourceName)>();
            foreach (var m in DeepSliceSyntax.SafeMatches(AspireAddResourceRegex(), file.Code)) {
                if (!mask.IsCode(m.Index)) continue;
                var varName = m.Groups["var"].Value;
                var resName = m.Groups["resName"].Value;
                var kind = m.Groups["kind"].Value;
                var tech = NormalizeAspireInfraTech(kind, m.Groups["receiver"].Value, infraVars);
                var infra = new InfraVar($"{resName} ({tech})", resName, tech);
                if (!string.IsNullOrEmpty(varName)) {
                    var stmtEnd = FindStatementEnd(file.Code, mask, m.Index + m.Length);
                    var dbMatch = !string.Equals(kind, "Database", StringComparison.Ordinal)
                        ? DeepSliceSyntax.SafeMatch(ChainedAddDatabaseRegex(), file.Code[(m.Index + m.Length)..stmtEnd]) : Match.Empty;
                    if (dbMatch.Success) {
                        var dbName = dbMatch.Groups["dbName"].Value;
                        var dbInfra = new InfraVar($"{dbName} ({tech})", dbName, tech);
                        infraVars[varName] = dbInfra; resToInfra.TryAdd(dbName, dbInfra);
                    } else infraVars[varName] = infra;
                }
                resToInfra.TryAdd(resName, infra);
            }
            foreach (var m in DeepSliceSyntax.SafeMatches(AspireAddProjectRegex(), file.Code)) {
                if (!mask.IsCode(m.Index)) continue;
                var resName = m.Groups["resName"].Value;
                var resolved = m.Groups["projType"].Success && m.Groups["projType"].Value.Length > 0
                    ? ResolveAspireProjectType(context, m.Groups["projType"].Value) : (m.Groups["projPath"].Success && m.Groups["projPath"].Value.Length > 0
                        ? ResolveProjectByPath(context, fileDir, m.Groups["projPath"].Value) : null);
                if (string.IsNullOrEmpty(resolved)) continue;
                if (m.Groups["var"].Value is { Length: > 0 } varName) projectVars[varName] = new ProjectVar(resolved, resName);
                resToProj.TryAdd(resName, resolved);
                aspireResourceToProject.TryAdd(resName, resolved);
                projectCalls.Add((m.Index, resolved, resName));
                context.AspireProjectCalls.Add((resolved, resName, SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, m.Index)));
            }
            foreach (var m in DeepSliceSyntax.SafeMatches(AspireWithReferenceRegex(), file.Code)) {
                if (!mask.IsCode(m.Index)) continue;
                var fromProj = ResolveWithReferenceOwner(file.Code, mask, m.Index, projectVars, infraVars, projectCalls);
                if (string.IsNullOrEmpty(fromProj)) continue;
                var openParen = file.Code.IndexOf('(', m.Index);
                if (openParen < 0) continue;
                var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                var innerRaw = closeParen > openParen ? file.Code[(openParen + 1)..closeParen] : m.Groups["arg"].Value;
                var argRaw = closeParen > openParen ? mask.CodeOnly(openParen + 1, closeParen - openParen - 1).Trim() : innerRaw.Trim();
                var loc = SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, m.Index);
                if (DeepSliceSyntax.SafeMatch(LeadingStringLiteralRegex(), innerRaw.TrimStart()) is { Success: true } sm) {
                    var refName = sm.Groups["name"].Value;
                    if (resToProj.TryGetValue(refName, out var tp) && !string.Equals(fromProj, tp, StringComparison.OrdinalIgnoreCase))
                        flows.Add(new() { Kind = IntegrationFlowKind.AspireReference, FromProject = fromProj, ToProject = tp, Label = refName, Location = loc });
                    else if (resToInfra.TryGetValue(refName, out var ti))
                        flows.Add(new() { Kind = IntegrationFlowKind.AspireReference, FromProject = fromProj, ToProject = ti.DisplayName, Label = ti.ResourceName, Location = loc });
                    continue;
                }
                var argIdent = ExtractLeadingIdentifier(argRaw);
                if (argIdent.Length == 0) continue;
                if (projectVars.TryGetValue(argIdent, out var pv) && !string.Equals(fromProj, pv.ProjectName, StringComparison.OrdinalIgnoreCase))
                    flows.Add(new() { Kind = IntegrationFlowKind.AspireReference, FromProject = fromProj, ToProject = pv.ProjectName, Label = pv.ResourceName, Location = loc });
                else if (infraVars.TryGetValue(argIdent, out var iv))
                    flows.Add(new() { Kind = IntegrationFlowKind.AspireReference, FromProject = fromProj, ToProject = iv.DisplayName, Label = iv.ResourceName, Location = loc });
            }
        }
        return aspireResourceToProject;
    }
    private static string? ResolveWithReferenceOwner(string code, SourceMask mask, int withRefIndex,
        Dictionary<string, ProjectVar> projectVars, Dictionary<string, InfraVar> infraVars,
        List<(int Index, string ProjectName, string ResourceName)> projectCalls) {
        var stmtStart = 0;
        for (var i = withRefIndex - 1; i >= 0; i--)
            if (mask.IsCode(i) && code[i] is ';' or '{' or '}') { stmtStart = i + 1; break; }
        var rootIdent = ExtractLeadingIdentifier(mask.CodeOnly(stmtStart, withRefIndex - stmtStart).TrimStart());
        if (rootIdent.Length > 0) {
            if (infraVars.ContainsKey(rootIdent)) return null;
            if (projectVars.TryGetValue(rootIdent, out var pv)) return pv.ProjectName;
        }
        foreach (var (idx, projName, _) in projectCalls)
            if (idx >= stmtStart && idx < withRefIndex) return projName;
        return null;
    }
    private static void DiscoverClientFlows(
        SystemEntrypointDiscovery.Context context, Dictionary<string, string> aspireResourceToProject, List<IntegrationFlowEdge> flows) {
        var uniqueProjects = BuildUniqueNormalizedProjectMap(context);
        var uniqueGrpcStems = BuildUniqueGrpcServiceProjectMap(context);
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || string.IsNullOrWhiteSpace(file.ProjectName) ||
                (!mask.ContainsCodeToken("AddHttpClient") && !mask.ContainsCodeToken("AddGrpcClient")))
                continue;
            var fromProj = file.ProjectName;
            foreach (var match in DeepSliceSyntax.SafeMatches(ClientRegistrationRegex(), file.Code)) {
                if (!mask.IsCode(match.Index)) continue;
                var isGrpc = string.Equals(match.Groups["kind"].Value, "AddGrpcClient", StringComparison.Ordinal);
                var openParen = match.Index + match.Length - 1;
                var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                if (closeParen < 0) continue;
                var fullCall = file.Code[openParen..FindStatementEnd(file.Code, mask, closeParen + 1)];
                var typeArgs = match.Groups["targs"].Success ? CSharpScanner.SplitTopLevel(match.Groups["targs"].Value) : [];
                var clientType = typeArgs.Count > 0 ? typeArgs[^1] : null;
                var namedClient = typeArgs.Count == 0 && DeepSliceSyntax.SafeMatch(LeadingStringLiteralRegex(), file.Code[(openParen + 1)..closeParen].TrimStart()) is { Success: true } sm
                    ? sm.Groups["name"].Value : null;
                var currentNs = DeepSliceSyntax.InnermostClass(scan.Classes, match.Index)?.Namespace ?? scan.Namespace;
                var targetProj = ResolveClientTargetProject(context, fromProj, isGrpc, typeArgs, namedClient, fullCall,
                    currentNs, scan.Usings, aspireResourceToProject, uniqueProjects, uniqueGrpcStems);
                if (string.IsNullOrEmpty(targetProj) || string.Equals(targetProj, fromProj, StringComparison.OrdinalIgnoreCase)) continue;
                flows.Add(new IntegrationFlowEdge {
                    Kind = isGrpc ? IntegrationFlowKind.GrpcClient : IntegrationFlowKind.HttpClient, FromProject = fromProj, ToProject = targetProj,
                    Label = (clientType is not null ? CSharpScanner.UnqualifiedTypeName(clientType) : null) ?? namedClient ?? targetProj,
                    MessageType = clientType, Location = SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index),
                });
            }
        }
    }
    private static string? ResolveClientTargetProject(SystemEntrypointDiscovery.Context context, string fromProject, bool isGrpc, List<string> typeArgs,
        string? namedClient, string fullCallText, string currentNs, IReadOnlyList<UsingDirective> usings,
        Dictionary<string, string> aspireMap, Dictionary<string, string?> uniqueProjects, Dictionary<string, string?> uniqueGrpc) {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAddHost(string name) {
            if (string.IsNullOrWhiteSpace(name) || LoopbackHosts.Contains(name)) return;
            if (aspireMap.TryGetValue(name, out var at) && !string.Equals(at, fromProject, StringComparison.OrdinalIgnoreCase)) { candidates.Add(at); return; }
            if (context.ProjectsByName.TryGetValue(name, out var ex) && !context.IsTestProject(ex.Name) && !string.Equals(ex.Name, fromProject, StringComparison.OrdinalIgnoreCase)) { candidates.Add(ex.Name); return; }
            var norm = NormalizeProjectKey(name);
            if (norm.Length > 0 && uniqueProjects.TryGetValue(norm, out var up) && up is not null && !string.Equals(up, fromProject, StringComparison.OrdinalIgnoreCase))
                candidates.Add(up);
        }
        foreach (var uriMatch in DeepSliceSyntax.SafeMatches(ServiceUriRegex(), fullCallText)) TryAddHost(uriMatch.Groups["host"].Value);
        if (candidates.Count == 1) return candidates.First();
        if (candidates.Count > 1) return null;
        if (!string.IsNullOrWhiteSpace(namedClient)) {
            TryAddHost(namedClient);
            if (candidates.Count == 1) return candidates.First();
            if (candidates.Count > 1) return null;
        }
        if (isGrpc && typeArgs.Count > 0) {
            var (name, _) = CSharpScanner.ParseTypeReference(typeArgs[^1]);
            var ns = CSharpScanner.NamespaceOfType(name);
            foreach (var rawStem in new[] { StripSuffix(CSharpScanner.SimpleName(name), "Client"), ns.Length > 0 ? CSharpScanner.SimpleName(ns) : "" })
                if (rawStem.Length > 0 && uniqueGrpc.TryGetValue(rawStem, out var gp) && gp is not null && !string.Equals(gp, fromProject, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(gp);
            if (candidates.Count == 1) return candidates.First();
            if (candidates.Count > 1) return null;
        }
        if (!isGrpc && typeArgs.Count > 0) {
            foreach (var rawType in typeArgs) {
                var (name, args) = CSharpScanner.ParseTypeReference(rawType);
                if (context.Hierarchy.TryResolveClass(name, currentNs, usings, Array.Empty<string>(), args.Count, out _) is { } decl &&
                    context.FileByClass.TryGetValue(decl, out var entry) && !context.IsTestProject(entry.File.ProjectName) &&
                    !string.IsNullOrEmpty(entry.File.ProjectName) && !string.Equals(entry.File.ProjectName, fromProject, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(entry.File.ProjectName);
            }
            if (candidates.Count == 1) return candidates.First();
        }
        return null;
    }
    private static void DiscoverSharedDbContextFlows(SystemEntrypointDiscovery.Context context, List<IntegrationFlowEdge> flows) {
        if (context.Result.DbContexts.Count == 0) return;
        var usageByDb = new Dictionary<string, Dictionary<string, SourceLocation?>>(StringComparer.Ordinal);
        void RecordUsage(string dbFull, string? projName, SourceLocation? loc) {
            if (string.IsNullOrWhiteSpace(projName) || context.IsTestProject(projName)) return;
            (usageByDb.TryGetValue(dbFull, out var pm) ? pm : (usageByDb[dbFull] = new(StringComparer.OrdinalIgnoreCase))).TryAdd(projName, loc);
        }
        foreach (var ep in context.Result.SystemEntrypoints)
            if (ep.ExecutionStyle != SystemExecutionStyle.Cqrs)
                foreach (var ctxFull in ep.TouchedDbContexts) RecordUsage(ctxFull, ep.ProjectName, ep.Location);
        void RecordFlowEdge(string from, string to) {
            if (context.ClassByFullName.TryGetValue(from, out var fd) && context.FileByClass.TryGetValue(fd, out var fe))
                RecordUsage(to, fe.File.ProjectName, SourceLocation.Create(fe.File.Path, context.Result.RootPath, fe.File.Code, fd.NameIndex));
        }
        foreach (var e in context.Result.FlowEdges) if (e.Kind == FlowEdgeKind.HandlerToDbContext) RecordFlowEdge(e.From, e.To);
        foreach (var e in context.Result.ResolvedEdges) if (e.Kind == FlowEdgeKind.HandlerToDbContextResolved) RecordFlowEdge(e.From, e.To);
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || string.IsNullOrWhiteSpace(file.ProjectName)) continue;
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || context.DbContextsByFullName.ContainsKey(decl.FullName) ||
                    decl.BaseRawNames.Any(b => b is "Migration" || b.StartsWith("IDesignTimeDbContextFactory", StringComparison.Ordinal))) continue;
                var deps = new List<string>(SystemEntrypointDiscovery.Context.GetClassDependencies(decl, file.Code, mask, scan.Classes));
                foreach (var p in decl.Properties) if (p.Type.Length > 0) DeepSliceSyntax.AddUnique(deps, p.Type);
                var loc = SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, decl.NameIndex);
                foreach (var dep in deps) {
                    var (name, args) = CSharpScanner.ParseTypeReference(dep);
                    var simple = CSharpScanner.SimpleName(name);
                    if (simple is "IDbContextFactory" or "DbContextFactory" && args.Count == 1 &&
                        SystemDependencyTracer.ResolveConcreteDbContext(context, args[0], decl.Namespace, decl.Usings, decl.ContainingTypes) is { } inner)
                    { RecordUsage(inner.FullName, file.ProjectName, loc); continue; }
                    if (SystemDependencyTracer.ResolveConcreteDbContext(context, dep, decl.Namespace, decl.Usings, decl.ContainingTypes) is { } direct)
                    { RecordUsage(direct.FullName, file.ProjectName, loc); continue; }
                    var sr = SystemDependencyTracer.LookupResolution(context, dep, decl.Namespace, decl.Usings, decl.ContainingTypes);
                    if (sr?.Implementation is not null && context.DbContextsByFullName.ContainsKey(sr.Implementation))
                        RecordUsage(sr.Implementation, file.ProjectName, loc);
                }
            }
        }
        foreach (var ctx in context.Result.DbContexts) {
            if (string.IsNullOrWhiteSpace(ctx.ProjectName) || context.IsTestProject(ctx.ProjectName) || !usageByDb.TryGetValue(ctx.FullName, out var users))
                continue;
            var valid = users.Where(kv => context.ProjectsByName.TryGetValue(kv.Key, out var pi) &&
                (string.Equals(pi.Name, ctx.ProjectName, StringComparison.OrdinalIgnoreCase) || pi.ReferenceNames.Contains(ctx.ProjectName, StringComparer.OrdinalIgnoreCase)))
                .Select(kv => (Project: context.ProjectsByName[kv.Key].Name, Location: kv.Value)).ToList();
            if (valid.Count < 2) continue;
            foreach (var (proj, loc) in valid)
                if (!string.Equals(proj, ctx.ProjectName, StringComparison.OrdinalIgnoreCase))
                    flows.Add(new() { Kind = IntegrationFlowKind.SharedDbContext, FromProject = proj, ToProject = ctx.ProjectName, Label = ctx.Name, MessageType = ctx.FullName, Location = loc });
        }
    }
    private static bool IsAspireFile(SystemEntrypointDiscovery.Context context, SourceFile file, SourceMask mask)
        => (!string.IsNullOrEmpty(file.ProjectName) && context.ProjectsByName.TryGetValue(file.ProjectName, out var proj) &&
            ((!string.IsNullOrEmpty(proj.Sdk) && proj.Sdk.Contains("Aspire", StringComparison.OrdinalIgnoreCase)) ||
             proj.PackageReferences.Any(p => p.StartsWith("Aspire.Hosting", StringComparison.OrdinalIgnoreCase)))) ||
           mask.ContainsCodeToken("DistributedApplication.CreateBuilder") || mask.ContainsCodeToken("AddProject<") ||
           mask.ContainsCodeToken("AddDotnetProject") || mask.ContainsCodeToken("AddProject(");
    private static string NormalizeAspireInfraTech(string kind, string receiver, Dictionary<string, InfraVar> infraVars)
        => string.Equals(kind, "Database", StringComparison.Ordinal) ? (infraVars.TryGetValue(receiver, out var p) ? p.Tech : "Database") : kind switch {
            "Postgres" or "PostgresDatabase" or "Npgsql" => "PostgreSQL", "SqlServer" => "SQL Server", "MySql" => "MySQL", "Sqlite" => "SQLite",
            "MongoDB" => "MongoDB", "AzureServiceBus" or "ServiceBus" => "Azure Service Bus",
            "AzureStorage" or "Storage" or "AzureBlobStorage" or "AzureQueueStorage" => "Azure Storage", "AzureCosmosDB" or "CosmosDB" => "Cosmos DB",
            _ => kind,
        };
    private static string? ResolveAspireProjectType(SystemEntrypointDiscovery.Context context, string rawType) {
        var type = rawType.Trim();
        if (type.StartsWith("global::", StringComparison.Ordinal)) type = type[8..];
        type = type.StartsWith("Projects.", StringComparison.Ordinal) ? type["Projects.".Length..] : CSharpScanner.SimpleName(type);
        if (context.ProjectsByName.TryGetValue(type, out var exact)) return exact.Name;
        var norm = type.Replace('.', '_').Replace('-', '_');
        var matches = context.Result.Projects
            .Where(p => string.Equals(p.Name.Replace('.', '_').Replace('-', '_').Replace(' ', '_'), norm, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
    private static string? ResolveProjectByPath(SystemEntrypointDiscovery.Context context, string baseDirectory, string relativePath) {
        if (MsBuildProjectLoader.ResolvePath(baseDirectory, relativePath) is not { } full) return null;
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        var matched = context.Result.Projects.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.FilePath), trimmed, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.DirectoryPath)), trimmed, StringComparison.OrdinalIgnoreCase));
        if (matched is not null) return matched.Name;
        var leaf = Path.GetFileName(trimmed);
        var stem = leaf.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(leaf) : leaf;
        return context.ProjectsByName.TryGetValue(stem, out var byName) ? byName.Name : null;
    }
    private static Dictionary<string, string?> BuildUniqueNormalizedProjectMap(SystemEntrypointDiscovery.Context context) {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in context.Result.Projects) {
            if (context.IsTestProject(p.Name) || NormalizeProjectKey(p.Name) is not { Length: > 0 } key) continue;
            map[key] = !map.TryGetValue(key, out var existing) ? p.Name : (existing is not null && !string.Equals(existing, p.Name, StringComparison.OrdinalIgnoreCase) ? null : existing);
        }
        return map;
    }
    private static Dictionary<string, string?> BuildUniqueGrpcServiceProjectMap(SystemEntrypointDiscovery.Context context) {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void AddStem(string stem, string proj) {
            if (stem.Length > 0) map[stem] = !map.TryGetValue(stem, out var ex) ? proj : (ex is not null && !string.Equals(ex, proj, StringComparison.OrdinalIgnoreCase) ? null : ex);
        }
        foreach (var ep in context.Result.SystemEntrypoints) {
            if (ep.Kind != SystemEntrypointKind.Grpc || string.IsNullOrWhiteSpace(ep.ProjectName)) continue;
            var className = ep.RouteOrTrigger.Contains('.', StringComparison.Ordinal) ? ep.RouteOrTrigger[..ep.RouteOrTrigger.IndexOf('.')] : ep.Name;
            AddStem(StripSuffix(className, "Service"), ep.ProjectName);
            AddStem(className, ep.ProjectName);
            if (context.ClassesBySimpleName.TryGetValue(className, out var decls))
                foreach (var d in decls) foreach (var bt in d.BaseTypeNames)
                    if (CSharpScanner.SimpleName(bt) is { } sb && sb.EndsWith("Base", StringComparison.Ordinal))
                        AddStem(StripSuffix(sb, "Base"), ep.ProjectName);
        }
        return map;
    }
    private static string NormalizeProjectKey(string name) => name.Replace(".", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)
               .Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
    private static string StripSuffix(string value, string suffix)
        => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && value.Length > suffix.Length ? value[..^suffix.Length] : value;
    private static string ExtractLeadingIdentifier(string text) {
        var s = text.TrimStart();
        var end = 0;
        while (end < s.Length && (char.IsLetterOrDigit(s[end]) || s[end] == '_')) end++;
        return end > 0 && !char.IsDigit(s[0]) ? s[..end] : "";
    }
    private static int FindStatementEnd(string code, SourceMask mask, int start) {
        for (var (i, braceDepth) = (start, 0); i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '{') braceDepth++;
            else if (code[i] == '}') { if (braceDepth == 0) return i; braceDepth--; }
            else if (code[i] == ';' && braceDepth == 0) return i;
        }
        return code.Length;
    }
}
