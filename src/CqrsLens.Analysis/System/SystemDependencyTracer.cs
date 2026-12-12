using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Traces downstream called services, touched DbContexts/entities, and published messages across CQRS handlers and multi-hop DI chains.</summary>
internal static partial class SystemDependencyTracer {
    private const int MaxServiceHops = 4;

    [GeneratedRegex(@"\.\s*(?:GetRequiredService|GetService|GetRequiredKeyedService|GetKeyedService)\s*<\s*(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()]*>)?)\s*>\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ServiceLocatorRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])new\s+(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[\(\{]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ObjectCreateRegex();
    private static readonly HashSet<string> FrameworkSimpleTypes = new(StringComparer.OrdinalIgnoreCase) {
        "object", "string", "bool", "byte", "sbyte", "short", "ushort", "int", "uint",
        "long", "ulong", "float", "double", "decimal", "char", "nint", "nuint", "dynamic",
        "Guid", "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Uri",
        "CancellationToken", "HttpContext", "HttpRequest", "HttpResponse", "ClaimsPrincipal",
        "IFormFile", "IFormFileCollection", "IFormCollection", "Stream", "PipeReader",
        "ServerCallContext", "IServiceProvider", "IServiceScope", "IServiceScopeFactory",
        "IConfiguration", "IHostEnvironment", "IWebHostEnvironment", "IHostApplicationLifetime",
        "ILogger", "ILoggerFactory", "IOptions", "IOptionsSnapshot", "IOptionsMonitor", "IMediator", "ISender", "IPublisher", "IMessageBus", "IValidator",
        "NavigationManager", "IJSRuntime", "IDistributedCache", "IMemoryCache", "HttpClient", "LinkGenerator", "ProblemDetails", "ValidationProblemDetails",
        "IEndpointRouteBuilder", "WebApplication", "RouteGroupBuilder", "IApplicationBuilder",
        "IServiceCollection", "ModelStateDictionary", "TempDataDictionary", "ViewDataDictionary",
        "IEnumerable", "IReadOnlyList", "IReadOnlyCollection", "IList", "ICollection",
        "IDictionary", "IReadOnlyDictionary", "ISet", "IReadOnlySet", "IQueryable", "IOrderedQueryable", "IAsyncEnumerable", "IResult", "IActionResult",
        "IDisposable", "IAsyncDisposable", "IEquatable", "IComparable", "IComparer",
        "IEqualityComparer", "IFormattable", "ISpanFormattable", "IUtf8SpanFormattable",
        "ICloneable", "ISerializable", "IValidatableObject", "INotifyPropertyChanged",
        "IValueTaskSource", "IFormatProvider", "IPrincipal", "IIdentity", "IHttpContextAccessor",
        "T", "TKey", "TValue", "TResult", "TResponse", "TRequest", "TEntity",
    };
    private static readonly string[] ServiceNameSuffixes = [
        "Service", "Services", "Repository", "Repositories", "Repo", "Store", "Manager",
        "Queries", "QueryService", "Client", "Gateway", "Handler", "Publisher", "Sender",
        "Provider", "Factory", "Helper", "Engine", "Processor", "Worker", "Accessor", "UnitOfWork", "EventBus", "Bus", "Context", "Adapter", "Proxy", "Facade",
    ];
    private static readonly string[] DtoSuffixes =
        ["Dto", "Request", "Command", "Query", "Response", "Result", "Reply", "Model", "ViewModel", "Payload", "Args", "Options", "Settings", "Config"];
    internal static void Trace(SystemEntrypointDiscovery.Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        CSharpScanner.ClassDecl? ownerClass, string parametersCode, string bodyCode, int bodySpanStart, int bodySpanEnd,
        SystemEntrypointInfo entrypoint, IReadOnlyList<CqrsRequest> matchedRequests,
        IReadOnlyList<string>? extraInjectedTypes = null, bool scopeToMethodBody = false) {
        foreach (var req in matchedRequests) DeepSliceSyntax.AddUnique(entrypoint.TargetRequests, req.FullName);
        if (matchedRequests.Count > 0 && entrypoint.ExecutionStyle == SystemExecutionStyle.Direct) entrypoint.ExecutionStyle = SystemExecutionStyle.Cqrs;
        List<(string Body, int Start, int End)>? visitedHelpers = null;
        HashSet<string>? referencedIdentifiers = null;
        SystemEntrypointDiscovery.ClassMethodIndex? methodIndex = null;
        if (scopeToMethodBody && ownerClass is not null && !string.IsNullOrWhiteSpace(bodyCode)) {
            methodIndex = context.GetClassMethodIndex(ownerClass, file, scan, mask);
            methodIndex.CollectScopedBodyAndIdentifiers(bodyCode, out referencedIdentifiers, out visitedHelpers);
        }
        var rootTypes = CollectRootDependencyTypes(context, ownerClass, file, mask, scan.Classes, parametersCode, bodyCode,
            extraInjectedTypes, matchedRequests, scopeToMethodBody, methodIndex, referencedIdentifiers, visitedHelpers);
        var currentNs = ownerClass?.Namespace ?? scan.Namespace;
        IReadOnlyList<string> containing = ownerClass?.ContainingTypes ?? (IReadOnlyList<string>)Array.Empty<string>();
        var visitedClasses = new HashSet<string>(StringComparer.Ordinal);
        if (ownerClass is not null) visitedClasses.Add(ownerClass.FullName);
        var visitedTypes = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(CSharpScanner.ClassDecl Class, int Depth)>();
        foreach (var rootType in rootTypes)
            ResolveTypeReference(context, rootType, currentNs, scan.Usings, containing, ownerClass, matchedRequests, 0,
                visitedTypes, visitedClasses, entrypoint.CalledServices, entrypoint.TouchedDbContexts,
                entrypoint.TouchedDataStores, entrypoint.TouchedEntities, queue);
        CollectDirectBodyEffects(context, file, scan, mask, ownerClass, parametersCode, bodyCode, bodySpanStart, bodySpanEnd,
            entrypoint.TouchedDbContexts, entrypoint.TouchedDataStores, entrypoint.TouchedEntities, entrypoint.PublishedMessages);
        if (scopeToMethodBody)
            DataStoreDiscovery.InspectMethodBody(context, file, scan, ownerClass, bodyCode, bodySpanStart, bodySpanEnd, entrypoint.TouchedDataStores, entrypoint.TouchedEntities);
        else if (ownerClass is not null && context.GetClassDataAccess(ownerClass) is { } ownerAccess) {
            AddAllUnique(entrypoint.TouchedDataStores, ownerAccess.DataStores);
            AddAllUnique(entrypoint.TouchedEntities, ownerAccess.Entities);
        }
        var combinedBodyCode = bodyCode;
        if (visitedHelpers is { Count: > 0 }) {
            foreach (var h in visitedHelpers) {
                CollectDirectBodyEffects(context, file, scan, mask, ownerClass, "", h.Body, h.Start, h.End,
                    entrypoint.TouchedDbContexts, entrypoint.TouchedDataStores, entrypoint.TouchedEntities, entrypoint.PublishedMessages);
                DataStoreDiscovery.InspectMethodBody(context, file, scan, ownerClass, h.Body, h.Start, h.End, entrypoint.TouchedDataStores, entrypoint.TouchedEntities);
            }
            combinedBodyCode = bodyCode + "\n" + string.Join('\n', visitedHelpers.Select(h => h.Body));
        }
        while (queue.Count > 0) {
            var (svcDecl, depth) = queue.Dequeue();
            var summary = GetOrComputeClassEffects(context, svcDecl);
            AddAllUnique(entrypoint.CalledServices, summary.DirectCalledServices);
            AddAllUnique(entrypoint.TouchedDbContexts, summary.DirectDbContexts);
            AddAllUnique(entrypoint.TouchedDataStores, summary.DirectDataStores);
            AddAllUnique(entrypoint.TouchedEntities, summary.DirectEntities);
            AddAllUnique(entrypoint.PublishedMessages, summary.DirectPublishedMessages);
            if (depth < MaxServiceHops)
                foreach (var nextDecl in summary.NextServiceClasses)
                    if (visitedClasses.Add(nextDecl.FullName)) queue.Enqueue((nextDecl, depth + 1));
        }
        RollUpCqrsEffects(context, matchedRequests, entrypoint);
        CollectScopedDbContextSetTouches(context, file.Code, mask, scan.Classes, ownerClass, parametersCode, combinedBodyCode, entrypoint);
        entrypoint.TargetRequests.Sort(StringComparer.Ordinal);
        entrypoint.CalledServices.Sort(StringComparer.Ordinal);
        entrypoint.TouchedDbContexts.Sort(StringComparer.Ordinal);
        entrypoint.TouchedDataStores.Sort(StringComparer.Ordinal);
        entrypoint.TouchedEntities.Sort(StringComparer.Ordinal);
        entrypoint.PublishedMessages.Sort(StringComparer.Ordinal);
    }
    internal static void PopulateServiceClassEffects(SystemEntrypointDiscovery.Context context) {
        ArgumentNullException.ThrowIfNull(context);
        var result = context.Result;
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in result.Requests) excluded.Add(r.FullName);
        foreach (var h in result.Handlers) excluded.Add(h.FullName);
        foreach (var nh in result.NotificationHandlers) excluded.Add(nh.FullName);
        foreach (var v in result.Validators) excluded.Add(v.FullName);
        foreach (var n in result.Notifications) excluded.Add(n.FullName);
        foreach (var db in result.DbContexts) excluded.Add(db.FullName);
        var candidates = new HashSet<CSharpScanner.ClassDecl>(ReferenceEqualityComparer.Instance);
        void AddCand(string? full) { if (!string.IsNullOrWhiteSpace(full) && context.ClassByFullName.TryGetValue(full, out var d)) candidates.Add(d); }
        foreach (var sr in result.ServiceResolutions) { AddCand(sr.Implementation); foreach (var c in sr.Candidates) if (c.DeclaredInScan) AddCand(c.Type); }
        foreach (var e in result.ServiceCallEdges) { AddCand(e.From); AddCand(e.To); }
        foreach (var e in result.ResolvedEdges) { AddCand(e.From); AddCand(e.Via); }
        foreach (var ep in result.SystemEntrypoints)
            foreach (var raw in ep.CalledServices)
                AddCand(raw.IndexOf(" -> ", StringComparison.Ordinal) is var arr && arr >= 0 ? raw[(arr + 4)..].Trim() : raw.Trim());
        foreach (var d in context.Classes) if (!d.IsAbstract && IsServiceLikeClass(context, d)) candidates.Add(d);
        var buckets = new Dictionary<string, (string? Proj, SourceLocation? Loc, List<string> Svc, List<string> Db, List<string> Ds, List<string> Ent, List<string> Pub)>(StringComparer.Ordinal);
        foreach (var decl in candidates.OrderBy(c => c.FullName, StringComparer.Ordinal).ThenBy(c => c.NameIndex)) {
            if (decl.IsAbstract || decl.TypeParameters.Count > 0 || excluded.Contains(decl.FullName) || !context.FileByClass.TryGetValue(decl, out var entry) ||
                ApiEndpointDiscovery.ContainsMaskedToken(entry.File.Code, entry.Mask,
                    ApiEndpointDiscovery.FindAttrPrefixStart(entry.File.Code, entry.Mask, decl.DeclarationIndex, 200), decl.DeclarationIndex, "static") ||
                context.IsTestProject(entry.File.ProjectName))
                continue;
            var s = GetOrComputeClassEffects(context, decl);
            if (s.DirectCalledServices.Count == 0 && s.DirectDbContexts.Count == 0 && s.DirectDataStores.Count == 0 &&
                s.DirectEntities.Count == 0 && s.DirectPublishedMessages.Count == 0) continue;
            if (!buckets.TryGetValue(decl.FullName, out var b))
                buckets[decl.FullName] = b = (entry.File.ProjectName, SourceLocation.Create(entry.File.Path, result.RootPath, entry.File.Code, decl.NameIndex), new(), new(), new(), new(), new());
            AddAllUnique(b.Svc, s.DirectCalledServices); AddAllUnique(b.Db, s.DirectDbContexts); AddAllUnique(b.Ds, s.DirectDataStores);
            AddAllUnique(b.Ent, s.DirectEntities); AddAllUnique(b.Pub, s.DirectPublishedMessages);
        }
        foreach (var (fullName, b) in buckets.OrderBy(kv => kv.Key, StringComparer.Ordinal)) {
            b.Svc.Sort(StringComparer.Ordinal); b.Db.Sort(StringComparer.Ordinal); b.Ds.Sort(StringComparer.Ordinal);
            b.Ent.Sort(StringComparer.Ordinal); b.Pub.Sort(StringComparer.Ordinal);
            result.ServiceClassEffects[fullName] = new ServiceClassEffect(b.Proj, b.Loc, b.Svc, b.Db, b.Ds, b.Ent, b.Pub);
        }
    }
    private static SystemEntrypointDiscovery.CachedClassEffects GetOrComputeClassEffects(SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl svcDecl)
    {
        if (context.TryGetCachedClassEffects(svcDecl, out var cached)) return cached;
        var summary = new SystemEntrypointDiscovery.CachedClassEffects();
        context.SetCachedClassEffects(svcDecl, summary);
        if (!context.FileByClass.TryGetValue(svcDecl, out var svcEntry)) return summary;
        var svcDeps = new List<string>(SystemEntrypointDiscovery.Context.GetClassDependencies(svcDecl, svcEntry.File.Code, svcEntry.Mask, svcEntry.Scan.Classes));
        foreach (var prop in svcDecl.Properties)
            if (prop.Type.Length > 0) DeepSliceSyntax.AddUnique(svcDeps, prop.Type);
        var hasBody = svcDecl.BodySpan.End > svcDecl.BodySpan.Start;
        var svcEnd = hasBody ? Math.Min(svcEntry.File.Code.Length, svcDecl.BodySpan.End) : 0;
        var svcBody = hasBody ? svcEntry.Mask.CodeOnly(svcDecl.BodySpan.Start, svcEnd - svcDecl.BodySpan.Start) : "";
        if (svcBody.Length > 0)
            foreach (var loc in ExtractServiceLocatorTypes(svcBody)) DeepSliceSyntax.AddUnique(svcDeps, loc);
        var visitedTypes = new HashSet<string>(StringComparer.Ordinal);
        var visitedClasses = new HashSet<string>(StringComparer.Ordinal) { svcDecl.FullName };
        var nextQueue = new Queue<(CSharpScanner.ClassDecl Class, int Depth)>();
        foreach (var dep in svcDeps)
            ResolveTypeReference(context, dep, svcDecl.Namespace, svcDecl.Usings, svcDecl.ContainingTypes, svcDecl,
                [], 0, visitedTypes, visitedClasses, summary.DirectCalledServices, summary.DirectDbContexts,
                summary.DirectDataStores, summary.DirectEntities, nextQueue);
        if (context.GetClassDataAccess(svcDecl) is { } svcAccess) {
            AddAllUnique(summary.DirectDataStores, svcAccess.DataStores);
            AddAllUnique(summary.DirectEntities, svcAccess.Entities);
        }
        while (nextQueue.Count > 0) {
            var (nextClass, _) = nextQueue.Dequeue();
            if (!summary.NextServiceClasses.Contains(nextClass)) summary.NextServiceClasses.Add(nextClass);
        }
        if (hasBody)
            CollectDirectBodyEffects(context, svcEntry.File, svcEntry.Scan, svcEntry.Mask, svcDecl,
                svcDecl.PrimaryConstructorParameters ?? "", svcBody, svcDecl.BodySpan.Start, svcEnd,
                summary.DirectDbContexts, summary.DirectDataStores, summary.DirectEntities, summary.DirectPublishedMessages);
        return summary;
    }
    private static void ResolveTypeReference(SystemEntrypointDiscovery.Context context, string typeRef, string scopeNs,
        IReadOnlyList<UsingDirective> scopeUsings, IReadOnlyList<string> scopeContaining,
        CSharpScanner.ClassDecl? ownerClass, IReadOnlyList<CqrsRequest> matchedRequests, int depth,
        HashSet<string> visitedTypes, HashSet<string> visitedClasses, List<string> calledServices,
        List<string> touchedDbContexts, List<string> touchedDataStores, List<string> touchedEntities, Queue<(CSharpScanner.ClassDecl Class, int Depth)> queue) {
        if (string.IsNullOrWhiteSpace(typeRef)) return;
        var (name, args) = CSharpScanner.ParseTypeReference(typeRef);
        if (name.Length == 0) return;
        var simple = CSharpScanner.SimpleName(name);
        if (IsFrameworkOrRequestType(simple, matchedRequests) || !visitedTypes.Add($"{scopeNs}|{typeRef}")) return;
        if (simple is "IDbContextFactory" or "DbContextFactory" && args.Count == 1 &&
            ResolveConcreteDbContext(context, args[0], scopeNs, scopeUsings, scopeContaining) is { } innerCtx)
        { DeepSliceSyntax.AddUnique(touchedDbContexts, innerCtx.FullName); return; }
        if (ResolveConcreteDbContext(context, typeRef, scopeNs, scopeUsings, scopeContaining) is { } directCtx)
        { DeepSliceSyntax.AddUnique(touchedDbContexts, directCtx.FullName); return; }
        TryAddGenericRepoEntity(typeRef, ownerClass, context, scopeNs, scopeUsings, scopeContaining, touchedEntities, touchedDataStores);
        if (LookupResolution(context, typeRef, scopeNs, scopeUsings, scopeContaining) is { } resolution) {
            if (resolution.Implementation is not null && context.DbContextsByFullName.ContainsKey(resolution.Implementation))
            { DeepSliceSyntax.AddUnique(touchedDbContexts, resolution.Implementation); return; }
            DeepSliceSyntax.AddUnique(calledServices, resolution.Implementation is not null ? $"{resolution.InterfaceName} -> {resolution.Implementation}" : resolution.InterfaceName);
            if (resolution.Implementation is not null && depth < MaxServiceHops &&
                context.ClassByFullName.TryGetValue(resolution.Implementation, out var implDecl) && visitedClasses.Add(implDecl.FullName))
                queue.Enqueue((implDecl, depth + 1));
            return;
        }
        if (context.Hierarchy.TryResolveClass(name, scopeNs, scopeUsings, scopeContaining, args.Count, out _) is { } classDecl) {
            if (context.DbContextsByFullName.ContainsKey(classDecl.FullName)) { DeepSliceSyntax.AddUnique(touchedDbContexts, classDecl.FullName); return; }
            if (!IsServiceLikeClass(context, classDecl)) return;
            DeepSliceSyntax.AddUnique(calledServices, classDecl.FullName);
            if (depth < MaxServiceHops && visitedClasses.Add(classDecl.FullName)) queue.Enqueue((classDecl, depth + 1));
            return;
        }
        if (simple.Length > 1 && simple[0] == 'I' && char.IsUpper(simple[1])) {
            var id = context.Hierarchy.ResolveInterfaceReference(name, scopeNs, scopeUsings, scopeContaining, args.Count, out _);
            DeepSliceSyntax.AddUnique(calledServices, id is not null && id.Contains('.', StringComparison.Ordinal)
                ? (id.Contains('`', StringComparison.Ordinal) ? id[..id.LastIndexOf('`')] : id) : name);
        }
    }
    private static List<string> CollectRootDependencyTypes(
        SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? ownerClass, SourceFile file, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, string parametersCode, string bodyCode, IReadOnlyList<string>? extraInjectedTypes,
        IReadOnlyList<CqrsRequest> matchedRequests, bool scopeToMethodBody, SystemEntrypointDiscovery.ClassMethodIndex? methodIndex,
        HashSet<string>? referencedIdentifiers, List<(string Body, int Start, int End)>? visitedHelpers) {
        var result = new List<string>();
        void Add(string? type) { if (!string.IsNullOrWhiteSpace(type)) DeepSliceSyntax.AddUnique(result, type.Trim()); }
        if (!string.IsNullOrWhiteSpace(parametersCode))
            foreach (var rawParam in CSharpScanner.SplitTopLevel(parametersCode)) Add(DeepSliceSyntax.ExtractParameterType(rawParam));
        if (extraInjectedTypes is not null) foreach (var extra in extraInjectedTypes) Add(extra);
        foreach (var loc in ExtractServiceLocatorTypes(bodyCode)) Add(loc);
        if (visitedHelpers is { Count: > 0 })
            foreach (var h in visitedHelpers) foreach (var loc in ExtractServiceLocatorTypes(h.Body)) Add(loc);
        if (ownerClass is null) return result;
        if (scopeToMethodBody && methodIndex is not null && referencedIdentifiers is not null) {
            foreach (var (mName, mType) in methodIndex.MemberTypes)
                if (referencedIdentifiers.Contains(mName)) Add(mType);
            if (!result.Any(t => !IsFrameworkOrRequestType(CSharpScanner.UnqualifiedTypeName(t), matchedRequests)) &&
                SystemEntrypointDiscovery.Context.GetClassDependencies(ownerClass, file.Code, mask, classes) is { Count: <= 3 } smallDeps)
                foreach (var dep in smallDeps) Add(dep);
        } else {
            foreach (var dep in SystemEntrypointDiscovery.Context.GetClassDependencies(ownerClass, file.Code, mask, classes)) Add(dep);
            foreach (var prop in ownerClass.Properties)
                if (prop.Attributes.Any(a => a.Contains("Inject", StringComparison.Ordinal)) || IsServicePropertyType(prop.Type, matchedRequests))
                    Add(prop.Type);
        }
        return result;
    }
    private static bool IsServicePropertyType(string type, IReadOnlyList<CqrsRequest> matchedRequests) {
        if (string.IsNullOrWhiteSpace(type)) return false;
        var simple = CSharpScanner.UnqualifiedTypeName(type);
        return !IsFrameworkOrRequestType(simple, matchedRequests) && ((simple.Length > 1 && simple[0] == 'I' && char.IsUpper(simple[1])) ||
                simple.EndsWith("Context", StringComparison.Ordinal) || simple.EndsWith("Service", StringComparison.Ordinal) ||
                simple.EndsWith("Repository", StringComparison.Ordinal));
    }
    private static IEnumerable<string> ExtractServiceLocatorTypes(string maskedBody) => !maskedBody.Contains("Service", StringComparison.Ordinal)
            ? [] : DeepSliceSyntax.SafeMatches(ServiceLocatorRegex(), maskedBody).Select(m => m.Groups["type"].Value.Trim()).Where(t => t.Length > 0);
    private static void CollectDirectBodyEffects(SystemEntrypointDiscovery.Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        CSharpScanner.ClassDecl? ownerClass, string parametersCode, string bodyCode, int spanStart, int spanEnd,
        List<string> touchedDbContexts, List<string> touchedDataStores, List<string> touchedEntities, List<string> publishedMessages) {
        var scopeNs = ownerClass?.Namespace ?? scan.Namespace;
        IReadOnlyList<UsingDirective> scopeUsings = ownerClass?.Usings ?? scan.Usings;
        IReadOnlyList<string> scopeContaining = ownerClass?.ContainingTypes ?? (IReadOnlyList<string>)Array.Empty<string>();
        if (ownerClass is not null) {
            if (DeepSliceSyntax.SafeMatch(NamedRepositoryRegex(), ownerClass.Name) is { Success: true } nm &&
                context.DbSetsByEntity.TryGetValue(nm.Groups["entity"].Value, out var stemLabel))
                DeepSliceSyntax.AddUnique(touchedEntities, stemLabel);
            foreach (var bt in CSharpScanner.SplitTopLevel(ownerClass.BaseList))
                TryAddGenericRepoEntity(bt, ownerClass, context, scopeNs, scopeUsings, scopeContaining, touchedEntities, touchedDataStores);
        }
        if ((context.DbSetsByProperty.Count > 0 || context.DbSetsByEntity.Count > 0 || context.Result.DbContexts.Count > 0) && bodyCode.Length > 0) {
            var localVars = BuildBodyReceiverTypes(context, ownerClass, file.Code, mask, scan.Classes, parametersCode, bodyCode);
            foreach (var (_, varType) in localVars)
                if (ResolveConcreteDbContext(context, varType, scopeNs, scan.Usings, scopeContaining) is { } ctx)
                    DeepSliceSyntax.AddUnique(touchedDbContexts, ctx.FullName);
            if (context.DbSetsByProperty.Count > 0 && bodyCode.Contains('.', StringComparison.Ordinal)) {
                foreach (var m in DeepSliceSyntax.SafeMatches(MemberAccessRegex(), bodyCode))
                    if (context.DbSetsByProperty.TryGetValue(m.Groups["prop"].Value, out var label) &&
                        ReceiverTypeMapBuilder.IsDbContextReceiver(ReceiverTypeMapBuilder.GetReceiverIdentifier(bodyCode, m.Index), localVars, context.DbContextTypeNames))
                        DeepSliceSyntax.AddUnique(touchedEntities, label);
            }
            if (context.DbSetsByEntity.Count > 0 && bodyCode.Contains(".Set", StringComparison.Ordinal)) {
                foreach (var m in DeepSliceSyntax.SafeMatches(DbContextSetMethodRegex(), bodyCode)) {
                    if (!ReceiverTypeMapBuilder.IsDbContextReceiver(ReceiverTypeMapBuilder.GetReceiverIdentifier(bodyCode, m.Index), localVars, context.DbContextTypeNames)) continue;
                    var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                    if (context.DbSetsByEntity.TryGetValue(entitySimple, out var label)) DeepSliceSyntax.AddUnique(touchedEntities, label);
                }
            }
        }
        if (spanEnd > spanStart)
            foreach (var hit in context.GetPublishedEventsForFile(file.Path))
                if (hit.Offset >= spanStart && hit.Offset < spanEnd) DeepSliceSyntax.AddUnique(publishedMessages, hit.EventName);
        if (context.Result.Notifications.Count > 0 && bodyCode.Contains("new", StringComparison.Ordinal)) {
            foreach (var m in DeepSliceSyntax.SafeMatches(ObjectCreateRegex(), bodyCode)) {
                var matching = context.Result.Notifications.Where(n => n.Name == CSharpScanner.UnqualifiedTypeName(m.Groups["type"].Value)).ToList();
                if (matching.Count > 0 && DeepSliceSyntax.PickNotification(matching, scopeNs, file.ProjectName) is { } picked)
                    DeepSliceSyntax.AddUnique(publishedMessages, picked.FullName);
            }
        }
    }
    private static void CollectScopedDbContextSetTouches(
        SystemEntrypointDiscovery.Context context, string fileCode, SourceMask mask, List<CSharpScanner.ClassDecl> classes,
        CSharpScanner.ClassDecl? ownerClass, string parametersCode, string bodyCode, SystemEntrypointInfo entrypoint) {
        if (entrypoint.TouchedDbContexts.Count == 0 || string.IsNullOrEmpty(bodyCode) || !bodyCode.Contains('.', StringComparison.Ordinal)) return;
        var candidateSets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var ctxFull in entrypoint.TouchedDbContexts)
            if (context.DbSetsByContextFullName.TryGetValue(ctxFull, out var sets))
                foreach (var (prop, label) in sets) candidateSets.TryAdd(prop, label);
        if (candidateSets.Count == 0) return;
        var localVars = BuildBodyReceiverTypes(context, ownerClass, fileCode, mask, classes, parametersCode, bodyCode);
        foreach (var m in DeepSliceSyntax.SafeMatches(MemberAccessRegex(), bodyCode)) {
            if (!candidateSets.TryGetValue(m.Groups["prop"].Value, out var label)) continue;
            var receiver = ReceiverTypeMapBuilder.GetReceiverIdentifier(bodyCode, m.Index);
            if (ReceiverTypeMapBuilder.IsDbContextReceiver(receiver, localVars, context.DbContextTypeNames) ||
                (string.Equals(receiver, "this", StringComparison.Ordinal) && ownerClass is not null && entrypoint.TouchedDbContexts.Contains(ownerClass.FullName)))
                DeepSliceSyntax.AddUnique(entrypoint.TouchedEntities, label);
        }
    }
    private static void RollUpCqrsEffects(SystemEntrypointDiscovery.Context context, IReadOnlyList<CqrsRequest> matchedRequests, SystemEntrypointInfo entrypoint)
    {
        foreach (var request in matchedRequests) {
            AddAllUnique(entrypoint.TouchedEntities, request.TouchedEntities);
            AddAllUnique(entrypoint.PublishedMessages, request.PublishedNotifications);
            foreach (var handlerFullName in request.Handlers) {
                if (!context.HandlersByFullName.TryGetValue(handlerFullName, out var handlers)) continue;
                foreach (var handler in handlers) {
                    context.ClassByFullName.TryGetValue(handler.FullName, out var handlerDecl);
                    if (handlerDecl is not null && context.GetClassDataAccess(handlerDecl) is { } ha)
                    { AddAllUnique(entrypoint.TouchedDataStores, ha.DataStores); AddAllUnique(entrypoint.TouchedEntities, ha.Entities); }
                    IReadOnlyList<UsingDirective> hUsings = handlerDecl?.Usings ?? (IReadOnlyList<UsingDirective>)Array.Empty<UsingDirective>();
                    foreach (var dep in handler.Dependencies) {
                        var (depName, _) = CSharpScanner.ParseTypeReference(dep);
                        var depSimple = CSharpScanner.SimpleName(depName);
                        if (IsFrameworkOrRequestType(depSimple, matchedRequests)) continue;
                        if (ResolveConcreteDbContext(context, dep, handler.Namespace, hUsings, handler.ContainingTypes) is { } directCtx)
                        { DeepSliceSyntax.AddUnique(entrypoint.TouchedDbContexts, directCtx.FullName); continue; }
                        if (LookupResolution(context, dep, handler.Namespace, hUsings, handler.ContainingTypes) is { } sr) {
                            if (sr.Implementation is not null && context.DbContextsByFullName.ContainsKey(sr.Implementation))
                                DeepSliceSyntax.AddUnique(entrypoint.TouchedDbContexts, sr.Implementation);
                            else
                                DeepSliceSyntax.AddUnique(entrypoint.CalledServices, sr.Implementation is not null ? $"{sr.InterfaceName} -> {sr.Implementation}" : sr.InterfaceName);
                            continue;
                        }
                        if (!depSimple.EndsWith("DbContext", StringComparison.Ordinal)) DeepSliceSyntax.AddUnique(entrypoint.CalledServices, depName);
                    }
                    if (context.FlowEdgesByFrom.TryGetValue(handler.FullName, out var flowEdges))
                        foreach (var e in flowEdges) if (e.Kind == FlowEdgeKind.HandlerToDbContext) DeepSliceSyntax.AddUnique(entrypoint.TouchedDbContexts, e.To);
                    if (context.ResolvedEdgesByFrom.TryGetValue(handler.FullName, out var resEdges))
                        foreach (var e in resEdges) if (e.Kind == FlowEdgeKind.HandlerToDbContextResolved) DeepSliceSyntax.AddUnique(entrypoint.TouchedDbContexts, e.To);
                    if (context.ServiceCallEdgesByFrom.TryGetValue(handler.FullName, out var callEdges))
                        foreach (var e in callEdges)
                            if (!context.DbContextsByFullName.ContainsKey(e.To))
                                DeepSliceSyntax.AddUnique(entrypoint.CalledServices, string.Equals(e.Via, e.To, StringComparison.Ordinal) ? e.To : $"{e.Via} -> {e.To}");
                }
            }
        }
    }
    private static Dictionary<string, string> BuildBodyReceiverTypes(
        SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? ownerClass, string fileCode,
        SourceMask mask, List<CSharpScanner.ClassDecl> classes, string parametersCode, string bodyCode) {
        var map = ownerClass is not null
            ? new Dictionary<string, string>(SystemEntrypointDiscovery.Context.GetClassMemberMap(ownerClass, fileCode, mask, classes), StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(parametersCode))
            foreach (var rawParam in CSharpScanner.SplitTopLevel(parametersCode))
                if (DeepSliceSyntax.ExtractParameterType(rawParam) is { Length: > 0 } pt && DeepSliceSyntax.ExtractParameterName(rawParam) is { Length: > 0 } pn)
                    map[pn.TrimStart('@')] = pt;
        return string.IsNullOrWhiteSpace(bodyCode) ? map
            : SystemMessagingScanner.BuildScopeVariableMap(bodyCode, mask, 0, bodyCode.Length, map, alreadyMasked: true);
    }
    private static void TryAddGenericRepoEntity(string typeRef, CSharpScanner.ClassDecl? scopeDecl, SystemEntrypointDiscovery.Context context,
        string scopeNs, IReadOnlyList<UsingDirective> scopeUsings, IReadOnlyList<string> scopeContaining,
        List<string> touchedEntities, List<string> touchedDataStores) {
        if (!typeRef.Contains('<', StringComparison.Ordinal)) return;
        if (context.DbSetsByEntity.Count > 0) {
            foreach (var m in DeepSliceSyntax.SafeMatches(GenericRepositoryRegex(), typeRef)) {
                var simple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                if ((scopeDecl is null || ReceiverTypeMapBuilder.IsEntityCandidate(simple, scopeDecl, context.DbSetsByEntity)) &&
                    context.DbSetsByEntity.TryGetValue(simple, out var label))
                    DeepSliceSyntax.AddUnique(touchedEntities, label);
            }
        }
        if (DataStoreDiscovery.TryResolveNonEfRepositoryEntity(context, typeRef, scopeDecl, scopeNs, scopeUsings, scopeContaining, out var neEnt, out var neStore))
        {
            if (neEnt is not null) DeepSliceSyntax.AddUnique(touchedEntities, neEnt);
            if (neStore is not null) DeepSliceSyntax.AddUnique(touchedDataStores, neStore);
        }
    }
    internal static DbContextInfo? ResolveConcreteDbContext(
        SystemEntrypointDiscovery.Context context, string typeRef, string currentNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing) {
        if (context.Result.DbContexts.Count == 0) return null;
        var (name, args) = CSharpScanner.ParseTypeReference(typeRef);
        if (name.Length == 0) return null;
        var classDecl = context.Hierarchy.TryResolveClass(name, currentNs, usings, containing, args.Count, out var ambiguous);
        if (ambiguous.Count > 0) return null;
        if (classDecl is not null && context.DbContextsByFullName.TryGetValue(classDecl.FullName, out var resolved)) return resolved;
        return context.DbContextBySimpleCandidate.TryGetValue(CSharpScanner.SimpleName(name), out var bySimple) ? bySimple : null;
    }
    internal static ServiceResolution? LookupResolution(
        SystemEntrypointDiscovery.Context context, string typeRef, string currentNs, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing)
        => context.ResolutionBySignature.Count == 0 && context.OpenResolutionByIdentity.Count == 0 ? null
            : HandlerDbContextResolver.LookupInterfaceResolution(typeRef, currentNs, usings, containing, context.Hierarchy, context.ResolutionBySignature, context.OpenResolutionByIdentity);
    private static bool IsServiceLikeClass(SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl decl) {
        if (decl.IsAbstract || context.RequestsByFullName.ContainsKey(decl.FullName) || DtoSuffixes.Any(s => decl.Name.EndsWith(s, StringComparison.Ordinal)))
            return false;
        if (ServiceNameSuffixes.Any(s => decl.Name.EndsWith(s, StringComparison.Ordinal))) return true;
        if (context.FileByClass.TryGetValue(decl, out var entry)) {
            foreach (var dep in SystemEntrypointDiscovery.Context.GetClassDependencies(decl, entry.File.Code, entry.Mask, entry.Scan.Classes)) {
                var s = CSharpScanner.UnqualifiedTypeName(dep);
                if (!IsFrameworkOrRequestType(s, []) &&
                    ((s.Length > 1 && s[0] == 'I' && char.IsUpper(s[1])) || context.DbContextBySimpleCandidate.ContainsKey(s) ||
                     ServiceNameSuffixes.Any(sfx => s.EndsWith(sfx, StringComparison.Ordinal))))
                    return true;
            }
        }
        return decl.BaseRawNames.Any(b => b.Length > 1 && b[0] == 'I' && char.IsUpper(b[1]) && !FrameworkSimpleTypes.Contains(CSharpScanner.UnqualifiedTypeName(b)));
    }
    private static bool IsFrameworkOrRequestType(string simple, IReadOnlyList<CqrsRequest> matchedRequests)
        => simple.Length == 0 || FrameworkSimpleTypes.Contains(simple) ||
           simple.StartsWith("ILogger", StringComparison.Ordinal) || simple.StartsWith("IOptions", StringComparison.Ordinal) ||
           matchedRequests.Any(r => string.Equals(r.Name, simple, StringComparison.Ordinal));
    private static void AddAllUnique(List<string> target, IEnumerable<string> values)
    { foreach (var v in values) DeepSliceSyntax.AddUnique(target, v); }
}
