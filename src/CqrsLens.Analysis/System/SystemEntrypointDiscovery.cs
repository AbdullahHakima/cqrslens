using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Discovers all system entrypoints (Controllers, FastEndpoints, Minimal APIs, gRPC, Razor Pages,
/// Blazor, workers, and message consumers) using a shared memoized <see cref="Context"/> and
/// shared <see cref="ApiEndpointDiscovery"/> helpers.
/// </summary>
internal static partial class SystemEntrypointDiscovery {
    internal sealed record PublishedEventHit(string ProjectName, string FilePath, int Offset, string SenderFullName,
        string EventName, string EventSimpleName, string? ResolvedFullName, bool IsTopic, SourceLocation? Location,
        int TypeArgumentCount = 0);

    internal sealed class CachedClassEffects {
        public List<string> DirectCalledServices { get; } = new(); public List<string> DirectDbContexts { get; } = new();
        public List<string> DirectDataStores { get; } = new(); public List<string> DirectEntities { get; } = new();
        public List<string> DirectPublishedMessages { get; } = new(); public List<CSharpScanner.ClassDecl> NextServiceClasses { get; } = new();
    }

    internal sealed class ClassDataAccess { public List<string> DataStores { get; } = new(); public List<string> Entities { get; } = new(); }

    internal sealed partial class ClassMethodIndex {
        private const int MaxHelperMethods = 200, MaxHelperHops = 6;

        [GeneratedRegex(
            @"(?<attrs>(?:\[\s*[^\[\]]*\]\s*)*)(?:(?:public|protected|internal|private|static|virtual|override|async|sealed|new)\s+)+[^\(\{;=]+?\s+(?<method>[A-Za-z_]\w*)\s*(?:<[^(){};=]*>)?\s*\(",
            RegexOptions.None, matchTimeoutMilliseconds: 2000)]
        private static partial Regex MemberMethodRegex();

        [GeneratedRegex(@"\[(?:Http(?:Get|Post|Put|Delete|Patch|Head|Options)|AcceptVerbs|Route)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
        private static partial Regex EndpointMethodAttrRegex();

        [GeneratedRegex(@"\[NonAction\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex NonActionAttrRegex();
        private ClassMethodIndex(IReadOnlyDictionary<string, string> memberTypes,
            IReadOnlyDictionary<string, List<(string Body, int Start, int End)>> helperMethods)
            => (MemberTypes, HelperMethodsByName) = (memberTypes, helperMethods);
        public IReadOnlyDictionary<string, string> MemberTypes { get; }
        public IReadOnlyDictionary<string, List<(string Body, int Start, int End)>> HelperMethodsByName { get; }
        internal static ClassMethodIndex Build(Context context, CSharpScanner.ClassDecl decl, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask) {
            var rawMembers = new Dictionary<string, string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal) { decl.FullName };
            var queue = new Queue<(CSharpScanner.ClassDecl Decl, int Depth)>();
            EnqueueBases(context, decl, 1, visited, queue);
            foreach (var (k, v) in SystemEntrypointDiscovery.Context.GetClassMemberMap(decl, file.Code, mask, scan.Classes)) rawMembers[k] = v;
            while (queue.Count > 0) {
                var (baseDecl, depth) = queue.Dequeue();
                if (!context.FileByClass.TryGetValue(baseDecl, out var baseEntry)) continue;
                foreach (var (k, v) in SystemEntrypointDiscovery.Context.GetClassMemberMap(baseDecl, baseEntry.File.Code, baseEntry.Mask, baseEntry.Scan.Classes))
                    rawMembers.TryAdd(k, v);
                if (depth < 5) EnqueueBases(context, baseDecl, depth + 1, visited, queue);
            }
            return new ClassMethodIndex(rawMembers, IndexHelperMethods(decl, file, scan, mask));
        }
        internal void CollectScopedBodyAndIdentifiers(
            string bodyCode, out HashSet<string> referencedIdentifiers, out List<(string Body, int Start, int End)> visitedHelpers) {
            referencedIdentifiers = new HashSet<string>(StringComparer.Ordinal);
            visitedHelpers = new List<(string Body, int Start, int End)>();
            if (string.IsNullOrEmpty(bodyCode)) return;
            var visitedSpans = new HashSet<(int Start, int End)>();
            var pending = new Queue<(string Code, int Depth)>();
            pending.Enqueue((bodyCode, 0));
            while (pending.Count > 0) {
                var (chunk, depth) = pending.Dequeue();
                var helpers = depth < MaxHelperHops ? HelperMethodsByName : null;
                for (var i = 0; i < chunk.Length;) {
                    if (char.IsLetter(chunk[i]) || chunk[i] == '_') {
                        var start = i++;
                        while (i < chunk.Length && (char.IsLetterOrDigit(chunk[i]) || chunk[i] == '_')) i++;
                        var ident = chunk[start..i];
                        referencedIdentifiers.Add(ident);
                        if (helpers is not null && helpers.TryGetValue(ident, out var overloads)) {
                            foreach (var ov in overloads) {
                                if (!visitedSpans.Add((ov.Start, ov.End))) continue;
                                visitedHelpers.Add(ov);
                                pending.Enqueue((ov.Body, depth + 1));
                            }
                        }
                    } else i++;
                }
            }
        }
        private static void EnqueueBases(Context context, CSharpScanner.ClassDecl decl, int depth, HashSet<string> visited, Queue<(CSharpScanner.ClassDecl Decl, int Depth)> queue)
        {
            foreach (var baseName in decl.BaseTypeNames) {
                if (context.Hierarchy.TryResolveClass(baseName, decl.Namespace, decl.Usings, decl.ContainingTypes, 0, out _) is { } resolved &&
                    visited.Add(resolved.FullName))
                    queue.Enqueue((resolved, depth));
            }
        }
        private static Dictionary<string, List<(string Body, int Start, int End)>> IndexHelperMethods(
            CSharpScanner.ClassDecl decl, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask) {
            var map = new Dictionary<string, List<(string Body, int Start, int End)>>(StringComparer.Ordinal);
            if (decl.BodySpan.End <= decl.BodySpan.Start) return map;
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            var count = 0;
            foreach (var match in DeepSliceSyntax.SafeMatches(MemberMethodRegex(), file.Code, decl.BodySpan.Start)) {
                if (match.Index >= bodyEnd || count >= MaxHelperMethods) break;
                if (!mask.IsCode(match.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, match.Index), decl)) continue;
                var methodName = match.Groups["method"].Value;
                if (string.Equals(methodName, decl.Name, StringComparison.Ordinal)) continue;
                var attrs = match.Groups["attrs"].Value;
                if (attrs.Length > 0 && DeepSliceSyntax.SafeIsMatch(EndpointMethodAttrRegex(), attrs) && !DeepSliceSyntax.SafeIsMatch(NonActionAttrRegex(), attrs))
                    continue;
                var openParen = match.Index + match.Length - 1;
                var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                if (closeParen < 0 || closeParen >= bodyEnd) continue;
                var methodStart = closeParen + 1;
                var methodEnd = DeepSliceSyntax.FindMethodEnd(file.Code, mask, methodStart, bodyEnd);
                var helperBody = mask.CodeOnly(methodStart, Math.Max(0, methodEnd - methodStart));
                if (helperBody.Length == 0) continue;
                if (!map.TryGetValue(methodName, out var list)) map[methodName] = list = new List<(string, int, int)>();
                list.Add((helperBody, methodStart, methodEnd));
                count++;
            }
            return map;
        }
    }

    internal sealed class Context {
        private IReadOnlyList<PublishedEventHit>? _publishedEvents;
        private Dictionary<string, List<PublishedEventHit>>? _publishedEventsByFile;
        private readonly Dictionary<CSharpScanner.ClassDecl, CachedClassEffects> _classEffects = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CSharpScanner.ClassDecl, ClassMethodIndex> _methodIndices = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<CSharpScanner.ClassDecl, ClassDataAccess> _dataAccess = new(ReferenceEqualityComparer.Instance);
        private static readonly FileMemo<CSharpScanner.ClassDecl, Dictionary<string, string>> MemberMaps = new();
        private static readonly FileMemo<CSharpScanner.ClassDecl, List<string>> ClassDependencies = new();
        private readonly Dictionary<string, string> _genericRepoStores = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> ParsedFiles { get; private init; } = null!;
        public AnalysisResult Result { get; private init; } = null!; public TypeHierarchy Hierarchy { get; private init; } = null!;
        public SourcePathFilter? PathFilter { get; private init; } public HashSet<string> TestProjects { get; private init; } = null!;
        public Dictionary<string, ProjectInfo> ProjectsByName { get; private init; } = null!;
        public List<CSharpScanner.ClassDecl> Classes { get; private init; } = null!;
        public Dictionary<string, CSharpScanner.ClassDecl> ClassByFullName { get; private init; } = null!;
        public Dictionary<string, List<CSharpScanner.ClassDecl>> ClassesBySimpleName { get; private init; } = null!;
        public Dictionary<CSharpScanner.ClassDecl, (SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> FileByClass { get; private init; } = null!;
        public Dictionary<string, DbContextInfo> DbContextsByFullName { get; private init; } = null!;
        public Dictionary<string, DbContextInfo?> DbContextBySimpleCandidate { get; private init; } = null!;
        public Dictionary<string, string> DbSetsByProperty { get; private init; } = null!;
        public Dictionary<string, string> DbSetsByEntity { get; private init; } = null!;
        public HashSet<string> DbContextTypeNames { get; private init; } = null!;
        public Dictionary<string, Dictionary<string, string>> DbSetsByContextFullName { get; private init; } = null!;
        public Dictionary<string, CqrsRequest> RequestsByFullName { get; private init; } = null!;
        public Dictionary<string, List<CqrsRequest>> RequestsBySimple { get; private init; } = null!;
        public Dictionary<string, List<HandlerInfo>> HandlersByFullName { get; private init; } = null!;
        public Dictionary<string, ServiceResolution> ResolutionBySignature { get; private init; } = null!;
        public Dictionary<string, ServiceResolution> OpenResolutionByIdentity { get; private init; } = null!;
        // These edges are populated after service resolution. Index them only when tracing the finished graph.
        private Dictionary<string, List<FlowEdge>>? _flows;
        private Dictionary<string, List<ResolvedEdge>>? _resolved;
        private Dictionary<string, List<ServiceCallEdge>>? _calls;
        public Dictionary<string, List<FlowEdge>> FlowEdgesByFrom => _flows ??= GroupByKey(Result.FlowEdges, e => e.From);
        public Dictionary<string, List<ResolvedEdge>> ResolvedEdgesByFrom => _resolved ??= GroupByKey(Result.ResolvedEdges, e => e.From);
        public Dictionary<string, List<ServiceCallEdge>> ServiceCallEdgesByFrom => _calls ??= GroupByKey(Result.ServiceCallEdges, e => e.From);
        public HashSet<string> SourceTypeNames { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, SourceFile> FilesByRelativePath { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string> Dependencies(CSharpScanner.ClassDecl decl) =>
            FileByClass.TryGetValue(decl, out var entry)
                ? GetClassDependencies(decl, entry.File.Code, entry.Mask, entry.Scan.Classes) : [];
        /// <summary>Every Aspire <c>AddProject</c> call that resolved to a scanned project (filled by <see cref="IntegrationFlowDiscovery"/>);
        /// the workspace topology reads it to see which solutions one AppHost deploys together.</summary>
        public List<(string ProjectName, string ResourceName, SourceLocation? Location)> AspireProjectCalls { get; } = new();
        public IReadOnlyList<PublishedEventHit> GetPublishedEvents() => _publishedEvents ??= SystemMessagingScanner.ScanAllPublishedEvents(this);
        public IReadOnlyList<PublishedEventHit> GetPublishedEventsForFile(string filePath) {
            _publishedEventsByFile ??= GetPublishedEvents().GroupBy(h => h.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            return _publishedEventsByFile.TryGetValue(filePath, out var hits) ? hits : Array.Empty<PublishedEventHit>();
        }
        /// <summary>
        /// A class's member name → type map, from its own file (code, mask and the file's classes must be the decl's file). Kept across
        /// scans for unchanged files (<see cref="FileMemo{TKey, TValue}"/>); callers copy before changing it.
        /// </summary>
        public static Dictionary<string, string> GetClassMemberMap(CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes)
            => MemberMaps.Get(decl, d => SystemMessagingScanner.BuildClassMemberMap(d, code, mask, classes));

        /// <summary>A class's injected dependency types, from its own file; kept across scans like <see cref="GetClassMemberMap"/>.</summary>
        public static List<string> GetClassDependencies(CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes)
            => ClassDependencies.Get(decl, d => {
                var deps = new List<string>();
                ReceiverTypeMapBuilder.Extract(d, code, mask, classes, deps);
                return deps;
            });
        public bool TryGetCachedClassEffects(CSharpScanner.ClassDecl decl, out CachedClassEffects effects) => _classEffects.TryGetValue(decl, out effects!);
        public void SetCachedClassEffects(CSharpScanner.ClassDecl decl, CachedClassEffects effects) => _classEffects[decl] = effects;
        public ClassMethodIndex GetClassMethodIndex(CSharpScanner.ClassDecl decl, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask)
            => _methodIndices.TryGetValue(decl, out var cached) ? cached : (_methodIndices[decl] = ClassMethodIndex.Build(this, decl, file, scan, mask));
        public ClassDataAccess? GetClassDataAccess(CSharpScanner.ClassDecl decl) => _dataAccess.TryGetValue(decl, out var a) ? a : null;
        public ClassDataAccess GetOrCreateClassDataAccess(CSharpScanner.ClassDecl decl) => _dataAccess.TryGetValue(decl, out var a) ? a : (_dataAccess[decl] = new ClassDataAccess());
        public string? GetGenericRepoStoreForProject(string? projectName) => !string.IsNullOrWhiteSpace(projectName) && _genericRepoStores.TryGetValue(projectName, out var s) ? s : null;
        public void SetGenericRepoStoreForProject(string projectName, string storeName) => _genericRepoStores[projectName] = storeName;
        public bool IsTestProject(string? projectName) => !string.IsNullOrWhiteSpace(projectName) && TestProjects.Contains(projectName);
        public bool IsTestProject(ProjectInfo project) => string.Equals(project.Layer, "Tests", StringComparison.OrdinalIgnoreCase) || TestProjects.Contains(project.Name);
        public bool IsTestFile(SourceFile file) => IsTestProject(file.ProjectName);
        public static void AddUniqueOrdinal(List<string> target, string value) => DeepSliceSyntax.AddUnique(target, value);
        public static Context Create(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
            AnalysisResult result, TypeHierarchy? hierarchy = null, SourcePathFilter? pathFilter = null, HandlerSliceAnalyzer.DbSetMappings? mappings = null) {
            hierarchy ??= new TypeHierarchy(parsedFiles.SelectMany(p => p.Scan.Classes), parsedFiles.SelectMany(p => p.Scan.InterfaceDecls));
            var testProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projectsByName = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in result.Projects) {
                projectsByName.TryAdd(p.Name, p);
                if (string.Equals(p.Layer, "Tests", StringComparison.OrdinalIgnoreCase)) testProjects.Add(p.Name);
            }
            foreach (var tp in TestProjectDiscovery.DiscoverTestProjects(result)) testProjects.Add(tp.Name);
            var classes = new List<CSharpScanner.ClassDecl>();
            var classByFull = new Dictionary<string, CSharpScanner.ClassDecl>(StringComparer.Ordinal);
            var classesBySimple = new Dictionary<string, List<CSharpScanner.ClassDecl>>(StringComparer.Ordinal);
            var fileByClass = new Dictionary<CSharpScanner.ClassDecl, (SourceFile, CSharpScanner.FileScan, SourceMask)>(ReferenceEqualityComparer.Instance);
            foreach (var entry in parsedFiles) {
                foreach (var decl in entry.Scan.Classes) {
                    classes.Add(decl);
                    classByFull.TryAdd(decl.FullName, decl);
                    fileByClass[decl] = entry;
                    (classesBySimple.TryGetValue(decl.Name, out var list) ? list : (classesBySimple[decl.Name] = new())).Add(decl);
                }
            }
            var dbContextsByFull = new Dictionary<string, DbContextInfo>(StringComparer.Ordinal);
            var dbContextBySimple = new Dictionary<string, DbContextInfo?>(StringComparer.Ordinal);
            var dbSetsByContext = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var ctx in result.DbContexts) {
                dbContextsByFull.TryAdd(ctx.FullName, ctx);
                dbContextBySimple[ctx.Name] = dbContextBySimple.ContainsKey(ctx.Name) ? null : ctx;
                var sets = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var s in ctx.DbSets) {
                    var simple = CSharpScanner.SimpleName(s.Entity);
                    if (!string.IsNullOrEmpty(s.Property) && !string.IsNullOrEmpty(simple)) sets.TryAdd(s.Property, simple);
                }
                dbSetsByContext[ctx.FullName] = sets;
            }
            var (byProp, byEntity, ctxNames) = mappings ?? HandlerSliceAnalyzer.BuildDbSetMappings(result, parsedFiles);
            var reqByFull = new Dictionary<string, CqrsRequest>(StringComparer.Ordinal);
            var reqBySimple = new Dictionary<string, List<CqrsRequest>>(StringComparer.Ordinal);
            foreach (var r in result.Requests) {
                reqByFull.TryAdd(r.FullName, r);
                (reqBySimple.TryGetValue(r.Name, out var l) ? l : (reqBySimple[r.Name] = new())).Add(r);
            }
            var (resBySig, openById) = HandlerDbContextResolver.IndexResolutions(result.ServiceResolutions);
            var context = new Context {
                ParsedFiles = parsedFiles, Result = result, Hierarchy = hierarchy, PathFilter = pathFilter,
                TestProjects = testProjects, ProjectsByName = projectsByName, Classes = classes, ClassByFullName = classByFull,
                ClassesBySimpleName = classesBySimple, FileByClass = fileByClass,
                DbContextsByFullName = dbContextsByFull, DbContextBySimpleCandidate = dbContextBySimple, DbSetsByProperty = byProp, DbSetsByEntity = byEntity,
                DbContextTypeNames = ctxNames, DbSetsByContextFullName = dbSetsByContext, RequestsByFullName = reqByFull, RequestsBySimple = reqBySimple,
                HandlersByFullName = GroupByKey(result.Handlers, h => h.FullName), ResolutionBySignature = resBySig,
                OpenResolutionByIdentity = openById,
            };
            foreach (var (file, scan, _) in parsedFiles) {
                if (SourceLocation.Create(file.Path, result.RootPath, file.Code, 0)?.File is { } relative)
                    context.FilesByRelativePath.TryAdd(relative, file);
                foreach (var c in scan.Classes) context.SourceTypeNames.Add(c.Name);
                foreach (var i in scan.InterfaceDecls) context.SourceTypeNames.Add(i.Name);
            }
            return context;
        }
        private static Dictionary<string, List<T>> GroupByKey<T>(IReadOnlyList<T> items, Func<T, string> selector)
            => items.GroupBy(selector, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }
    internal static Context CreateContext(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        AnalysisResult result, TypeHierarchy? hierarchy = null, SourcePathFilter? pathFilter = null)
        => Context.Create(parsedFiles, result, hierarchy, pathFilter);
    public static void Discover(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        AnalysisResult result, TypeHierarchy? hierarchy = null) => Discover(Context.Create(parsedFiles, result, hierarchy));
    internal static void Discover(Context context) {
        ArgumentNullException.ThrowIfNull(context);
        var entrypoints = new List<SystemEntrypointInfo>();
        DiscoverControllersAndFastEndpoints(context, entrypoints);
        DiscoverMinimalApis(context, entrypoints);
        DiscoverRazorAndBlazor(context, entrypoints);
        SystemMessagingScanner.Discover(context, entrypoints);
        context.Result.SystemEntrypoints.AddRange(entrypoints.OrderBy(e => e.Kind)
            .ThenBy(e => e.ProjectName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.RouteOrTrigger, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Method, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.Ordinal));
    }
    private static List<CqrsRequest> MatchRequests(Context context, SourceFile file, CSharpScanner.FileScan scan, CSharpScanner.ClassDecl? owner,
        string paramsCode, string bodyCode) => context.RequestsBySimple.Count > 0
            ? ApiEndpointDiscovery.FindReferencedRequests(paramsCode, bodyCode, context.RequestsBySimple, file.ProjectName, scan.Usings,
                owner?.Namespace ?? scan.Namespace, owner?.ContainingTypes) : new List<CqrsRequest>();
    private static SystemEntrypointInfo EmitEntrypoint(
        Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, CSharpScanner.ClassDecl? owner,
        string name, SystemEntrypointKind kind, string method, string routeOrTrigger, SourceLocation? loc, bool inferred,
        string paramsCode, string bodyCode, int spanStart, int spanEnd, List<CqrsRequest> matchedRequests,
        List<SystemEntrypointInfo> target, IReadOnlyList<string>? extraInjects = null, bool scopeToMethod = false) {
        var ep = new SystemEntrypointInfo {
            Name = name, Kind = kind, ExecutionStyle = matchedRequests.Count > 0 ? SystemExecutionStyle.Cqrs : SystemExecutionStyle.Direct, Method = method,
            RouteOrTrigger = routeOrTrigger, ProjectName = file.ProjectName, Location = loc, IsInferred = inferred,
        };
        SystemDependencyTracer.Trace(context, file, scan, mask, owner, paramsCode, bodyCode, spanStart, spanEnd,
            ep, matchedRequests, extraInjects, scopeToMethod);
        target.Add(ep);
        return ep;
    }
    #region Controllers and FastEndpoints

    [GeneratedRegex(
        @"\[Http(?<verb>Get|Post|Put|Delete|Patch|Head|Options)(?:\s*\(\s*(?:@?""(?<route>[^""]*)""|[^)\r\n]*Name\s*=\s*""[^""]*""[^)\r\n]*|(?<constRef>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*))\s*(?:,|\)))?",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ControllerHttpAttrRegex();

    [GeneratedRegex(
        @"(?<attrs>(?:\[\s*[^\[\]]*\]\s*)*)(?:public)\s+(?:(?:async|virtual|override|sealed|new)\s+)*(?<ret>(?:[^\(\{;=]+?))\s+(?<method>[A-Za-z_]\w*)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PublicActionRegex();

    [GeneratedRegex(@"\[NonAction\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex CtrlNonActionAttrRegex();

    [GeneratedRegex(@"\[Area\s*\(\s*(?:@?""(?<lit>[^""]+)""|(?<const>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*))\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AreaAttributeRegex();

    [GeneratedRegex(@"\[ActionName\s*\(\s*@?""(?<name>[^""]+)""\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ActionNameAttributeRegex();
    private static void DiscoverControllersAndFastEndpoints(Context context, List<SystemEntrypointInfo> target) {
        Dictionary<string, string>? constStrings = null;
        Dictionary<string, string> GetConstStrings() => constStrings ??= ApiEndpointDiscovery.BuildConstStringLookup(context.ParsedFiles);
        var ctrlCache = new Dictionary<CSharpScanner.ClassDecl, bool>(ReferenceEqualityComparer.Instance);
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || scan.Classes.Count == 0) continue;
            DiscoverControllersInFile(context, file, scan, mask, ctrlCache, GetConstStrings, target);
            DiscoverFastEndpointsInFile(context, file, scan, mask, GetConstStrings, target);
        }
    }
    private static void DiscoverControllersInFile(Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        Dictionary<CSharpScanner.ClassDecl, bool> ctrlCache, Func<Dictionary<string, string>> getConstStrings, List<SystemEntrypointInfo> target) {
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
            if (!InheritsControllerBase(context, decl, ctrlCache) && !ApiEndpointDiscovery.HasControllerAttribute(file.Code, mask, decl.DeclarationIndex))
                continue;
            if (ApiEndpointDiscovery.ContainsMaskedToken(file.Code, mask, Math.Max(0, decl.DeclarationIndex - 400), decl.DeclarationIndex, "[NonController"))
                continue;
            var classRoute = ExtractClassRoutePrefix(context, file.Code, mask, decl);
            var areaName = ExtractClassArea(context, file.Code, mask, decl, getConstStrings);
            var isApi = IsApiControllerClass(context, file.Code, mask, decl);
            var stem = ApiEndpointDiscovery.ControllerStem(decl.Name);
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            foreach (var match in DeepSliceSyntax.SafeMatches(PublicActionRegex(), file.Code, decl.BodySpan.Start)) {
                if (match.Index >= bodyEnd) break;
                if (!mask.IsCode(match.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, match.Index), decl)) continue;
                var methodName = match.Groups["method"].Value;
                var attrs = match.Groups["attrs"].Value;
                if (string.Equals(methodName, decl.Name, StringComparison.Ordinal) ||
                    (attrs.Length > 0 && DeepSliceSyntax.SafeIsMatch(CtrlNonActionAttrRegex(), attrs)))
                    continue;
                var openParen = match.Index + match.Length - 1;
                var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                if (closeParen < 0 || closeParen >= bodyEnd) continue;
                var actionParams = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                var actionStart = closeParen + 1;
                var actionEnd = DeepSliceSyntax.FindMethodEnd(file.Code, mask, actionStart, bodyEnd);
                var actionBody = mask.CodeOnly(actionStart, Math.Max(0, actionEnd - actionStart));
                var matched = MatchRequests(context, file, scan, decl, actionParams, actionBody);
                var routeAction = attrs.Length > 0 && DeepSliceSyntax.SafeMatch(ActionNameAttributeRegex(), attrs) is { Success: true } an
                    ? an.Groups["name"].Value : methodName;
                var loc = SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index);
                var httpAttrs = attrs.Length > 0 ? DeepSliceSyntax.SafeMatches(ControllerHttpAttrRegex(), attrs) : Array.Empty<Match>();
                if (httpAttrs.Count > 0) {
                    foreach (var hm in httpAttrs) {
                        var subRoute = hm.Groups["route"].Success ? hm.Groups["route"].Value : string.Empty;
                        EmitEntrypoint(context, file, scan, mask, decl, $"{decl.Name}.{methodName}", SystemEntrypointKind.Http,
                            hm.Groups["verb"].Value.ToUpperInvariant(),
                            ApiEndpointDiscovery.ForSystemController(classRoute, subRoute, stem, routeAction, areaName, isApi),
                            loc, string.IsNullOrEmpty(classRoute) && string.IsNullOrEmpty(subRoute),
                            actionParams, actionBody, actionStart, actionEnd, matched, target, scopeToMethod: true);
                    }
                } else {
                    var rm = attrs.Length > 0 ? DeepSliceSyntax.SafeMatch(ApiEndpointDiscovery.RouteAttribute(), attrs) : Match.Empty;
                    var subRoute = rm.Success ? rm.Groups["route"].Value : string.Empty;
                    EmitEntrypoint(context, file, scan, mask, decl, $"{decl.Name}.{methodName}", SystemEntrypointKind.Http,
                        InferVerbFromRequestsOrName(matched, methodName),
                        ApiEndpointDiscovery.ForSystemController(classRoute, subRoute, stem, routeAction, areaName, isApi),
                        loc, string.IsNullOrEmpty(classRoute) && string.IsNullOrEmpty(subRoute),
                        actionParams, actionBody, actionStart, actionEnd, matched, target, scopeToMethod: true);
                }
            }
        }
    }
    private static void DiscoverFastEndpointsInFile(Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        Func<Dictionary<string, string>> getConstStrings, List<SystemEntrypointInfo> target) {
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start ||
                !decl.BaseRawNames.Any(b => b is "Endpoint" or "EndpointWithoutRequest" or "EndpointWithMapper")) continue;
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            foreach (var verbMatch in DeepSliceSyntax.SafeMatches(ApiEndpointDiscovery.FastEndpointVerb(), file.Code, decl.BodySpan.Start)) {
                if (verbMatch.Index >= bodyEnd) break;
                if (!mask.IsCode(verbMatch.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, verbMatch.Index), decl)) continue;
                var maskedBody = mask.CodeOnly(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start);
                var matched = new List<CqrsRequest>();
                if (context.RequestsBySimple.Count > 0) {
                    var epArgs = CSharpScanner.ExtractAllGenericArguments(decl.BaseList, "Endpoint")
                        .Concat(CSharpScanner.ExtractAllGenericArguments(decl.BaseList, "EndpointWithoutRequest"))
                        .Concat(CSharpScanner.ExtractAllGenericArguments(decl.BaseList, "EndpointWithMapper")).FirstOrDefault();
                    if (epArgs is { Count: >= 1 } &&
                        ApiEndpointDiscovery.ResolveRequest(epArgs[0], context.RequestsBySimple, file.ProjectName, scan.Usings, decl.Namespace) is { } p)
                        matched.Add(p);
                    if (matched.Count == 0) matched.AddRange(MatchRequests(context, file, scan, decl, string.Empty, maskedBody));
                }
                string rawRoute;
                var inferred = false;
                if (verbMatch.Groups["route"].Success) rawRoute = verbMatch.Groups["route"].Value;
                else { inferred = !getConstStrings().TryGetValue(verbMatch.Groups["constRef"].Value, out var c); rawRoute = inferred ? "" : c!; }
                EmitEntrypoint(context, file, scan, mask, decl, decl.Name, SystemEntrypointKind.Http, verbMatch.Groups["verb"].Value.ToUpperInvariant(),
                    inferred && rawRoute.Length == 0 ? "" : ApiEndpointDiscovery.NormalizeRoute(rawRoute),
                    SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, verbMatch.Index), inferred,
                    decl.PrimaryConstructorParameters ?? string.Empty, maskedBody, decl.BodySpan.Start, bodyEnd, matched, target);
            }
        }
    }
    private static bool InheritsControllerBase(Context context, CSharpScanner.ClassDecl decl, Dictionary<CSharpScanner.ClassDecl, bool> cache) {
        if (cache.TryGetValue(decl, out var cached)) return cached;
        cache[decl] = false;
        if (decl.BaseRawNames.Any(b => b is "ControllerBase" or "Controller" or "ApiController" or "BaseController")) return cache[decl] = true;
        foreach (var baseName in decl.BaseTypeNames) {
            if (context.ClassesBySimpleName.ContainsKey(CSharpScanner.SimpleName(baseName)) &&
                context.Hierarchy.TryResolveClass(baseName, decl.Namespace, decl.Usings, decl.ContainingTypes, 0, out _) is { } resolved &&
                InheritsControllerBase(context, resolved, cache))
                return cache[decl] = true;
        }
        return false;
    }
    private static string ExtractClassRoutePrefix(Context context, string code, SourceMask mask, CSharpScanner.ClassDecl declaration) {
        var direct = ApiEndpointDiscovery.ExtractRouteAttributeFromDeclaration(code, mask, declaration);
        if (direct.Length > 0) return direct;
        var visited = new HashSet<CSharpScanner.ClassDecl>(ReferenceEqualityComparer.Instance) { declaration };
        var queue = new Queue<(CSharpScanner.ClassDecl Decl, int Depth)>();
        queue.Enqueue((declaration, 0));
        while (queue.Count > 0) {
            var (cur, depth) = queue.Dequeue();
            if (depth >= 5) continue;
            foreach (var baseName in cur.BaseTypeNames) {
                var baseDecl = context.Hierarchy.TryResolveClass(baseName, cur.Namespace, cur.Usings, cur.ContainingTypes, 0, out _);
                if (baseDecl is null || !visited.Add(baseDecl)) continue;
                if (context.FileByClass.TryGetValue(baseDecl, out var baseEntry)) {
                    var r = ApiEndpointDiscovery.ExtractRouteAttributeFromDeclaration(baseEntry.File.Code, baseEntry.Mask, baseDecl);
                    if (r.Length > 0) return r;
                }
                queue.Enqueue((baseDecl, depth + 1));
            }
        }
        return string.Empty;
    }
    private static string? ExtractClassArea(
        Context context, string code, SourceMask mask, CSharpScanner.ClassDecl declaration, Func<Dictionary<string, string>> getConstStrings) {
        var visited = new HashSet<string>(StringComparer.Ordinal) { declaration.FullName };
        var queue = new Queue<(CSharpScanner.ClassDecl Decl, string Code, SourceMask Mask, int Depth)>();
        queue.Enqueue((declaration, code, mask, 0));
        while (queue.Count > 0) {
            var (curDecl, curCode, curMask, depth) = queue.Dequeue();
            var prefix = ApiEndpointDiscovery.ExtractDeclarationAttributes(curCode, curMask, curDecl, out var start);
            foreach (var match in DeepSliceSyntax.SafeMatches(AreaAttributeRegex(), prefix)) {
                if (!curMask.IsCode(start + match.Index)) continue;
                if (match.Groups["lit"].Success) return match.Groups["lit"].Value;
                var constRef = match.Groups["const"].Value;
                if (string.IsNullOrWhiteSpace(constRef)) continue;
                var constMap = getConstStrings();
                if (constMap.TryGetValue(constRef, out var resolved)) return resolved;
                var dot = constRef.LastIndexOf('.');
                if (dot > 0 && dot < constRef.Length - 1) {
                    var twoPart = constRef.LastIndexOf('.', dot - 1) is var sd && sd >= 0 ? constRef[(sd + 1)..] : constRef;
                    return constMap.TryGetValue(twoPart, out resolved) ? resolved : constRef[(dot + 1)..];
                }
                return constRef;
            }
            if (depth >= 5) continue;
            foreach (var baseName in curDecl.BaseTypeNames) {
                var baseDecl = context.Hierarchy.TryResolveClass(baseName, curDecl.Namespace, curDecl.Usings, curDecl.ContainingTypes, 0, out _);
                if (baseDecl is not null && visited.Add(baseDecl.FullName) && context.FileByClass.TryGetValue(baseDecl, out var baseEntry))
                    queue.Enqueue((baseDecl, baseEntry.File.Code, baseEntry.Mask, depth + 1));
            }
        }
        return null;
    }
    private static bool IsApiControllerClass(Context context, string code, SourceMask mask, CSharpScanner.ClassDecl declaration) {
        var visited = new HashSet<string>(StringComparer.Ordinal) { declaration.FullName };
        var queue = new Queue<(CSharpScanner.ClassDecl Decl, string Code, SourceMask Mask, int Depth)>();
        queue.Enqueue((declaration, code, mask, 0));
        while (queue.Count > 0) {
            var (curDecl, curCode, curMask, depth) = queue.Dequeue();
            if (depth > 0 && curDecl.Name is "Controller" or "ControllerBase") continue;
            if ((curDecl.BaseRawNames.Any(b => b is "ApiController" or "ControllerBase") && !curDecl.BaseRawNames.Contains("Controller", StringComparer.Ordinal)) ||
                ApiEndpointDiscovery.ExtractDeclarationAttributes(curCode, curMask, curDecl, out _).Contains("ApiController", StringComparison.Ordinal))
                return true;
            if (depth >= 5) continue;
            foreach (var baseName in curDecl.BaseTypeNames) {
                var baseDecl = context.Hierarchy.TryResolveClass(baseName, curDecl.Namespace, curDecl.Usings, curDecl.ContainingTypes, 0, out _);
                if (baseDecl is not null && visited.Add(baseDecl.FullName) && context.FileByClass.TryGetValue(baseDecl, out var baseEntry))
                    queue.Enqueue((baseDecl, baseEntry.File.Code, baseEntry.Mask, depth + 1));
            }
        }
        return false;
    }
    private static string InferVerbFromRequestsOrName(List<CqrsRequest> matchedRequests, string methodName) => matchedRequests.Count > 0
            ? (string.Equals(matchedRequests[0].Kind, "Query", StringComparison.Ordinal) ? "GET" : "POST") : methodName switch {
                _ when methodName.StartsWith("Get", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("List", StringComparison.OrdinalIgnoreCase) ||
                       methodName.StartsWith("Find", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Search", StringComparison.OrdinalIgnoreCase) ||
                       methodName.StartsWith("Index", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Details", StringComparison.OrdinalIgnoreCase) => "GET",
                _ when methodName.StartsWith("Delete", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Remove", StringComparison.OrdinalIgnoreCase) => "DELETE",
                _ when methodName.StartsWith("Put", StringComparison.OrdinalIgnoreCase) || methodName.StartsWith("Update", StringComparison.OrdinalIgnoreCase) ||
                       methodName.StartsWith("Edit", StringComparison.OrdinalIgnoreCase) => "PUT",
                _ when methodName.StartsWith("Patch", StringComparison.OrdinalIgnoreCase) => "PATCH", _ => "POST",
            };
    #endregion
    #region Minimal APIs

    [GeneratedRegex(@"(?:(?<target>[A-Za-z_]\w*)\s*\.\s*)?Map(?<verb>Get|Post|Put|Delete|Patch)\s*\(\s*(?:(?<handler>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)?)\s*,\s*@?""(?<route>[^""]*)"")", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex HandlerFirstMapRegex();
    private static void DiscoverMinimalApis(Context context, List<SystemEntrypointInfo> target) {
        Dictionary<(string Project, string ClassName, string MethodName), ApiEndpointDiscovery.LocalMethodInfo>? projectMethods = null;
        Dictionary<(string Project, string ClassName, string MethodName), ApiEndpointDiscovery.LocalMethodInfo> GetProjectMethods() {
            if (projectMethods is not null) return projectMethods;
            projectMethods = new Dictionary<(string, string, string), ApiEndpointDiscovery.LocalMethodInfo>();
            foreach (var (f, s, m) in context.ParsedFiles) {
                if (context.IsTestFile(f) || string.IsNullOrWhiteSpace(f.ProjectName)) continue;
                foreach (var info in ApiEndpointDiscovery.IndexLocalMethods(f, s, m).All)
                    if (info.OwnerClass is not null) projectMethods.TryAdd((f.ProjectName, info.OwnerClass.Name, info.Name), info);
            }
            return projectMethods;
        }
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || !ApiEndpointDiscovery.ContainsMaskedMinimalApiVerb(file.Code, mask)) continue;
            var localMethods = ApiEndpointDiscovery.IndexLocalMethods(file, scan, mask);
            var groupBindings = mask.ContainsCodeToken(".MapGroup") ? ApiEndpointDiscovery.IndexMapGroupBindings(file.Code, scan.Classes, mask)
                : new List<ApiEndpointDiscovery.GroupBinding>();
            var matchedOffsets = new HashSet<int>();
            foreach (var match in DeepSliceSyntax.SafeMatches(ApiEndpointDiscovery.MinimalApiMap(), file.Code)) {
                if (!mask.IsCode(match.Index)) continue;
                var openParen = file.Code.IndexOf('(', match.Index);
                var closeParen = openParen >= 0 ? DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen) : -1;
                if (closeParen <= openParen) continue;
                matchedOffsets.Add(match.Groups["verb"].Index);
                var fullRoute = ApiEndpointDiscovery.CombineRoutes(
                    ApiEndpointDiscovery.ResolveMinimalApiPrefix(file.Code, mask, groupBindings, match.Groups["target"].Value, match.Index) ?? "",
                    match.Groups["route"].Value);
                var enclosing = DeepSliceSyntax.InnermostClass(scan.Classes, match.Index);
                string endpointName = $"Map{match.Groups["verb"].Value}", paramsCode = "", bodyCode = "";
                int locationIndex = match.Index, bodyStart = openParen, bodyEnd = closeParen;
                var traceFile = file; var traceScan = scan; var traceMask = mask; var traceOwner = enclosing;
                var handlerArg = ApiEndpointDiscovery.ExtractSecondArgumentSpan(file.Code, mask, match.Groups["route"].Index + match.Groups["route"].Length + 1, closeParen);
                if (handlerArg.End > handlerArg.Start) {
                    if (ApiEndpointDiscovery.TryParseInlineLambda(file.Code, mask, handlerArg.Start, handlerArg.End, out paramsCode, out bodyCode, out bodyStart, out bodyEnd))
                    {
                    } else if (ResolveMethodGroup(mask.CodeOnly(handlerArg.Start, handlerArg.End - handlerArg.Start).Trim(),
                        enclosing, file.ProjectName ?? "", localMethods, GetProjectMethods) is { } resolved) {
                        var ownerName = resolved.OwnerClass?.Name ?? enclosing?.Name;
                        endpointName = ownerName is not null ? $"{ownerName}.{resolved.Name}" : resolved.Name;
                        locationIndex = resolved.Index;
                        traceFile = resolved.File; traceScan = resolved.Scan; traceMask = resolved.Mask; traceOwner = resolved.OwnerClass;
                        paramsCode = resolved.Params; bodyCode = resolved.Body; bodyStart = resolved.BodyStart; bodyEnd = resolved.BodyEnd;
                    } else { paramsCode = bodyCode = mask.CodeOnly(openParen + 1, closeParen - openParen - 1); }
                }
                EmitEntrypoint(context, file, traceScan, traceMask, traceOwner, endpointName, SystemEntrypointKind.Http,
                    match.Groups["verb"].Value.ToUpperInvariant(), fullRoute,
                    SourceLocation.Create(traceFile.Path, context.Result.RootPath, traceFile.Code, locationIndex), false,
                    paramsCode, bodyCode, bodyStart, bodyEnd,
                    MatchRequests(context, traceFile, traceScan, traceOwner, paramsCode, bodyCode), target, scopeToMethod: true);
            }
            foreach (var match in DeepSliceSyntax.SafeMatches(HandlerFirstMapRegex(), file.Code)) {
                var verbIndex = match.Groups["verb"].Index;
                if (matchedOffsets.Contains(verbIndex) || !mask.IsCode(match.Index) || !mask.IsCode(verbIndex)) continue;
                var handlerName = match.Groups["handler"].Value;
                var enclosing = DeepSliceSyntax.InnermostClass(scan.Classes, match.Index);
                if (!localMethods.TryGet(enclosing, handlerName, out var targetMethod)) continue;
                var subRoute = match.Groups["route"].Success ? match.Groups["route"].Value : "";
                var inferred = !ApiEndpointDiscovery.TryResolveGroupPrefix(groupBindings, match.Groups["target"].Value, match.Index, out var prefix) && enclosing is not null;
                if (inferred && enclosing is not null) prefix = $"/api/{enclosing.Name}";
                var tOwner = targetMethod.OwnerClass ?? enclosing;
                var matched = MatchRequests(context, targetMethod.File, targetMethod.Scan, tOwner, targetMethod.Params, targetMethod.Body);
                EmitEntrypoint(context, file, targetMethod.Scan, targetMethod.Mask, targetMethod.OwnerClass,
                    enclosing is not null ? $"{enclosing.Name}.{handlerName}" : handlerName,
                    SystemEntrypointKind.Http, match.Groups["verb"].Value.ToUpperInvariant(), ApiEndpointDiscovery.CombineRoutes(prefix, subRoute),
                    SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, targetMethod.Index), inferred,
                    targetMethod.Params, targetMethod.Body, targetMethod.BodyStart, targetMethod.BodyEnd, matched, target, scopeToMethod: true);
            }
        }
    }
    private static ApiEndpointDiscovery.LocalMethodInfo? ResolveMethodGroup(string rawHandler, CSharpScanner.ClassDecl? enclosingClass, string projectName,
        ApiEndpointDiscovery.LocalMethodMap localMethods,
        Func<Dictionary<(string Project, string ClassName, string MethodName), ApiEndpointDiscovery.LocalMethodInfo>> getProjectMethods) {
        if (string.IsNullOrWhiteSpace(rawHandler)) return null;
        var expr = rawHandler.Trim();
        var dot = expr.LastIndexOf('.');
        if (dot > 0) {
            var ownerSimple = CSharpScanner.SimpleName(expr[..dot].Trim());
            var methodPart = expr[(dot + 1)..].Trim();
            if (enclosingClass is not null && string.Equals(ownerSimple, enclosingClass.Name, StringComparison.Ordinal))
                return localMethods.TryGet(enclosingClass, methodPart, out var same) ? same : null;
            if (localMethods.TryGet(enclosingClass, methodPart, out var localMatch) &&
                string.Equals(localMatch.OwnerClass?.Name, ownerSimple, StringComparison.Ordinal))
                return localMatch;
            if (getProjectMethods().TryGetValue((projectName, ownerSimple, methodPart), out var remote)) return remote;
            return localMethods.TryGet(enclosingClass, methodPart, out var fb) ? fb : null;
        }
        return localMethods.TryGet(enclosingClass, expr, out var direct) ? direct : null;
    }
    #endregion
    #region Razor Pages and Blazor

    [GeneratedRegex(
        @"\b(?:public|private|protected|internal|async|virtual|override|sealed|new)\s+(?:[^\(\{;=]+?\s+)?(?<method>On(?<verb>Get|Post|Put|Delete|Patch)[A-Za-z0-9_]*)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PageHandlerMethodRegex();
    private static void DiscoverRazorAndBlazor(Context context, List<SystemEntrypointInfo> target) {
        var root = context.Result.RootPath;
        var (cshtmlFiles, razorFiles) = ScanFiles.For(context.Result).EntrypointMarkup();
        var handledCshtml = new HashSet<string>(PathComparer.Ordinal);
        DiscoverPageModels(context, handledCshtml, target);
        DiscoverStandaloneRazorPages(context, root, cshtmlFiles, handledCshtml, target);
        DiscoverBlazorComponents(context, root, razorFiles, target);
    }
    private static void DiscoverPageModels(Context context, HashSet<string> handledCshtml, List<SystemEntrypointInfo> target) {
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || scan.Classes.Count == 0) continue;
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start || !InheritsPageModel(context, decl)) continue;
                var injects = new List<string>();
                var route = ApiEndpointDiscovery.ResolveRazorPageRoute(file.Path, decl, injects, out var cshtmlPath, out var inferred);
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                var memberTypes = ApiEndpointDiscovery.CollectClassMemberTypes(decl, file.Code, mask, scan.Classes);
                var emitted = false;
                foreach (var match in DeepSliceSyntax.SafeMatches(PageHandlerMethodRegex(), file.Code, decl.BodySpan.Start)) {
                    if (match.Index >= bodyEnd) break;
                    if (!mask.IsCode(match.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, match.Index), decl)) continue;
                    var openParen = match.Index + match.Length - 1;
                    var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                    if (closeParen < 0 || closeParen >= bodyEnd) continue;
                    var paramsCode = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                    var mStart = closeParen + 1;
                    var mEnd = DeepSliceSyntax.FindMethodEnd(file.Code, mask, mStart, bodyEnd);
                    var bodyCode = mask.CodeOnly(mStart, Math.Max(0, mEnd - mStart));
                    var matched = MatchRequests(context, file, scan, decl, paramsCode, bodyCode);
                    ApiEndpointDiscovery.AddMemberDispatchedRequests(bodyCode, memberTypes, context.RequestsBySimple,
                        file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes, matched);
                    EmitEntrypoint(context, file, scan, mask, decl, $"{decl.Name}.{match.Groups["method"].Value}",
                        SystemEntrypointKind.RazorPage, match.Groups["verb"].Value.ToUpperInvariant(), route,
                        SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index), inferred,
                        paramsCode, bodyCode, mStart, mEnd, matched, target, injects, scopeToMethod: true);
                    emitted = true;
                }
                if (emitted && cshtmlPath is not null) handledCshtml.Add(cshtmlPath);
            }
        }
    }
    private static void DiscoverStandaloneRazorPages(
        Context context, string root, List<string> cshtmlFiles, HashSet<string> handledCshtml, List<SystemEntrypointInfo> target) {
        foreach (var cshtmlPath in cshtmlFiles) {
            if (handledCshtml.Contains(cshtmlPath) || !ApiEndpointDiscovery.IsIncludedPath(context.PathFilter, root, cshtmlPath)) continue;
            var ownerProject = ProjectLocator.FindOwningProject(context.Result.Projects, cshtmlPath)?.Name;
            if (context.IsTestProject(ownerProject)) continue;
            var markup = ScanFiles.For(context.Result).ReadMarkup(cshtmlPath);
            if (markup is null || !markup.Contains("@page", StringComparison.Ordinal)) continue;
            var directive = ApiEndpointDiscovery.FindPageDirective(markup);
            if (!directive.Success) continue;
            var explicitRoute = directive.Groups["route"].Success ? directive.Groups["route"].Value.Trim() : "";
            var inferred = explicitRoute.Length == 0;
            var route = inferred ? ApiEndpointDiscovery.DerivePagesConventionRoute(cshtmlPath, Path.GetFileNameWithoutExtension(cshtmlPath))
                : ApiEndpointDiscovery.NormalizeRoute(explicitRoute);
            var injects = ApiEndpointDiscovery.ExtractRazorInjects(markup);
            var scan = new CSharpScanner.FileScan { Namespace = "" };
            if (injects.Count > 0) scan.Usings.AddRange(ApiEndpointDiscovery.BuildCombinedUsings(markup, null));
            EmitEntrypoint(context, new SourceFile(cshtmlPath, "", ownerProject), scan, SourceMask.Build(""), null,
                Path.GetFileNameWithoutExtension(cshtmlPath), SystemEntrypointKind.RazorPage, "GET", route,
                SourceLocation.FromLine(cshtmlPath, root, 1, 1), inferred, "", "", 0, 0, [], target, injects);
        }
    }
    private static void DiscoverBlazorComponents(Context context, string root, List<string> razorFiles, List<SystemEntrypointInfo> target) {
        var handledCodeBehind = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (razorFiles.Count > 0) {
            var filesByPath = new Dictionary<string, (SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)>(PathComparer.Ordinal);
            foreach (var item in context.ParsedFiles) filesByPath.TryAdd(item.File.Path, item);
            foreach (var razorPath in razorFiles) {
                if (!ApiEndpointDiscovery.IsIncludedPath(context.PathFilter, root, razorPath)) continue;
                var cbPath = razorPath + ".cs";
                var hasCb = filesByPath.TryGetValue(cbPath, out var cb);
                if (hasCb) handledCodeBehind.Add(cbPath);
                var ownerProject = hasCb ? cb.File.ProjectName : ProjectLocator.FindOwningProject(context.Result.Projects, razorPath)?.Name;
                if (context.IsTestProject(ownerProject)) continue;
                var markup = ScanFiles.For(context.Result).ReadMarkup(razorPath);
                if (markup is null || !markup.Contains("@page", StringComparison.Ordinal)) continue;
                var routes = ApiEndpointDiscovery.FindPageRoutes(markup);
                if (routes.Count == 0) continue;
                var usings = ApiEndpointDiscovery.BuildCombinedUsings(markup, hasCb ? cb.Scan.Usings : null);
                var injects = ApiEndpointDiscovery.ExtractRazorInjects(markup);
                var matched = new List<CqrsRequest>();
                var combinedBlock = new List<string>();
                var maskedBlocks = new List<string>();
                foreach (var block in ApiEndpointDiscovery.ExtractCodeBlocks(markup)) {
                    combinedBlock.Add(block);
                    var bMask = SourceMask.Build(block);
                    var masked = bMask.CodeOnly(0, block.Length);
                    maskedBlocks.Add(masked);
                    if (context.RequestsBySimple.Count > 0) {
                        var tempDecl = new CSharpScanner.ClassDecl {
                            Name = "__RazorComponent", Namespace = "", BaseList = "", BaseTypeNames = new(), BaseRawNames = new(), BodySpan = (0, block.Length),
                        };
                        ApiEndpointDiscovery.CollectDispatchedOrCreated(
                            masked, ApiEndpointDiscovery.CollectClassMemberTypes(tempDecl, block, bMask, CSharpScanner.ScanText(block, bMask).Classes),
                            context.RequestsBySimple, ownerProject, usings, hasCb ? cb.Scan.Classes.FirstOrDefault()?.Namespace : null, null, matched);
                    }
                }
                CSharpScanner.ClassDecl? cbDecl = null;
                if (hasCb) {
                    foreach (var decl in cb.Scan.Classes) {
                        if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
                        cbDecl ??= decl;
                        var bodyEnd = Math.Min(cb.File.Code.Length, decl.BodySpan.End);
                        if (context.RequestsBySimple.Count > 0) {
                            ApiEndpointDiscovery.CollectDispatchedOrCreated(cb.Mask.CodeOnly(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start),
                                ApiEndpointDiscovery.CollectClassMemberTypes(decl, cb.File.Code, cb.Mask, cb.Scan.Classes),
                                context.RequestsBySimple, cb.File.ProjectName, usings, decl.Namespace, decl.ContainingTypes, matched);
                        }
                    }
                }
                var compName = Path.GetFileNameWithoutExtension(razorPath);
                var loc = SourceLocation.FromLine(razorPath, root, 1, 1);
                foreach (var route in routes) {
                    if (hasCb && cbDecl is not null) {
                        var bodyEnd = Math.Min(cb.File.Code.Length, cbDecl.BodySpan.End);
                        EmitEntrypoint(context, cb.File, cb.Scan, cb.Mask, cbDecl, compName, SystemEntrypointKind.Blazor,
                            "BLAZOR", route, loc, false, cbDecl.PrimaryConstructorParameters ?? "",
                            cb.Mask.CodeOnly(cbDecl.BodySpan.Start, bodyEnd - cbDecl.BodySpan.Start) + "\n" + string.Join('\n', maskedBlocks),
                            cbDecl.BodySpan.Start, bodyEnd, matched, target, injects);
                    } else {
                        var synScan = new CSharpScanner.FileScan { Namespace = cbDecl?.Namespace ?? "" };
                        synScan.Usings.AddRange(usings);
                        var blockText = string.Join('\n', combinedBlock);
                        var synMask = SourceMask.Build(blockText);
                        EmitEntrypoint(context, new SourceFile(razorPath, blockText, ownerProject), synScan, synMask, null,
                            compName, SystemEntrypointKind.Blazor, "BLAZOR", route, loc, false, "",
                            synMask.CodeOnly(0, blockText.Length), 0, blockText.Length, matched, target, injects);
                    }
                }
            }
        }
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || handledCodeBehind.Contains(file.Path) || !file.Code.Contains("Route", StringComparison.Ordinal)) continue;
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
                if (!file.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase) &&
                    !decl.BaseRawNames.Any(b => b is "ComponentBase" or "OwningComponentBase"))
                    continue;
                var route = ApiEndpointDiscovery.ExtractRouteAttributeFromDeclaration(file.Code, mask, decl);
                if (string.IsNullOrEmpty(route)) continue;
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                var maskedBody = mask.CodeOnly(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start);
                var matched = new List<CqrsRequest>();
                if (context.RequestsBySimple.Count > 0) {
                    ApiEndpointDiscovery.CollectDispatchedOrCreated(
                        maskedBody, ApiEndpointDiscovery.CollectClassMemberTypes(decl, file.Code, mask, scan.Classes),
                        context.RequestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes, matched);
                }
                EmitEntrypoint(context, file, scan, mask, decl, decl.Name, SystemEntrypointKind.Blazor, "BLAZOR", ApiEndpointDiscovery.NormalizeRoute(route),
                    SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, decl.NameIndex), false,
                    decl.PrimaryConstructorParameters ?? "", maskedBody, decl.BodySpan.Start, bodyEnd, matched, target);
            }
        }
    }
    private static bool InheritsPageModel(Context context, CSharpScanner.ClassDecl decl) {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var (cur, depth) = (decl, 0); depth < 8 && cur is not null; depth++) {
            if (cur.BaseRawNames.Any(b => b == "PageModel" || b.EndsWith("PageModel", StringComparison.Ordinal))) return true;
            if (!visited.Add(cur.FullName)) break;
            cur = cur.BaseTypeNames.Select(b => context.Hierarchy.TryResolveClass(b, cur.Namespace, cur.Usings, cur.ContainingTypes, 0, out _))
                                   .FirstOrDefault(r => r is not null);
        }
        return false;
    }
    #endregion
}
