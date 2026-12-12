using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text;
using static CqrsLens.ArchitectureDiff;

namespace CqrsLens;

/// <summary>Compares two CqrsLens scans (from <see cref="AnalysisResult"/> or <c>--format json</c> reports) and generates Markdown (for pull request comments and human review) or JSON diff reports.</summary>
public static class ArchitectureDiffer {
    public const string CommentMarker = "<!-- cqrslens-architecture-diff -->"; public const int CurrentSchemaVersion = 2;
    private static readonly JsonSerializerOptions WriteOptions = new() {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    internal static JsonReportDocument LoadSnapshot(string path, AnalysisMode analysisMode, AnalysisOptions options,
        bool analysisModeSpecified = false, string? baselinePath = null)
        => ArchitectureSnapshotLoader.LoadSnapshot(path, analysisMode, options, analysisModeSpecified, baselinePath);
    internal static ArchitectureDiff Compare(AnalysisResult baseline, AnalysisResult current) => ArchitectureDiffCalculator.Compare(baseline, current);
    internal static ArchitectureDiff Compare(JsonReportDocument baseline, JsonReportDocument current) => ArchitectureDiffCalculator.Compare(baseline, current);
    internal static string FormatConsoleSummary(ArchitectureDiff diff) {
        if (!diff.HasChanges) return "Architecture diff: no changes detected.";
        var parts = new List<string> {
            $"+{diff.Requests.Added.Count}/-{diff.Requests.Removed.Count}/~{diff.Requests.Modified.Count} request(s)",
            $"+{diff.Handlers.Added.Count}/-{diff.Handlers.Removed.Count} handler(s)",
            $"+{diff.Validators.Added.Count}/-{diff.Validators.Removed.Count} validator(s)",
        };
        if (diff.Endpoints.HasChanges)
            parts.Add($"+{diff.Endpoints.Added.Count}/-{diff.Endpoints.Removed.Count} endpoint(s)");
        if (diff.Behaviors.HasChanges)
            parts.Add($"+{diff.Behaviors.Added.Count}/-{diff.Behaviors.Removed.Count} behavior(s)");
        if (diff.Projects.HasChanges)
            parts.Add($"+{diff.Projects.Added.Count}/-{diff.Projects.Removed.Count}/~{diff.Projects.Modified.Count} project(s)");
        if (diff.DbContexts.HasChanges)
            parts.Add($"+{diff.DbContexts.Added.Count}/-{diff.DbContexts.Removed.Count}/~{diff.DbContexts.Modified.Count} DbContext(s)");
        parts.Add($"+{diff.Checks.NewFindings.Count}/-{diff.Checks.ResolvedFindings.Count} check finding(s)");
        return "Architecture diff: " + string.Join(", ", parts) + ".";
    }
    internal static string GenerateJson(ArchitectureDiff diff, bool legacy = false) {
        ArgumentNullException.ThrowIfNull(diff);
        if (legacy) {
            var document = JsonSerializer.SerializeToNode(diff, WriteOptions)!.AsObject();
            document["schemaVersion"] = 1;
            document.Remove("endpoints");
            document["summary"]!.AsObject().Remove("endpoints");
            document["hasChanges"] = HasLegacyChanges(diff);
            return document.ToJsonString(WriteOptions) + "\n";
        }
        return JsonSerializer.Serialize(diff, WriteOptions) + "\n";
    }
    internal static string GenerateMarkdown(ArchitectureDiff diff, AnalysisResult? headResult = null, string? ciRoot = null)
        => ArchitectureDiffMarkdownRenderer.Generate(diff, headResult, ciRoot);

    private static bool HasLegacyChanges(ArchitectureDiff diff) =>
        diff.Projects.HasChanges || diff.Requests.HasChanges || diff.Handlers.HasChanges ||
        diff.Validators.HasChanges || diff.Behaviors.HasChanges || diff.DbContexts.HasChanges || diff.Checks.HasChanges;

    internal static class ArchitectureDiffCalculator {
        internal static ArchitectureDiff Compare(AnalysisResult baseline, AnalysisResult current)
            => Compare(JsonReportGenerator.CreateDocument(baseline), JsonReportGenerator.CreateDocument(current));
        internal static ArchitectureDiff Compare(JsonReportDocument baseline, JsonReportDocument current) {
            ArgumentNullException.ThrowIfNull(baseline);
            ArgumentNullException.ThrowIfNull(current);
            var baseEndpoints = EndpointDiffComparer.Collect(baseline);
            var headEndpoints = EndpointDiffComparer.Collect(current);
            var diff = new ArchitectureDiff {
                SchemaVersion = ArchitectureDiffer.CurrentSchemaVersion, ToolVersion = ToolInfo.Version,
                Scanner = current.Scanner, GeneratedAt = current.GeneratedAt, BaseRootName = baseline.RootName, HeadRootName = current.RootName,
                Watermark = current.Watermark, Summary = BuildSummary(baseline, current, baseEndpoints.Count, headEndpoints.Count),
                Projects = ProjectDiffComparer.Compare(baseline.Projects, current.Projects),
                Requests = RequestDiffComparer.Compare(baseline.Requests, current.Requests),
                Handlers = HandlerDiffComparer.Compare(baseline.Handlers, current.Handlers),
                Validators = ValidatorDiffComparer.Compare(baseline.Validators, current.Validators),
                Behaviors = BehaviorDiffComparer.Compare(baseline.Behaviors, current.Behaviors),
                DbContexts = DbContextDiffComparer.Compare(baseline.DbContexts, current.DbContexts),
                Checks = CheckDiffComparer.Compare(baseline.Checks, current.Checks),
                Endpoints = EndpointDiffComparer.Compare(baseEndpoints, headEndpoints),
            };
            diff.HasChanges = HasLegacyChanges(diff) || diff.Endpoints.HasChanges;
            return diff;
        }
        private static DiffSummary BuildSummary(JsonReportDocument baseline, JsonReportDocument current, int baseEndpoints, int headEndpoints) {
            var baseErrors = ActiveChecks(baseline).Count(IsError);
            var headErrors = ActiveChecks(current).Count(IsError);
            return new DiffSummary {
                Endpoints = new DiffMetric(baseEndpoints, headEndpoints),
                Projects = new DiffMetric(baseline.Projects.Count, current.Projects.Count),
                Requests = new DiffMetric(baseline.Requests.Count, current.Requests.Count),
                Handlers = new DiffMetric(baseline.Handlers.Count, current.Handlers.Count),
                Validators = new DiffMetric(baseline.Validators.Count, current.Validators.Count),
                Behaviors = new DiffMetric(baseline.Behaviors.Count, current.Behaviors.Count),
                DbContexts = new DiffMetric(baseline.DbContexts.Count, current.DbContexts.Count), Errors = new DiffMetric(baseErrors, headErrors),
                Warnings = new DiffMetric(ActiveChecks(baseline).Count() - baseErrors, ActiveChecks(current).Count() - headErrors),
            };
        }
        private static IEnumerable<JsonCheckFinding> ActiveChecks(JsonReportDocument document)
            => document.BaselineApplied ? document.Checks.Where(finding => !finding.Known) : document.Checks;
        private static bool IsError(JsonCheckFinding finding) => string.Equals(finding.Severity, "error", StringComparison.OrdinalIgnoreCase);
    }

    internal static class ArchitectureSnapshotLoader {
        internal static JsonReportDocument LoadSnapshot(string path, AnalysisMode analysisMode, AnalysisOptions options,
            bool analysisModeSpecified = false, string? baselinePath = null) {
            if (Directory.Exists(path)) {
                var fullDir = Path.GetFullPath(path);
                if (CsprojParser.FindProjectFiles(fullDir).Count == 0)
                    throw new DiffException($"no .csproj files found under diff directory: {path}");
                var baseSettings = ConfigurationLoader.Load(fullDir, null);
                var effectiveMode = analysisModeSpecified ? analysisMode : baseSettings.AnalysisMode ?? analysisMode;
                var baseResult = Analyzer.Analyze(path, effectiveMode, new AnalysisOptions {
                        Markers = options.Markers.Count > 0 ? options.Markers : baseSettings.Markers,
                        HandlerMarkers = options.HandlerMarkers.Count > 0 ? options.HandlerMarkers : baseSettings.HandlerMarkers,
                        GeneratedAt = options.GeneratedAt, Include = baseSettings.Include.Count > 0 ? baseSettings.Include : options.Include,
                        Exclude = baseSettings.Exclude.Count > 0 ? baseSettings.Exclude : options.Exclude,
                        LayerOverrides = baseSettings.LayerOverrides.Count > 0 ? baseSettings.LayerOverrides : options.LayerOverrides,
                        RuleSeverities = baseSettings.RuleSeverities.Count > 0 ? baseSettings.RuleSeverities : options.RuleSeverities,
                    });
                if (!string.IsNullOrWhiteSpace(baselinePath)) {
                    var baseline = BaselineStore.Read(baselinePath);
                    BaselineMatcher.Apply(baseResult, baseline, baselinePath);
                }
                return JsonReportGenerator.CreateDocument(baseResult);
            }
            if (File.Exists(path)) return JsonReportGenerator.ReadDocument(path);
            throw new DiffException($"diff path not found: {path}");
        }
    }
    private static (List<T> Added, List<T> Removed) CompareKeyDiff<T>(IReadOnlyList<T> baseItems, IReadOnlyList<T> headItems, Func<T, string> key,
        Func<IEnumerable<T>, List<T>> sort) {
        var baseKeys = baseItems.Select(key).ToHashSet(StringComparer.Ordinal);
        var headKeys = headItems.Select(key).ToHashSet(StringComparer.Ordinal);
        return (sort(headItems.Where(x => !baseKeys.Contains(key(x)))), sort(baseItems.Where(x => !headKeys.Contains(key(x)))));
    }

    internal static class BehaviorDiffComparer {
        public static BehaviorDiffSection Compare(IReadOnlyList<JsonBehavior> baseBehaviors, IReadOnlyList<JsonBehavior> headBehaviors) {
            var (added, removed) = CompareKeyDiff(baseBehaviors, headBehaviors, b => DiffKey.Combine(b.Name, b.Project),
                items => items.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList());
            return new BehaviorDiffSection { Added = added, Removed = removed };
        }
    }

    internal static class DbContextDiffComparer {
        public static DbContextDiffSection Compare(IReadOnlyList<JsonDbContext> baseContexts, IReadOnlyList<JsonDbContext> headContexts) {
            var section = new DbContextDiffSection();
            static string Key(JsonDbContext context) => !string.IsNullOrEmpty(context.FullName)
                    ? context.FullName : string.IsNullOrEmpty(context.Namespace) ? context.Name : $"{context.Namespace}.{context.Name}";
            static string DbSetKey(JsonDbSet set) => $"{set.Property} -> {set.Entity}";
            static string RelationshipKey(JsonEntityRelationship relationship) => $"{CSharpScanner.SimpleName(relationship.PrincipalEntity)} -> " +
                   $"{CSharpScanner.SimpleName(relationship.DependentEntity)} ({relationship.Kind})";
            var baseByKey = baseContexts.GroupBy(Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var headByKey = headContexts.GroupBy(Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var head in headContexts.OrderBy(Key, StringComparer.Ordinal)) {
                var key = Key(head);
                if (!baseByKey.TryGetValue(key, out var baseline)) { section.Added.Add(head); continue; }
                var addedDbSets = Difference(head.DbSets.Select(DbSetKey), baseline.DbSets.Select(DbSetKey));
                var removedDbSets = Difference(baseline.DbSets.Select(DbSetKey), head.DbSets.Select(DbSetKey));
                var addedEntities = Difference(head.Entities.Select(entity => entity.FullName), baseline.Entities.Select(entity => entity.FullName));
                var removedEntities = Difference(baseline.Entities.Select(entity => entity.FullName), head.Entities.Select(entity => entity.FullName));
                var addedRelationships = Difference(head.Relationships.Select(RelationshipKey), baseline.Relationships.Select(RelationshipKey));
                var removedRelationships = Difference(baseline.Relationships.Select(RelationshipKey), head.Relationships.Select(RelationshipKey));
                if (addedDbSets.Count == 0 && removedDbSets.Count == 0 && addedEntities.Count == 0 && removedEntities.Count == 0 &&
                    addedRelationships.Count == 0 && removedRelationships.Count == 0) { continue; }
                section.Modified.Add(new ModifiedDbContextDiff {
                    Name = head.Name, Project = head.Project, AddedDbSets = addedDbSets, RemovedDbSets = removedDbSets,
                    AddedEntities = addedEntities, RemovedEntities = removedEntities,
                    AddedRelationships = addedRelationships, RemovedRelationships = removedRelationships,
                });
            }
            foreach (var baseline in baseContexts.OrderBy(Key, StringComparer.Ordinal)) {
                if (!headByKey.ContainsKey(Key(baseline))) section.Removed.Add(baseline);
            }
            return section;
        }
        private static List<string> Difference(IEnumerable<string> left, IEnumerable<string> right) => left.Except(right, StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal).ToList();
    }

    internal static class EndpointDiffComparer {
        private static string Key(JsonEndpoint e) => DiffKey.Combine(e.Project, e.Name, e.HttpMethod, e.Route, e.TargetRequestFullName);

        // Non-mediator HTTP routes live in the system inventory, outside the CQRS endpoint list.
        internal static List<JsonEndpoint> Collect(JsonReportDocument document) {
            var endpoints = document.Endpoints?.ToList() ?? new List<JsonEndpoint>();
            if (document.SystemEntrypoints is null) return endpoints;
            var mapped = endpoints.Select(e => (e.Project, e.HttpMethod, e.Route)).ToHashSet();
            foreach (var entry in document.SystemEntrypoints) {
                if (entry.Kind != "http" || entry.ExecutionStyle != "direct" ||
                    mapped.Contains((entry.Project, entry.Method, entry.RouteOrTrigger))) continue;
                endpoints.Add(new JsonEndpoint {
                    Name = entry.Name, Project = entry.Project, HttpMethod = entry.Method,
                    Route = entry.RouteOrTrigger, Inferred = entry.Inferred, Location = entry.Location,
                });
            }
            return endpoints;
        }

        public static EndpointDiffSection Compare(IReadOnlyList<JsonEndpoint> baseEndpoints, IReadOnlyList<JsonEndpoint> headEndpoints) {
            var baseRemaining = CountKeys(baseEndpoints);
            var added = new List<JsonEndpoint>();
            foreach (var endpoint in headEndpoints) {
                var key = Key(endpoint);
                if (baseRemaining.TryGetValue(key, out var count) && count > 0) baseRemaining[key] = count - 1;
                else added.Add(endpoint);
            }
            var headRemaining = CountKeys(headEndpoints);
            var removed = new List<JsonEndpoint>();
            var unchanged = 0;
            foreach (var endpoint in baseEndpoints) {
                var key = Key(endpoint);
                if (headRemaining.TryGetValue(key, out var count) && count > 0) {
                    headRemaining[key] = count - 1;
                    unchanged++;
                } else { removed.Add(endpoint); }
            }
            return new EndpointDiffSection {
                Added = added.OrderBy(e => e.Name, StringComparer.Ordinal)
                    .ThenBy(e => e.HttpMethod, StringComparer.Ordinal).ThenBy(e => e.Route, StringComparer.Ordinal).ToList(), Removed = removed
                    .OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.HttpMethod, StringComparer.Ordinal)
                    .ThenBy(e => e.Route, StringComparer.Ordinal).ToList(), Unchanged = unchanged,
            };
        }
        private static Dictionary<string, int> CountKeys(IEnumerable<JsonEndpoint> endpoints) {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var endpoint in endpoints) {
                var key = Key(endpoint);
                counts[key] = counts.TryGetValue(key, out var count) ? count + 1 : 1;
            }
            return counts;
        }
    }

