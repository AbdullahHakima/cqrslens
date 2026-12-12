using System.Text;
using static CqrsLens.MermaidDiagramText;

namespace CqrsLens;

/// <summary>Builds the Mermaid diagram sources shared by the Markdown and HTML reports.</summary>
public static class DiagramBuilder {
    /// <summary>
    /// Maximum requests in one CQRS diagram. The accurate request-only subgraph
    /// layout is roughly 100 px per request on GitHub; 15 keeps each part under
    /// about 1,600 px while staying far below Mermaid's 50,000-character limit.
    /// </summary>
    internal const int MaxRequestsPerCqrsDiagram = CqrsDiagramBuilder.MaxRequestsPerCqrsDiagram;

    /// <summary>Makes an ASCII-only, Mermaid-safe base id from an arbitrary name. Reserved words are prefixed with <c>n_</c>; diagram builders add role prefixes.</summary>
    public static string MermaidId(string? name) => MermaidDiagramText.MermaidId(name);

    /// <summary>
    /// Escapes text used inside a quoted Mermaid label. GitHub HTML-decodes its
    /// input before Mermaid sees it, so HTML entities such as <c>&amp;quot;</c>
    /// are unsafe. Mermaid's own <c>#...;</c> entities are decoded exactly once.
    /// The label must not be able to terminate its quote or inject a new line.
    /// </summary>
    public static string MermaidLabel(string? value) => MermaidDiagramText.MermaidLabel(value);
    public static string? ProjectGraph(AnalysisResult result) => ProjectDiagramBuilder.ProjectGraph(result);
    public static string? LayerGraph(AnalysisResult result) => ProjectDiagramBuilder.LayerGraph(result);

    /// <summary>
    /// Project dependency graph without test projects (<paramref name="excludeTests"/>) and/or
    /// zoomed to the projects matching <paramref name="focusService"/> plus their direct
    /// neighbors. With no filter active the output equals <see cref="ProjectGraph(AnalysisResult)"/>.
    /// </summary>
    public static string? ProjectGraph(AnalysisResult result, bool excludeTests, string? focusService = null)
        => ProjectDiagramBuilder.ProjectGraph(result, excludeTests, focusService);

    /// <summary>Layer diagram with the same filters as <see cref="ProjectGraph(AnalysisResult, bool, string?)"/>.</summary>
    public static string? LayerGraph(AnalysisResult result, bool excludeTests, string? focusService = null)
        => ProjectDiagramBuilder.LayerGraph(result, excludeTests, focusService);

    /// <summary>
    /// Builds the C4-style System &amp; Container Landscape (<c>flowchart LR</c>), or returns
    /// <see langword="null"/> when no service profiles, system entrypoints or integration
    /// flows were discovered. Test projects are never drawn.
    /// </summary>
    public static string? SystemLandscape(AnalysisResult result, string? focusService = null) => SystemLandscapeDiagramBuilder.Build(result, focusService);

    /// <summary>Legacy single-diagram helper. Prefer <see cref="CqrsMapSections"/> for reports: large solutions are split into multiple bounded diagrams.</summary>
    public static string? CqrsMap(AnalysisResult result) => CqrsDiagramBuilder.CqrsMap(result);

    /// <summary>Builds one CQRS map for small solutions, or splits larger solutions by project and then into balanced parts. Every request appears exactly once.</summary>
    public static IReadOnlyList<DiagramSection> CqrsMapSections(AnalysisResult result) => CqrsDiagramBuilder.CqrsMapSections(result);

    /// <summary>Builds CQRS map sections using the requested split mode: the default fixed-count split, or an opt-in group-by-feature split.</summary>
    public static IReadOnlyList<DiagramSection> CqrsMapSections(AnalysisResult result,
        CqrsMapSplitMode split) => CqrsDiagramBuilder.CqrsMapSections(result, split);

    /// <summary>Whether a Mermaid source is safely inside GitHub's renderer limits.</summary>
    internal static bool IsWithinMermaidLimits(string source) => MermaidDiagramText.IsWithinMermaidLimits(source);

    /// <summary>Builds a Mermaid <c>flowchart LR</c> fan-out diagram for discovered notifications (domain events) and their notification handlers, or returns <see langword="null"/> when no notifications were discovered.</summary>
    public static string? NotificationMap(AnalysisResult result) => NotificationDiagramBuilder.NotificationMap(result);

    /// <summary>Builds bounded flow diagrams from the Phase 4 flow edges. Every flow edge appears in exactly one section; unresolved dispatches are never drawn.</summary>
    public static IReadOnlyList<FlowDiagramSection> FlowDiagramSections(AnalysisResult result) => FlowDiagramPlanner.Sections(result);

    /// <summary>Builds the pipeline behavior chain, in the order the model lists the behaviors (registered order, not resolved execution order).</summary>
    public static string? BehaviorChain(AnalysisResult result) => BehaviorChainDiagramBuilder.BehaviorChain(result);

    /// <summary>Builds a Mermaid <c>erDiagram</c> for one <see cref="DbContextInfo"/>, or returns <see langword="null"/> when the context has no discovered entities.</summary>
    public static string? ErDiagram(DbContextInfo context) => ErDiagramBuilder.ErDiagram(context);

