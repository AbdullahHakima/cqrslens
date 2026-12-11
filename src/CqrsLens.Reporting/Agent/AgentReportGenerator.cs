using System.Text;
using System.Text.Json.Nodes;

namespace CqrsLens;

/// <summary>Produces bounded markdown and structured JSON views for AI coding agents.</summary>
public static class AgentReportGenerator {
    public static string Generate(AnalysisResult result, string? sliceFilter = null, int maxSlices = 0) => GenerateMapCore(result, sliceFilter, maxSlices);
    public static string GenerateSliceData(AnalysisResult result, string? sliceFilter = null, int maxSlices = 0)
        => GenerateSliceDataCore(result, sliceFilter, maxSlices);
    public static string GenerateDnaAndIndex(AnalysisResult result, bool includeIndex = false) => GenerateDnaCore(result, includeIndex);
    public static string GenerateEntityImpact(AnalysisResult result, string entityFilter, bool containsFilter = false, int maxResults = 0)
        => GenerateEntityCore(result, entityFilter, containsFilter, maxResults);
    public static string GenerateRequestImpact(AnalysisResult result, string requestFilter, bool containsFilter = false, int maxResults = 0)
        => GenerateRequestCore(result, requestFilter, containsFilter, maxResults);
    public static string GenerateChecksSummary(AnalysisResult result) => AgentChecksSummaryGenerator.Generate(result);
    internal static string GenerateChecksSummary(AnalysisResult result, CheckFilter filter) => AgentChecksSummaryGenerator.Generate(result, filter);
    internal static string GenerateChecksGrouped(AnalysisResult result, CheckFilter filter, string groupBy)
        => AgentChecksSummaryGenerator.GenerateGrouped(result, filter, groupBy);
    public static string VerifyClaim(AnalysisResult result, string? subject, string? relation, string? claimObject)
        => AgentClaimVerifier.Format(AgentClaimVerifier.Verify(result, subject, relation, claimObject));
    private static JsonObject WithMeta(JsonObject node, string? project, SourceLocation? loc) {
        if (!string.IsNullOrEmpty(project)) node["project"] = project;
        if (loc is not null) node["location"] = $"{loc.File}:{loc.Line}";
        return node;
    }
    // --- AgentCheckRules ---
    internal static readonly IReadOnlyList<string> AllCheckRules = new[] {
        ArchitectureChecker.MissingHandlerCode, ArchitectureChecker.MultipleHandlersCode,
        ArchitectureChecker.LayerViolationCode, ArchitectureChecker.ApplicationLayerViolationCode,
        ArchitectureChecker.CircularProjectDependencyCode, ArchitectureChecker.CircularServiceDependencyCode,
        ArchitectureChecker.CommandWithoutValidatorCode, ArchitectureChecker.OrphanValidatorCode,
        ArchitectureChecker.OrphanNotificationCode, ArchitectureChecker.AmbiguousProjectNameCode,
        ArchitectureChecker.UnreachableRequestCode, ArchitectureChecker.UnpublishedNotificationCode,
    };
    // --- AgentReportLimits ---
    internal const int DefaultSliceLimit = 5; internal const int MaxSliceLimit = 25;
    internal const int MaxTraceCharacters = 14_000; internal const int MaxListItems = 12;
    internal const int MaxCheckLimit = 200;
    internal const int MaxDiffLimit = 200;
    internal static readonly HashSet<string> GenericKindFilters = new(StringComparer.OrdinalIgnoreCase) {
        "Command", "Query", "Request", "Handler", "Notification", "Event", "CommandHandler", "QueryHandler",
    };
    // --- AgentReportLookups ---
    internal static (Dictionary<string, T> ByFull, Dictionary<string, T> BySimple) BuildLookups<T>(IEnumerable<T> items,
        Func<T, string> fullName, Func<T, string> simpleName) where T : class {
        var byFullCandidates = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        var bySimpleCandidates = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var item in items) {
            var full = fullName(item);
            if (!byFullCandidates.TryGetValue(full, out var fullList)) byFullCandidates[full] = fullList = new List<T>();
            fullList.Add(item);
            var simple = simpleName(item);
            if (!bySimpleCandidates.TryGetValue(simple, out var list)) bySimpleCandidates[simple] = list = new List<T>();
            list.Add(item);
        }
        // A name is safe to resolve only when exactly one declaration owns it. Otherwise
        // `Resolve` would silently return whichever type happened to be scanned first.
        var byFull = byFullCandidates.Where(pair => pair.Value.Count == 1).ToDictionary(pair => pair.Key, pair => pair.Value[0], StringComparer.Ordinal);
        var bySimple = bySimpleCandidates.Where(pair => pair.Value.Count == 1).ToDictionary(pair => pair.Key, pair => pair.Value[0], StringComparer.Ordinal);
        return (byFull, bySimple);
    }
    internal static T? Resolve<T>(string name, IReadOnlyDictionary<string, T> byFull, IReadOnlyDictionary<string, T> bySimple) where T : class {
        if (byFull.TryGetValue(name, out var hit)) return hit;
        return bySimple.TryGetValue(CSharpScanner.SimpleName(name), out hit) ? hit : null;
    }
    // --- AgentReportFormatter ---
    internal static string JoinLimited<T>(IEnumerable<T> items, int limit, Func<T, string> format) {
        var list = items as IList<T> ?? items.ToList();
        var text = string.Join(", ", list.Take(limit).Select(format));
        return list.Count > limit ? $"{text} … +{list.Count - limit} more" : text;
    }
    internal static string EntityNameFromLabel(string label) {
        var open = label.IndexOf('(');
        var close = label.LastIndexOf(')');
        return open >= 0 && close > open + 1 ? label[(open + 1)..close].Trim() : label.Trim();
    }
    internal static string EntityPropertyFromLabel(string label) { var open = label.IndexOf('('); return open > 0 ? label[..open].Trim() : ""; }
    internal static bool TypeContainsName(string type, string name) {
        var tokenStart = -1;
        for (var i = 0; i <= type.Length; i++) {
            var isTokenChar = i < type.Length && (char.IsLetterOrDigit(type[i]) || type[i] == '_');
            if (isTokenChar) {
                if (tokenStart < 0) tokenStart = i;
                continue;
            }
            if (tokenStart >= 0) {
                if (type.AsSpan(tokenStart, i - tokenStart).Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
                tokenStart = -1;
            }
        }
        return false;
    }
    internal static string FormatNotificationHandlerSummary(string nhName,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple) {
        var nh = Resolve(nhName, notifHandlersByFull, notifHandlersBySimple);
        var baseText = $"`{CSharpScanner.SimpleName(nhName)}`{FormatLoc(nh?.Location)}";
        if (nh is null) return baseText;
        var details = new List<string>();
        if (nh.TouchedEntities.Count > 0)
            details.Add($"Touches: {JoinLimited(nh.TouchedEntities, MaxListItems, e => $"`{e}`")}");
        if (nh.PublishedNotifications.Count > 0)
            details.Add($"Publishes: {JoinLimited(nh.PublishedNotifications, MaxListItems, n => $"`{CSharpScanner.SimpleName(n)}`")}");
        if (nh.DispatchedRequests.Count > 0)
            details.Add($"Dispatches: {JoinLimited(nh.DispatchedRequests, MaxListItems, d => $"`{CSharpScanner.SimpleName(d)}`")}");
        return details.Count == 0 ? baseText : $"{baseText} [{string.Join("; ", details)}]";
    }
    internal static bool EndpointTargetsRequest(EndpointInfo endpoint, CqrsRequest request, bool allowSimpleNameFallback) {
        if (!string.IsNullOrEmpty(endpoint.TargetRequestFullName))
            return string.Equals(endpoint.TargetRequestFullName, request.FullName, StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(endpoint.TargetRequestNamespace)) {
            return string.Equals(endpoint.TargetRequestNamespace, request.Namespace, StringComparison.Ordinal) &&
                   string.Equals(endpoint.TargetRequestName, request.Name, StringComparison.Ordinal);
        }
        // No namespace information at all: a simple-name match is safe only when the name is unique.
        return allowSimpleNameFallback && string.Equals(endpoint.TargetRequestName, request.Name, StringComparison.Ordinal);
    }
    internal static string FormatEndpoint(EndpointInfo endpoint) {
        var inferred = endpoint.IsInferred ? " _(inferred)_" : "";
        return $"`{endpoint.DisplayLabel}`{inferred} (`{endpoint.Name}`{FormatLoc(endpoint.Location)})";
    }
    internal static string FormatLoc(SourceLocation? loc) => loc is null ? "" : $" (`{loc.File}:{loc.Line}`)";
    // --- AgentArchitectureDnaWriter ---
    internal static void AppendArchitecturalDna(StringBuilder sb, AnalysisResult result, IReadOnlyDictionary<string, HandlerInfo> handlersByFull,
        IReadOnlyDictionary<string, HandlerInfo> handlersBySimple) {
        sb.AppendLine("## Architectural DNA & Conventions");
        sb.AppendLine();
        AppendTopology(sb, result);
        AppendConventions(sb, result, handlersByFull, handlersBySimple);
        sb.AppendLine();
    }
    private static void AppendTopology(StringBuilder sb, AnalysisResult result) {
        if (result.Projects.Count == 0) return;
        sb.AppendLine("### Layer & Project Topology");
        foreach (var p in result.Projects.OrderBy(p => p.Layer, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) {
            var refs = p.ReferenceNames.Count > 0
                ? $" → references {string.Join(", ", p.ReferenceNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).Select(r => $"`{r}`"))}"
                : " (leaf project)";
            sb.AppendLine($"- **`{p.Name}`** [Layer: `{p.Layer}`]{refs}");
        }
        sb.AppendLine();
    }
    private static void AppendConventions(StringBuilder sb, AnalysisResult result, IReadOnlyDictionary<string, HandlerInfo> handlersByFull,
        IReadOnlyDictionary<string, HandlerInfo> handlersBySimple) {
        sb.AppendLine("### Codebase Conventions");
        var mediatorLabel = result.Conventions.Count > 0 ? string.Join(", ", result.Conventions)
            : "not detected (no mediator/dispatch convention found in source)";
        sb.AppendLine($"- **Mediator / Dispatch**: `{mediatorLabel}`");
        if (result.ArchitectureStyles.Count > 0)
            sb.AppendLine($"- **Architecture Styles**: {string.Join(", ", result.ArchitectureStyles.Select(s => $"`{s}`"))}");
        foreach (var solution in result.SolutionStyles)
            sb.AppendLine($"  - Solution `{solution.Path}` ({solution.Projects.Count} projects, {solution.HostCount} services): {string.Join(", ", solution.Styles.Select(s => $"`{s}`"))}");
        if (result.Workspace is { } workspace) {
            sb.AppendLine($"- **Workspace Topology**: {WorkspaceTopologyRenderer.Summary(workspace)}");
            foreach (var link in workspace.Links.GroupBy(l => (l.FromUnit, l.ToUnit)).Take(20))
                sb.AppendLine($"  - `{link.Key.FromUnit}` → `{link.Key.ToUnit}`: {string.Join(", ", link.Select(l => l.Kind).Distinct().Order().Select(WorkspaceTopologyRenderer.KindLabel))}");
        }
        var directEntrypoints = result.SystemEntrypoints.Where(e => e.ExecutionStyle != SystemExecutionStyle.Cqrs).ToList();
        if (directEntrypoints.Count > 0) {
            var styleCounts = directEntrypoints.GroupBy(e => SystemViewFilter.StyleLabel(e.ExecutionStyle), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Select(g => $"{g.Key} ({g.Count()})");
            sb.AppendLine($"- **Direct Entrypoints & Workers**: {directEntrypoints.Count} ({string.Join(", ", styleCounts)})");
        }
        if (result.IntegrationFlows.Count > 0) {
            var flowKinds = result.IntegrationFlows.GroupBy(f => f.Kind).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
                .Take(4).Select(g => $"{g.Key} ({g.Count()})");
            sb.AppendLine($"- **Integration Flows**: {result.IntegrationFlows.Count} ({string.Join(", ", flowKinds)})");
        }
        if (result.Requests.Count > 0) { AppendSliceLayout(sb, result, handlersByFull, handlersBySimple); AppendRequestProjects(sb, result); }
        if (result.Behaviors.Count > 0) {
            var behaviors = string.Join(", ", result.Behaviors.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
                .Select(b => $"`{b.Name}`{FormatLoc(b.Location)}"));
            sb.AppendLine($"- **Pipeline Behaviors**: {behaviors}");
        }
        if (result.DbContexts.Count > 0) {
            var contexts = string.Join(", ", result.DbContexts.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Select(c => $"`{c.Name}` ({c.DbSets.Count} DbSet(s){FormatLoc(c.Location)})"));
            sb.AppendLine($"- **Data Contexts**: {contexts}");
        }
        var nonEfStores = result.DataStores.Where(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6).ToList();
        if (nonEfStores.Count > 0) {
            var stores = string.Join(", ", nonEfStores.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Take(10).Select(s => {
                    var prov = string.IsNullOrWhiteSpace(s.Provider) || s.Name.Contains(s.Provider, StringComparison.OrdinalIgnoreCase)
                        ? "" : $" [{s.Provider}]";
                    return $"`{s.Name}`{prov} ({s.Entities.Count} entities/tables{FormatLoc(s.Location)})";
                }));
            var more = nonEfStores.Count > 10 ? $" +{nonEfStores.Count - 10} more" : "";
            sb.AppendLine($"- **Data Stores**: {stores}{more}");
        }
    }
    private static void AppendSliceLayout(StringBuilder sb, AnalysisResult result, IReadOnlyDictionary<string, HandlerInfo> handlersByFull,
        IReadOnlyDictionary<string, HandlerInfo> handlersBySimple) {
        var colocatedCount = 0;
        var linkedCount = 0;
        foreach (var r in result.Requests) {
            if (r.Location is null || r.Handlers.Count == 0) continue;
            var h = Resolve(r.Handlers[0], handlersByFull, handlersBySimple);
            if (h?.Location is null) continue;
            linkedCount++;
            if (string.Equals(r.Location.File, h.Location.File, StringComparison.OrdinalIgnoreCase)) colocatedCount++;
        }
        if (linkedCount == 0) return;
        var layoutStyle = colocatedCount * 2 >= linkedCount
            ? $"Co-located vertical slices ({colocatedCount}/{linkedCount} requests share a file with their handler)"
            : $"Separate request and handler files ({linkedCount - colocatedCount}/{linkedCount} handlers in dedicated files)";
        sb.AppendLine($"- **Slice File Layout**: {layoutStyle}");
    }
    private static void AppendRequestProjects(StringBuilder sb, AnalysisResult result) {
        var reqProjects = result.Requests.Where(r => !string.IsNullOrEmpty(r.ProjectName))
            .Select(r => r.ProjectName!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (reqProjects.Count > 0)
            sb.AppendLine($"- **Request Contracts Live In**: {string.Join(", ", reqProjects.Select(p => $"`{p}`"))}");
    }
    // --- AgentDataModelWriter ---
    internal static void AppendDataModelSummary(StringBuilder sb, AnalysisResult result, string? filter,
        List<CqrsRequest> matchedRequests, bool exactFilter = false, IEnumerable<string>? extraTouchedEntities = null) {
        var touchedSet = new HashSet<string>(matchedRequests.SelectMany(r => r.TouchedEntities), StringComparer.OrdinalIgnoreCase);
        if (extraTouchedEntities is not null) {
            foreach (var ent in extraTouchedEntities) touchedSet.Add(ent);
        }
        bool Matches(string value, string? property = null) {
            if (filter is null) return true;
            if (exactFilter) {
                return value.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                       (property is not null && property.Equals(filter, StringComparison.OrdinalIgnoreCase));
            }
            return value.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                   (property is not null && property.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }
        var anyOutput = false;
        var sectionSb = new StringBuilder();
        foreach (var ctx in result.DbContexts.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)) {
            var relevantSets = filter is null ? ctx.DbSets : ctx.DbSets.Where(s => {
                    var entitySimple = CSharpScanner.SimpleName(s.Entity);
                    var label = $"{s.Property} ({entitySimple})";
                    // Entity impact shows only the requested entity's schema. A slice may touch
                    // several other DbSets, but those are not part of the entity being traced.
                    if (exactFilter) return Matches(entitySimple, s.Property);
                    return touchedSet.Contains(label) || Matches(entitySimple, s.Property);
                }).ToList();
            if (filter is not null && relevantSets.Count == 0) continue;
            anyOutput = true;
            sectionSb.AppendLine($"### DbContext: `{ctx.Name}`{FormatLoc(ctx.Location)}");
            if (relevantSets.Count > 0) {
                var setList = JoinLimited(relevantSets, 20, s => $"`{s.Property}` → `{s.Entity}`");
                sectionSb.AppendLine($"- **DbSets**: {setList}");
            }
            var relevantEntityNames = new HashSet<string>(relevantSets.Select(s => CSharpScanner.SimpleName(s.Entity)), StringComparer.OrdinalIgnoreCase);
            AppendEntities(sectionSb, ctx, filter, relevantEntityNames, Matches);
            AppendRelationships(sectionSb, ctx, filter);
            sectionSb.AppendLine();
        }
        if (anyOutput) { sb.AppendLine("## Data Model (EF Core)"); sb.AppendLine(); sb.Append(sectionSb); }
        AppendNonEfStoresSummary(sb, result, filter, Matches);
    }
    private static void AppendNonEfStoresSummary(StringBuilder sb, AnalysisResult result, string? filter, Func<string, string?, bool> matches) {
        var nonEfStores = result.DataStores.Where(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (nonEfStores.Count == 0) return;
        var matchedStores = new List<(DataStoreInfo Store, List<string> Entities)>();
        foreach (var store in nonEfStores) {
            var relevantEntities = filter is null ? store.Entities.ToList() : store.Entities.Where(e => matches(CSharpScanner.SimpleName(e), null)).ToList();
            if (filter is not null && relevantEntities.Count == 0 && !matches(store.Name, store.Technology)) continue;
            matchedStores.Add((store, relevantEntities));
        }
        if (matchedStores.Count == 0) return;
        sb.AppendLine("## Data Model (Non-EF Data Stores)");
        sb.AppendLine();
        foreach (var (store, entities) in matchedStores) {
            var prov = string.IsNullOrWhiteSpace(store.Provider) ? "" : $" ({store.Provider})";
            sb.AppendLine($"### Data Store: `{store.Name}` — `{store.Technology}`{prov}{FormatLoc(store.Location)}");
            if (entities.Count > 0) {
                var list = JoinLimited(entities, 25, e => $"`{e}`");
                sb.AppendLine($"- **Entities / Tables**: {list}");
            }
            if (store.AccessedBy.Count > 0) {
                var acc = JoinLimited(store.AccessedBy, 15, a => $"`{CSharpScanner.SimpleName(a)}`");
                sb.AppendLine($"- **Accessed By**: {acc}");
            }
            sb.AppendLine();
        }
    }
    private static void AppendEntities(StringBuilder sb, DbContextInfo ctx, string? filter,
        HashSet<string> relevantEntityNames, Func<string, string?, bool> matches) {
        foreach (var entity in ctx.Entities.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)) {
            if (filter is not null && !relevantEntityNames.Contains(entity.Name) && !matches(entity.Name, null)) continue;
            var keys = entity.Properties.Where(p => p.IsKey).Select(p => $"`{p.Name}: {p.Type}` (PK)");
            var fks = entity.Properties.Where(p => p.IsForeignKey && !p.IsKey).Select(p => $"`{p.Name}: {p.Type}` (FK)");
            var scalars = entity.Properties.Where(p => !p.IsKey && !p.IsForeignKey && !p.IsNavigation).Select(p => $"`{p.Name}: {p.Type}`");
            var allProps = keys.Concat(fks).Concat(scalars).ToList();
            var propsText = JoinLimited(allProps, 40, p => p);
            if (allProps.Count == 0) propsText = "_no scalar properties_";
            sb.AppendLine($"- **Entity `{entity.Name}`**{FormatLoc(entity.Location)}: {propsText}");
        }
    }
    private static void AppendRelationships(StringBuilder sb, DbContextInfo ctx, string? filter) {
        if (filter is not null || ctx.Relationships.Count == 0) return;
        var rels = ctx.Relationships.Select(r => {
            var arrow = r.Kind switch { EntityRelationshipKind.OneToOne => "1:1", EntityRelationshipKind.ManyToMany => "*:*", _ => "1:*", };
            return $"`{CSharpScanner.SimpleName(r.PrincipalEntity)}` {arrow} `{CSharpScanner.SimpleName(r.DependentEntity)}`";
        });
        sb.AppendLine($"- **Relationships**: {string.Join(", ", rels)}");
    }
    // --- AgentDnaIndexGenerator ---
    private static string GenerateDnaCore(AnalysisResult result, bool includeIndex = false) {
        ArgumentNullException.ThrowIfNull(result);
        var rootName = new DirectoryInfo(result.RootPath).Name;
        var sb = new StringBuilder();
        var (handlersByFull, handlersBySimple) = BuildLookups(result.Handlers, h => h.FullName, h => h.Name);
        sb.AppendLine($"# CqrsLens Architectural DNA & Slice Index — `{rootName}`");
        sb.AppendLine();
        sb.AppendLine($"> {result.Projects.Count} project(s), {result.Endpoints.Count} endpoint(s), " +
                      $"{result.Requests.Count} request(s), {result.Handlers.Count} handler(s), " +
                      $"{result.Validators.Count} validator(s), {result.Behaviors.Count} behavior(s), " +
                      $"{result.Notifications.Count} notification(s), {result.DbContexts.Count} DbContext(s).");
        sb.AppendLine();
        AppendArchitecturalDna(sb, result, handlersByFull, handlersBySimple);
        sb.AppendLine($"## Vertical Slice Index ({result.Requests.Count})");
        sb.AppendLine();
        if (!includeIndex) {
            sb.AppendLine($"_Index omitted to keep this response compact. Call `get_architecture_dna` with `includeIndex: true` to list all {result.Requests.Count} slice(s), or use `trace_slice` with a domain noun._");
            sb.AppendLine();
            return sb.ToString();
        }
        if (result.Requests.Count == 0) {
            sb.AppendLine("_No CQRS requests discovered._");
        } else {
            foreach (var r in result.Requests.Take(200)) {
                var response = string.IsNullOrEmpty(r.ResponseType) ? "void" : r.ResponseType;
                var ep = r.Entrypoints.Count > 0 ? $" [{string.Join(", ", r.Entrypoints.Take(3))}]" : "";
                var proj = string.IsNullOrEmpty(r.ProjectName) ? "" : $" (`{r.ProjectName}`)";
                sb.AppendLine($"- **[{r.Kind}] `{r.Name}`** → `{response}`{ep}{proj}{FormatLoc(r.Location)}");
            }
            if (result.Requests.Count > 200)
                sb.AppendLine($"- _+{result.Requests.Count - 200} more slice(s); use `trace_slice` to narrow._");
        }
        sb.AppendLine();
        if (result.Notifications.Count > 0) {
            sb.AppendLine($"## Domain Events & Notifications Index ({result.Notifications.Count})");
            sb.AppendLine();
            foreach (var n in result.Notifications.Take(100))
                sb.AppendLine($"- **`{n.Name}`** ({n.Handlers.Count} handler(s)){FormatLoc(n.Location)}");
            if (result.Notifications.Count > 100)
                sb.AppendLine($"- _+{result.Notifications.Count - 100} more notification(s)._");
            sb.AppendLine();
        }
        return sb.ToString();
    }
    // --- AgentEntityImpactGenerator ---
    private static string GenerateEntityCore(AnalysisResult result, string entityFilter, bool containsFilter = false, int maxResults = 0) {
        ArgumentNullException.ThrowIfNull(result);
        var filter = (entityFilter ?? "").Trim();
        var sb = new StringBuilder();
        var rootName = new DirectoryInfo(result.RootPath).Name;
        sb.AppendLine($"# CqrsLens Entity Impact Trace — `{filter}` (`{rootName}`)");
        sb.AppendLine();
        var (handlersByFull, handlersBySimple) = BuildLookups(result.Handlers, h => h.FullName, h => h.Name);
        bool MatchesEntityLabel(string label) {
            if (containsFilter) return label.Contains(filter, StringComparison.OrdinalIgnoreCase);
            var entity = EntityNameFromLabel(label);
            var property = EntityPropertyFromLabel(label);
            return entity.Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                   CSharpScanner.SimpleName(entity).Equals(filter, StringComparison.OrdinalIgnoreCase) ||
                   property.Equals(filter, StringComparison.OrdinalIgnoreCase);
        }
        bool MatchesType(string? type) {
            if (string.IsNullOrEmpty(type)) return false;
            return containsFilter ? type.Contains(filter, StringComparison.OrdinalIgnoreCase) : TypeContainsName(type, filter);
        }
        var impactedRequests = result.Requests.Where(r => r.TouchedEntities.Any(MatchesEntityLabel) || MatchesType(r.ResponseType) ||
                r.Properties.Any(p => MatchesType(p.Type)) || r.Handlers.Any(hName => {
                    var h = Resolve(hName, handlersByFull, handlersBySimple);
                    return h is not null && (h.TouchedEntities.Any(MatchesEntityLabel) || h.Dependencies.Any(MatchesType));
                })).ToList();
        var impactedEntrypoints = result.SystemEntrypoints.Where(e => e.ExecutionStyle != SystemExecutionStyle.Cqrs &&
                        e.TouchedEntities.Any(MatchesEntityLabel)).OrderBy(e => e.Kind)
            .ThenBy(e => e.ProjectName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.DisplayLabel, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.Ordinal).ToList();
        var limit = maxResults > 0 ? Math.Min(maxResults, 50) : 25;
        var shownRequests = impactedRequests.Take(limit).ToList();
        var shownEntrypoints = impactedEntrypoints.Take(limit).ToList();
        AppendDataModelSummary(sb, result, filter,
            impactedRequests, exactFilter: !containsFilter, extraTouchedEntities: impactedEntrypoints.SelectMany(e => e.TouchedEntities));
        if (impactedRequests.Count > 0 || impactedEntrypoints.Count == 0) {
            sb.AppendLine(shownRequests.Count == impactedRequests.Count ? $"## Impacted Vertical Slices ({impactedRequests.Count})"
                : $"## Impacted Vertical Slices (showing {shownRequests.Count} of {impactedRequests.Count})");
            sb.AppendLine();
            if (impactedRequests.Count == 0) {
                sb.AppendLine($"_No commands or queries directly touch or depend on `{filter}`._");
                var known = KnownEntityNames(result);
                if (known.Count > 0) {
                    sb.AppendLine();
                    sb.AppendLine($"Known entities: {JoinLimited(known, 20, e => $"`{e}`")}. " + (containsFilter ? "" : "Use `match: \"contains\"` for a substring search."));
                }
            } else {
                foreach (var r in shownRequests) {
                    var response = string.IsNullOrEmpty(r.ResponseType) ? "void" : r.ResponseType;
                    var ep = r.Entrypoints.Count > 0 ? $" · Entrypoints: {JoinLimited(r.Entrypoints, 3, e => $"`{e}`")}" : "";
                    sb.AppendLine($"- **[{r.Kind}] `{r.Name}`** → `{response}`{FormatLoc(r.Location)}{ep}");
                    foreach (var hName in r.Handlers.Take(3)) {
                        var h = Resolve(hName, handlersByFull, handlersBySimple);
                        if (h is null) continue;
                        var deps = h.Dependencies.Count > 0 ? $" · Deps: {JoinLimited(h.Dependencies, MaxListItems, d => $"`{d}`")}" : "";
                        var sets = h.TouchedEntities.Count > 0 ? $" · DbSets: {JoinLimited(h.TouchedEntities, MaxListItems, e => $"`{e}`")}" : "";
                        sb.AppendLine($"  - Handler: `{h.Name}`{FormatLoc(h.Location)}{deps}{sets}");
                    }
                }
                if (impactedRequests.Count > shownRequests.Count)
                    sb.AppendLine($"_+{impactedRequests.Count - shownRequests.Count} more impacted slice(s) — narrow the entity or raise `limit`._");
            }
            sb.AppendLine();
        }
        if (impactedEntrypoints.Count > 0) {
            sb.AppendLine(shownEntrypoints.Count == impactedEntrypoints.Count
                ? $"## Direct Entrypoints & Workers Touching {filter} ({impactedEntrypoints.Count})"
                : $"## Direct Entrypoints & Workers Touching {filter} (showing {shownEntrypoints.Count} of {impactedEntrypoints.Count})");
            sb.AppendLine();
            foreach (var ep in shownEntrypoints) {
                var kind = SystemViewFilter.KindLabel(ep.Kind);
                var style = SystemViewFilter.StyleLabel(ep.ExecutionStyle);
                var proj = string.IsNullOrEmpty(ep.ProjectName) ? "" : $" · Project: `{ep.ProjectName}`";
                var services = ep.CalledServices.Count > 0
                    ? $" · Services: {JoinLimited(ep.CalledServices, MaxListItems, s => $"`{CSharpScanner.SimpleName(s)}`")}" : "";
                var contexts = ep.TouchedDbContexts.Count > 0
                    ? $" · DbContexts: {JoinLimited(ep.TouchedDbContexts, MaxListItems, c => $"`{CSharpScanner.SimpleName(c)}`")}" : "";
                var sets = ep.TouchedEntities.Count > 0 ? $" · DbSets: {JoinLimited(ep.TouchedEntities, MaxListItems, e => $"`{e}`")}" : "";
                var publishes = ep.PublishedMessages.Count > 0
                    ? $" · Publishes: {JoinLimited(ep.PublishedMessages, MaxListItems, m => $"`{CSharpScanner.SimpleName(m)}`")}" : "";
                sb.AppendLine($"- **[{kind}/{style}] `{ep.DisplayLabel}`** (`{ep.Name}`){FormatLoc(ep.Location)}{proj}{services}{contexts}{sets}{publishes}");
            }
            if (impactedEntrypoints.Count > shownEntrypoints.Count)
                sb.AppendLine($"_+{impactedEntrypoints.Count - shownEntrypoints.Count} more direct entrypoint(s) — narrow the entity or raise `limit`._");
            sb.AppendLine();
        }
        return sb.ToString();
    }
    private static List<string> KnownEntityNames(AnalysisResult result) {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var context in result.DbContexts) {
            foreach (var set in context.DbSets) names.Add(CSharpScanner.SimpleName(set.Entity));
            foreach (var entity in context.Entities) names.Add(entity.Name);
        }
        foreach (var label in result.Requests.SelectMany(r => r.TouchedEntities)) names.Add(CSharpScanner.SimpleName(EntityNameFromLabel(label)));
        foreach (var label in result.SystemEntrypoints.SelectMany(e => e.TouchedEntities)) names.Add(CSharpScanner.SimpleName(EntityNameFromLabel(label)));
        foreach (var entity in result.DataStores.SelectMany(d => d.Entities)) names.Add(CSharpScanner.SimpleName(EntityNameFromLabel(entity)));
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    }
    // --- AgentSliceMatcher ---
    internal static int ScoreSlice(CqrsRequest r, string filter, IReadOnlyDictionary<string, HandlerInfo> handlersByFull,
        IReadOnlyDictionary<string, HandlerInfo> handlersBySimple, IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple, IReadOnlyDictionary<string, List<EndpointInfo>> endpointsByRequest) {
        var score = NameScore(r.Name, filter, exact: 1000, prefix: 900, contains: 750);
        if (r.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 600);
        if (endpointsByRequest.TryGetValue(r.Name, out var eps)) {
            foreach (var endpoint in eps.Where(e => EndpointTargetsRequest(e, r, allowSimpleNameFallback: false))) {
                score = Math.Max(score, NameScore(endpoint.Route, filter, exact: 950, prefix: 850, contains: 700));
                score = Math.Max(score, NameScore(endpoint.Name, filter, exact: 900, prefix: 800, contains: 650));
            }
        }
        score = Math.Max(score, NameScore(r.Entrypoints.FirstOrDefault() ?? "", filter, 800, 700, 600));
        foreach (var entity in r.TouchedEntities) {
            var entityName = EntityNameFromLabel(entity);
            var entityScore = Math.Max(NameScore(entity, filter, 850, 750, 600), NameScore(entityName, filter, 850, 750, 600));
            score = Math.Max(score, entityScore);
        }
        foreach (var property in r.Properties) {
            score = Math.Max(score, NameScore(property.Name, filter, 650, 550, 400));
            score = Math.Max(score, NameScore(property.Type, filter, 500, 400, 300));
        }
        foreach (var notification in r.PublishedNotifications)
            score = Math.Max(score, NameScore(CSharpScanner.SimpleName(notification), filter, 750, 650, 500));
        foreach (var dispatched in r.DispatchedRequests) score = Math.Max(score, NameScore(CSharpScanner.SimpleName(dispatched), filter, 700, 600, 450));
        foreach (var hName in r.Handlers) {
            score = Math.Max(score, NameScore(hName, filter, 900, 800, 650));
            var h = Resolve(hName, handlersByFull, handlersBySimple);
            if (h is null) continue;
            score = Math.Max(score, NameScore(h.Name, filter, 900, 800, 650));
            foreach (var dep in h.Dependencies) score = Math.Max(score, NameScore(dep, filter, 650, 550, 450));
        }
        foreach (var vName in r.Validators) {
            score = Math.Max(score, NameScore(vName, filter, 850, 750, 600));
            var v = Resolve(vName, validatorsByFull, validatorsBySimple);
            if (v is not null) score = Math.Max(score, NameScore(v.Name, filter, 850, 750, 600));
        }
        return score;
    }
    internal static int ScoreEntrypoint(SystemEntrypointInfo ep, string filter) {
        var score = Math.Max(NameScore(ep.Name, filter, exact: 1000, prefix: 900, contains: 750),
            Math.Max(NameScore(ep.RouteOrTrigger, filter, exact: 950, prefix: 850, contains: 700),
                NameScore(ep.DisplayLabel, filter, exact: 950, prefix: 850, contains: 700)));
        if (ep.Name.EndsWith("." + filter, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 950);
        foreach (var svc in ep.CalledServices) {
            score = Math.Max(score, NameScore(svc, filter, 800, 700, 550));
            score = Math.Max(score, NameScore(CSharpScanner.SimpleName(svc), filter, 800, 700, 550));
        }
        foreach (var ctx in ep.TouchedDbContexts) {
            score = Math.Max(score, NameScore(ctx, filter, 750, 650, 500));
            score = Math.Max(score, NameScore(CSharpScanner.SimpleName(ctx), filter, 750, 650, 500));
        }
        foreach (var ds in ep.TouchedDataStores) score = Math.Max(score, NameScore(ds, filter, 750, 650, 500));
        foreach (var entity in ep.TouchedEntities) {
            var entityName = EntityNameFromLabel(entity);
            score = Math.Max(score, Math.Max(NameScore(entity, filter, 850, 750, 600), NameScore(CSharpScanner.SimpleName(entityName), filter, 850, 750, 600)));
        }
        foreach (var msg in ep.PublishedMessages) score = Math.Max(score, NameScore(CSharpScanner.SimpleName(msg), filter, 750, 650, 500));
        if (!string.IsNullOrEmpty(ep.ProjectName)) score = Math.Max(score, NameScore(ep.ProjectName, filter, 500, 400, 300));
        return score;
    }
    internal static int NameScore(string value, string filter, int exact, int prefix, int contains) {
        if (value.Length == 0) return 0;
        if (value.Equals(filter, StringComparison.OrdinalIgnoreCase)) return exact;
        if (value.StartsWith(filter, StringComparison.OrdinalIgnoreCase)) return prefix;
        return value.Contains(filter, StringComparison.OrdinalIgnoreCase) ? contains : 0;
    }
    // --- AgentSliceWriter ---
    internal static void AppendSlice(StringBuilder sb, CqrsRequest r, IReadOnlyDictionary<string, List<EndpointInfo>> endpointsByRequest,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull, IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple,
        IReadOnlyDictionary<string, CqrsNotification> notificationsByFull, IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple,
        bool allowSimpleNameEndpointFallback, MetricThresholds? thresholds = null) {
        var response = string.IsNullOrEmpty(r.ResponseType) ? "void" : r.ResponseType;
        sb.AppendLine($"### [{r.Kind}] `{r.Name}` → `{response}`");
        var contractLoc = FormatLoc(r.Location);
        var projLabel = string.IsNullOrEmpty(r.ProjectName) ? "" : $" [Project: `{r.ProjectName}`]";
        var markerLabel = string.IsNullOrEmpty(r.ViaMarker) ? "" : $" [Marker: `{r.ViaMarker}`]";
        sb.AppendLine($"- **Contract**: `{r.FullName}`{contractLoc}{projLabel}{markerLabel}");
        if (r.Properties.Count > 0) {
            var props = JoinLimited(r.Properties, 20, p => $"`{p.Name}: {p.Type}`");
            sb.AppendLine($"- **Payload**: {props}");
        }
        var wroteEndpoint = false;
        if (endpointsByRequest.TryGetValue(r.Name, out var eps) && eps.Count > 0) {
            var epItems = eps.Where(e => EndpointTargetsRequest(e, r, allowSimpleNameEndpointFallback)).Select(FormatEndpoint).ToList();
            if (epItems.Count > 0) {
                sb.AppendLine($"- **Entrypoints**: {JoinLimited(epItems, 5, e => e)}");
                wroteEndpoint = true;
            }
        }
        if (!wroteEndpoint && r.Entrypoints.Count > 0)
            sb.AppendLine($"- **Entrypoints**: {JoinLimited(r.Entrypoints, 5, e => $"`{e}`")}");
        if (r.Validators.Count > 0) {
            var valItems = r.Validators.Select(vName => {
                var v = Resolve(vName, validatorsByFull, validatorsBySimple);
                return $"`{CSharpScanner.SimpleName(vName)}`{FormatLoc(v?.Location)}";
            });
            sb.AppendLine($"- **Validators**: {JoinLimited(valItems, 5, v => v)}");
        }
        if (r.Handlers.Count == 0) {
            sb.AppendLine("- **Handlers**: _None (MissingHandler)_");
        } else {
            foreach (var hName in r.Handlers.Take(5)) {
                var h = Resolve(hName, handlersByFull, handlersBySimple);
                var hSimple = CSharpScanner.SimpleName(hName);
                var hProj = !string.IsNullOrEmpty(h?.ProjectName) && h!.ProjectName != r.ProjectName ? $" [Project: `{h.ProjectName}`]" : "";
                sb.AppendLine($"- **Handler**: `{hSimple}`{FormatLoc(h?.Location)}{hProj}");
                if (h is null) continue;
                if (h.Metrics is { } metrics) {
                    var breaches = HandlerMetricsView.Breaches(metrics, thresholds ?? MetricThresholds.None);
                    sb.AppendLine($"  - **Metrics**: {HandlerMetricsView.Summary(metrics)}{(breaches.Count == 0 ? "" : $" ⚠ over limit: {string.Join(", ", breaches)}")}");
                }
                if (h.Dependencies.Count > 0)
                    sb.AppendLine($"  - **Dependencies**: {JoinLimited(h.Dependencies, MaxListItems, d => $"`{d}`")}");
                if (h.TouchedEntities.Count > 0)
                    sb.AppendLine($"  - **Touches DbSets**: {JoinLimited(h.TouchedEntities, MaxListItems, e => $"`{e}`")}");
                if (h.PublishedNotifications.Count > 0) {
                    var notifSummaries = h.PublishedNotifications.Take(10).Select(nFull => {
                        var notif = Resolve(nFull, notificationsByFull, notificationsBySimple);
                        var nSimple = CSharpScanner.SimpleName(nFull);
                        if (notif is null || notif.Handlers.Count == 0)
                            return $"`{nSimple}` (no handlers)";
                        var nhList = notif.Handlers.Take(3).Select(nhName =>
                            FormatNotificationHandlerSummary(nhName, notifHandlersByFull, notifHandlersBySimple));
                        var extra = notif.Handlers.Count > 3 ? $" … +{notif.Handlers.Count - 3} more" : "";
                        return $"`{nSimple}` → {string.Join(", ", nhList)}{extra}";
                    });
                    var eventText = string.Join("; ", notifSummaries);
                    if (h.PublishedNotifications.Count > 10)
                        eventText += $" … +{h.PublishedNotifications.Count - 10} more";
                    sb.AppendLine($"  - **Publishes Events**: {eventText}");
                }
                if (h.DispatchedRequests.Count > 0) {
                    var dispatched = h.DispatchedRequests.Select(d => $"`{CSharpScanner.SimpleName(d)}`");
                    sb.AppendLine($"  - **Dispatches Requests**: {JoinLimited(dispatched, MaxListItems, d => d)}");
                }
            }
            if (r.Handlers.Count > 5)
                sb.AppendLine($"  - _+{r.Handlers.Count - 5} more handler(s)._");
        }
        if (r.FailurePaths.Count > 0)
            sb.AppendLine($"- **Fails with**: {JoinLimited(r.FailurePaths, MaxListItems, f => $"`{f.Failure}` → {FailurePathText.Status(f)} via {FailurePathText.Origin(f)}{FormatLoc(f.Location)}")}");
        sb.AppendLine();
    }
    internal static void AppendDirectEntrypoint(StringBuilder sb, SystemEntrypointInfo ep) {
        var kind = SystemViewFilter.KindLabel(ep.Kind);
        var style = SystemViewFilter.StyleLabel(ep.ExecutionStyle);
        var inferred = ep.IsInferred ? " _(inferred)_" : "";
        sb.AppendLine($"#### [{kind} / {style}] `{ep.DisplayLabel}` (`{ep.Name}`){inferred}");
        var projLabel = string.IsNullOrEmpty(ep.ProjectName) ? "" : $" [Project: `{ep.ProjectName}`]";
        var trigger = string.IsNullOrEmpty(ep.RouteOrTrigger) ? ep.Name : ep.RouteOrTrigger;
        sb.AppendLine($"- **Target**: `{trigger}`{FormatLoc(ep.Location)}{projLabel}");
        if (ep.CalledServices.Count > 0)
            sb.AppendLine($"- **Called Services**: {JoinLimited(ep.CalledServices, MaxListItems, FormatCalledService)}");
        if (ep.TouchedDbContexts.Count > 0) {
            sb.AppendLine($"- **Touches DbContexts**: {JoinLimited(ep.TouchedDbContexts, MaxListItems, c => $"`{CSharpScanner.SimpleName(c)}`")}");
        }
        if (ep.TouchedDataStores.Count > 0) {
            sb.AppendLine($"- **Touches Data Stores**: {JoinLimited(ep.TouchedDataStores, MaxListItems, ds => $"`{ds}`")}");
        }
        if (ep.TouchedEntities.Count > 0) {
            sb.AppendLine($"- **Touches DbSets / Entities**: {JoinLimited(ep.TouchedEntities, MaxListItems, e => $"`{e}`")}");
        }
        if (ep.PublishedMessages.Count > 0) {
            sb.AppendLine($"- **Publishes Events**: {JoinLimited(ep.PublishedMessages, MaxListItems, m => $"`{CSharpScanner.SimpleName(m)}`")}");
        }
        if (ep.TargetRequests.Count > 0) {
            sb.AppendLine($"- **Dispatches Requests**: {JoinLimited(ep.TargetRequests, MaxListItems, r => $"`{CSharpScanner.SimpleName(r)}`")}");
        }
        sb.AppendLine();
    }
    private static string FormatCalledService(string calledService) {
        var arrow = calledService.IndexOf(" -> ", StringComparison.Ordinal);
        if (arrow < 0)
            return $"`{CSharpScanner.SimpleName(calledService)}`";
        var lhs = CSharpScanner.SimpleName(calledService[..arrow].Trim());
        var rhs = CSharpScanner.SimpleName(calledService[(arrow + 4)..].Trim());
        return $"`{lhs} -> {rhs}`";
    }
    // --- AgentArchitectureMapGenerator ---
    private static string GenerateMapCore(AnalysisResult result, string? sliceFilter = null, int maxSlices = 0) {
        ArgumentNullException.ThrowIfNull(result);
        var filter = string.IsNullOrWhiteSpace(sliceFilter) ? null : sliceFilter.Trim();
        var rootName = new DirectoryInfo(result.RootPath).Name;
        var sb = new StringBuilder();
        var (handlersByFull, handlersBySimple) = BuildLookups(result.Handlers, h => h.FullName, h => h.Name);
        var (validatorsByFull, validatorsBySimple) = BuildLookups(result.Validators, v => v.FullName, v => v.Name);
        var (notificationsByFull, notificationsBySimple) = BuildLookups(result.Notifications, n => n.FullName, n => n.Name);
        var (notifHandlersByFull, notifHandlersBySimple) = BuildLookups(result.NotificationHandlers, h => h.FullName, h => h.Name);
        var endpointsByRequest = result.Endpoints.GroupBy(e => e.TargetRequestName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (filter is not null) {
            sb.AppendLine($"# CqrsLens Vertical Slice Trace — `{filter}` (`{rootName}`)");
            sb.AppendLine();
        } else {
            sb.AppendLine($"# CqrsLens Agent Architecture Map — `{rootName}`");
            sb.AppendLine();
            sb.AppendLine($"> Generated by CqrsLens {ToolInfo.Version} ({result.ScannerName} scanner) · " +
                          $"{result.Projects.Count} project(s), {result.Endpoints.Count} endpoint(s), " +
                          $"{result.Requests.Count} request(s), {result.Handlers.Count} handler(s), " +
                          $"{result.Validators.Count} validator(s), {result.Behaviors.Count} behavior(s), " +
                          $"{result.Notifications.Count} notification(s), {result.DbContexts.Count} DbContext(s).");
            sb.AppendLine();
            AppendArchitecturalDna(sb, result, handlersByFull, handlersBySimple);
        }
        var duplicateRequestNames = new HashSet<string>(result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => g.Key), StringComparer.Ordinal);
        var matchedCount = 0;
        var matchedRequests = new List<CqrsRequest>();
        var directCandidates = result.SystemEntrypoints.Where(e => e.ExecutionStyle != SystemExecutionStyle.Cqrs).ToList();
        var matchedDirectCount = 0;
        var matchedDirect = new List<SystemEntrypointInfo>();
        var genericKindFilter = false;
        if (filter is null) {
            matchedRequests.AddRange(result.Requests);
            matchedCount = matchedRequests.Count;
            matchedDirect.AddRange(directCandidates.Take(200));
            matchedDirectCount = directCandidates.Count;
        } else {
            var hasExactName = result.Requests.Any(r => string.Equals(r.Name, filter, StringComparison.OrdinalIgnoreCase)) ||
                directCandidates.Any(e => string.Equals(e.Name, filter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.RouteOrTrigger, filter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.DisplayLabel, filter, StringComparison.OrdinalIgnoreCase));
            if (GenericKindFilters.Contains(filter) && !hasExactName) {
                // "Command" is a kind, not a slice. Matching it as a substring would return
                // every command in the codebase and drown the agent's context window.
                genericKindFilter = true;
            } else {
                // Exact names rank first, but related prefix/substring slices remain visible
                // (and countable) instead of being silently hidden by an exact-hit shortcut.
                var ranked = result.Requests
                    .Select(r => (Request: r, Score: ScoreSlice(r, filter, handlersByFull, handlersBySimple, validatorsByFull, validatorsBySimple, endpointsByRequest)))
                    .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score)
                    .ThenBy(hit => hit.Request.Name, StringComparer.OrdinalIgnoreCase).ThenBy(hit => hit.Request.FullName, StringComparer.Ordinal).ToList();
                matchedCount = ranked.Count;
                var limit = maxSlices > 0 ? Math.Min(maxSlices, MaxSliceLimit) : DefaultSliceLimit;
                matchedRequests.AddRange(ranked.Take(limit).Select(hit => hit.Request));
                var rankedDirect = directCandidates.Select(e => (Entrypoint: e, Score: ScoreEntrypoint(e, filter)))
                    .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Entrypoint.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(hit => hit.Entrypoint.RouteOrTrigger, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(hit => hit.Entrypoint.ProjectName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToList();
                matchedDirectCount = rankedDirect.Count;
                matchedDirect.AddRange(rankedDirect.Take(limit).Select(hit => hit.Entrypoint));
            }
        }
        var showCqrsSection = matchedRequests.Count > 0 || matchedDirect.Count == 0;
        var outputTruncated = false;
        var sliceBudgetUsed = 0;
        if (showCqrsSection) {
            sb.AppendLine(filter is null ? $"## End-to-End Vertical Slices ({matchedRequests.Count})"
                : $"## Matched Vertical Slices (showing {matchedRequests.Count} of {matchedCount})");
            sb.AppendLine();
            if (matchedRequests.Count == 0) {
                sb.AppendLine(filter is null ? "_No CQRS requests discovered._" : genericKindFilter
                        ? $"_`{filter}` names a CQRS kind, not a slice. Search by a domain noun or exact request name (for example `CreateOrder` or `Order`)._"
                        : $"_No vertical slices matched filter `{filter}`._");
                sb.AppendLine();
            } else {
                var sliceText = new StringBuilder();
                foreach (var r in matchedRequests) {
                    var one = new StringBuilder();
                    AppendSlice(one, r, endpointsByRequest, handlersByFull, handlersBySimple, validatorsByFull, validatorsBySimple,
                        notificationsByFull, notificationsBySimple, notifHandlersByFull, notifHandlersBySimple,
                        allowSimpleNameEndpointFallback: !duplicateRequestNames.Contains(r.Name), result.MetricThresholds);
                    // Keep a single trace under roughly 4k tokens even when a payload or handler
                    // dependency list is unusually large. Full (unfiltered) reports are not capped.
                    if (filter is not null && sliceText.Length > 0 && sliceText.Length + one.Length > MaxTraceCharacters) { outputTruncated = true; break; }
                    sliceText.Append(one);
                }
                sliceBudgetUsed = sliceText.Length;
                sb.Append(sliceText);
                var hiddenByLimit = matchedCount - matchedRequests.Count;
                if (hiddenByLimit > 0)
                    sb.AppendLine($"_+{hiddenByLimit} more slice(s) matched — refine the query or raise `limit` (max {MaxSliceLimit})._");
                if (outputTruncated) sb.AppendLine("_Output capped to stay inside the agent context budget; narrow the query to see later slices._");
                if (hiddenByLimit > 0 || outputTruncated) sb.AppendLine();
            }
        }
        if (matchedDirect.Count > 0) {
            if (matchedRequests.Count == 0 && filter is not null) {
                sb.AppendLine($"## Matched Operations (showing {matchedDirect.Count} of {matchedDirectCount})");
                sb.AppendLine();
            }
            sb.AppendLine(filter is null ? $"### Direct Operations & Non-CQRS Entrypoints ({matchedDirectCount})"
                : $"### Direct Operations & Non-CQRS Entrypoints (showing {matchedDirect.Count} of {matchedDirectCount})");
            sb.AppendLine();
            var directText = new StringBuilder();
            var directTruncated = false;
            foreach (var ep in matchedDirect) {
                var one = new StringBuilder();
                AppendDirectEntrypoint(one, ep);
                if (filter is not null && (sliceBudgetUsed > 0 || directText.Length > 0) &&
                    sliceBudgetUsed + directText.Length + one.Length > MaxTraceCharacters) { directTruncated = true; break; }
                directText.Append(one);
            }
            sb.Append(directText);
            var hiddenDirect = matchedDirectCount - matchedDirect.Count;
            if (hiddenDirect > 0)
                sb.AppendLine($"_+{hiddenDirect} more direct operation(s) matched — refine the query or raise `limit` (max {MaxSliceLimit})._");
            if (directTruncated)
                sb.AppendLine("_Direct operations output capped to stay inside the agent context budget; narrow the query to see later operations._");
            if (hiddenDirect > 0 || directTruncated) sb.AppendLine();
        }
        // Notifications section (all in full mode, or matched in slice mode)
        var relevantNotifications = filter is null ? result.Notifications
            : result.Notifications.Where(n => n.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            n.Handlers.Any(h => h.Contains(filter, StringComparison.OrdinalIgnoreCase)) ||
                            matchedRequests.Any(r => r.PublishedNotifications.Contains(n.FullName, StringComparer.Ordinal))).ToList();
        if (relevantNotifications.Count > 0) {
            sb.AppendLine($"## Domain Events & Notifications ({relevantNotifications.Count})");
            sb.AppendLine();
            foreach (var n in relevantNotifications.Take(filter is null ? 50 : MaxListItems)) {
                var nLoc = FormatLoc(n.Location);
                var handlersText = n.Handlers.Count == 0 ? "_No handlers_"
                    : string.Join(", ", n.Handlers.Take(5).Select(hName => FormatNotificationHandlerSummary(hName, notifHandlersByFull, notifHandlersBySimple)))
                      + (n.Handlers.Count > 5 ? $" … +{n.Handlers.Count - 5} more" : "");
                sb.AppendLine($"- **`{n.Name}`**{nLoc} → {handlersText}");
            }
            if (relevantNotifications.Count > (filter is null ? 50 : MaxListItems))
                sb.AppendLine($"- _+{relevantNotifications.Count - (filter is null ? 50 : MaxListItems)} more notification(s)._");
            sb.AppendLine();
        }
        // Data Model section
        if (result.DbContexts.Count > 0 || result.DataStores.Count > 0) {
            AppendDataModelSummary(sb, result, filter, matchedRequests, extraTouchedEntities: matchedDirect.SelectMany(e => e.TouchedEntities));
        }
        // Architecture Checks
        if (filter is null && result.Checks.Count > 0) {
            var activeChecks = result.BaselineApplied ? result.Checks.Where(c => !c.IsKnown).ToList() : result.Checks;
            if (activeChecks.Count > 0) {
                sb.AppendLine($"## Active Architecture Checks ({activeChecks.Count})");
                sb.AppendLine();
                foreach (var check in activeChecks) {
                    var sev = check.Severity == CheckSeverity.Error ? "ERROR" : "WARN";
                    sb.AppendLine($"- **[{sev}] `{check.Code}`**: {check.Message}{FormatLoc(check.Location)}");
                }
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }
    // --- AgentRequestImpactGenerator ---
    private static string GenerateRequestCore(AnalysisResult result, string requestFilter, bool containsFilter = false, int maxResults = 0) {
        ArgumentNullException.ThrowIfNull(result);
        var filter = (requestFilter ?? "").Trim();
        var rootName = new DirectoryInfo(result.RootPath).Name;
        var sb = new StringBuilder();
        sb.AppendLine($"# CqrsLens Request Impact Trace — `{filter}` (`{rootName}`)");
        sb.AppendLine();
        var matched = result.Requests.Where(r => Matches(r, filter, containsFilter))
            .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.FullName, StringComparer.Ordinal).ToList();
        if (matched.Count == 0) { AppendNotFound(sb, result, filter, containsFilter); return sb.ToString(); }
        var limit = maxResults > 0 ? Math.Min(maxResults, 50) : 25;
        var shown = matched.Take(limit).ToList();
        sb.AppendLine(matched.Count == shown.Count ? $"Matched {matched.Count} request(s) in the scanned model; tracing all of them."
            : $"Matched {matched.Count} request(s) in the scanned model; showing {shown.Count} (limit {limit}).");
        sb.AppendLine();
        var (handlersByFull, handlersBySimple) = BuildLookups(result.Handlers, h => h.FullName, h => h.Name);
        var (validatorsByFull, validatorsBySimple) = BuildLookups(result.Validators, v => v.FullName, v => v.Name);
        var (notificationsByFull, notificationsBySimple) = BuildLookups(result.Notifications, n => n.FullName, n => n.Name);
        var (notifHandlersByFull, notifHandlersBySimple) = BuildLookups(result.NotificationHandlers, h => h.FullName, h => h.Name);
        var duplicateNames = new HashSet<string>(result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key),
            StringComparer.Ordinal);
        foreach (var request in shown) {
            AppendRequestImpact(sb, result, request, handlersByFull, handlersBySimple, validatorsByFull, validatorsBySimple,
                notificationsByFull, notificationsBySimple, notifHandlersByFull, notifHandlersBySimple,
                allowSimpleNameEndpointFallback: !duplicateNames.Contains(request.Name));
        }
        if (matched.Count > shown.Count) {
            sb.AppendLine($"_+{matched.Count - shown.Count} more matching request(s) — narrow the name or raise `limit`._");
            sb.AppendLine();
        }
        return sb.ToString();
    }
    private static bool Matches(CqrsRequest request, string filter, bool contains) {
        if (contains) {
            return request.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || request.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }
        return string.Equals(request.Name, filter, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(request.FullName, filter, StringComparison.OrdinalIgnoreCase);
    }
    private static void AppendRequestImpact(StringBuilder sb, AnalysisResult result, CqrsRequest request,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull, IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple,
        IReadOnlyDictionary<string, CqrsNotification> notificationsByFull, IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple,
        bool allowSimpleNameEndpointFallback) {
        var response = string.IsNullOrEmpty(request.ResponseType) ? "void" : request.ResponseType;
        var handlers = request.Handlers.Select(name => Resolve(name, handlersByFull, handlersBySimple)).Where(h => h is not null).Select(h => h!).ToList();
        var endpoints = result.Endpoints.Where(e => EndpointTargetsRequest(e, request, allowSimpleNameEndpointFallback))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Route, StringComparer.Ordinal).ToList();
        var notifications = PublishedNotifications(request, handlers, request.PublishedNotifications, notificationsByFull, notificationsBySimple);
        var dbContextEdges = DbContextEdges(result, handlers);
        var serviceCalls = ServiceCalls(result, handlers);
        var references = ReverseReach(result, request, allowSimpleNameEndpointFallback);
        var registered = BehaviorOrdering.Registered(result.Behaviors);
        var unregistered = BehaviorOrdering.Unregistered(result.Behaviors);
        sb.AppendLine($"## [{request.Kind}] `{request.Name}` → `{response}`{FormatLoc(request.Location)}" + ProjectSuffix(request.ProjectName));
        sb.AppendLine($"- Handlers: {request.Handlers.Count} · Validators: {request.Validators.Count} · " +
            $"Published notifications: {notifications.Count} · Endpoints: {endpoints.Count} · " +
            $"DbContext edges: {dbContextEdges.Count} · Reverse reach: {references.Count}");
        sb.AppendLine();
        AppendHandlers(sb, request, handlers);
        AppendValidators(sb, request, validatorsByFull, validatorsBySimple);
        AppendBehaviors(sb, registered, unregistered);
        AppendEndpoints(sb, request, endpoints, result);
        AppendNotifications(sb, notifications, notifHandlersByFull, notifHandlersBySimple);
        AppendDbContextEdges(sb, dbContextEdges);
        AppendServiceCalls(sb, serviceCalls);
        AppendReverseReach(sb, references, result);
    }
    private static void AppendHandlers(StringBuilder sb, CqrsRequest request, IReadOnlyList<HandlerInfo> handlers) {
        sb.AppendLine($"### Handlers ({handlers.Count})");
        if (handlers.Count == 0) {
            sb.AppendLine(request.Handlers.Count == 0 ? "The scan model links no handler to this request."
                : $"The scan model holds {request.Handlers.Count} unresolved handler name(s) for this request: " +
                  $"{JoinLimited(request.Handlers, MaxListItems, n => $"`{n}`")}.");
            sb.AppendLine();
            return;
        }
        foreach (var handler in handlers) {
            var deps = handler.Dependencies.Count > 0 ? $" · Deps: {JoinLimited(handler.Dependencies, MaxListItems, d => $"`{d}`")}" : "";
            sb.AppendLine($"- `{handler.Name}`{FormatLoc(handler.Location)}{deps}");
            if (handler.TouchedEntities.Count > 0)
                sb.AppendLine($"  - DbSet touches: {JoinLimited(handler.TouchedEntities, MaxListItems, e => $"`{e}`")}");
            if (handler.DispatchedRequests.Count > 0)
                sb.AppendLine($"  - Dispatches: {JoinLimited(handler.DispatchedRequests, MaxListItems, d => $"`{CSharpScanner.SimpleName(d)}`")}");
        }
        sb.AppendLine();
    }
    private static void AppendValidators(StringBuilder sb, CqrsRequest request, IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple) {
        sb.AppendLine($"### Validators ({request.Validators.Count})");
        if (request.Validators.Count == 0) { sb.AppendLine("The scan model links no validator to this request."); sb.AppendLine(); return; }
        foreach (var name in request.Validators) {
            var validator = Resolve(name, validatorsByFull, validatorsBySimple);
            sb.AppendLine(validator is null ? $"- `{CSharpScanner.SimpleName(name)}` (unresolved — no source declaration in the scanned model)"
                : $"- `{validator.Name}`{FormatLoc(validator.Location)}{ProjectSuffix(validator.ProjectName)}");
        }
        sb.AppendLine();
    }
    private static void AppendBehaviors(StringBuilder sb, IReadOnlyList<BehaviorOrdering.SiteGroup> registered, IReadOnlyList<BehaviorInfo> unregistered) {
        var total = registered.Sum(g => g.Behaviors.Count) + unregistered.Count;
        sb.AppendLine($"### Pipeline behaviors ({total})");
        if (total == 0) { sb.AppendLine("The scan model registers no pipeline behaviors."); sb.AppendLine(); return; }
        sb.AppendLine($"_{BehaviorOrdering.RegisteredOrderNote}_");
        foreach (var group in registered) {
            foreach (var behavior in group.Behaviors) {
                var order = behavior.RegistrationOrder is { } value ? $"order {value}, " : "";
                sb.AppendLine($"- `{behavior.Name}` ({order}{group.Site}){FormatLoc(behavior.Location)}");
            }
        }
        if (unregistered.Count > 0) {
            sb.AppendLine($"_{BehaviorOrdering.UnregisteredHeading}_");
            foreach (var behavior in unregistered)
                sb.AppendLine($"- `{behavior.Name}`{FormatLoc(behavior.Location)}{ProjectSuffix(behavior.ProjectName)}");
        }
        sb.AppendLine();
    }
    private static void AppendEndpoints(StringBuilder sb, CqrsRequest request, IReadOnlyList<EndpointInfo> endpoints, AnalysisResult result) {
        sb.AppendLine($"### Endpoints ({endpoints.Count})");
        if (endpoints.Count == 0) { sb.AppendLine("No endpoint dispatches this request in the scanned model."); sb.AppendLine(); return; }
        foreach (var endpoint in endpoints) {
            var inferred = endpoint.IsInferred ? " _(inferred)_" : "";
            var edge = result.FlowEdges.FirstOrDefault(e => e.Kind == FlowEdgeKind.EndpointToRequest &&
                string.Equals(e.To, request.FullName, StringComparison.Ordinal) && string.Equals(e.From, endpoint.Name, StringComparison.Ordinal));
            var edgeLoc = edge is not null && edge.Location is not null ? $" (`{edge.Location.File}:{edge.Location.Line}`)" : FormatLoc(endpoint.Location);
            sb.AppendLine($"- `{endpoint.DisplayLabel}`{inferred} (`{endpoint.Name}`{edgeLoc})");
        }
        sb.AppendLine();
    }

    private sealed record PublishedNotification(string Name, CqrsNotification? Resolved);
    private static List<PublishedNotification> PublishedNotifications(CqrsRequest request,
        IReadOnlyList<HandlerInfo> handlers, IReadOnlyList<string> requestPublished,
        IReadOnlyDictionary<string, CqrsNotification> notificationsByFull, IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple) {
        var names = new List<string>();
        void Add(string name) { if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name); }
        foreach (var name in requestPublished) Add(name);
        foreach (var handler in handlers)
            foreach (var name in handler.PublishedNotifications) Add(name);
        return names.Select(name => new PublishedNotification(name, Resolve(name, notificationsByFull, notificationsBySimple))).ToList();
    }
    private static void AppendNotifications(StringBuilder sb,
        IReadOnlyList<PublishedNotification> notifications, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple) {
        sb.AppendLine($"### Notifications published ({notifications.Count})");
        if (notifications.Count == 0) {
            sb.AppendLine("The scan model records no notification published by this request or its handler(s).");
            sb.AppendLine();
            return;
        }
        foreach (var published in notifications) {
            if (published.Resolved is null) {
                sb.AppendLine($"- `{CSharpScanner.SimpleName(published.Name)}` " + "(unresolved — no source declaration in the scanned model)");
                continue;
            }
            var notification = published.Resolved;
            sb.AppendLine($"- `{notification.Name}`{FormatLoc(notification.Location)}" + ProjectSuffix(notification.ProjectName) +
                          (string.IsNullOrEmpty(notification.ViaMarker) ? "" : $" via `{notification.ViaMarker}`"));
            if (notification.Handlers.Count == 0) { sb.AppendLine("  - No notification handler is linked to it in the scanned model."); continue; }
            sb.AppendLine($"  - Handlers ({notification.Handlers.Count}):");
            foreach (var handlerName in notification.Handlers) {
                var handler = Resolve(handlerName, notifHandlersByFull, notifHandlersBySimple);
                sb.AppendLine(handler is null ? $"    - `{CSharpScanner.SimpleName(handlerName)}` (unresolved — no source declaration in the scanned model)"
                    : $"    - `{handler.Name}`{FormatLoc(handler.Location)}");
            }
        }
        sb.AppendLine();
    }

    private sealed record DbContextEdgeRow(string Kind, string From, string To,
        string? Via, IReadOnlyList<string>? ViaChain, bool Resolved, SourceLocation? Location, string? Project);
    private static List<DbContextEdgeRow> DbContextEdges(AnalysisResult result, IReadOnlyList<HandlerInfo> handlers) {
        var handlerFullNames = new HashSet<string>(handlers.Select(h => h.FullName), StringComparer.Ordinal);
        var uniqueSimpleNames = result.Handlers.GroupBy(h => h.Name, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var fallbackSimpleNames = new HashSet<string>(handlers.Where(h => uniqueSimpleNames.Contains(h.Name)).Select(h => h.Name), StringComparer.Ordinal);
        bool MatchesHandler(string from) => handlerFullNames.Contains(from) ||
            (!from.Contains('.', StringComparison.Ordinal) && fallbackSimpleNames.Contains(from));
        var rows = new List<DbContextEdgeRow>();
        foreach (var edge in result.FlowEdges) {
            if (edge.Kind == FlowEdgeKind.HandlerToDbContext && MatchesHandler(edge.From))
                rows.Add(new DbContextEdgeRow(
                    "handlerToDbContext", edge.From, edge.To, Via: null, ViaChain: null, Resolved: false, edge.Location, edge.ProjectName));
        }
        // Resolved through the service-resolution index: the interface or hop chain is named
        // so the hop is never mistaken for a direct reference.
        foreach (var edge in result.ResolvedEdges) {
            if (edge.Kind == FlowEdgeKind.HandlerToDbContextResolved && MatchesHandler(edge.From))
                rows.Add(new DbContextEdgeRow(
                    "handlerToDbContextResolved", edge.From, edge.To, edge.Via, edge.ViaChain, Resolved: true, edge.Location, edge.ProjectName));
        }
        return rows.OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ThenBy(e => e.Via ?? "", StringComparer.Ordinal)
            .ToList();
    }
    private static void AppendDbContextEdges(StringBuilder sb, IReadOnlyList<DbContextEdgeRow> edges) {
        sb.AppendLine($"### DbContext edges ({edges.Count})");
        if (edges.Count == 0) {
            sb.AppendLine("No `handlerToDbContext` flow edge is recorded for this request's handler(s) in the scanned model.");
            sb.AppendLine();
            return;
        }
        foreach (var edge in edges) {
            var viaDisplay = edge.ViaChain is { Count: > 1 }
                ? string.Join(" -> ", edge.ViaChain) : edge.Via;
            var resolved = edge.Resolved ? $" (resolved through DI via `{viaDisplay}`)" : "";
            sb.AppendLine($"- `{edge.Kind}` `{edge.From}` → `{edge.To}`{resolved}{FormatLoc(edge.Location)}" + ProjectSuffix(edge.Project));
        }
        sb.AppendLine();
    }

    private sealed record ServiceCallRow(string From, string Via, string Method, string To, SourceLocation? Location, string? Project);
    private static List<ServiceCallRow> ServiceCalls(AnalysisResult result, IReadOnlyList<HandlerInfo> handlers) {
        var handlerFullNames = new HashSet<string>(handlers.Select(h => h.FullName), StringComparer.Ordinal);
        var uniqueSimpleNames = result.Handlers.GroupBy(h => h.Name, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        var fallbackSimpleNames = new HashSet<string>(handlers.Where(h => uniqueSimpleNames.Contains(h.Name)).Select(h => h.Name), StringComparer.Ordinal);
        return result.ServiceCallEdges.Where(edge => handlerFullNames.Contains(edge.From) ||
                           (!edge.From.Contains('.', StringComparison.Ordinal) && fallbackSimpleNames.Contains(edge.From))).Select(edge => new ServiceCallRow(
                edge.From, edge.Via, edge.Method, edge.To, edge.Location, edge.ProjectName)).OrderBy(e => e.From, StringComparer.Ordinal)
            .ThenBy(e => e.Method, StringComparer.Ordinal).ThenBy(e => e.Via, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
    }
    private static void AppendServiceCalls(StringBuilder sb, IReadOnlyList<ServiceCallRow> edges) {
        sb.AppendLine($"### Service calls ({edges.Count})");
        if (edges.Count == 0) {
            sb.AppendLine("No service-call edge is recorded for this request's handler(s) in the scanned model.");
            sb.AppendLine();
            return;
        }
        foreach (var edge in edges) {
            sb.AppendLine($"- `{edge.Method}` via `{edge.Via}` → `{edge.To}`{FormatLoc(edge.Location)}" + ProjectSuffix(edge.Project));
        }
        sb.AppendLine();
    }

    private sealed record Reference(string Kind, string Name, string How, SourceLocation? Location);
    private static List<Reference> ReverseReach(AnalysisResult result, CqrsRequest request, bool allowSimpleNameEndpointFallback) {
        var references = new List<Reference>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string kind, string name, string how, SourceLocation? location) {
            var key = $"{kind}\u0000{name}";
            if (!seen.Add(key)) return;
            references.Add(new Reference(kind, name, how, location));
        }
        // The endpoint catalog's own record of the dispatch (with the edge's provenance when the
        // model holds an endpointToRequest edge for it).
        foreach (var endpoint in result.Endpoints) {
            if (!EndpointTargetsRequest(endpoint, request, allowSimpleNameEndpointFallback)) continue;
            var edge = result.FlowEdges.FirstOrDefault(e => e.Kind == FlowEdgeKind.EndpointToRequest &&
                string.Equals(e.To, request.FullName, StringComparison.Ordinal) && string.Equals(e.From, endpoint.Name, StringComparison.Ordinal));
            if (edge is not null) {
                Add("endpoint", endpoint.Name, "dispatches this request (`endpointToRequest` edge)", edge.Location ?? endpoint.Location);
            } else
                Add("endpoint", endpoint.Name, "dispatches this request (endpoint target)", endpoint.Location);
        }
        // An endpoint→request edge whose endpoint is not in the catalog is still a model fact.
        foreach (var edge in result.FlowEdges) {
            if (edge.Kind == FlowEdgeKind.EndpointToRequest && string.Equals(edge.To, request.FullName, StringComparison.Ordinal))
                Add("endpoint", edge.From, "dispatches this request (`endpointToRequest` edge)", edge.Location);
        }
        // Handler→request flow edges (the model holds none in the frozen corpora, but the
        // relation is modelled and must be surfaced when present).
        foreach (var edge in result.FlowEdges) {
            if (edge.Kind == FlowEdgeKind.HandlerToRequest && string.Equals(edge.To, request.FullName, StringComparison.Ordinal))
                Add("handler", edge.From, "sends this request (`handlerToRequest` edge)", edge.Location);
        }
        // Resolved dispatch call sites whose target is this request.
        foreach (var site in result.DispatchCallSites) {
            if (site.TargetKind == DispatchTargetKind.Request && string.Equals(site.TargetFullName, request.FullName, StringComparison.Ordinal)) {
                var sender = site.SenderFullName ?? "(sender unresolved)";
                Add("dispatch site", sender, "resolved dispatch call site", site.Location);
            }
        }
        // DispatchedRequests lists: handlers, notification handlers and other requests that
        // name this request as one they send.
        foreach (var handler in result.Handlers) {
            if (NamesRequest(handler.DispatchedRequests, request)) Add("handler", handler.FullName, "records dispatching this request", handler.Location);
        }
        foreach (var notifHandler in result.NotificationHandlers) {
            if (NamesRequest(notifHandler.DispatchedRequests, request))
                Add("notification handler", notifHandler.FullName, "records dispatching this request", notifHandler.Location);
        }
        foreach (var sender in result.Requests) {
            if (!ReferenceEquals(sender, request) && NamesRequest(sender.DispatchedRequests, request))
                Add("request", sender.FullName, "records dispatching this request", sender.Location);
        }
        return references.OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();
    }
    private static bool NamesRequest(IEnumerable<string> dispatched, CqrsRequest request) {
        foreach (var name in dispatched) {
            // A dispatched name is stored as a full type name when it resolved; match it exactly
            // so a duplicated simple name (e.g. two modules' CreateMemberCommand) never cross-links.
            if (string.Equals(name, request.FullName, StringComparison.Ordinal)) return true;
            // A bare simple name carries no namespace, so it can only name this request when this
            // request's simple name is itself unambiguous in the model.
            if (!name.Contains('.') && string.Equals(CSharpScanner.SimpleName(name), request.Name, StringComparison.Ordinal)) return true;
        }
        return false;
    }
    private static void AppendReverseReach(StringBuilder sb, IReadOnlyList<Reference> references, AnalysisResult result) {
        sb.AppendLine($"### Reverse reach ({references.Count}) — shapes that reference this request");
        if (references.Count == 0) {
            sb.Append("No shape in the scanned model references this request.");
            if (result.UnresolvedDispatches.Count > 0) {
                sb.Append($" The scan holds {result.UnresolvedDispatches.Count} unresolved dispatch call site(s) " +
                          "whose targets could not be resolved (runtime-typed send); none is attributed to this request.");
            }
            sb.AppendLine();
            sb.AppendLine();
            return;
        }
        foreach (var reference in references)
            sb.AppendLine($"- {reference.Kind} `{reference.Name}` — {reference.How}{FormatLoc(reference.Location)}");
        sb.AppendLine();
    }
    private static void AppendNotFound(StringBuilder sb, AnalysisResult result, string filter, bool contains) {
        var subject = contains ? $"matching `{filter}`" : $"named `{filter}`";
        sb.AppendLine($"No request {subject} is present in the scanned model " + $"({result.Requests.Count} request(s) inventoried). No impact can be traced; " +
                      "the name is not completed or guessed.");
        var known = result.Requests.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (known.Count > 0) {
            sb.AppendLine();
            sb.AppendLine($"Known requests: {JoinLimited(known, 20, n => $"`{n}`")}." + (contains ? "" : " Use `match: \"contains\"` for a substring search."));
        }
        sb.AppendLine();
    }
    private static string ProjectSuffix(string? project) => string.IsNullOrEmpty(project) ? "" : $" · project `{project}`";
    // --- AgentSliceDataGenerator ---
    private static string GenerateSliceDataCore(AnalysisResult result, string? sliceFilter, int maxSlices) {
        ArgumentNullException.ThrowIfNull(result);
        var filter = string.IsNullOrWhiteSpace(sliceFilter) ? null : sliceFilter.Trim();
        var rootName = new DirectoryInfo(result.RootPath).Name;
        var (handlersByFull, handlersBySimple) = BuildLookups(result.Handlers, h => h.FullName, h => h.Name);
        var (validatorsByFull, validatorsBySimple) = BuildLookups(result.Validators, v => v.FullName, v => v.Name);
        var (notificationsByFull, notificationsBySimple) = BuildLookups(result.Notifications, n => n.FullName, n => n.Name);
        var (notifHandlersByFull, notifHandlersBySimple) = BuildLookups(result.NotificationHandlers, h => h.FullName, h => h.Name);
        var endpointsByRequest = result.Endpoints.GroupBy(e => e.TargetRequestName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var endpointEdgesByTo = result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.EndpointToRequest)
            .GroupBy(e => e.To, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var dbEdgesByFrom = result.FlowEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContext)
            .GroupBy(e => e.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var resolvedDbEdgesByFrom = result.ResolvedEdges.Where(e => e.Kind == FlowEdgeKind.HandlerToDbContextResolved)
            .GroupBy(e => e.From, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var serviceCallsByFrom = result.ServiceCallEdges.GroupBy(e => e.From, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var duplicateRequestNames = new HashSet<string>(result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1)
                .Select(g => g.Key), StringComparer.Ordinal);
        // The same matched requests, in the same rank order, the rendered text form would show.
        var matchedCount = 0;
        var matched = new List<CqrsRequest>();
        var genericKindFilter = false;
        var directCandidates = result.SystemEntrypoints.Where(e => e.ExecutionStyle != SystemExecutionStyle.Cqrs).ToList();
        var matchedDirectCount = 0;
        var matchedDirect = new List<SystemEntrypointInfo>();
        if (filter is null) {
            matched.AddRange(result.Requests);
            matchedCount = matched.Count;
            matchedDirect.AddRange(directCandidates);
            matchedDirectCount = matchedDirect.Count;
        } else {
            var hasExactName = result.Requests.Any(r => string.Equals(r.Name, filter, StringComparison.OrdinalIgnoreCase)) ||
                directCandidates.Any(e => string.Equals(e.Name, filter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.RouteOrTrigger, filter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(e.DisplayLabel, filter, StringComparison.OrdinalIgnoreCase));
            if (GenericKindFilters.Contains(filter) && !hasExactName) {
                genericKindFilter = true;
            } else {
                var ranked = result.Requests.Select(r => (Request: r, Score: ScoreSlice(
                        r, filter, handlersByFull, handlersBySimple, validatorsByFull, validatorsBySimple, endpointsByRequest)))
                    .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score)
                    .ThenBy(hit => hit.Request.Name, StringComparer.OrdinalIgnoreCase).ThenBy(hit => hit.Request.FullName, StringComparer.Ordinal).ToList();
                matchedCount = ranked.Count;
                var limit = maxSlices > 0 ? Math.Min(maxSlices, MaxSliceLimit) : DefaultSliceLimit;
                matched.AddRange(ranked.Take(limit).Select(hit => hit.Request));
                var rankedDirect = directCandidates.Select(e => (Entrypoint: e, Score: ScoreEntrypoint(e, filter)))
                    .Where(hit => hit.Score > 0).OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Entrypoint.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(hit => hit.Entrypoint.RouteOrTrigger, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(hit => hit.Entrypoint.ProjectName ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToList();
                matchedDirectCount = rankedDirect.Count;
                matchedDirect.AddRange(rankedDirect.Take(limit).Select(hit => hit.Entrypoint));
            }
        }
        var root = new JsonObject {
            ["root"] = rootName, ["query"] = filter, ["totalMatched"] = matchedCount + matchedDirectCount, ["shown"] = matched.Count + matchedDirect.Count,
        };
        if (genericKindFilter) {
            root["note"] = $"`{filter}` names a CQRS kind, not a slice. Search by a domain noun or exact request name.";
        }
        root["behaviors"] = BuildBehaviors(result.Behaviors);
        var slices = new JsonArray();
        foreach (var r in matched) {
            slices.Add(BuildSlice(r, result, endpointsByRequest, handlersByFull, handlersBySimple, validatorsByFull, validatorsBySimple,
                notificationsByFull, notificationsBySimple, notifHandlersByFull, notifHandlersBySimple,
                endpointEdgesByTo, dbEdgesByFrom, resolvedDbEdgesByFrom, serviceCallsByFrom,
                allowSimpleNameEndpointFallback: !duplicateRequestNames.Contains(r.Name)));
        }
        root["slices"] = slices;
        if (matchedDirect.Count > 0) {
            var directNodes = new JsonArray();
            foreach (var ep in matchedDirect) directNodes.Add(DirectEntrypointNode(ep));
            root["directEntrypoints"] = directNodes;
        }
        return root.ToJsonString();
    }
    private static JsonObject DirectEntrypointNode(SystemEntrypointInfo ep) {
        var node = new JsonObject {
            ["name"] = ep.Name, ["kind"] = SystemViewFilter.KindLabel(ep.Kind),
            ["executionStyle"] = SystemViewFilter.StyleLabel(ep.ExecutionStyle), ["method"] = ep.Method,
            ["routeOrTrigger"] = ep.RouteOrTrigger, ["displayLabel"] = ep.DisplayLabel, ["inferred"] = ep.IsInferred,
        };
        WithMeta(node, ep.ProjectName, ep.Location);
        if (ep.CalledServices.Count > 0) node["calledServices"] = StringArray(ep.CalledServices);
        if (ep.TouchedDbContexts.Count > 0) node["touchedDbContexts"] = StringArray(ep.TouchedDbContexts);
        if (ep.TouchedDataStores.Count > 0) node["touchedDataStores"] = StringArray(ep.TouchedDataStores);
        if (ep.TouchedEntities.Count > 0) node["touchedEntities"] = StringArray(ep.TouchedEntities);
        if (ep.PublishedMessages.Count > 0) node["publishedMessages"] = StringArray(ep.PublishedMessages);
        if (ep.TargetRequests.Count > 0) node["targetRequests"] = StringArray(ep.TargetRequests);
        return node;
    }
    private static JsonObject BuildBehaviors(IReadOnlyList<BehaviorInfo> behaviors) {
        var registered = new JsonArray();
        foreach (var group in BehaviorOrdering.Registered(behaviors))
            foreach (var behavior in group.Behaviors) registered.Add(BehaviorNode(behavior, orderDeterminable: true));
        var unregistered = new JsonArray();
        foreach (var behavior in BehaviorOrdering.Unregistered(behaviors)) unregistered.Add(BehaviorNode(behavior, orderDeterminable: false));
        // The registered-order / not-guaranteed-execution-order label is the model's own wording.
        return new JsonObject {
            ["label"] = BehaviorOrdering.RegisteredOrderNote, ["registered"] = registered,
            ["unregistered"] = unregistered, ["unregisteredLabel"] = BehaviorOrdering.UnregisteredHeading,
        };
    }
    private static JsonObject BehaviorNode(BehaviorInfo behavior, bool orderDeterminable) {
        var node = new JsonObject { ["name"] = behavior.Name, ["orderDeterminable"] = orderDeterminable, };
        WithMeta(node, behavior.ProjectName, behavior.Location);
        if (behavior.RegistrationOrder is { } order) node["registeredOrder"] = order;
        if (!string.IsNullOrEmpty(behavior.RegistrationSite)) node["registrationSite"] = behavior.RegistrationSite;
        return node;
    }
    private static JsonObject BuildSlice(CqrsRequest request, AnalysisResult result, IReadOnlyDictionary<string, List<EndpointInfo>> endpointsByRequest,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull, IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple,
        IReadOnlyDictionary<string, CqrsNotification> notificationsByFull, IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple,
        IReadOnlyDictionary<string, List<FlowEdge>> endpointEdgesByTo, IReadOnlyDictionary<string, List<FlowEdge>> dbEdgesByFrom,
        IReadOnlyDictionary<string, List<ResolvedEdge>> resolvedDbEdgesByFrom, IReadOnlyDictionary<string, List<ServiceCallEdge>> serviceCallsByFrom,
        bool allowSimpleNameEndpointFallback) {
        var slice = new JsonObject {
            ["request"] = RequestNode(request), ["validators"] = ValidatorNodes(request, validatorsByFull, validatorsBySimple),
            ["handlers"] = HandlerNodes(request, handlersByFull, handlersBySimple), ["notifications"] = NotificationNodes(
                request, handlersByFull, handlersBySimple, notificationsByFull, notificationsBySimple, notifHandlersByFull, notifHandlersBySimple),
            ["endpointEdges"] = EndpointEdgeNodes(request, endpointEdgesByTo), ["dbContextEdges"] = DbContextEdgeNodes(
                request, dbEdgesByFrom, resolvedDbEdgesByFrom, handlersByFull, handlersBySimple), ["serviceCallEdges"] = ServiceCallEdgeNodes(
                request, serviceCallsByFrom, handlersByFull, handlersBySimple, notificationsByFull, notificationsBySimple,
                notifHandlersByFull, notifHandlersBySimple),
        };
        var endpoints = ResolvedEndpointNodes(request, endpointsByRequest, allowSimpleNameEndpointFallback);
        if (endpoints.Count > 0) slice["endpoints"] = endpoints;
        if (request.Entrypoints.Count > 0) slice["entrypoints"] = StringArray(request.Entrypoints);
        if (request.FailurePaths.Count > 0) {
            var failures = new JsonArray();
            foreach (var path in request.FailurePaths) {
                var node = new JsonObject { ["failure"] = path.Failure, ["kind"] = path.Kind, ["origin"] = path.Origin, ["statusSource"] = path.StatusSource };
                if (path.Via is not null) node["via"] = path.Via;
                if (path.StatusCode is { } status) node["statusCode"] = status;
                if (path.MappingLocation is { } mapping) node["mappingLocation"] = $"{mapping.File}:{mapping.Line}";
                if (path.Location is { } loc) node["location"] = $"{loc.File}:{loc.Line}";
                failures.Add(node);
            }
            slice["failurePaths"] = failures;
        }
        return slice;
    }
    private static JsonObject RequestNode(CqrsRequest request) {
        var node = new JsonObject { ["name"] = request.Name, ["fullName"] = request.FullName, ["kind"] = request.Kind, };
        if (!string.IsNullOrEmpty(request.ResponseType)) node["responseType"] = request.ResponseType;
        WithMeta(node, request.ProjectName, request.Location);
        if (!string.IsNullOrEmpty(request.ViaMarker)) node["viaMarker"] = request.ViaMarker;
        if (request.Properties.Count > 0) {
            var payload = new JsonArray();
            foreach (var property in request.Properties)
                payload.Add(new JsonObject { ["name"] = property.Name, ["type"] = property.Type });
            node["payload"] = payload;
        }
        return node;
    }
    private static JsonObject ShapeNode(string rawName, string? name, string? fullName, string? project, SourceLocation? loc) {
        var node = new JsonObject { ["name"] = name ?? CSharpScanner.SimpleName(rawName), ["fullName"] = fullName ?? rawName };
        WithMeta(node, project, loc);
        return node;
    }
    private static void AddHandlerArrays(JsonObject node, IReadOnlyList<string> dependencies, IReadOnlyList<string> touchedEntities,
        IReadOnlyList<string> publishedNotifications, IReadOnlyList<string> dispatchedRequests) {
        if (dependencies.Count > 0) node["dependencies"] = StringArray(dependencies);
        if (touchedEntities.Count > 0) node["touchedDbSets"] = StringArray(touchedEntities);
        if (publishedNotifications.Count > 0) node["publishedNotifications"] = StringArray(publishedNotifications);
        if (dispatchedRequests.Count > 0) node["dispatchedRequests"] = StringArray(dispatchedRequests);
    }
    private static JsonArray ValidatorNodes(CqrsRequest request,
        IReadOnlyDictionary<string, ValidatorInfo> validatorsByFull, IReadOnlyDictionary<string, ValidatorInfo> validatorsBySimple) {
        var nodes = new JsonArray();
        foreach (var name in request.Validators) {
            var v = Resolve(name, validatorsByFull, validatorsBySimple);
            nodes.Add(ShapeNode(name, v?.Name, v?.FullName, v?.ProjectName, v?.Location));
        }
        return nodes;
    }
    private static JsonArray HandlerNodes(CqrsRequest request,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple) {
        var nodes = new JsonArray();
        foreach (var name in request.Handlers) {
            var h = Resolve(name, handlersByFull, handlersBySimple);
            var node = ShapeNode(name, h?.Name, h?.FullName, h?.ProjectName, h?.Location);
            if (h is not null) AddHandlerArrays(node, h.Dependencies, h.TouchedEntities, h.PublishedNotifications, h.DispatchedRequests);
            if (h?.Metrics is { } m) {
                var metrics = new JsonObject {
                    ["lines"] = m.Lines, ["constructorDependencies"] = m.ConstructorDependencies, ["fanOut"] = m.FanOut,
                    ["cyclomaticComplexity"] = m.CyclomaticComplexity,
                };
                if (m.MostComplexMember is not null) metrics["mostComplexMember"] = m.MostComplexMember;
                node["metrics"] = metrics;
            }
            nodes.Add(node);
        }
        return nodes;
    }
    private static JsonArray NotificationNodes(CqrsRequest request,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple,
        IReadOnlyDictionary<string, CqrsNotification> notificationsByFull, IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple) {
        var names = new List<string>();
        void Add(string notification) { if (!names.Contains(notification, StringComparer.Ordinal)) names.Add(notification); }
        foreach (var n in request.PublishedNotifications) Add(n);
        foreach (var hn in request.Handlers) {
            if (Resolve(hn, handlersByFull, handlersBySimple) is { } h)
                foreach (var n in h.PublishedNotifications) Add(n);
        }
        var nodes = new JsonArray();
        foreach (var name in names) {
            var n = Resolve(name, notificationsByFull, notificationsBySimple);
            var node = ShapeNode(name, n?.Name, n?.FullName, n?.ProjectName, n?.Location);
            if (!string.IsNullOrEmpty(n?.ViaMarker)) node["viaMarker"] = n!.ViaMarker;
            var handlers = new JsonArray();
            var list = n is { } resolved ? resolved.Handlers : (IEnumerable<string>)Array.Empty<string>();
            foreach (var hn in list) {
                var h = Resolve(hn, notifHandlersByFull, notifHandlersBySimple);
                var hNode = ShapeNode(hn, h?.Name, h?.FullName, h?.ProjectName, h?.Location);
                if (h is not null) AddHandlerArrays(hNode, h.Dependencies, h.TouchedEntities, h.PublishedNotifications, h.DispatchedRequests);
                handlers.Add(hNode);
            }
            node["handlers"] = handlers;
            nodes.Add(node);
        }
        return nodes;
    }
    private static JsonArray ResolvedEndpointNodes(CqrsRequest request,
        IReadOnlyDictionary<string, List<EndpointInfo>> endpointsByRequest, bool allowSimpleNameEndpointFallback) {
        var nodes = new JsonArray();
        if (!endpointsByRequest.TryGetValue(request.Name, out var endpoints)) return nodes;
        foreach (var endpoint in endpoints.Where(e => EndpointTargetsRequest(e, request, allowSimpleNameEndpointFallback))) {
            var node = new JsonObject {
                ["name"] = endpoint.Name, ["label"] = endpoint.DisplayLabel, ["httpMethod"] = endpoint.HttpMethod, ["route"] = endpoint.Route,
                ["targetRequest"] = string.IsNullOrEmpty(endpoint.TargetRequestFullName) ? endpoint.TargetRequestName
                    : endpoint.TargetRequestFullName, ["inferred"] = endpoint.IsInferred,
            };
            WithMeta(node, endpoint.ProjectName, endpoint.Location);
            nodes.Add(node);
        }
        return nodes;
    }
    private static JsonArray EndpointEdgeNodes(CqrsRequest request, IReadOnlyDictionary<string, List<FlowEdge>> endpointEdgesByTo) {
        var nodes = new JsonArray();
        if (endpointEdgesByTo.TryGetValue(request.FullName, out var edges)) {
            foreach (var edge in edges) nodes.Add(FlowEdgeNode(edge));
        }
        return nodes;
    }
    private static JsonArray DbContextEdgeNodes(CqrsRequest request,
        IReadOnlyDictionary<string, List<FlowEdge>> dbEdgesByFrom, IReadOnlyDictionary<string, List<ResolvedEdge>> resolvedDbEdgesByFrom,
        IReadOnlyDictionary<string, HandlerInfo> handlersByFull, IReadOnlyDictionary<string, HandlerInfo> handlersBySimple) {
        var handlerNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in request.Handlers) {
            handlerNames.Add(name);
            var handler = Resolve(name, handlersByFull, handlersBySimple);
            if (handler is not null) handlerNames.Add(handler.FullName);
        }
        var nodes = new JsonArray();
        foreach (var handlerName in handlerNames) {
            if (dbEdgesByFrom.TryGetValue(handlerName, out var edges)) {
                foreach (var edge in edges) nodes.Add(FlowEdgeNode(edge));
            }
            if (resolvedDbEdgesByFrom.TryGetValue(handlerName, out var resolvedEdges)) {
                foreach (var edge in resolvedEdges) nodes.Add(ResolvedFlowEdgeNode(edge));
            }
        }
        return nodes;
    }
    private static JsonArray ServiceCallEdgeNodes(CqrsRequest request,
        IReadOnlyDictionary<string, List<ServiceCallEdge>> serviceCallsByFrom, IReadOnlyDictionary<string, HandlerInfo> handlersByFull,
        IReadOnlyDictionary<string, HandlerInfo> handlersBySimple, IReadOnlyDictionary<string, CqrsNotification> notificationsByFull,
        IReadOnlyDictionary<string, CqrsNotification> notificationsBySimple, IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersByFull,
        IReadOnlyDictionary<string, NotificationHandlerInfo> notifHandlersBySimple) {
        var members = new HashSet<string>(StringComparer.Ordinal);
        var notificationNames = new List<string>();
        void AddNotification(string name) { if (!notificationNames.Contains(name, StringComparer.Ordinal)) notificationNames.Add(name); }
        foreach (var name in request.Handlers) {
            members.Add(name);
            var handler = Resolve(name, handlersByFull, handlersBySimple);
            if (handler is null) continue;
            members.Add(handler.FullName);
            foreach (var published in handler.PublishedNotifications) AddNotification(published);
        }
        foreach (var published in request.PublishedNotifications) AddNotification(published);
        foreach (var name in notificationNames) {
            var notification = Resolve(name, notificationsByFull, notificationsBySimple);
            if (notification is null) continue;
            foreach (var handlerName in notification.Handlers) {
                members.Add(handlerName);
                var handler = Resolve(handlerName, notifHandlersByFull, notifHandlersBySimple);
                if (handler is not null) members.Add(handler.FullName);
            }
        }
        var nodes = new JsonArray();
        foreach (var member in members) {
            if (!serviceCallsByFrom.TryGetValue(member, out var edges)) continue;
            foreach (var edge in edges) {
                var node = new JsonObject { ["kind"] = "serviceCall", ["from"] = edge.From, ["via"] = edge.Via, ["method"] = edge.Method, ["to"] = edge.To, };
                WithMeta(node, edge.ProjectName, edge.Location);
                nodes.Add(node);
            }
        }
        return nodes;
    }
    private static JsonObject ResolvedFlowEdgeNode(ResolvedEdge edge) {
        var node = new JsonObject { ["kind"] = "handlerToDbContextResolved", ["from"] = edge.From, ["to"] = edge.To, ["via"] = edge.Via, };
        if (edge.ViaChain is { Count: > 1 }) node["viaChain"] = StringArray(edge.ViaChain);
        WithMeta(node, edge.ProjectName, edge.Location);
        return node;
    }
    private static JsonObject FlowEdgeNode(FlowEdge edge) {
        var node = new JsonObject { ["kind"] = FlowEdgeKindName(edge.Kind), ["from"] = edge.From, ["to"] = edge.To, };
        WithMeta(node, edge.ProjectName, edge.Location);
        return node;
    }
    private static string FlowEdgeKindName(FlowEdgeKind kind) => kind switch {
        FlowEdgeKind.EndpointToRequest => "endpointToRequest", FlowEdgeKind.RequestToHandler => "requestToHandler",
        FlowEdgeKind.HandlerToRequest => "handlerToRequest", FlowEdgeKind.HandlerToNotification => "handlerToNotification",
        FlowEdgeKind.HandlerToDbContext => "handlerToDbContext", _ => "unknown",
    };
    private static JsonArray StringArray(IEnumerable<string> values) {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }
}