    internal static class ProjectDiffComparer {
        public static ProjectDiffSection Compare(IReadOnlyList<JsonProject> baseProjects, IReadOnlyList<JsonProject> headProjects) {
            var section = new ProjectDiffSection();
            var baseByName = baseProjects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var headByName = headProjects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var head in headProjects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) {
                if (!baseByName.TryGetValue(head.Name, out var baseline)) { section.Added.Add(head); continue; }
                var layerChanged = !string.Equals(baseline.Layer, head.Layer, StringComparison.OrdinalIgnoreCase);
                var addedReferences = Difference(head.References, baseline.References);
                var removedReferences = Difference(baseline.References, head.References);
                var addedPackages = Difference(head.Packages, baseline.Packages);
                var removedPackages = Difference(baseline.Packages, head.Packages);
                if (!layerChanged && addedReferences.Count == 0 && removedReferences.Count == 0 && addedPackages.Count == 0 &&
                    removedPackages.Count == 0) { continue; }
                section.Modified.Add(new ModifiedProjectDiff {
                    Name = head.Name, OldLayer = layerChanged ? baseline.Layer : null,
                    NewLayer = layerChanged ? head.Layer : null, AddedReferences = addedReferences,
                    RemovedReferences = removedReferences, AddedPackages = addedPackages, RemovedPackages = removedPackages,
                });
            }
            foreach (var baseline in baseProjects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) {
                if (!headByName.ContainsKey(baseline.Name)) section.Removed.Add(baseline);
            }
            return section;
        }
        private static List<string> Difference(IReadOnlyList<string> left, IReadOnlyList<string> right) => left.Except(right, StringComparer.OrdinalIgnoreCase)
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static class RequestDiffComparer {
        public static RequestDiffSection Compare(IReadOnlyList<JsonRequest> baseRequests, IReadOnlyList<JsonRequest> headRequests) {
            var section = new RequestDiffSection();
            var baseCounts = baseRequests.GroupBy(r => r.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var headCounts = headRequests.GroupBy(r => r.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            string Key(JsonRequest request) {
                var duplicateInBase = baseCounts.TryGetValue(request.FullName, out var baseCount) && baseCount > 1;
                var duplicateInHead = headCounts.TryGetValue(request.FullName, out var headCount) && headCount > 1;
                return duplicateInBase || duplicateInHead ? DiffKey.Combine(request.FullName, request.Project, request.ResponseType) : request.FullName;
            }
            var baseByKey = baseRequests.GroupBy(Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var headByKey = headRequests.GroupBy(Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            foreach (var head in headRequests.OrderBy(r => r.FullName, StringComparer.Ordinal)) {
                var key = Key(head);
                if (!baseByKey.TryGetValue(key, out var baseline)) { section.Added.Add(head); continue; }
                var kindChanged = !string.Equals(baseline.Kind, head.Kind, StringComparison.Ordinal);
                var responseChanged = !string.Equals(baseline.ResponseType ?? "", head.ResponseType ?? "", StringComparison.Ordinal);
                var projectChanged = !string.Equals(baseline.Project ?? "", head.Project ?? "", StringComparison.Ordinal);
                var addedHandlers = Difference(head.Handlers, baseline.Handlers);
                var removedHandlers = Difference(baseline.Handlers, head.Handlers);
                var addedValidators = Difference(head.Validators, baseline.Validators);
                var removedValidators = Difference(baseline.Validators, head.Validators);
                if (!kindChanged && !responseChanged && !projectChanged && addedHandlers.Count == 0 && removedHandlers.Count == 0 &&
                    addedValidators.Count == 0 && removedValidators.Count == 0) { continue; }
                section.Modified.Add(new ModifiedRequestDiff {
                    FullName = head.FullName, Name = head.Name, Project = head.Project, OldKind = kindChanged ? baseline.Kind : null,
                    NewKind = kindChanged ? head.Kind : null, OldResponseType = responseChanged ? baseline.ResponseType : null,
                    NewResponseType = responseChanged ? head.ResponseType : null, OldProject = projectChanged ? baseline.Project : null,
                    NewProject = projectChanged ? head.Project : null, AddedHandlers = addedHandlers,
                    RemovedHandlers = removedHandlers, AddedValidators = addedValidators, RemovedValidators = removedValidators, HeadSnapshot = head,
                });
            }
            foreach (var baseline in baseRequests.OrderBy(r => r.FullName, StringComparer.Ordinal)) {
                if (!headByKey.ContainsKey(Key(baseline))) section.Removed.Add(baseline);
            }
            return section;
        }
        private static List<string> Difference(IReadOnlyList<string> left, IReadOnlyList<string> right) => left.Except(right, StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal).ToList();
    }

    internal static class ValidatorDiffComparer {
        public static ValidatorDiffSection Compare(IReadOnlyList<JsonValidator> baseValidators, IReadOnlyList<JsonValidator> headValidators) {
            var (added, removed) = CompareKeyDiff(baseValidators, headValidators, v => DiffKey.Combine(v.FullName, v.TargetType),
                items => items.OrderBy(v => v.FullName, StringComparer.Ordinal).ThenBy(v => v.TargetType, StringComparer.Ordinal).ToList());
            return new ValidatorDiffSection { Added = added, Removed = removed };
        }
    }

    internal static class ArchitectureDiffMarkdownRenderer {
        internal static string Generate(ArchitectureDiff diff, AnalysisResult? headResult = null, string? ciRoot = null) {
            ArgumentNullException.ThrowIfNull(diff);
            var markdown = new StringBuilder();
            markdown.AppendLine(ArchitectureDiffer.CommentMarker);
            markdown.AppendLine("## CqrsLens Architecture Diff");
            markdown.AppendLine();
            var timestamp = DateTimeOffset.TryParse(diff.GeneratedAt, out var generatedAt) ? $"{generatedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC"
                : ReportGenerator.InlineText(diff.GeneratedAt);
            var rootComparison = string.Equals(diff.BaseRootName, diff.HeadRootName, StringComparison.Ordinal) ||
                string.IsNullOrEmpty(diff.BaseRootName) ? ReportGenerator.CodeSpan(string.IsNullOrEmpty(diff.HeadRootName) ? "." : diff.HeadRootName)
                    : $"{ReportGenerator.CodeSpan(diff.BaseRootName)} → {ReportGenerator.CodeSpan(diff.HeadRootName)}";
            markdown.AppendLine($"Compared {rootComparison} with **CqrsLens {ToolInfo.Version}** " + $"({ReportGenerator.InlineText(diff.Scanner)} scanner) on {timestamp}.");
            markdown.AppendLine();
            WriteWatermark(markdown, diff.Watermark);
            if (diff.HasChanges) {
                markdown.AppendLine(DiffHeadlineBuilder.Build(diff));
                markdown.AppendLine();
            } else { markdown.AppendLine("✅ **No architecture changes detected** between the base scan and this revision."); markdown.AppendLine(); }
            DiffSummaryTableWriter.Write(markdown, diff.Summary);
            DiffChecksSectionWriter.Write(markdown, diff, headResult, ciRoot);
            DiffCqrsSurfaceSectionWriter.Write(markdown, diff);
            if (diff.Endpoints.HasChanges) {
                markdown.AppendLine("### Endpoint changes").AppendLine();
                foreach (var (label, items) in new[] { ("Added", diff.Endpoints.Added), ("Removed", diff.Endpoints.Removed) }) {
                    foreach (var endpoint in items) {
                        var route = ReportGenerator.CodeSpan($"{endpoint.HttpMethod} {endpoint.Route}");
                        var target = ReportGenerator.CodeSpan(endpoint.TargetRequestFullName ?? endpoint.Name);
                        markdown.AppendLine($"- {label} {route} → {target}");
                    }
                }
                markdown.AppendLine();
            }
            DiffProjectsSectionWriter.Write(markdown, diff.Projects);
            DiffDbContextsSectionWriter.Write(markdown, diff.DbContexts);
            markdown.AppendLine("---");
            markdown.AppendLine($"_Diff generated by [CqrsLens](https://github.com/AbdullahHakima/cqrslens) {ToolInfo.Version}._");
            return markdown.ToString();
        }
        private static void WriteWatermark(StringBuilder markdown, string? watermark) {
            if (string.IsNullOrWhiteSpace(watermark)) return;
            markdown.AppendLine("```text");
            markdown.AppendLine(ConsoleArtwork.RenderWatermarkStamp(watermark, useColor: false));
            markdown.AppendLine("```");
            markdown.AppendLine();
        }
    }

    internal static class DiffChecksSectionWriter {
        public static void Write(StringBuilder markdown, ArchitectureDiff diff, AnalysisResult? headResult, string? ciRoot) {
            markdown.AppendLine("### Architecture Checks");
            markdown.AppendLine();
            if (!diff.Checks.HasChanges) {
                if (diff.Summary.Errors.Head == 0 && diff.Summary.Warnings.Head == 0) markdown.AppendLine("All checks passed (no new or resolved findings).");
                else
                    markdown.AppendLine($"No change in architecture check findings " + $"({diff.Summary.Errors.Head} error(s), {diff.Summary.Warnings.Head} warning(s)).");
                markdown.AppendLine();
                return;
            }
            var newErrors = diff.Checks.NewFindings.Count(finding => string.Equals(finding.Severity, "error", StringComparison.OrdinalIgnoreCase));
            var newWarnings = diff.Checks.NewFindings.Count - newErrors;
            markdown.AppendLine($"**{newErrors}** new error(s), **{newWarnings}** new warning(s), " + $"**{diff.Checks.ResolvedFindings.Count}** resolved finding(s).");
            markdown.AppendLine();
            if (diff.Checks.NewFindings.Count > 0) {
                WriteFindingsTable(markdown, $"New findings ({diff.Checks.NewFindings.Count})", diff.Checks.NewFindings, headResult, ciRoot, isResolved: false);
            }
            if (diff.Checks.ResolvedFindings.Count > 0) {
                WriteFindingsTable(markdown, $"Resolved findings ({diff.Checks.ResolvedFindings.Count})", diff.Checks.ResolvedFindings,
                    headResult: null, ciRoot: null, isResolved: true);
            }
        }
        private static void WriteFindingsTable(StringBuilder markdown, string title, IReadOnlyList<JsonCheckFinding> findings,
            AnalysisResult? headResult, string? ciRoot, bool isResolved) {
            markdown.AppendLine($"#### {title}");
            markdown.AppendLine();
            markdown.AppendLine("| Status | Rule | Finding | Location |");
            markdown.AppendLine("| --- | --- | --- | --- |");
            foreach (var finding in findings) {
                var status = isResolved ? "✅ resolved" : string.Equals(finding.Severity, "error", StringComparison.OrdinalIgnoreCase) ? "❌ error"
                        : "⚠️ warning";
                var location = DiffLocationFormatter.Format(finding.Location, headResult, ciRoot);
                markdown.AppendLine($"| {status} | {ReportGenerator.TableCell(finding.Code)} | " + $"{ReportGenerator.TableCell(finding.Message)} | {location} |");
            }
            markdown.AppendLine();
        }
    }

    internal static class DiffCqrsMermaidWriter {
        public static string? Build(RequestDiffSection requests) {
            var totalChanged = requests.Added.Count + requests.Modified.Count + requests.Removed.Count;
            if (totalChanged == 0 || totalChanged > DiagramBuilder.MaxRequestsPerCqrsDiagram) return null;
            var diagram = new StringBuilder();
            diagram.AppendLine("flowchart LR");
            diagram.AppendLine("    accTitle: CQRS diff map");
            diagram.AppendLine($"    accDescr: {requests.Added.Count} added, {requests.Modified.Count} modified, " + $"{requests.Removed.Count} removed request(s).");
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var idByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            string Allocate(string key, string prefix, string name) {
                if (idByKey.TryGetValue(key, out var existing)) return existing;
                var baseId = prefix + "_" + DiagramBuilder.MermaidId(name);
                var id = baseId;
                var suffix = 2;
                while (!usedIds.Add(id))
                    id = $"{baseId}_{suffix++}";
                idByKey[key] = id;
                return id;
            }
            var items = new List<(JsonRequest Request, string StatusClass, string Prefix)>();
            foreach (var request in requests.Added) items.Add((request, "clsAdded", "+ "));
            foreach (var modified in requests.Modified) items.Add((modified.HeadSnapshot, "clsModified", "~ "));
            foreach (var request in requests.Removed) items.Add((request, "clsRemoved", "- "));
            foreach (var (request, statusClass, prefix) in items) {
                var requestId = Allocate("req:" + request.FullName + ":" + statusClass, "req", request.Name);
                var label = DiagramBuilder.MermaidLabel(prefix + request.Name);
                diagram.AppendLine($"    {requestId}[\"{label}\"]:::{statusClass}");
                foreach (var handler in request.Handlers.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal)) {
                    var handlerName = CSharpScanner.SimpleName(handler);
                    var handlerId = Allocate("hdl:" + handler, "hdl", handlerName);
                    diagram.AppendLine($"    {handlerId}([\"{DiagramBuilder.MermaidLabel(handlerName)}\"]):::clsHandler");
                    diagram.AppendLine($"    {requestId} --> {handlerId}");
                }
                foreach (var validator in request.Validators.Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal)) {
                    var validatorName = CSharpScanner.SimpleName(validator);
                    var validatorId = Allocate("val:" + validator, "val", validatorName);
                    diagram.AppendLine($"    {validatorId}[\"{DiagramBuilder.MermaidLabel(validatorName)}\"]:::clsValidator");
                    diagram.AppendLine($"    {validatorId} -.->|validates| {requestId}");
                }
            }
            diagram.AppendLine("    classDef clsAdded fill:#ecfdf5,stroke:#059669,stroke-width:2px,color:#064e3b");
            diagram.AppendLine("    classDef clsModified fill:#eff6ff,stroke:#d97706,stroke-width:2px,color:#1e3a8a");
            diagram.AppendLine("    classDef clsRemoved fill:#fef2f2,stroke:#dc2626,stroke-width:2px,stroke-dasharray:4 3,color:#7f1d1d");
            diagram.AppendLine("    classDef clsHandler fill:#f8fafc,stroke:#475569,stroke-width:1.5px,color:#1e293b");
            diagram.AppendLine("    classDef clsValidator fill:#fff7ed,stroke:#c2410c,stroke-width:1.5px,color:#431407");
            return diagram.ToString().TrimEnd();
        }
    }

    internal static class DiffCqrsSurfaceSectionWriter {
        public static void Write(StringBuilder markdown, ArchitectureDiff diff) {
            if (!diff.Requests.HasChanges && !diff.Handlers.HasChanges && !diff.Validators.HasChanges && !diff.Behaviors.HasChanges) return;
            markdown.AppendLine("### CQRS Surface Changes");
            markdown.AppendLine();
            var deltaDiagram = DiffCqrsMermaidWriter.Build(diff.Requests);
            if (deltaDiagram is not null && DiagramBuilder.IsWithinMermaidLimits(deltaDiagram)) {
                markdown.AppendLine("**Delta legend:** green = added request · amber = modified request · dashed red/gray = removed request.");
                markdown.AppendLine();
                markdown.AppendLine("```mermaid");
                markdown.AppendLine(deltaDiagram);
                markdown.AppendLine("```");
                markdown.AppendLine();
            }
            WriteAddedRequests(markdown, diff.Requests.Added);
            WriteModifiedRequests(markdown, diff.Requests.Modified);
            WriteRemovedRequests(markdown, diff.Requests.Removed);
            WriteBehaviorChanges(markdown, diff.Behaviors);
        }
        private static void WriteAddedRequests(StringBuilder markdown, IReadOnlyList<JsonRequest> added) {
            if (added.Count == 0) return;
            markdown.AppendLine($"#### Added requests ({added.Count})");
            markdown.AppendLine();
            markdown.AppendLine("| Request | Type | Response | Handler | Validators | Project |");
            markdown.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var request in added) {
                var handlers = request.Handlers.Count > 0 ? string.Join(", ", request.Handlers.Select(CSharpScanner.SimpleName)) : "—";
                var validators = request.Validators.Count > 0 ? string.Join(", ", request.Validators.Select(CSharpScanner.SimpleName)) : "—";
                markdown.AppendLine($"| + {ReportGenerator.TableCell(request.Name)} | {ReportGenerator.TableCell(request.Kind)} | " +
                    $"{ReportGenerator.TableCell(request.ResponseType ?? "—")} | {ReportGenerator.TableCell(handlers)} | " +
                    $"{ReportGenerator.TableCell(validators)} | {ReportGenerator.TableCell(request.Project ?? "—")} |");
            }
            markdown.AppendLine();
        }
        private static void WriteModifiedRequests(StringBuilder markdown, IReadOnlyList<ModifiedRequestDiff> modified) {
            if (modified.Count == 0) return;
            markdown.AppendLine($"#### Modified requests ({modified.Count})");
            markdown.AppendLine();
            markdown.AppendLine("| Request | Project | Changes |");
            markdown.AppendLine("| --- | --- | --- |");
            foreach (var request in modified) {
                var changes = DiffRequestChangeFormatter.Format(request);
                markdown.AppendLine($"| ~ {ReportGenerator.TableCell(request.Name)} | " +
                    $"{ReportGenerator.TableCell(request.Project ?? "—")} | " + $"{ReportGenerator.TableCell(changes)} |");
            }
            markdown.AppendLine();
        }
        private static void WriteRemovedRequests(StringBuilder markdown, IReadOnlyList<JsonRequest> removed) {
            if (removed.Count == 0) return;
            markdown.AppendLine($"#### Removed requests ({removed.Count})");
            markdown.AppendLine();
            markdown.AppendLine("| Request | Type | Response | Project |");
            markdown.AppendLine("| --- | --- | --- | --- |");
            foreach (var request in removed) {
                markdown.AppendLine($"| - {ReportGenerator.TableCell(request.Name)} | {ReportGenerator.TableCell(request.Kind)} | " +
                    $"{ReportGenerator.TableCell(request.ResponseType ?? "—")} | {ReportGenerator.TableCell(request.Project ?? "—")} |");
            }
            markdown.AppendLine();
        }
        private static void WriteBehaviorChanges(StringBuilder markdown, BehaviorDiffSection behaviors) {
            if (!behaviors.HasChanges) return;
            markdown.AppendLine("#### Pipeline behaviors");
            markdown.AppendLine();
            foreach (var behavior in behaviors.Added) {
                markdown.AppendLine($"- ➕ Added {ReportGenerator.CodeSpan(behavior.Name)}" + FormatProject(behavior.Project));
            }
            foreach (var behavior in behaviors.Removed) {
                markdown.AppendLine($"- ➖ Removed {ReportGenerator.CodeSpan(behavior.Name)}" + FormatProject(behavior.Project));
            }
            markdown.AppendLine();
        }
        private static string FormatProject(string? project) => project is null ? "" : $" ({ReportGenerator.InlineText(project)})";
    }

    internal static class DiffDbContextsSectionWriter {
        public static void Write(StringBuilder markdown, DbContextDiffSection dbContexts) {
            if (!dbContexts.HasChanges) return;
            markdown.AppendLine("### Data Access Changes (DbContexts)");
            markdown.AppendLine();
            foreach (var context in dbContexts.Added) {
                var sets = context.DbSets.Count > 0 ? string.Join(", ", context.DbSets.Select(set => $"{set.Property} → {set.Entity}")) : "no DbSets";
                markdown.AppendLine($"- ➕ Added DbContext **{ReportGenerator.InlineText(context.Name)}** " +
                    $"({ReportGenerator.InlineText(context.Project ?? "—")}): {ReportGenerator.InlineText(sets)}");
            }
            foreach (var context in dbContexts.Removed) {
                markdown.AppendLine($"- ➖ Removed DbContext **{ReportGenerator.InlineText(context.Name)}** " + $"({ReportGenerator.InlineText(context.Project ?? "—")})");
            }
            foreach (var context in dbContexts.Modified) {
                var parts = new List<string>();
                if (context.AddedDbSets.Count > 0)
                    parts.Add($"+DbSets: {string.Join(", ", context.AddedDbSets)}");
                if (context.RemovedDbSets.Count > 0)
                    parts.Add($"-DbSets: {string.Join(", ", context.RemovedDbSets)}");
                if (context.AddedEntities.Count > 0)
                    parts.Add($"+Entities: {string.Join(", ", context.AddedEntities.Select(CSharpScanner.SimpleName))}");
                if (context.RemovedEntities.Count > 0)
                    parts.Add($"-Entities: {string.Join(", ", context.RemovedEntities.Select(CSharpScanner.SimpleName))}");
                if (context.AddedRelationships.Count > 0)
                    parts.Add($"+Relationships: {string.Join(", ", context.AddedRelationships)}");
                if (context.RemovedRelationships.Count > 0)
                    parts.Add($"-Relationships: {string.Join(", ", context.RemovedRelationships)}");
                markdown.AppendLine($"- 🔄 Modified DbContext **{ReportGenerator.InlineText(context.Name)}**: " + $"{ReportGenerator.InlineText(string.Join("; ", parts))}");
            }
            markdown.AppendLine();
        }
    }

    internal static class DiffHeadlineBuilder {
        public static string Build(ArchitectureDiff diff) {
            var items = new List<string>();
            if (diff.Requests.HasChanges)
                items.Add($"+{diff.Requests.Added.Count}/-{diff.Requests.Removed.Count}/~{diff.Requests.Modified.Count} request(s)");
            if (diff.Handlers.HasChanges)
                items.Add($"+{diff.Handlers.Added.Count}/-{diff.Handlers.Removed.Count} handler(s)");
            if (diff.Validators.HasChanges)
                items.Add($"+{diff.Validators.Added.Count}/-{diff.Validators.Removed.Count} validator(s)");
            if (diff.Behaviors.HasChanges)
                items.Add($"+{diff.Behaviors.Added.Count}/-{diff.Behaviors.Removed.Count} behavior(s)");
            if (diff.Endpoints.HasChanges)
                items.Add($"+{diff.Endpoints.Added.Count}/-{diff.Endpoints.Removed.Count} endpoint(s)");
            if (diff.Projects.HasChanges)
                items.Add($"+{diff.Projects.Added.Count}/-{diff.Projects.Removed.Count}/~{diff.Projects.Modified.Count} project(s)");
            if (diff.DbContexts.HasChanges)
                items.Add($"+{diff.DbContexts.Added.Count}/-{diff.DbContexts.Removed.Count}/~{diff.DbContexts.Modified.Count} DbContext(s)");
            if (diff.Checks.HasChanges)
                items.Add($"+{diff.Checks.NewFindings.Count} new / -{diff.Checks.ResolvedFindings.Count} resolved check finding(s)");
            return $"🔄 **Changes detected:** {string.Join(", ", items)}.";
        }
    }

    internal static class DiffLocationFormatter {
        public static string Format(JsonLocation? location, AnalysisResult? headResult, string? ciRoot) {
            if (location is null || string.IsNullOrEmpty(location.File)) return "—";
            var file = headResult is not null ? CiPath.Relative(headResult, location.File, ciRoot) : location.File.Replace('\\', '/');
            return ReportGenerator.TableCell($"{file}:{location.Line}:{location.Column}");
        }
    }

    internal static class DiffProjectsSectionWriter {
        public static void Write(StringBuilder markdown, ProjectDiffSection projects) {
            if (!projects.HasChanges) return;
            markdown.AppendLine("### Project & Layer Changes");
            markdown.AppendLine();
            foreach (var line in Lines(projects)) markdown.AppendLine(line);
            markdown.AppendLine();
        }
        internal static IEnumerable<string> Lines(ProjectDiffSection projects) {
            foreach (var project in projects.Added) {
                var references = project.References.Count > 0 ? $" → references: {string.Join(", ", project.References)}" : "";
                yield return $"- ➕ Added project **{ReportGenerator.InlineText(project.Name)}** " +
                    $"(`{ReportGenerator.InlineText(project.Layer)}`){ReportGenerator.InlineText(references)}";
            }
            foreach (var project in projects.Removed) {
                yield return $"- ➖ Removed project **{ReportGenerator.InlineText(project.Name)}** " + $"(`{ReportGenerator.InlineText(project.Layer)}`)";
            }
            foreach (var project in projects.Modified) {
                var parts = new List<string>();
                if (project.OldLayer is not null && project.NewLayer is not null)
                    parts.Add($"layer `{project.OldLayer}` → `{project.NewLayer}`");
                if (project.AddedReferences.Count > 0)
                    parts.Add($"+refs: {string.Join(", ", project.AddedReferences)}");
                if (project.RemovedReferences.Count > 0)
                    parts.Add($"-refs: {string.Join(", ", project.RemovedReferences)}");
                if (project.AddedPackages.Count > 0)
                    parts.Add($"+packages: {string.Join(", ", project.AddedPackages)}");
                if (project.RemovedPackages.Count > 0)
                    parts.Add($"-packages: {string.Join(", ", project.RemovedPackages)}");
                yield return $"- 🔄 Modified project **{ReportGenerator.InlineText(project.Name)}**: " + ReportGenerator.InlineText(string.Join("; ", parts));
            }
        }
    }

    internal static class DiffRequestChangeFormatter {
        public static string Format(ModifiedRequestDiff modified) {
            var parts = new List<string>();
            if (modified.OldKind is not null && modified.NewKind is not null)
                parts.Add($"Kind: {modified.OldKind} → {modified.NewKind}");
            if (modified.OldResponseType != modified.NewResponseType)
                parts.Add($"Response: {modified.OldResponseType ?? "—"} → {modified.NewResponseType ?? "—"}");
            if (modified.OldProject != modified.NewProject)
                parts.Add($"Project: {modified.OldProject ?? "—"} → {modified.NewProject ?? "—"}");
            if (modified.AddedHandlers.Count > 0)
                parts.Add($"+Handler: {string.Join(", ", modified.AddedHandlers.Select(CSharpScanner.SimpleName))}");
            if (modified.RemovedHandlers.Count > 0)
                parts.Add($"-Handler: {string.Join(", ", modified.RemovedHandlers.Select(CSharpScanner.SimpleName))}");
            if (modified.AddedValidators.Count > 0)
                parts.Add($"+Validator: {string.Join(", ", modified.AddedValidators.Select(CSharpScanner.SimpleName))}");
            if (modified.RemovedValidators.Count > 0)
                parts.Add($"-Validator: {string.Join(", ", modified.RemovedValidators.Select(CSharpScanner.SimpleName))}");
            return string.Join("; ", parts);
        }
    }

    internal static class DiffSummaryTableWriter {
        public static void Write(StringBuilder markdown, DiffSummary summary) {
            markdown.AppendLine("| Metric | Base | Head | Delta |");
            markdown.AppendLine("| --- | ---: | ---: | ---: |");
            AppendMetricRow(markdown, "Projects", summary.Projects);
            AppendMetricRow(markdown, "Requests (commands + queries)", summary.Requests);
            AppendMetricRow(markdown, "Handlers", summary.Handlers);
            AppendMetricRow(markdown, "Validators", summary.Validators);
            AppendMetricRow(markdown, "Pipeline behaviors", summary.Behaviors);
            AppendMetricRow(markdown, "Endpoints", summary.Endpoints);
            AppendMetricRow(markdown, "DbContexts", summary.DbContexts);
            AppendMetricRow(markdown, "Check errors", summary.Errors);
            AppendMetricRow(markdown, "Check warnings", summary.Warnings);
            markdown.AppendLine();
        }
        private static void AppendMetricRow(StringBuilder markdown, string label, DiffMetric metric) {
            var deltaText = metric.Delta switch {
                > 0 => $"+{metric.Delta}", < 0 => metric.Delta.ToString(), _ => "0",
            };
            markdown.AppendLine($"| {label} | {metric.Base} | {metric.Head} | {deltaText} |");
        }
    }
}