    internal sealed class MermaidIdAllocator {
        private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal); private readonly HashSet<string> _used = new(StringComparer.Ordinal);
        internal string Allocate(string key, string prefix, string preferredName) {
            if (_ids.TryGetValue(key, out var existing)) return existing;
            var baseId = prefix + "_" + MermaidDiagramText.SanitizeMermaidId(preferredName);
            var id = baseId;
            var suffix = 2;
            while (!_used.Add(id))
                id = $"{baseId}_{suffix++}";
            _ids[key] = id;
            return id;
        }
    }

    internal readonly record struct CqrsStats(int Handlers, int Validators, int MissingHandlers, int MissingValidators) {
        internal static CqrsStats Create(IReadOnlyList<CqrsRequest> requests, HashSet<string> missingHandlers, HashSet<string> missingValidators) {
            var requestNames = requests.Select(r => r.FullName).ToHashSet(StringComparer.Ordinal);
            return new CqrsStats(requests.SelectMany(r => r.Handlers).Distinct(StringComparer.Ordinal).Count(),
                requests.SelectMany(r => r.Validators).Distinct(StringComparer.Ordinal).Count(), missingHandlers.Count(requestNames.Contains),
                missingValidators.Count(requestNames.Contains));
        }
    }

    internal static class CqrsDiagramPlanner {
        internal static IReadOnlyList<DiagramSection> Sections(AnalysisResult result) => Sections(result, CqrsMapSplitMode.Count);
        internal static IReadOnlyList<DiagramSection> Sections(AnalysisResult result, CqrsMapSplitMode split) {
            if (result.Requests.Count == 0) return Array.Empty<DiagramSection>();
            var missingHandlers = new HashSet<string>(StringComparer.Ordinal);
            var missingValidators = new HashSet<string>(StringComparer.Ordinal);
            foreach (var check in result.Checks) {
                if (check.Target is null) continue;
                if (check.Code == ArchitectureChecker.MissingHandlerCode) missingHandlers.Add(check.Target);
                else if (check.Code == ArchitectureChecker.CommandWithoutValidatorCode) missingValidators.Add(check.Target);
            }
            var groups = result.Requests.GroupBy(split == CqrsMapSplitMode.Feature
                    ? CqrsRequestOrdering.FeatureKey : CqrsRequestOrdering.ProjectKey, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new {
                    Label = split == CqrsMapSplitMode.Feature ? CqrsRequestOrdering.FeatureHeading(g.First()) : g.Key, Key = g.Key,
                    Requests = CqrsRequestOrdering.OrderRequests(g),
                }).ToList();
            if (split == CqrsMapSplitMode.Count && result.Requests.Count <= CqrsDiagramBuilder.MaxRequestsPerCqrsDiagram) {
                var requests = groups.SelectMany(g => g.Requests).ToList();
                var stats = CqrsStats.Create(requests, missingHandlers, missingValidators);
                var source = CqrsDiagramWriter.BuildSource(requests, missingHandlers, missingValidators, stats);
                var projectName = groups.Count == 1 && groups[0].Key != MermaidDiagramText.UnassignedProject ? groups[0].Label : null;
                return new[] {
                    new DiagramSection(projectName, requests, source, Part: 1, PartCount: 1, ProjectRequestCount: requests.Count, stats.Handlers,
                        stats.Validators, stats.MissingHandlers, stats.MissingValidators),
                };
            }
            var sections = new List<DiagramSection>();
            foreach (var group in groups) {
                var built = new List<(List<CqrsRequest> Requests, string Source, CqrsStats Stats)>();
                // Unsplit: one candidate chunk per project; BuildBounded still splits it
                // only when the map would exceed the renderer's safety limit.
                var chunks = split == CqrsMapSplitMode.Unsplit ? (IReadOnlyList<List<CqrsRequest>>)new[] { group.Requests.ToList() }
                    : FeatureChunks(group.Requests);
                foreach (var chunk in chunks) built.AddRange(BuildBounded(chunk, missingHandlers, missingValidators));
                for (var i = 0; i < built.Count; i++) {
                    var part = built[i];
                    sections.Add(new DiagramSection(group.Key == MermaidDiagramText.UnassignedProject ? null : group.Label, part.Requests, part.Source,
                        Part: i + 1, PartCount: built.Count, ProjectRequestCount: group.Requests.Count, part.Stats.Handlers,
                        part.Stats.Validators, part.Stats.MissingHandlers, part.Stats.MissingValidators));
                }
            }
            return sections;
        }
        private static List<(List<CqrsRequest> Requests, string Source, CqrsStats Stats)> BuildBounded(IReadOnlyList<CqrsRequest> requests,
            HashSet<string> missingHandlers, HashSet<string> missingValidators) {
            var result = new List<(List<CqrsRequest>, string, CqrsStats)>();
            var pending = new Stack<List<CqrsRequest>>();
            pending.Push(requests.ToList());
            while (pending.Count > 0) {
                var chunk = pending.Pop();
                var stats = CqrsStats.Create(chunk, missingHandlers, missingValidators);
                var source = CqrsDiagramWriter.BuildSource(chunk, missingHandlers, missingValidators, stats);
                if (chunk.Count <= 1 || DiagramBuilder.IsWithinMermaidLimits(source)) { result.Add((chunk, source, stats)); continue; }
                var middle = (chunk.Count + 1) / 2;
                pending.Push(chunk.Skip(middle).ToList());
                pending.Push(chunk.Take(middle).ToList());
            }
            return result;
        }
        private static IReadOnlyList<List<CqrsRequest>> FeatureChunks(IReadOnlyList<CqrsRequest> requests) {
            if (requests.Count == 0) return Array.Empty<List<CqrsRequest>>();
            var max = CqrsDiagramBuilder.MaxRequestsPerCqrsDiagram;
            var partCount = (requests.Count + max - 1) / max;
            var target = (requests.Count + partCount - 1) / partCount;
            var runs = new List<List<CqrsRequest>>();
            foreach (var request in requests) {
                if (runs.Count == 0 || !string.Equals(CqrsRequestOrdering.FeatureName(runs[^1][0]), CqrsRequestOrdering.FeatureName(request),
                        StringComparison.Ordinal))
                    runs.Add(new List<CqrsRequest>());
                runs[^1].Add(request);
            }
            var chunks = new List<List<CqrsRequest>>();
            var current = new List<CqrsRequest>();
            void Flush() {
                if (current.Count == 0) return;
                chunks.Add(current);
                current = new List<CqrsRequest>();
            }
            foreach (var run in runs) {
                if (run.Count > max) {
                    // A single feature too large to fit: split it evenly.
                    Flush();
                    for (var i = 0; i < run.Count; i += target) chunks.Add(run.Skip(i).Take(target).ToList());
                    continue;
                }
                if (current.Count > 0 && current.Count + run.Count > target) Flush();
                current.AddRange(run);
            }
            Flush();
            return chunks;
        }
    }

    internal static class CqrsDiagramWriter {
        internal static string BuildSource(IReadOnlyList<CqrsRequest> requests, HashSet<string> missingHandlers, HashSet<string> missingValidators,
            CqrsStats stats) {
            var ids = new MermaidIdAllocator();
            var groups = requests.GroupBy(CqrsRequestOrdering.ProjectKey, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new ProjectGroup(g.Key, CqrsRequestOrdering.OrderRequests(g))).ToList();
            var orderedRequests = groups.SelectMany(g => g.Requests).ToList();
            var requestNameCounts = orderedRequests.GroupBy(r => r.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var projectIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var description = $"{MermaidDiagramText.CountText(requests.Count, "request")}, " +
                $"{MermaidDiagramText.CountText(stats.Handlers, "handler")}, " + $"{MermaidDiagramText.CountText(stats.Validators, "validator")}";
            if (stats.MissingHandlers > 0)
                description += $", {stats.MissingHandlers} MissingHandler";
            if (stats.MissingValidators > 0)
                description += $", {stats.MissingValidators} CommandWithoutValidator";
            description += ".";
            var sb = new StringBuilder();
            sb.AppendLine("flowchart LR");
            sb.AppendLine("    accTitle: CQRS map");
            sb.AppendLine($"    accDescr: {description}");
            WriteProjectGroups(sb, groups, requestNameCounts, missingHandlers, missingValidators, ids, projectIds);
            var handlerFqns = orderedRequests.SelectMany(r => r.Handlers).Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToList();
            var handlerIds = WriteHandlers(sb, handlerFqns, ids);
            var validatorFqns = orderedRequests.SelectMany(r => r.Validators).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
            var validatorIds = WriteValidators(sb, validatorFqns, ids);
            WriteRequestEdges(sb, orderedRequests, requestNameCounts, handlerIds, validatorIds, ids);
            foreach (var projectId in projectIds.Values)
                sb.AppendLine($"    style {projectId} fill:none,stroke:#94a3b8,stroke-dasharray:4 3");
            EmitClassDefs(sb, stats);
            return sb.ToString().TrimEnd();
        }
        private static void WriteProjectGroups(StringBuilder sb, List<ProjectGroup> groups, Dictionary<string, int> requestNameCounts,
            HashSet<string> missingHandlers, HashSet<string> missingValidators, MermaidIdAllocator ids, Dictionary<string, string> projectIds) {
            foreach (var group in groups) {
                var projectId = ids.Allocate("project-group:" + group.Project, "prj", group.Project);
                projectIds[group.Project] = projectId;
                var subgraphLabel = group.Project == MermaidDiagramText.UnassignedProject ? "Unassigned requests" : $"Requests in {group.Project}";
                sb.AppendLine($"    subgraph {projectId}[\"{MermaidDiagramText.MermaidLabel(subgraphLabel)}\"]");
                foreach (var request in group.Requests) {
                    var requestLabel = requestNameCounts[request.Name] > 1 ? request.FullName : request.Name;
                    var requestId = ids.Allocate("request:" + request.FullName, "req", requestLabel);
                    sb.AppendLine($"        {requestId}[\"{MermaidDiagramText.MermaidLabel(requestLabel)}\"]" +
                        $":::{RequestClass(request, missingHandlers, missingValidators)}");
                }
                sb.AppendLine("    end");
            }
        }
        private static Dictionary<string, string> WriteHandlers(StringBuilder sb, List<string> handlerFqns, MermaidIdAllocator ids) {
            var handlerIds = handlerFqns.ToDictionary(h => h, h => ids.Allocate("handler:" + h,
                    "hdl", CqrsDiagramBuilder.ShortNodeLabel(h, handlerFqns)), StringComparer.Ordinal);
            foreach (var handler in handlerFqns) {
                var handlerLabel = CqrsDiagramBuilder.ShortNodeLabel(handler, handlerFqns);
                sb.AppendLine($"    {handlerIds[handler]}([\"{MermaidDiagramText.MermaidLabel(handlerLabel)}\"])" + ":::clsHandler");
            }
            return handlerIds;
        }
        private static Dictionary<string, string> WriteValidators(StringBuilder sb, List<string> validatorFqns, MermaidIdAllocator ids) {
            var validatorIds = validatorFqns.ToDictionary(v => v, v => ids.Allocate("validator:" + v,
                    "val", CqrsDiagramBuilder.ShortNodeLabel(v, validatorFqns)), StringComparer.Ordinal);
            foreach (var validator in validatorFqns) {
                var validatorLabel = CqrsDiagramBuilder.ShortNodeLabel(validator, validatorFqns);
                sb.AppendLine($"    {validatorIds[validator]}[\"{MermaidDiagramText.MermaidLabel(validatorLabel)}\"]" + ":::clsValidator");
            }
            return validatorIds;
        }
        private static void WriteRequestEdges(StringBuilder sb, List<CqrsRequest> orderedRequests, Dictionary<string, int> requestNameCounts,
            Dictionary<string, string> handlerIds, Dictionary<string, string> validatorIds, MermaidIdAllocator ids) {
            foreach (var request in orderedRequests) {
                var requestId = ids.Allocate("request:" + request.FullName, "req", requestNameCounts[request.Name] > 1 ? request.FullName : request.Name);
                foreach (var handler in request.Handlers.Distinct(StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal))
                    sb.AppendLine($"    {requestId} --> {handlerIds[handler]}");
                foreach (var validator in request.Validators.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal))
                    sb.AppendLine($"    {validatorIds[validator]} -.->|validates| {requestId}");
            }
        }
        private static string RequestClass(CqrsRequest request, HashSet<string> missingHandlers, HashSet<string> missingValidators) {
            if (missingHandlers.Contains(request.FullName)) return "clsMissingHandler";
            if (missingValidators.Contains(request.FullName)) return "clsCommandNoValidator";
            return request.Kind switch { "Command" => "clsCommand", "Query" => "clsQuery", _ => "clsRequest", };
        }
        private static void EmitClassDefs(StringBuilder sb, CqrsStats stats) {
            sb.AppendLine("    classDef clsCommand fill:#e8f1ff,stroke:#2563eb,stroke-width:2px,color:#102a43");
            sb.AppendLine("    classDef clsQuery fill:#e6fffa,stroke:#0f766e,stroke-width:2px,color:#0f2e2e");
            sb.AppendLine("    classDef clsRequest fill:#f5f3ff,stroke:#6d28d9,stroke-width:2px,color:#2e1065");
            sb.AppendLine("    classDef clsHandler fill:#f8fafc,stroke:#475569,stroke-width:1.5px,color:#1e293b");
            sb.AppendLine("    classDef clsValidator fill:#fff7ed,stroke:#c2410c,stroke-width:1.5px,color:#431407");
            if (stats.MissingHandlers > 0)
                sb.AppendLine("    classDef clsMissingHandler fill:#fef2f2,stroke:#dc2626,stroke-width:2px,stroke-dasharray:4 3,color:#7f1d1d");
            if (stats.MissingValidators > 0)
                sb.AppendLine("    classDef clsCommandNoValidator fill:#e8f1ff,stroke:#d97706,stroke-width:2px,stroke-dasharray:4 3,color:#102a43");
        }

        private sealed record ProjectGroup(string Project, List<CqrsRequest> Requests);
    }

    internal static class CqrsDiagramBuilder {
        internal const int MaxRequestsPerCqrsDiagram = 15;
        internal static string? CqrsMap(AnalysisResult result) {
            var sections = CqrsMapSections(result);
            return sections.Count > 0 ? sections[0].Source : null;
        }
        internal static IReadOnlyList<DiagramSection> CqrsMapSections(AnalysisResult result) => CqrsDiagramPlanner.Sections(result);
        internal static IReadOnlyList<DiagramSection> CqrsMapSections(AnalysisResult result, CqrsMapSplitMode split)
            => CqrsDiagramPlanner.Sections(result, split);
        internal static string ShortNodeLabel(string fullName, IReadOnlyCollection<string> peerFullNames) {
            var shortName = MermaidDiagramText.ShortTypeName(fullName);
            var sameShortCount = peerFullNames.Count(p => string.Equals(MermaidDiagramText.ShortTypeName(p), shortName, StringComparison.Ordinal));
            if (sameShortCount <= 1) return shortName;
            return fullName.Count(c => c == '.') <= 2 ? fullName : MermaidDiagramText.ShortTypeName(fullName, peerFullNames);
        }
    }

    internal static class BehaviorChainDiagramBuilder {
        internal static string? BehaviorChain(AnalysisResult result) {
            if (result.Behaviors.Count == 0) return null;
            var behaviors = BehaviorOrdering.Flattened(result.Behaviors).ToList();
            var nameCounts = behaviors.GroupBy(b => CSharpScanner.SimpleName(b.Name), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var ids = new MermaidIdAllocator();
            var sb = new StringBuilder();
            sb.AppendLine("flowchart LR");
            sb.AppendLine("    accTitle: Pipeline behavior chain");
            sb.AppendLine($"    accDescr: {BehaviorOrdering.ChainCaption(behaviors)}");
            sb.AppendLine("    req([\"Request\"]):::clsChainRequest");
            var previous = "req";
            for (var i = 0; i < behaviors.Count; i++) {
                var behavior = behaviors[i];
                var simple = CSharpScanner.SimpleName(behavior.Name);
                var label = nameCounts[simple] > 1 ? behavior.Name : simple;
                var id = ids.Allocate("behavior:" + behavior.Name + ":" + i, "bhv", label);
                // Rectangle shape: the zero-JS SVG parser (MermaidNodeSyntax) does not
                // support the subroutine [[...]] shape, so a plain rectangle is used.
                sb.AppendLine($"    {id}[\"{MermaidLabel(label)}\"]:::clsChainBehavior");
                sb.AppendLine($"    {previous} --> {id}");
                previous = id;
            }
            sb.AppendLine($"    {previous} --> hdl([\"Handler\"]):::clsChainHandler");
            sb.AppendLine("    classDef clsChainRequest fill:#dbeafe,stroke:#2563eb,stroke-width:1.5px,color:#1e3a8a");
            sb.AppendLine("    classDef clsChainBehavior fill:#fef3c7,stroke:#d97706,stroke-width:1.5px,color:#78350f");
            sb.AppendLine("    classDef clsChainHandler fill:#f8fafc,stroke:#475569,stroke-width:1.5px,color:#1e293b");
            return sb.ToString().TrimEnd();
        }
    }

    internal static class ErDiagramBuilder {
        internal static string? ErDiagram(DbContextInfo context) {
            if (context.Entities.Count == 0) return null;
            var orderedEntities = context.Entities.OrderBy(e => e.FullName, StringComparer.Ordinal).ToList();
            var nameCounts = orderedEntities.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var ids = new MermaidIdAllocator();
            var entityIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var entityLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entity in orderedEntities) {
                var label = nameCounts[entity.Name] > 1 ? entity.FullName : entity.Name;
                entityLabels[entity.FullName] = label;
                entityIds[entity.FullName] = ids.Allocate("entity:" + entity.FullName, "ent", label);
            }
            var orderedRelationships = context.Relationships.Where(r => entityIds.ContainsKey(r.PrincipalEntity) &&
                            entityIds.ContainsKey(r.DependentEntity)).OrderBy(r => r.PrincipalEntity, StringComparer.Ordinal)
                .ThenBy(r => r.DependentEntity, StringComparer.Ordinal).ThenBy(r => r.PrincipalNavigation, StringComparer.Ordinal)
                .ThenBy(r => r.DependentNavigation, StringComparer.Ordinal).ToList();
            var entityText = orderedEntities.Count == 1 ? "1 entity" : $"{orderedEntities.Count} entities";
            var inheritance = orderedEntities.Where(e => e.BaseEntity is not null && entityIds.ContainsKey(e.BaseEntity)).ToList();
            var relationshipText = CountText(orderedRelationships.Count, "relationship") +
                (inheritance.Count == 0 ? "" : ", " + CountText(inheritance.Count, "inheritance link"));
            var sb = new StringBuilder();
            sb.AppendLine("erDiagram");
            sb.AppendLine($"    accTitle: {MermaidLabel(context.Name)} ER diagram");
            sb.AppendLine($"    accDescr: {entityText}, {relationshipText}.");
            foreach (var entity in orderedEntities) {
                var id = entityIds[entity.FullName];
                var label = MermaidLabel(entityLabels[entity.FullName]);
                var scalars = entity.Properties.Where(p => !p.IsNavigation).OrderBy(p => p.IsKey ? 0 : 1).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
                if (scalars.Count == 0) {
                    sb.AppendLine($"    {id}[\"{label}\"]");
                    continue;
                }
                sb.AppendLine($"    {id}[\"{label}\"] {{");
                foreach (var property in scalars) {
                    var attrType = ErAttributeType(property.Type);
                    var attrName = SanitizeMermaidId(property.Name);
                    var keySuffix = (property.IsKey, property.IsForeignKey) switch {
                        (true, true) => " PK, FK", (true, false) => " PK", (false, true) => " FK", _ => "",
                    };
                    sb.AppendLine($"        {attrType} {attrName}{keySuffix}");
                }
                sb.AppendLine("    }");
            }
            foreach (var relationship in orderedRelationships) {
                var principalId = entityIds[relationship.PrincipalEntity];
                var dependentId = entityIds[relationship.DependentEntity];
                var connector = ErConnector(relationship);
                var label = MermaidLabel(ErRelationshipLabel(relationship));
                sb.AppendLine($"    {principalId} {connector} {dependentId} : \"{label}\"");
            }
            foreach (var derived in inheritance)
                sb.AppendLine($"    {entityIds[derived.BaseEntity!]} ||..o| {entityIds[derived.FullName]} : \"inherits\"");
            return sb.ToString().TrimEnd();
        }
        private static string ErAttributeType(string? type) {
            var normalized = EfAnnotations.NormalizeType(type);
            if (normalized.StartsWith("global::", StringComparison.Ordinal)) normalized = normalized[8..];
            var openCount = normalized.Count(c => c == '<');
            var closeCount = normalized.Count(c => c == '>');
            var sb = new StringBuilder(normalized.Length);
            foreach (var c in normalized) {
                if ((c == '<' || c == '>') && openCount == 1 && closeCount == 1) {
                    sb.Append('~');
                } else if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
                         or '_' or '.' or '[' or ']' or '?') {
                    sb.Append(c);
                } else
                    sb.Append('_');
            }
            var result = sb.ToString().Trim('_');
            if (result.Length == 0) return "object";
            if (!char.IsLetter(result[0]) && result[0] != '_') return "t_" + result;
            return result;
        }
        private static string ErConnector(EntityRelationshipInfo relationship) => relationship.ConfiguredBy switch {
                "owned" or "complex" => relationship.Kind == EntityRelationshipKind.OneToMany ? "||--o{" : relationship.IsRequired ? "||--||" : "||--o|",
                _ => ErConventionalConnector(relationship),
            };
        private static string ErConventionalConnector(EntityRelationshipInfo relationship) => relationship.Kind switch {
                EntityRelationshipKind.ManyToMany => "}o--o{", EntityRelationshipKind.OneToOne => relationship.IsRequired ? "||--o|" : "|o--o|",
                _ => relationship.IsRequired ? "||--o{" : "|o--o{",
            };
        private static string ErRelationshipLabel(EntityRelationshipInfo relationship) {
            if (relationship.ConfiguredBy is "owned" or "complex") return $"{relationship.PrincipalNavigation} ({relationship.ConfiguredBy})";
            var principalNav = relationship.PrincipalNavigation;
            var dependentNav = relationship.DependentNavigation;
            if (!string.IsNullOrEmpty(principalNav) && !string.IsNullOrEmpty(dependentNav)) {
                return string.Equals(principalNav, dependentNav, StringComparison.Ordinal) ? principalNav : $"{principalNav} / {dependentNav}";
            }
            if (!string.IsNullOrEmpty(principalNav)) return principalNav;
            if (!string.IsNullOrEmpty(dependentNav)) return dependentNav;
            if (!string.IsNullOrEmpty(relationship.ForeignKey)) return relationship.ForeignKey;
            return "has";
        }
    }

    internal static class FlowDiagramBuilder {
        internal static string BuildSource(IReadOnlyList<FlowEdge> edges, IReadOnlyList<ResolvedEdge> resolvedEdges, string? subgraphLabel) {
            var ordered = edges.GroupBy(e => (e.Kind, e.From, e.To)).Select(g => g.First()).OrderBy(e => e.Kind)
                .ThenBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
            var orderedResolved = resolvedEdges.GroupBy(e => (e.Kind, e.From, e.Via, e.To)).Select(g => g.First()).OrderBy(e => e.From, StringComparer.Ordinal)
                .ThenBy(e => e.Via, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
            var ids = new MermaidIdAllocator();
            var nodeIds = new Dictionary<string, string>(StringComparer.Ordinal);
            var nodeOrder = new List<(string Role, string Name)>();
            var roleNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Register(string role, string name) {
                var key = role + "|" + name;
                if (nodeIds.ContainsKey(key)) return;
                nodeIds[key] = "";
                nodeOrder.Add((role, name));
                if (!roleNames.TryGetValue(role, out var names)) roleNames[role] = names = new List<string>();
                names.Add(name);
            }
            foreach (var edge in ordered) { var (fromRole, toRole) = Roles(edge.Kind); Register(fromRole, edge.From); Register(toRole, edge.To); }
            foreach (var edge in orderedResolved) { var (fromRole, toRole) = Roles(edge.Kind); Register(fromRole, edge.From); Register(toRole, edge.To); }
            var roleShortNames = roleNames.ToDictionary(kv => kv.Key,
                kv => (IReadOnlyDictionary<string, string>)BuildShortNameMap(kv.Value), StringComparer.Ordinal);
            foreach (var (role, name) in nodeOrder) {
                var label = NodeLabel(role, name, roleShortNames[role]);
                nodeIds[role + "|" + name] = ids.Allocate(role + "|" + name, Prefix(role), label);
            }
            var description = new StringBuilder();
            description.Append(CountText(ordered.Count + orderedResolved.Count, "edge"));
            description.Append(", ");
            description.Append(CountText(nodeOrder.Count, "node"));
            description.Append('.');
            var sb = new StringBuilder();
            sb.AppendLine("flowchart LR");
            sb.AppendLine("    accTitle: Flow map");
            sb.AppendLine($"    accDescr: {description}");
            if (subgraphLabel is not null)
                sb.AppendLine($"    subgraph flow[\"{MermaidLabel(subgraphLabel)}\"]");
            foreach (var (role, name) in nodeOrder) {
                var id = nodeIds[role + "|" + name];
                var label = NodeLabel(role, name, roleShortNames[role]);
                var shape = role == "endpoint" ? $"([\"{MermaidLabel(label)}\"])" : $"[\"{MermaidLabel(label)}\"]";
                sb.AppendLine($"        {id}{shape}:::{ClassName(role)}");
            }
            if (subgraphLabel is not null) sb.AppendLine("    end");
            foreach (var edge in ordered) {
                var (fromRole, toRole) = Roles(edge.Kind);
                var fromId = nodeIds[fromRole + "|" + edge.From];
                var toId = nodeIds[toRole + "|" + edge.To];
                sb.AppendLine($"    {fromId} -->|{EdgeLabel(edge.Kind)}| {toId}");
            }
            // DI-resolved hops are dotted and name the interface they resolve through, so
            // they are visibly distinct from a direct edge.
            foreach (var edge in orderedResolved) {
                var (fromRole, toRole) = Roles(edge.Kind);
                var fromId = nodeIds[fromRole + "|" + edge.From];
                var toId = nodeIds[toRole + "|" + edge.To];
                sb.AppendLine($"    {fromId} -.->|{MermaidLabel(ResolvedEdgeLabel(edge))}| {toId}");
            }
            sb.AppendLine("    classDef clsFlowEndpoint fill:#e0f2fe,stroke:#0284c7,stroke-width:2px,color:#0c4a6e");
            sb.AppendLine("    classDef clsFlowRequest fill:#dbeafe,stroke:#2563eb,stroke-width:1.5px,color:#1e3a8a");
            sb.AppendLine("    classDef clsFlowHandler fill:#f8fafc,stroke:#475569,stroke-width:1.5px,color:#1e293b");
            sb.AppendLine("    classDef clsFlowNotification fill:#fdf4ff,stroke:#a21caf,stroke-width:2px,color:#4a044e");
            sb.AppendLine("    classDef clsFlowDbContext fill:#ecfdf5,stroke:#059669,stroke-width:2px,color:#064e3b");
            if (subgraphLabel is not null) sb.AppendLine("    style flow fill:none,stroke:#94a3b8,stroke-dasharray:4 3");
            return sb.ToString().TrimEnd();
        }
        private static string EndpointLabel(string name) {
            var lastDot = name.LastIndexOf('.');
            if (lastDot <= 0) return name;
            var previousDot = name.LastIndexOf('.', lastDot - 1);
            return name[(previousDot + 1)..];
        }
        private static string NodeLabel(string role, string name, IReadOnlyDictionary<string, string> shortNames) => role == "endpoint"
                ? EndpointLabel(name) : shortNames.TryGetValue(name.Trim(), out var shortName) ? shortName : ShortTypeName(name);
        private static (string From, string To) Roles(FlowEdgeKind kind) => kind switch {
            FlowEdgeKind.EndpointToRequest => ("endpoint", "request"), FlowEdgeKind.RequestToHandler => ("request", "handler"),
            FlowEdgeKind.HandlerToRequest => ("handler", "request"), FlowEdgeKind.HandlerToNotification => ("handler", "notification"),
            FlowEdgeKind.HandlerToDbContext => ("handler", "dbcontext"), FlowEdgeKind.HandlerToDbContextResolved => ("handler", "dbcontext"),
            _ => ("request", "request"),
        };
        private static string Prefix(string role) => role switch {
            "endpoint" => "ep", "request" => "req", "handler" => "hdl", "notification" => "ntf", "dbcontext" => "dbc", _ => "n",
        };
        private static string ClassName(string role) => role switch {
            "endpoint" => "clsFlowEndpoint", "request" => "clsFlowRequest", "handler" => "clsFlowHandler", "notification" => "clsFlowNotification",
            "dbcontext" => "clsFlowDbContext", _ => "clsFlowRequest",
        };
        private static string EdgeLabel(FlowEdgeKind kind) => kind switch {
            FlowEdgeKind.EndpointToRequest => "dispatches", FlowEdgeKind.RequestToHandler => "handled by",
            FlowEdgeKind.HandlerToRequest => "sends", FlowEdgeKind.HandlerToNotification => "publishes", FlowEdgeKind.HandlerToDbContext => "uses", _ => "to",
        };
        private static string ResolvedEdgeLabel(ResolvedEdge edge) => edge.ViaChain is { Count: > 1 }
                ? $"resolved via {string.Join(" → ", edge.ViaChain.Select(n => ShortTypeName(n)))}" : $"resolved via {ShortTypeName(edge.Via)}";
    }

    internal sealed class ProjectDiagramData {
        private ProjectDiagramData(IReadOnlyList<ProjectInfo> projects,
            IReadOnlyDictionary<string, string> labels, IReadOnlyDictionary<string, ProjectInfo?> projectsByName,
            int referenceCount, HashSet<(string Source, string Target)> violations) {
            Projects = projects;
            Labels = labels;
            ProjectsByName = projectsByName;
            ReferenceCount = referenceCount;
            Violations = violations;
        }
        public IReadOnlyList<ProjectInfo> Projects { get; } public IReadOnlyDictionary<string, string> Labels { get; }
        public IReadOnlyDictionary<string, ProjectInfo?> ProjectsByName { get; } public int ReferenceCount { get; }
        public HashSet<(string Source, string Target)> Violations { get; }
        internal static ProjectDiagramData Create(AnalysisResult result) => Create(result, null);
        internal static ProjectDiagramData Create(AnalysisResult result, IReadOnlyList<ProjectInfo>? projects) {
            var ordered = projects is null ? OrderedProjects(result) : projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(p => p.FilePath, StringComparer.Ordinal).ToList();
            var projectsByName = UniqueProjectsByName(ordered);
            return new ProjectDiagramData(ordered, ProjectLabels(result, ordered), projectsByName,
                ResolvedReferenceCount(ordered, projectsByName), LayerViolationPairs(result.Checks));
        }
        private static List<ProjectInfo> OrderedProjects(AnalysisResult result) => result.Projects
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, StringComparer.Ordinal).ToList();
        private static Dictionary<string, string> ProjectLabels(AnalysisResult result, IReadOnlyList<ProjectInfo> projects) {
            var nameCounts = projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var project in projects) {
                labels[project.FilePath] = nameCounts[project.Name] == 1 ? project.Name : DisambiguatedProjectLabel(result, project);
            }
            return labels;
        }
        private static string DisambiguatedProjectLabel(AnalysisResult result, ProjectInfo project) {
            var relative = Path.GetRelativePath(result.RootPath, project.DirectoryPath).Replace(Path.DirectorySeparatorChar, '/');
            if (relative is "." or "") relative = Path.GetFileName(project.FilePath);
            return $"{project.Name} ({relative})";
        }
        private static Dictionary<string, ProjectInfo?> UniqueProjectsByName(IReadOnlyList<ProjectInfo> projects)
            => projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
                    g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);
        private static int ResolvedReferenceCount(IReadOnlyList<ProjectInfo> projects,
            IReadOnlyDictionary<string, ProjectInfo?> projectsByName) => projects.Sum(project => project.ReferenceNames.Count(dependency =>
                projectsByName.TryGetValue(dependency, out var target) && target is not null));
        private static HashSet<(string Source, string Target)> LayerViolationPairs(IEnumerable<CheckFinding> checks) {
            var pairs = new HashSet<(string, string)>();
            foreach (var check in checks) {
                if ((check.Code != ArchitectureChecker.LayerViolationCode && check.Code != ArchitectureChecker.ApplicationLayerViolationCode) ||
                    string.IsNullOrEmpty(check.Target))
                    continue;
                var separator = check.Target.IndexOf(" -> ", StringComparison.Ordinal);
                if (separator > 0 && separator + 4 < check.Target.Length) pairs.Add((check.Target[..separator], check.Target[(separator + 4)..]));
            }
            return pairs;
        }
    }

    internal static class ProjectDiagramSyntax {
        internal static List<int> EmitEdges(StringBuilder sb, ProjectDiagramData data, IReadOnlyDictionary<string, string> projectIds) {
            var linkIndexes = new List<int>();
            var edgeIndex = 0;
            foreach (var project in data.Projects) {
                foreach (var dependency in project.ReferenceNames.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ThenBy(d => d, StringComparer.Ordinal)) {
                    if (!data.ProjectsByName.TryGetValue(dependency, out var target) || target is null) continue;
                    var violation = data.Violations.Contains((project.Name, target.Name));
                    var label = violation ? "|violates|" : "";
                    sb.AppendLine($"    {projectIds[project.FilePath]} -->{label} {projectIds[target.FilePath]}");
                    if (violation) linkIndexes.Add(edgeIndex);
                    edgeIndex++;
                }
            }
            return linkIndexes;
        }
        internal static void EmitLinkStyles(StringBuilder sb, IEnumerable<int> indexes) {
            foreach (var index in indexes)
                sb.AppendLine($"    linkStyle {index} stroke:#dc2626,stroke-width:2px,stroke-dasharray:4 3");
        }
        internal static void EmitLayerClassDefs(StringBuilder sb) {
            sb.AppendLine("    classDef clsLayerDomain fill:#ecfdf5,stroke:#059669,stroke-width:2px,color:#064e3b");
            sb.AppendLine("    classDef clsLayerApplication fill:#eff6ff,stroke:#2563eb,stroke-width:2px,color:#1e3a8a");
            sb.AppendLine("    classDef clsLayerInfrastructure fill:#fff7ed,stroke:#c2410c,stroke-width:2px,color:#431407");
            sb.AppendLine("    classDef clsLayerApi fill:#f5f3ff,stroke:#7c3aed,stroke-width:2px,color:#2e1065");
            sb.AppendLine("    classDef clsLayerTests fill:#f8fafc,stroke:#64748b,stroke-width:1.5px,color:#1e293b");
            sb.AppendLine("    classDef clsLayerOther fill:#f8fafc,stroke:#64748b,stroke-width:1.5px,color:#1e293b");
        }
        internal static string LayerClass(string layer) => layer.ToLowerInvariant() switch {
                "domain" => "clsLayerDomain", "application" => "clsLayerApplication",
                "infrastructure" => "clsLayerInfrastructure", "api" or "web" or "ui" => "clsLayerApi", "tests" => "clsLayerTests", _ => "clsLayerOther",
            };
    }

    internal static class LayerGraphWriter {
        internal static string Write(ProjectDiagramData data) {
            var projectsByLayer = data.Projects.GroupBy(p => p.Layer, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            // Outer dependents on top, core at the bottom, so dependency arrows flow
            // consistently top-to-bottom: Tests → Api/Web/UI → ad-hoc folders (Src) →
            // Infrastructure → Application → Domain. ProjectInfo.Layer is not changed.
            var layers = OrderLayersOuterToCore(data.Projects.Select(p => p.Layer)).ToList();
            var ids = new MermaidIdAllocator();
            var projectIds = data.Projects.ToDictionary(p => p.FilePath,
                p => ids.Allocate("project:" + p.FilePath, "prj", data.Labels[p.FilePath]), StringComparer.Ordinal);
            var layerIds = layers.ToDictionary(layer => layer, layer => ids.Allocate("layer:" + layer, "lyr", layer), StringComparer.Ordinal);
            var sb = new StringBuilder();
            sb.AppendLine("flowchart TD");
            sb.AppendLine("    accTitle: Layer diagram");
            sb.AppendLine($"    accDescr: {data.Projects.Count} projects, {layers.Count} layers, " + $"{data.ReferenceCount} references.");
            foreach (var layer in layers) {
                sb.AppendLine($"    subgraph {layerIds[layer]}[\"{MermaidDiagramText.MermaidLabel(layer)}\"]");
                foreach (var project in projectsByLayer[layer])
                    sb.AppendLine($"        {projectIds[project.FilePath]}[\"{MermaidDiagramText.MermaidLabel(data.Labels[project.FilePath])}\"]" +
                        $":::{ProjectDiagramSyntax.LayerClass(project.Layer)}");
                sb.AppendLine("    end");
            }
            var linkIndexes = ProjectDiagramSyntax.EmitEdges(sb, data, projectIds);
            foreach (var layer in layers)
                sb.AppendLine($"    style {layerIds[layer]} fill:none,stroke:#94a3b8,stroke-dasharray:4 3");
            ProjectDiagramSyntax.EmitLinkStyles(sb, linkIndexes);
            ProjectDiagramSyntax.EmitLayerClassDefs(sb);
            return sb.ToString().TrimEnd();
        }
        private static IEnumerable<string> OrderLayersOuterToCore(IEnumerable<string> layers) => layers
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(LayoutRank).ThenBy(layer => layer, StringComparer.OrdinalIgnoreCase);
        private static int LayoutRank(string layer) {
            if (string.Equals(layer, "Tests", StringComparison.OrdinalIgnoreCase)) return 0;
            if (layer.Equals("Api", StringComparison.OrdinalIgnoreCase) || layer.Equals("Web", StringComparison.OrdinalIgnoreCase) ||
                layer.Equals("UI", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (layer.Equals("Infrastructure", StringComparison.OrdinalIgnoreCase)) return 3;
            if (layer.Equals("Application", StringComparison.OrdinalIgnoreCase)) return 4;
            if (layer.Equals("Domain", StringComparison.OrdinalIgnoreCase)) return 5;
            return 2; // ad-hoc folders such as Src, Persistence, Common
        }
    }

    internal static class ProjectGraphWriter {
        internal static string Write(ProjectDiagramData data) {
            var ids = new MermaidIdAllocator();
            var projectIds = data.Projects.ToDictionary(p => p.FilePath,
                p => ids.Allocate("project:" + p.FilePath, "prj", data.Labels[p.FilePath]), StringComparer.Ordinal);
            var sb = new StringBuilder();
            sb.AppendLine("flowchart TD");
            sb.AppendLine("    accTitle: Project dependency graph");
            sb.AppendLine($"    accDescr: {data.Projects.Count} projects, {data.ReferenceCount} references.");
            foreach (var project in data.Projects)
                sb.AppendLine($"    {projectIds[project.FilePath]}[\"{MermaidDiagramText.MermaidLabel(data.Labels[project.FilePath])}\"]" +
                    $":::{ProjectDiagramSyntax.LayerClass(project.Layer)}");
            var linkIndexes = ProjectDiagramSyntax.EmitEdges(sb, data, projectIds);
            ProjectDiagramSyntax.EmitLinkStyles(sb, linkIndexes);
            ProjectDiagramSyntax.EmitLayerClassDefs(sb);
            return sb.ToString().TrimEnd();
        }
    }

    internal static class ProjectDiagramBuilder {
        internal static string? ProjectGraph(AnalysisResult result) => result.Projects.Count == 0
                ? null : ProjectGraphWriter.Write(ProjectDiagramData.Create(result));
        internal static string? LayerGraph(AnalysisResult result) => result.Projects.Count == 0
                ? null : LayerGraphWriter.Write(ProjectDiagramData.Create(result));
        internal static string? ProjectGraph(AnalysisResult result, bool excludeTests, string? focusService) {
            var projects = SystemViewFilter.FilterProjects(result, excludeTests, focusService);
            if (projects is null) return ProjectGraph(result);
            return projects.Count == 0 ? null : ProjectGraphWriter.Write(ProjectDiagramData.Create(result, projects));
        }
        internal static string? LayerGraph(AnalysisResult result, bool excludeTests, string? focusService) {
            var projects = SystemViewFilter.FilterProjects(result, excludeTests, focusService);
            if (projects is null) return LayerGraph(result);
            return projects.Count == 0 ? null : LayerGraphWriter.Write(ProjectDiagramData.Create(result, projects));
        }
    }

    internal static class SystemLandscapeDiagramBuilder {
        private const int MaxDataNodes = 30; private const int MaxEdgeLabelLength = 36;
        private static readonly string[] BrokerTechnologies = { "RabbitMQ", "Kafka", "Azure Service Bus", "MassTransit", "NServiceBus", };
        private static readonly string[] DatabaseTechnologies = { "PostgreSQL", "SQL Server", "SQLite", "MongoDB", "MySQL", "Cosmos DB", "Oracle", };
        private static readonly (string Key, string Label)[] Groups = {
            ("ui", "UI / Clients"), ("api", "APIs & Services"), ("worker", "Workers & Processors"), ("orchestrator", "Orchestrators"),
            ("data", "Data & Messaging"),
        };
        internal static string? Build(AnalysisResult result, string? focusService = null) {
            ArgumentNullException.ThrowIfNull(result);
            if (result.ServiceProfiles.Count == 0 && result.SystemEntrypoints.Count == 0 && result.IntegrationFlows.Count == 0) return null;
            var full = Compose(result, focusService, includeData: true);
            if (full is null || MermaidDiagramText.IsWithinMermaidLimits(full)) return full;
            // Too large: drop the inferred data layer before giving up (callers emit a limit note).
            return Compose(result, focusService, includeData: false) ?? full;
        }
        private static string? Compose(AnalysisResult result, string? focusService, bool includeData) {
            var knownProjects = new HashSet<string>(SystemViewFilter.KnownProjectNames(result), StringComparer.OrdinalIgnoreCase);
            // ---- Services --------------------------------------------------------------------
            var services = new Dictionary<string, ServiceRuntimeRole>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in result.ServiceProfiles) {
                if (profile.RuntimeRole == ServiceRuntimeRole.Tests) continue;
                if (profile.RuntimeRole != ServiceRuntimeRole.Library ||
                    result.SystemEntrypoints.Any(e => SystemViewFilter.SameProject(e.ProjectName, profile.ProjectName)) ||
                    result.IntegrationFlows.Any(f => SystemViewFilter.SameProject(f.FromProject, profile.ProjectName) ||
                                                     SystemViewFilter.SameProject(f.ToProject, profile.ProjectName)))
                    services[profile.ProjectName] = profile.RuntimeRole;
            }
            foreach (var entrypoint in result.SystemEntrypoints) {
                if (!string.IsNullOrWhiteSpace(entrypoint.ProjectName) && !SystemViewFilter.IsTestProject(result, entrypoint.ProjectName))
                    services.TryAdd(entrypoint.ProjectName, ServiceRuntimeRole.Api);
            }
            foreach (var flow in result.IntegrationFlows) {
                foreach (var end in new[] { flow.FromProject, flow.ToProject }) {
                    if (!string.IsNullOrWhiteSpace(end) && knownProjects.Contains(end) && !SystemViewFilter.IsTestProject(result, end)) {
                        services.TryAdd(end, SystemViewFilter.FindProfile(result, end)?.RuntimeRole switch {
                            ServiceRuntimeRole.Worker => ServiceRuntimeRole.Worker, ServiceRuntimeRole.Ui => ServiceRuntimeRole.Ui,
                            ServiceRuntimeRole.Orchestrator => ServiceRuntimeRole.Orchestrator, _ => ServiceRuntimeRole.Api,
                        });
                    }
                }
            }
            // ---- Focus -------------------------------------------------------------------------
            var focused = SystemViewFilter.ResolveFocus(result, focusService);
            HashSet<string>? neighborhood = null;
            if (focused.Count > 0) {
                neighborhood = SystemViewFilter.FocusNeighborhood(result, focused);
                foreach (var name in services.Keys.ToList()) { if (!neighborhood.Contains(name)) services.Remove(name); }
            }
            // ---- Flows between visible ends --------------------------------------------------
            var flows = result.IntegrationFlows.Where(f => !SystemViewFilter.IsTestProject(result, f.FromProject) &&
                            !SystemViewFilter.IsTestProject(result, f.ToProject))
                .Where(f => focused.Count == 0 || focused.Contains(f.FromProject) || focused.Contains(f.ToProject))
                .Where(f => services.ContainsKey(f.FromProject))
                .Where(f => services.ContainsKey(f.ToProject) || (includeData && !knownProjects.Contains(f.ToProject))).ToList();
            // ---- Data & messaging nodes --------------------------------------------------------
            var dataNodes = new List<(string Key, string Label, bool IsBroker)>();
            var dataEdges = new List<(string Service, string DataKey, string? Label)>();
            string? busKey = null;
            if (includeData) CollectData(result, services, flows, knownProjects, focused.Count > 0, dataNodes, dataEdges, out busKey);
            var dataKeys = new HashSet<string>(dataNodes.Select(n => n.Key), StringComparer.OrdinalIgnoreCase);
            if (services.Count == 0) return null;
            // ---- Emit ---------------------------------------------------------------------------
            var ids = new MermaidIdAllocator();
            string ServiceId(string name) => ids.Allocate("svc:" + name.ToUpperInvariant(), "svc", name);
            string DataId(string key) => ids.Allocate("data:" + key, "data", key);
            var sb = new StringBuilder();
            sb.AppendLine("flowchart LR");
            sb.AppendLine("    accTitle: System landscape");
            sb.AppendLine($"    accDescr: {MermaidDiagramText.CountText(services.Count, "service")}, " +
                $"{MermaidDiagramText.CountText(dataNodes.Count, "data or messaging node")}, " + $"{MermaidDiagramText.CountText(flows.Count, "integration flow")}.");
            var groupIds = new List<string>();
            foreach (var (key, label) in Groups) {
                var members = key == "data" ? new List<string>() : services.Where(s => GroupKey(s.Value) == key)
                        .Select(s => s.Key).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
                if (key == "data" ? dataNodes.Count == 0 : members.Count == 0) continue;
                var groupId = ids.Allocate("group:" + key, "grp", key);
                groupIds.Add(groupId);
                sb.AppendLine($"    subgraph {groupId}[\"{MermaidDiagramText.MermaidLabel(label)}\"]");
                if (key == "data") {
                    foreach (var node in dataNodes) {
                        var shape = node.IsBroker ? $"([\"{MermaidDiagramText.MermaidLabel(node.Label)}\"])"
                            : $"[\"{MermaidDiagramText.MermaidLabel(node.Label)}\"]";
                        sb.AppendLine($"        {DataId(node.Key)}{shape}:::{(node.IsBroker ? "clsBroker" : "clsData")}");
                    }
                } else {
                    foreach (var name in members) {
                        var cls = focused.Contains(name) ? "clsFocus" : RoleClass(services[name]);
                        sb.AppendLine($"        {ServiceId(name)}[\"{MermaidDiagramText.MermaidLabel(ServiceLabel(result, name, services[name]))}\"]:::{cls}");
                    }
                }
                sb.AppendLine("    end");
            }
            var edgeCount = 0;
            var dottedEdges = new List<int>();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Edge(string from, string to, string? label, bool dotted) {
                var key = $"{from}|{to}|{label}|{dotted}";
                if (!emitted.Add(key)) return;
                var arrow = dotted ? "-.->" : "-->";
                var text = string.IsNullOrWhiteSpace(label) ? "" : $"|{EdgeLabel(label)}|";
                sb.AppendLine($"    {from} {arrow}{text} {to}");
                if (dotted) dottedEdges.Add(edgeCount);
                edgeCount++;
            }
            // Integration events through the broker hub when one exists, else direct.
            var eventFlows = flows.Where(f => f.Kind == IntegrationFlowKind.IntegrationEvent).ToList();
            if (busKey is not null && eventFlows.Count > 0) {
                foreach (var publisher in eventFlows.GroupBy(f => f.FromProject, StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                    Edge(ServiceId(publisher.Key), DataId(busKey), EventsLabel(publisher, "publishes"), dotted: false);
                foreach (var subscriber in eventFlows.Where(f => services.ContainsKey(f.ToProject)).GroupBy(f => f.ToProject, StringComparer.OrdinalIgnoreCase)
                             .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                    Edge(DataId(busKey), ServiceId(subscriber.Key), EventsLabel(subscriber, "delivers"), dotted: true);
            } else {
                foreach (var pair in eventFlows.Where(f => services.ContainsKey(f.ToProject))
                             .GroupBy(f => (From: f.FromProject.ToUpperInvariant(), To: f.ToProject.ToUpperInvariant()))
                             .OrderBy(g => g.Key.From, StringComparer.Ordinal).ThenBy(g => g.Key.To, StringComparer.Ordinal)) {
                    var first = pair.First();
                    Edge(ServiceId(first.FromProject), ServiceId(first.ToProject), EventsLabel(pair, "event"), dotted: true);
                }
            }
            foreach (var flow in flows.Where(f => f.Kind != IntegrationFlowKind.IntegrationEvent).OrderBy(f => f.FromProject, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(f => f.ToProject, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Kind)) {
                string target;
                if (services.ContainsKey(flow.ToProject)) target = ServiceId(flow.ToProject);
                else if (dataKeys.Contains(InfraKey(flow.ToProject))) target = DataId(InfraKey(flow.ToProject));
                else continue;
                var (label, dotted) = flow.Kind switch {
                    IntegrationFlowKind.HttpClient => ("HTTP", false), IntegrationFlowKind.GrpcClient => ("gRPC", false),
                    IntegrationFlowKind.SharedDbContext => ("shares " + flow.Label, true), _ => ("references", true),
                };
                Edge(ServiceId(flow.FromProject), target, label, dotted);
            }
            foreach (var (service, dataKey, label) in dataEdges.OrderBy(e => e.Service, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(e => e.DataKey, StringComparer.Ordinal)) {
                if (services.ContainsKey(service)) Edge(ServiceId(service), DataId(dataKey), label, dotted: false);
            }
            foreach (var groupId in groupIds)
                sb.AppendLine($"    style {groupId} fill:none,stroke:#94a3b8,stroke-dasharray:4 3");
            foreach (var index in dottedEdges)
                sb.AppendLine($"    linkStyle {index} stroke:#7c3aed,stroke-width:1.5px,stroke-dasharray:4 3");
            sb.AppendLine("    classDef clsUi fill:#fdf4ff,stroke:#a21caf,stroke-width:2px,color:#4a044e");
            sb.AppendLine("    classDef clsApi fill:#eff6ff,stroke:#2563eb,stroke-width:2px,color:#1e3a8a");
            sb.AppendLine("    classDef clsWorker fill:#fff7ed,stroke:#c2410c,stroke-width:2px,color:#431407");
            sb.AppendLine("    classDef clsOrchestrator fill:#f5f3ff,stroke:#7c3aed,stroke-width:2px,color:#2e1065");
            sb.AppendLine("    classDef clsData fill:#ecfdf5,stroke:#059669,stroke-width:2px,color:#064e3b");
            sb.AppendLine("    classDef clsBroker fill:#fefce8,stroke:#ca8a04,stroke-width:2px,color:#422006");
            sb.AppendLine("    classDef clsFocus fill:#fee2e2,stroke:#dc2626,stroke-width:3px,color:#450a0a");
            return sb.ToString().TrimEnd();
        }
        private static void CollectData(AnalysisResult result,
            IReadOnlyDictionary<string, ServiceRuntimeRole> services, IReadOnlyList<IntegrationFlowEdge> flows,
            IReadOnlySet<string> knownProjects, bool focusedView,
            List<(string Key, string Label, bool IsBroker)> dataNodes, List<(string Service, string DataKey, string? Label)> dataEdges, out string? busKey) {
            busKey = null;
            var nodeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool AddNode(string key, string label, bool isBroker) {
                if (nodeKeys.Contains(key)) return true;
                if (dataNodes.Count >= MaxDataNodes) return false;
                nodeKeys.Add(key);
                dataNodes.Add((key, label, isBroker));
                return true;
            }
            // Message broker: detected technologies, or integration events with no explicit broker.
            var brokerTechs = result.ServiceProfiles.Where(p => services.ContainsKey(p.ProjectName))
                .SelectMany(p => p.Technologies).Where(t => BrokerTechnologies.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList();
            var hasEvents = flows.Any(f => f.Kind == IntegrationFlowKind.IntegrationEvent);
            if (brokerTechs.Count > 0 || hasEvents) {
                var label = brokerTechs.Count > 0 ? $"Event Bus · {string.Join(" / ", brokerTechs)}" : "Event Bus";
                if (AddNode("bus", label, isBroker: true)) busKey = "bus";
            }
            // Aspire infrastructure resources referenced by services.
            foreach (var flow in flows.Where(f => !knownProjects.Contains(f.ToProject)).OrderBy(f => f.ToProject, StringComparer.OrdinalIgnoreCase)) {
                var isBroker = BrokerTechnologies.Any(t => flow.ToProject.Contains(t, StringComparison.OrdinalIgnoreCase));
                AddNode(InfraKey(flow.ToProject), flow.ToProject, isBroker);
            }
            // Redis caches.
            var redisCachedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in result.ServiceProfiles.Where(p => services.ContainsKey(p.ProjectName) &&
                                     p.Technologies.Contains("Redis", StringComparer.OrdinalIgnoreCase))
                         .OrderBy(p => p.ProjectName, StringComparer.OrdinalIgnoreCase)) {
                if (AddNode("cache", "Cache · Redis", isBroker: false)) {
                    dataEdges.Add((profile.ProjectName, "cache", "caches"));
                    redisCachedServices.Add(profile.ProjectName);
                }
            }
            // DbContexts → services that touch them (entrypoint tracing), else owner / dependents.
            var dbContextsByFull = result.DbContexts.GroupBy(c => c.FullName, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var uniqueSimpleDbContexts = result.DbContexts.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
            var duplicateDbContextNames = result.DbContexts.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var touchedBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var storeTouchedBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var entrypoint in result.SystemEntrypoints) {
                if (string.IsNullOrWhiteSpace(entrypoint.ProjectName) || !services.ContainsKey(entrypoint.ProjectName)) continue;
                foreach (var context in entrypoint.TouchedDbContexts) {
                    if (!dbContextsByFull.TryGetValue(context, out var resolvedContext))
                        uniqueSimpleDbContexts.TryGetValue(MermaidDiagramText.ShortTypeName(context), out resolvedContext);
                    var dbKey = resolvedContext?.FullName ?? context;
                    if (!touchedBy.TryGetValue(dbKey, out var set)) touchedBy[dbKey] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(entrypoint.ProjectName);
                }
                foreach (var ds in entrypoint.TouchedDataStores) {
                    if (!storeTouchedBy.TryGetValue(ds, out var dsSet)) storeTouchedBy[ds] = dsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    dsSet.Add(entrypoint.ProjectName);
                }
            }
            foreach (var context in result.DbContexts.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.FullName, StringComparer.Ordinal)) {
                var key = "db_" + context.FullName;
                var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (touchedBy.TryGetValue(context.FullName, out var traced)) users.UnionWith(traced);
                if (users.Count == 0 && context.ProjectName is not null) {
                    if (services.ContainsKey(context.ProjectName)) {
                        users.Add(context.ProjectName);
                    } else {
                        foreach (var project in result.Projects) {
                            if (services.ContainsKey(project.Name) && project.ReferenceNames.Contains(context.ProjectName, StringComparer.OrdinalIgnoreCase))
                                users.Add(project.Name);
                        }
                    }
                }
                if (users.Count == 0 && focusedView)
                    continue; // focused view: skip stores unrelated to the visible services
                if (!AddNode(key, DbLabel(result, context, duplicateDbContextNames.Contains(context.Name)), isBroker: false)) break;
                foreach (var user in users) dataEdges.Add((user, key, null));
            }
            // Non-EF DataStores (Linq2Db, Dapper, MongoDB, NHibernate, ADO.NET, Cosmos DB, Marten, RavenDB, Redis).
            foreach (var store in result.DataStores.Where(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6)
                         .OrderBy(d => d.Kind).ThenBy(d => d.Name, StringComparer.Ordinal)) {
                if (store.Kind == DataStoreKind.Redis && store.ProjectName is not null && redisCachedServices.Contains(store.ProjectName)) continue;
                var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (storeTouchedBy.TryGetValue(store.Name, out var tracedStoreUsers)) users.UnionWith(tracedStoreUsers);
                foreach (var effect in result.ServiceClassEffects.Values) {
                    if (!string.IsNullOrWhiteSpace(effect.ProjectName) && services.ContainsKey(effect.ProjectName) &&
                        effect.TouchedDataStores.Contains(store.Name, StringComparer.Ordinal))
                        users.Add(effect.ProjectName);
                }
                if (store.ProjectName is not null && services.ContainsKey(store.ProjectName)) users.Add(store.ProjectName);
                else if (users.Count == 0 && store.ProjectName is not null) {
                    foreach (var project in result.Projects) {
                        if (services.ContainsKey(project.Name) && project.ReferenceNames.Contains(store.ProjectName, StringComparer.OrdinalIgnoreCase))
                            users.Add(project.Name);
                    }
                }
                if (users.Count == 0 && focusedView) continue;
                var key = $"ds_{store.Kind}_{store.Name}";
                var label = !string.IsNullOrWhiteSpace(store.Provider) && !store.Name.Contains(store.Provider, StringComparison.OrdinalIgnoreCase)
                    ? $"{store.Name} · {store.Provider}" : store.Name;
                if (!AddNode(key, label, isBroker: false)) break;
                foreach (var user in users) dataEdges.Add((user, key, null));
            }
        }
        private static string DbLabel(AnalysisResult result, DbContextInfo context, bool includeQualifier) {
            var owner = SystemViewFilter.FindProfile(result, context.ProjectName);
            var tech = owner?.Technologies.Where(t => DatabaseTechnologies.Contains(t, StringComparer.OrdinalIgnoreCase))
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>();
            var baseName = includeQualifier && !string.IsNullOrWhiteSpace(context.ProjectName ?? context.Namespace)
                ? $"{context.Name} ({context.ProjectName ?? context.Namespace})" : context.Name;
            return tech.Count > 0 ? $"{baseName} · {string.Join(" / ", tech)}" : $"{baseName} · DbContext";
        }
        private static string ServiceLabel(AnalysisResult result, string name, ServiceRuntimeRole role) {
            var profile = SystemViewFilter.FindProfile(result, name);
            var entrypointCount = result.SystemEntrypoints.Count(e => SystemViewFilter.SameProject(e.ProjectName, name) &&
                e.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Grpc or
                          SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage);
            var profileEndpoints = profile is null ? 0 : profile.HttpEndpointCount + profile.GrpcEndpointCount;
            var endpoints = Math.Max(entrypointCount, profileEndpoints);
            var processors = profile is not null ? profile.WorkerCount + profile.MessageConsumerCount
                : result.SystemEntrypoints.Count(e => SystemViewFilter.SameProject(e.ProjectName, name) &&
                    e.Kind is SystemEntrypointKind.Worker or SystemEntrypointKind.MessageConsumer);
            var detail = role switch {
                ServiceRuntimeRole.Worker => MermaidDiagramText.CountText(processors, "processor"), ServiceRuntimeRole.Orchestrator => "orchestrator",
                _ => MermaidDiagramText.CountText(endpoints, "endpoint"),
            };
            return $"{name} · {SystemViewFilter.RoleLabel(role)} · {detail}";
        }
        private static string GroupKey(ServiceRuntimeRole role) => role switch {
            ServiceRuntimeRole.Ui => "ui", ServiceRuntimeRole.Worker => "worker", ServiceRuntimeRole.Orchestrator => "orchestrator", _ => "api",
        };
        private static string RoleClass(ServiceRuntimeRole role) => role switch {
            ServiceRuntimeRole.Ui => "clsUi", ServiceRuntimeRole.Worker => "clsWorker", ServiceRuntimeRole.Orchestrator => "clsOrchestrator", _ => "clsApi",
        };
        private static string InfraKey(string name) => "infra_" + name;
        private static string EventsLabel(IEnumerable<IntegrationFlowEdge> flows, string verb) {
            var events = flows.Select(f => f.MessageType ?? f.Label).Select(e => MermaidDiagramText.ShortTypeName(e)).Distinct(StringComparer.Ordinal)
                .OrderBy(e => e, StringComparer.Ordinal).ToList();
            return events.Count == 1 ? events[0] : $"{verb} {events.Count} events";
        }
        private static string EdgeLabel(string value) {
            var sb = new StringBuilder(value.Length);
            foreach (var c in value) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or ' ' or '/' ? c : ' ');
            var text = string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (text.Length > MaxEdgeLabelLength) text = string.Concat(text.AsSpan(0, MaxEdgeLabelLength - 1).TrimEnd(), "…");
            return text.Length == 0 ? "flow" : MermaidDiagramText.MermaidLabel(text);
        }
    }
}
