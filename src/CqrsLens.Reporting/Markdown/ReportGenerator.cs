using System.Text;

namespace CqrsLens;

/// <summary>Public entry point for the Markdown architecture report.</summary>
public static class ReportGenerator {
    /// <summary>Makes a Mermaid-safe node id from an arbitrary name.</summary>
    public static string MermaidId(string? name) => DiagramBuilder.MermaidId(name);

    /// <summary>Collapses user-derived text that must stay on one report line.</summary>
    internal static string InlineText(string? value) => MarkdownEscaping.InlineText(value);

    /// <summary>Escapes text that Markdown must not interpret as HTML.</summary>
    internal static string MarkdownText(string? value) => MarkdownEscaping.MarkdownText(value);

    /// <summary>Escapes a value used in a Markdown table cell.</summary>
    internal static string TableCell(string? value) => MarkdownEscaping.TableCell(value);

    /// <summary>Renders a Markdown code span, widening the fence when needed.</summary>
    internal static string CodeSpan(string? value) => MarkdownEscaping.CodeSpan(value);
    public static string Generate(AnalysisResult result) => MarkdownReportWriter.Generate(result);

    /// <summary>Generates the Markdown report with the requested CQRS map split mode (<see cref="CqrsMapSplitMode.Count"/> is the default and unchanged).</summary>
    public static string Generate(AnalysisResult result, CqrsMapSplitMode cqrsMapSplit) => MarkdownReportWriter.Generate(result, cqrsMapSplit);

    /// <summary>
    /// Generates the Markdown report in the requested <paramref name="viewMode"/>
    /// (<see cref="ReportViewMode.Full"/> or concise <see cref="ReportViewMode.Overview"/>),
    /// optionally focusing on a service (<paramref name="focusService"/>) and/or excluding
    /// test projects (<paramref name="excludeTests"/>).
    /// </summary>
    public static string Generate(AnalysisResult result, CqrsMapSplitMode cqrsMapSplit = CqrsMapSplitMode.Count, ReportViewMode viewMode = ReportViewMode.Full,
        string? focusService = null, bool excludeTests = false) => MarkdownReportWriter.Generate(result, cqrsMapSplit, viewMode, focusService, excludeTests);
    internal static void AppendDiagnosticsMarkdown(StringBuilder md,
        IReadOnlyList<AnalysisDiagnostic> diagnostics) => MarkdownDiagnosticsWriter.AppendDiagnosticsMarkdown(md, diagnostics);
    internal static void AppendChecksMarkdown(StringBuilder md, IReadOnlyList<CheckFinding> checks, bool baselineApplied = false)
        => MarkdownChecksWriter.AppendChecksMarkdown(md, checks, baselineApplied);

    /// <summary>The one-line timing footer used at the end of every report.</summary>
    public static string TimingFooter(AnalysisResult result) => MarkdownReportWriter.TimingFooter(result);

    internal static class MarkdownBehaviorWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            md.AppendLine("## Pipeline Behaviors");
            md.AppendLine();
            if (result.Behaviors.Count == 0) { md.AppendLine("_No IPipelineBehavior implementations found._"); md.AppendLine(); return; }
            md.AppendLine($"_{BehaviorOrdering.RegisteredOrderNote}_");
            md.AppendLine();
            var chain = DiagramBuilder.BehaviorChain(result);
            if (chain is not null) { MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, chain, "behavior chain"); md.AppendLine(); }
            var registered = BehaviorOrdering.Registered(result.Behaviors);
            if (registered.Count > 0) {
                md.AppendLine("### Registered order");
                md.AppendLine();
                foreach (var group in registered) {
                    md.AppendLine($"#### {CodeSpan(group.Site)}");
                    md.AppendLine();
                    md.AppendLine("| # | Behavior | Project | Source |");
                    md.AppendLine("| --- | --- | --- | --- |");
                    foreach (var b in group.Behaviors) {
                        var loc = b.Location is null ? "—" : CodeSpan(b.Location.ToString());
                        md.AppendLine($"| {b.RegistrationOrder} | {TableCell(b.Name)} | " + $"{TableCell(b.ProjectName ?? "—")} | {loc} |");
                    }
                    md.AppendLine();
                }
            }
            var unregistered = BehaviorOrdering.Unregistered(result.Behaviors);
            if (unregistered.Count > 0) {
                md.AppendLine($"### {BehaviorOrdering.UnregisteredHeading}");
                md.AppendLine();
                md.AppendLine("| Behavior | Project | Source |");
                md.AppendLine("| --- | --- | --- |");
                foreach (var b in unregistered) {
                    var loc = b.Location is null ? "—" : CodeSpan(b.Location.ToString());
                    md.AppendLine($"| {TableCell(b.Name)} | {TableCell(b.ProjectName ?? "—")} | {loc} |");
                }
                md.AppendLine();
            }
        }
    }

    internal static class MarkdownChecksWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            md.AppendLine("## Architecture Checks");
            md.AppendLine();
            AppendChecksMarkdown(md, result.Checks, result.BaselineApplied, result);
            md.AppendLine();
        }
        internal static void WriteSummary(StringBuilder md, AnalysisResult result) {
            md.AppendLine("## Architecture Checks");
            md.AppendLine();
            if (result.Checks.Count == 0) { md.AppendLine("All checks passed."); md.AppendLine(); return; }
            var newChecks = result.BaselineApplied ? result.Checks.Where(c => !c.IsKnown).ToList() : result.Checks;
            var knownCount = result.BaselineApplied ? result.Checks.Count(c => c.IsKnown) : 0;
            var errors = newChecks.Count(c => c.Severity == CheckSeverity.Error);
            var warnings = newChecks.Count - errors;
            md.AppendLine(result.BaselineApplied ? $"{errors} new error(s), {warnings} new warning(s); {knownCount} known finding(s) from the baseline."
                : $"{errors} error(s), {warnings} warning(s).");
            ProjectCycleGroupWriter.Write(md, result);
            if (newChecks.Count > 0) {
                var metrics = FindingsClustering.Analyze(newChecks, result);
                md.AppendLine();
                md.AppendLine($"**Findings summary:** {metrics.Total} finding(s) — " + $"{metrics.Errors} error(s), {metrics.Warnings} warning(s) across " +
                              $"{metrics.ByModule.Count} module(s) and {metrics.Clusters.Count} cluster(s).");
                md.AppendLine();
                AppendRuleAndModuleTables(md, metrics);
            }
            md.AppendLine();
        }
        internal static void AppendChecksMarkdown(StringBuilder md, IReadOnlyList<CheckFinding> checks, bool baselineApplied = false,
            AnalysisResult? result = null) {
            if (checks.Count == 0) { md.AppendLine("All checks passed."); return; }
            var newChecks = baselineApplied ? checks.Where(c => !c.IsKnown).ToList() : checks.ToList();
            var knownChecks = baselineApplied ? checks.Where(c => c.IsKnown).ToList() : new List<CheckFinding>();
            var newErrors = newChecks.Count(c => c.Severity == CheckSeverity.Error);
            var newWarnings = newChecks.Count - newErrors;
            if (baselineApplied) {
                md.AppendLine($"{newErrors} new error(s), {newWarnings} new warning(s); " + $"{knownChecks.Count} known finding(s) from the baseline:");
            } else {
                var errors = newChecks.Count(c => c.Severity == CheckSeverity.Error);
                var warnings = newChecks.Count - errors;
                md.AppendLine($"{errors} error(s), {warnings} warning(s):");
            }
            md.AppendLine();
            if (baselineApplied && newChecks.Count == 0) { md.AppendLine("No new findings."); md.AppendLine(); }
            if (result is not null) ProjectCycleGroupWriter.Write(md, result);
            foreach (var group in GroupChecks(newChecks)) AppendCheckGroupMarkdown(md, group, known: false);
            if (knownChecks.Count > 0) {
                md.AppendLine();
                md.AppendLine("Known (from baseline):");
                md.AppendLine();
                foreach (var group in GroupChecks(knownChecks)) AppendCheckGroupMarkdown(md, group, known: true);
            }
            if (result is not null && newChecks.Count > 0) AppendFindingsMetrics(md, FindingsClustering.Analyze(newChecks, result));
        }
        internal static void AppendFindingsMetrics(StringBuilder md, FindingsClustering.FindingsMetrics metrics) {
            md.AppendLine();
            md.AppendLine($"**Findings summary:** {metrics.Total} finding(s) — " + $"{metrics.Errors} error(s), {metrics.Warnings} warning(s) across " +
                          $"{metrics.ByModule.Count} module(s) and {metrics.Clusters.Count} cluster(s).");
            md.AppendLine();
            AppendRuleAndModuleTables(md, metrics);
            md.AppendLine("### Findings by module and feature");
            md.AppendLine();
            md.AppendLine("_Each row is one module (project) and feature cluster; every finding is counted exactly " +
                          "once. Findings whose target has no resolvable feature appear under `(unassigned)`._");
            md.AppendLine();
            md.AppendLine("| Module | Feature | Rules | Errors | Warnings | Total |");
            md.AppendLine("| --- | --- | --- | ---: | ---: | ---: |");
            foreach (var cluster in metrics.Clusters) {
                var rules = cluster.Rules.Count == 0 ? "—" : string.Join(", ", cluster.Rules.Select(r => $"{r.Code} {r.Total}"));
                md.AppendLine($"| {TableCell(cluster.Module)} | " + $"{TableCell(cluster.Feature)} | " +
                              $"{TableCell(rules)} | " + $"{cluster.Errors} | {cluster.Warnings} | {cluster.Total} |");
            }
        }
        private static void AppendRuleAndModuleTables(StringBuilder md, FindingsClustering.FindingsMetrics metrics) {
            static void WriteTable<T>(StringBuilder sb, string heading, string col, IEnumerable<T> rows,
                Func<T, (string Key, int Errors, int Warnings, int Total)> sel) {
                sb.AppendLine($"### {heading}").AppendLine();
                sb.AppendLine($"| {col} | Errors | Warnings | Total |").AppendLine("| --- | ---: | ---: | ---: |");
                foreach (var row in rows) {
                    var (k, e, w, t) = sel(row);
                    sb.AppendLine($"| {TableCell(k)} | {e} | {w} | {t} |");
                }
                sb.AppendLine();
            }
            WriteTable(md, "Findings by rule", "Rule", metrics.ByRule, r => (r.Code, r.Errors, r.Warnings, r.Total));
            WriteTable(md, "Findings by module", "Module", metrics.ByModule, m => (m.Module, m.Errors, m.Warnings, m.Total));
        }

        internal sealed record CheckFindingGroup(string Code, CheckSeverity HighestSeverity, int TotalCount,
            IReadOnlyList<(string Note, int RepeatCount)> SharedNotes, IReadOnlyList<(CheckFinding Finding, string DisplayMessage, int RepeatCount)> Items);
        internal static IReadOnlyList<CheckFindingGroup> GroupChecks(IReadOnlyList<CheckFinding> checks) {
            if (checks.Count == 0) return Array.Empty<CheckFindingGroup>();
            var groups = new List<CheckFindingGroup>();
            var orderedGroups = checks.GroupBy(c => c.Code, StringComparer.Ordinal)
                .OrderBy(g => g.Min(c => SeverityRank(c.Severity))).ThenByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal);
            foreach (var group in orderedGroups) {
                var list = group.ToList();
                var highestSeverity = list.OrderBy(c => SeverityRank(c.Severity)).First().Severity;
                var trailingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var trailingOrder = new List<string>();
                foreach (var c in list) {
                    if (TrySplitTrailingSentence(c.Message, out _, out var trailing)) {
                        if (!trailingCounts.TryGetValue(trailing, out var count)) {
                            trailingOrder.Add(trailing);
                            trailingCounts[trailing] = 1;
                        } else
                            trailingCounts[trailing] = count + 1;
                    }
                }
                var sharedTrailing = new HashSet<string>(trailingOrder.Where(t => trailingCounts[t] >= 2), StringComparer.Ordinal);
                var sharedNotes = trailingOrder.Where(sharedTrailing.Contains).Select(t => (Note: t, RepeatCount: trailingCounts[t])).ToList();
                var trimmed = list.Select(c => {
                        if (TrySplitTrailingSentence(c.Message, out var prefix, out var trailing) && sharedTrailing.Contains(trailing))
                            return (Finding: c, DisplayMessage: prefix);
                        return (Finding: c, DisplayMessage: c.Message);
                    }).ToList();
                var items = trimmed.GroupBy(x => (x.Finding.Severity, x.Finding.Code, x.DisplayMessage, LocationKey: x.Finding.Location is null ? ""
                                : $"{x.Finding.Location.File}:{x.Finding.Location.Line}:{x.Finding.Location.Column}"), x => x).Select(g => {
                        var first = g.First();
                        return (first.Finding, first.DisplayMessage, RepeatCount: g.Count());
                    }).ToList();
                groups.Add(new CheckFindingGroup(group.Key, highestSeverity, list.Count, sharedNotes, items));
            }
            return groups;
        }
        private static bool TrySplitTrailingSentence(string message, out string prefix, out string trailing) {
            var idx = message.LastIndexOf(". ", StringComparison.Ordinal);
            if (idx > 0 && idx + 2 < message.Length) { prefix = message[..(idx + 1)]; trailing = message[(idx + 2)..]; return true; }
            prefix = message;
            trailing = "";
            return false;
        }
        private static int SeverityRank(CheckSeverity severity) => severity switch { CheckSeverity.Error => 0, CheckSeverity.Warning => 1, _ => 2, };
        private static void AppendCheckGroupMarkdown(StringBuilder md, CheckFindingGroup group, bool known) {
            var headerIcon = known ? "ℹ️" : group.HighestSeverity == CheckSeverity.Error ? "❌" : "⚠️";
            md.AppendLine($"### {headerIcon} {InlineText(group.Code)} ({group.TotalCount})");
            md.AppendLine();
            foreach (var (note, count) in group.SharedNotes)
                md.AppendLine($"- ℹ️ _{InlineText(note)} (×{count})_");
            foreach (var (check, displayMessage, repeatCount) in group.Items) AppendCheckMarkdown(md, check, displayMessage, repeatCount, known);
            md.AppendLine();
        }
        private static void AppendCheckMarkdown(StringBuilder md, CheckFinding check, string displayMessage, int repeatCount, bool known) {
            var badge = known ? "ℹ️ Known" : check.Severity == CheckSeverity.Error ? "❌ Error" : "⚠️ Warning";
            var repeat = repeatCount > 1 ? $" (×{repeatCount})" : "";
            var locality = check.Location is null ? "" : $" {CodeSpan($"{check.Location.File}:{check.Location.Line}:{check.Location.Column}")}";
            md.AppendLine($"- {badge} **{InlineText(check.Code)}** — {InlineText(displayMessage)}{repeat}{locality}");
        }
    }

    internal static class MarkdownConfigurationWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var view = ConfigurationView.Build(result);
            md.AppendLine("## Configuration & Conventions");
            md.AppendLine();
            md.AppendLine("_The settings this scan ran under (declared) and what it found under them (actual). " +
                          "Declared values are the resolved configuration; actual values are the scan outcome._");
            md.AppendLine();
            md.AppendLine("### Declared");
            md.AppendLine();
            md.AppendLine("| Setting | Value |");
            md.AppendLine("| --- | --- |");
            foreach (var row in view.Declared)
                md.AppendLine($"| {TableCell(row.Label)} | {TableCell(row.Value)} |");
            md.AppendLine();
            md.AppendLine("### Actual");
            md.AppendLine();
            md.AppendLine("| Fact | Value |");
            md.AppendLine("| --- | --- |");
            md.AppendLine($"| Layer-model status | {TableCell(view.LayerStatus)} |");
            md.AppendLine($"| Layer checks | {TableCell(view.LayerChecks)} |");
            md.AppendLine($"| Requests discovered | {view.RequestsDiscovered} |");
            md.AppendLine($"| Conventions detected | {TableCell(view.Conventions)} |");
            md.AppendLine();
        }
    }

    internal static class MarkdownCqrsWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) => Write(md, result, CqrsMapSplitMode.Count);
        internal static void Write(StringBuilder md, AnalysisResult result, CqrsMapSplitMode cqrsMapSplit) {
            md.AppendLine("## CQRS Map");
            md.AppendLine();
            var cqrsSections = DiagramBuilder.CqrsMapSections(result, cqrsMapSplit);
            if (cqrsSections.Count == 0) {
                md.AppendLine("_No MediatR requests found._");
            } else {
                md.AppendLine(CqrsLegend(result));
                md.AppendLine();
                md.AppendLine(GroupingNote(cqrsMapSplit));
                md.AppendLine();
                if (cqrsSections.Count > 1) {
                    var projectCount = result.Requests.Select(r => string.IsNullOrEmpty(r.ProjectName) ? "(unassigned)" : r.ProjectName)
                        .Distinct(StringComparer.Ordinal).Count();
                    var projectText = projectCount == 1 ? "1 project" : $"{projectCount} projects";
                    md.AppendLine($"_{result.Requests.Count} requests across {projectText}. " + SplitNote(cqrsMapSplit) + "_");
                    md.AppendLine();
                }
                foreach (var section in cqrsSections) {
                    if (cqrsSections.Count > 1) {
                        md.AppendLine($"### {MarkdownText(section.Heading)}");
                        md.AppendLine();
                    }
                    if (!DiagramBuilder.IsWithinMermaidLimits(section.Source)) {
                        md.AppendLine($"_Diagram omitted: {section.Requests.Count} requests exceed the CqrsLens " +
                                      "safety limit (45,000 characters / 400 edges). The Requests table below " + "lists every request._");
                    } else {
                        MarkdownDiagramWriter.AppendMermaid(md, section.Source);
                        md.AppendLine();
                        md.AppendLine($"_{MarkdownText(section.Caption)}_");
                    }
                    md.AppendLine();
                }
            }
            md.AppendLine();
        }
        internal static void WriteRequestsTable(StringBuilder md, AnalysisResult result) {
            var callersByRequest = result.DispatchCallSites.Where(s => s.TargetKind == DispatchTargetKind.Request &&
                            !s.IsTestProject && !string.IsNullOrEmpty(s.SenderFullName)).GroupBy(s => s.TargetFullName, StringComparer.Ordinal).ToDictionary(
                    g => g.Key, g => g.Select(s => MermaidDiagramText.ShortTypeName(s.SenderFullName))
                          .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            md.AppendLine("## Requests");
            md.AppendLine();
            md.AppendLine("| Request | Type | Response | Handler | Validators | Dispatched by | Project |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var r in result.Requests) {
                callersByRequest.TryGetValue(r.FullName, out var callers);
                var dispatchedBy = callers is { Count: > 0 } ? string.Join(", ", callers) : "—";
                md.AppendLine($"| {TableCell(r.Name)} | {TableCell(r.Kind)} | {TableCell(r.ResponseType ?? "—")} | " +
                              $"{TableCell(r.Handlers.Count > 0 ? string.Join(", ", r.Handlers.Select(MermaidDiagramText.ShortTypeName)) : "—")} | " +
                              $"{TableCell(r.Validators.Count > 0 ? string.Join(", ", r.Validators.Select(MermaidDiagramText.ShortTypeName)) : "—")} | " +
                              $"{TableCell(dispatchedBy)} | " + $"{TableCell(r.ProjectName ?? "—")} |");
            }
        }
        private static string GroupingNote(CqrsMapSplitMode split) => split == CqrsMapSplitMode.Feature
                ? "_Requests are grouped by feature. Handler and validator nodes are shown " + "where linked and may be declared in a different project._"
                : "_Requests are grouped by declaring project. Handler and validator nodes are shown " + "where linked and may be declared in a different project._";
        private static string SplitNote(CqrsMapSplitMode split) => split switch {
            CqrsMapSplitMode.Feature => "Diagrams are split by feature; every request appears exactly once.",
            CqrsMapSplitMode.Unsplit => "Diagrams are grouped by project and only split further when a map exceeds GitHub's " +
                "rendering limits; every request appears exactly once.", _ =>
                "Diagrams are split by project and balanced so each stays within GitHub's " + "rendering limits; every request appears exactly once.",
        };
        private static string CqrsLegend(AnalysisResult result) {
            var text = "**Legend:** blue = command · teal = query · violet = other request · " + "gray stadium = handler · amber = validator.";
            if (result.Checks.Any(c => c.Code == ArchitectureChecker.MissingHandlerCode)) text += " Red dashed request = `MissingHandler` finding.";
            if (result.Checks.Any(c => c.Code == ArchitectureChecker.CommandWithoutValidatorCode))
                text += " Amber dashed request = `CommandWithoutValidator` finding.";
            return text;
        }
    }

    internal static class MarkdownDataModelWriter {
        internal static void Write(StringBuilder md, DataModelView.Summary view) {
            md.AppendLine("### Data model — all DbContexts");
            md.AppendLine();
            md.AppendLine("_Every DbContext in the solution with its entities and relationships in one place; " +
                          "each context's entity set matches its ER diagram below. Contexts with no entities " + "discovered are listed explicitly and never dropped._");
            md.AppendLine();
            md.AppendLine($"**{view.ContextCount} DbContext(s):** {view.ContextsWithEntities} with entities, " +
                          $"{view.ContextsWithoutEntities} with none · {view.EntityCount} entities · " + $"{view.RelationshipCount} relationships.");
            md.AppendLine();
            md.AppendLine("| DbContext | Project | Entities | DbSets | Relationships |");
            md.AppendLine("| --- | --- | ---: | ---: | ---: |");
            foreach (var context in view.Contexts)
                md.AppendLine($"| {TableCell(context.DisplayName)} | " + $"{TableCell(context.Project ?? "—")} | " +
                              $"{context.EntityCount} | {context.DbSets.Count} | {context.RelationshipCount} |");
            md.AppendLine();
            var withoutEntities = view.Contexts.Where(c => c.EntityCount == 0).ToList();
            if (withoutEntities.Count > 0) {
                md.AppendLine($"#### DbContexts with no entities discovered ({withoutEntities.Count})");
                md.AppendLine();
                md.AppendLine("| DbContext | Project |");
                md.AppendLine("| --- | --- |");
                foreach (var context in withoutEntities)
                    md.AppendLine($"| {TableCell(context.DisplayName)} | " + $"{TableCell(context.Project ?? "—")} |");
                md.AppendLine();
            }
            foreach (var context in view.Contexts.Where(c => c.EntityCount > 0)) {
                md.AppendLine($"#### {MarkdownText(context.DisplayName)} — " + $"{context.EntityCount} entities, {context.RelationshipCount} relationships");
                md.AppendLine();
                md.AppendLine("| Entity | Key | Mapped DbSet | Mapping |");
                md.AppendLine("| --- | --- | --- | --- |");
                foreach (var entity in context.Entities)
                    md.AppendLine($"| {TableCell(DataModelView.EntityLabel(context, entity))} | " + $"{TableCell(DataModelView.KeyLabel(entity))} | " +
                                  $"{TableCell(DataModelView.DbSetLabel(context, entity))} | {TableCell(DataModelView.MappingLabel(context, entity))} |");
                if (context.Relationships.Count > 0) {
                    md.AppendLine();
                    md.AppendLine("| Principal | Dependent | Navigation | FK | Kind |");
                    md.AppendLine("| --- | --- | --- | --- | --- |");
                    foreach (var relationship in context.Relationships)
                        md.AppendLine($"| {TableCell(relationship.PrincipalEntity)} | " + $"{TableCell(relationship.DependentEntity)} | " +
                                      $"{TableCell(DataModelView.NavigationLabel(relationship))} | " + $"{TableCell(relationship.ForeignKey ?? "—")} | " +
                                      $"{TableCell(DataModelView.KindLabel(relationship.Kind))} |");
                }
                md.AppendLine();
            }
        }
    }

    internal static class MarkdownDbContextWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            md.AppendLine("## Data Access (DbContexts)");
            md.AppendLine();
            if (result.DbContexts.Count == 0) {
                md.AppendLine("_No DbContext classes found._");
            } else {
                var orderedContexts = result.DbContexts.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.Namespace, StringComparer.Ordinal).ToList();
                var contextNameCounts = orderedContexts.GroupBy(c => c.Name, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                md.AppendLine("| DbContext | Project | DbSets (property → entity) |");
                md.AppendLine("| --- | --- | --- |");
                foreach (var ctx in orderedContexts) {
                    var sets = ctx.DbSets.Count > 0 ? string.Join(", ", ctx.DbSets.Select(s => $"{s.Property} → {s.Entity}")) : "—";
                    md.AppendLine($"| {TableCell(ctx.Name)} | {TableCell(ctx.ProjectName ?? "—")} | {TableCell(sets)} |");
                }
                md.AppendLine();
                MarkdownDataModelWriter.Write(md, DataModelView.Build(result));
                foreach (var ctx in orderedContexts) {
                    var erDiagram = DiagramBuilder.ErDiagram(ctx);
                    if (erDiagram is null) continue;
                    var title = contextNameCounts[ctx.Name] > 1 && !string.IsNullOrEmpty(ctx.Namespace) ? $"{ctx.Namespace}.{ctx.Name}" : ctx.Name;
                    md.AppendLine();
                    md.AppendLine($"### {MarkdownText(title)} ER Diagram");
                    md.AppendLine();
                    MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, erDiagram, $"{InlineText(title)} ER diagram");
                }
            }
            md.AppendLine();
        }
    }

    internal static class MarkdownDiagnosticsWriter {
        internal static void WriteScanDiagnostics(StringBuilder md, AnalysisResult result) {
            if (result.SkippedFiles.Count == 0) return;
            md.AppendLine("## Scan Diagnostics");
            md.AppendLine();
            md.AppendLine($"{result.FileCount} of {result.DiscoveredFileCount} source files scanned. " + $"{result.SkippedFiles.Count} skipped:");
            md.AppendLine();
            foreach (var file in result.SkippedFiles)
                md.AppendLine($"- {CodeSpan(file)}");
            md.AppendLine();
        }
        internal static void WriteAnalysisDiagnostics(StringBuilder md, AnalysisResult result) {
            md.AppendLine("## Analysis Diagnostics");
            md.AppendLine();
            AppendDiagnosticsMarkdown(md, result.Diagnostics);
            md.AppendLine();
        }
        internal static void AppendDiagnosticsMarkdown(StringBuilder md, IReadOnlyList<AnalysisDiagnostic> diagnostics) {
            if (diagnostics.Count == 0) { md.AppendLine("No analysis diagnostics."); return; }
            var errors = diagnostics.Count(d => d.Severity == AnalysisDiagnosticSeverity.Error);
            var warnings = diagnostics.Count(d => d.Severity == AnalysisDiagnosticSeverity.Warning);
            var info = diagnostics.Count - errors - warnings;
            md.AppendLine($"{errors} error(s), {warnings} warning(s), {info} info item(s):");
            md.AppendLine();
            foreach (var diagnostic in diagnostics) {
                var badge = diagnostic.Severity switch {
                    AnalysisDiagnosticSeverity.Error => "❌ Error", AnalysisDiagnosticSeverity.Warning => "⚠️ Warning", _ => "ℹ️ Info",
                };
                var locality = diagnostic.Location is null ? ""
                    : $" {CodeSpan($"{diagnostic.Location.File}:{diagnostic.Location.Line}:{diagnostic.Location.Column}")}";
                var project = string.IsNullOrEmpty(diagnostic.ProjectName) ? "" : $" ({InlineText(diagnostic.ProjectName)})";
                md.AppendLine($"- {badge} **{InlineText(diagnostic.Code)}** — {InlineText(diagnostic.Message)}{locality}{project}");
            }
        }
    }

    internal static class MarkdownDiagramWriter {
        internal static void WriteProjectGraph(StringBuilder md, AnalysisResult result, bool excludeTests = false, string? focusService = null) {
            md.AppendLine("## Project Dependency Graph");
            md.AppendLine();
            var projectGraph = excludeTests || !string.IsNullOrWhiteSpace(focusService) ? DiagramBuilder.ProjectGraph(result, excludeTests, focusService)
                : DiagramBuilder.ProjectGraph(result);
            if (projectGraph is null) {
                md.AppendLine("_No projects found._");
            } else {
                AppendDiagramOrLimitNote(md, projectGraph, "project graph");
                md.AppendLine();
                if (result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) {
                    md.AppendLine("_Project references are drawn only when the target name resolves to a single " +
                                  "project; ambiguous duplicate names are reported under Architecture Checks._");
                    md.AppendLine();
                }
                md.AppendLine(LayerLegend(result));
            }
            md.AppendLine();
        }
        internal static void WriteLayers(StringBuilder md, AnalysisResult result, bool excludeTests = false, string? focusService = null) {
            md.AppendLine("## Layers");
            md.AppendLine();
            var layerGraph = excludeTests || !string.IsNullOrWhiteSpace(focusService) ? DiagramBuilder.LayerGraph(result, excludeTests, focusService)
                : DiagramBuilder.LayerGraph(result);
            if (layerGraph is null) {
                md.AppendLine("_No projects found._");
            } else {
                AppendDiagramOrLimitNote(md, layerGraph, "layer graph");
                md.AppendLine();
                md.AppendLine("_Dashed boundaries group projects into layers. Projects are grouped by Clean " +
                              "Architecture naming convention (Domain / Application / Infrastructure / Api / " +
                              "Web / UI); projects matching no convention are grouped by their top-level folder._");
            }
            md.AppendLine();
        }
        internal static void WriteFlow(StringBuilder md, AnalysisResult result) {
            var sections = DiagramBuilder.FlowDiagramSections(result);
            if (sections.Count == 0) return;
            md.AppendLine("## Flow");
            md.AppendLine();
            var totalEdges = sections.Sum(s => s.Edges.Count + s.ResolvedEdges.Count);
            var edgeText = totalEdges == 1 ? "1 resolved flow edge" : $"{totalEdges} resolved flow edges";
            var sectionText = sections.Count == 1 ? "1 diagram" : $"{sections.Count} feature/project diagrams";
            var unresolvedNote = result.UnresolvedDispatches.Count > 0
                ? $" {result.UnresolvedDispatches.Count} unresolved dispatch call(s) are not drawn as edges." : "";
            var dbContextNote = result.ResolvedEdges.Count > 0 ? "DbContext nodes appear when a handler references a discovered DbContext type directly, " +
                  "or through an injected interface resolved through DI"
                : "DbContext nodes appear only when a handler directly references a discovered DbContext type";
            md.AppendLine($"_{edgeText} across {sectionText} " +
                $"(endpoint → request → handler and onward; {dbContextNote}; " + $"every flow edge appears in exactly one diagram).{unresolvedNote}_");
            md.AppendLine();
            var legend = "**Legend:** blue stadium = endpoint · blue = request · gray = handler · " + "fuchsia = notification · green = DbContext";
            if (result.ResolvedEdges.Count > 0) legend += " · dotted = DI-resolved";
            md.AppendLine(legend + ".");
            md.AppendLine();
            foreach (var section in sections) {
                if (sections.Count > 1 || section.Label is not null) {
                    md.AppendLine($"### {MarkdownText(section.Heading)}");
                    md.AppendLine();
                }
                if (!DiagramBuilder.IsWithinMermaidLimits(section.Source)) {
                    md.AppendLine($"_Diagram omitted: {section.Edges.Count} edges exceed the CqrsLens " + "safety limit (45,000 characters / 400 edges)._");
                } else {
                    AppendMermaid(md, section.Source);
                    md.AppendLine();
                    md.AppendLine($"_{MarkdownText(section.Caption)}_");
                }
                md.AppendLine();
            }
        }
        internal static void AppendMermaid(StringBuilder md, string source) { md.AppendLine("```mermaid"); md.AppendLine(source); md.AppendLine("```"); }
        internal static void AppendDiagramOrLimitNote(StringBuilder md, string source, string label) {
            if (!DiagramBuilder.IsWithinMermaidLimits(source)) {
                md.AppendLine($"_Diagram omitted: the {label} exceeds the CqrsLens safety limit " + "(45,000 characters / 400 edges)._");
                return;
            }
            AppendMermaid(md, source);
        }
        private static string LayerLegend(AnalysisResult result) {
            var text = "**Layer colors:** green = Domain · blue = Application · amber = Infrastructure · " + "purple = Api/Web/UI · gray = Tests/other.";
            if (result.Checks.Any(c => c.Code is ArchitectureChecker.LayerViolationCode or ArchitectureChecker.ApplicationLayerViolationCode))
                text += " Red dashed edges mark `LayerViolation` findings.";
            return text;
        }
    }

    internal static class MarkdownDirectFlowWriter {
        internal static void Write(StringBuilder md, AnalysisResult result, string? focusService = null, bool excludeTests = false) {
            var sections = DirectFlowDiagramBuilder.Build(result, focusService, excludeTests);
            if (sections.Count == 0) return;
            md.AppendLine("## Direct Flows");
            md.AppendLine();
            md.AppendLine("_Non-CQRS execution paths (HTTP Direct, gRPC, Background Workers, and Event Consumers) " +
                          "traced from entrypoints through injected services to DbContexts and published integration events._");
            md.AppendLine();
            md.AppendLine("**Legend:** blue stadium = HTTP/UI entrypoint · indigo stadium = gRPC · amber stadium = Worker · " +
                          "purple stadium = Event consumer · gray = Service · green = DbContext · gold dashed = Published event.");
            md.AppendLine();
            foreach (var section in sections) {
                if (sections.Count > 1 || !string.IsNullOrWhiteSpace(section.ProjectName)) {
                    md.AppendLine($"### {MarkdownText(section.Heading)}");
                    md.AppendLine();
                }
                MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, section.Source, "direct flow");
                md.AppendLine();
                md.AppendLine($"_{MarkdownText(section.Caption)}_");
                md.AppendLine();
            }
        }
    }

    internal static class MarkdownDirectSequenceWriter {
        internal static void Write(StringBuilder md, AnalysisResult result, string? focusService = null,
            bool excludeTests = false, string heading = "Operation Sequences") {
            var sequences = DirectSequenceBuilder.Build(result, focusService, excludeTests);
            if (sequences.Count == 0) return;
            md.AppendLine($"## {MarkdownText(heading)}");
            md.AppendLine();
            md.AppendLine("_Sequence diagrams for non-CQRS operations (direct HTTP endpoints, gRPC RPCs, workers, and event consumers) " +
                          "built strictly from traced service, DbContext, and integration-event dependencies._");
            md.AppendLine();
            foreach (var seq in sequences) {
                md.AppendLine($"### {MarkdownText(seq.OperationName)}");
                md.AppendLine();
                MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, seq.Source, "operation sequence");
                md.AppendLine();
                md.AppendLine($"_{MarkdownText(seq.Caption)}_");
                md.AppendLine();
            }
        }
    }

    internal static class MarkdownEndpointWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var view = EndpointCatalogView.Build(result);
            md.AppendLine("## API Endpoints");
            md.AppendLine();
            md.AppendLine("_The HTTP surface and the request each endpoint dispatches to. `inferred` marks a " +
                          "route or verb guessed from naming rather than read from source; an `unresolved` " + "target has no matching request in the model._");
            md.AppendLine();
            if (view.EndpointCount == 0) { md.AppendLine("_No endpoints discovered._"); md.AppendLine(); return; }
            var inferred = view.InferredCount > 0 ? $" ({view.InferredCount} inferred)" : "";
            md.AppendLine($"**{view.EndpointCount} endpoint(s)**{inferred} across {view.ProjectCount} project(s).");
            md.AppendLine();
            md.AppendLine("| Method | Route | Endpoint | Project | Target request | Handler | Inferred |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | :---: |");
            foreach (var row in view.Rows) {
                md.AppendLine($"| {TableCell(row.Method)} | {TableCell(row.Route)} | " + $"{TableCell(row.Endpoint)} | {TableCell(row.Project)} | " +
                              $"{TableCell(row.Target)} | {TableCell(row.Handler)} | " + $"{(row.Inferred ? "yes" : "—")} |");
            }
            md.AppendLine();
        }
    }

    internal static class MarkdownEscaping {
        internal static string InlineText(string? value) => (value ?? "").Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
        internal static string MarkdownText(string? value) => InlineText(value)
                .Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
        internal static string TableCell(string? value) => MarkdownText(value).Replace("|", "\\|", StringComparison.Ordinal);
        internal static string CodeSpan(string? value) {
            var text = InlineText(value);
            var fence = text.Contains('`') ? "``" : "`";
            return $"{fence}{text}{fence}";
        }
    }

    internal static class MarkdownNotificationWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            if (result.Notifications.Count == 0 && result.NotificationHandlers.Count == 0) return;
            md.AppendLine("## Domain Events & Notifications");
            md.AppendLine();
            var notificationMap = DiagramBuilder.NotificationMap(result);
            if (notificationMap is not null) {
                md.AppendLine(NotificationLegend());
                md.AppendLine();
                MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, notificationMap, "notification map");
                md.AppendLine();
                var omission = NotificationDiagramBuilder.ComputeOmission(result);
                if (omission.HasOmission) {
                    md.AppendLine($"_{omission.Omitted} notifications with no publisher or handler are omitted from " +
                                  $"this diagram; all {omission.Total} are listed in the table below._");
                    md.AppendLine();
                }
            }
            if (result.Notifications.Count > 0) {
                var allHandlers = result.Notifications.SelectMany(n => n.Handlers).Distinct(StringComparer.Ordinal).ToList();
                md.AppendLine("### Notifications");
                md.AppendLine();
                md.AppendLine("| Notification | Marker | Handlers | Project | Source |");
                md.AppendLine("| --- | --- | --- | --- | --- |");
                foreach (var n in result.Notifications) {
                    var handlers = n.Handlers.Count > 0 ? string.Join(", ", n.Handlers
                            .Select(h => MermaidDiagramText.ShortTypeName(h, allHandlers)).OrderBy(h => h, StringComparer.Ordinal)) : "—";
                    var source = n.Location is null ? "—" : CodeSpan(n.Location.ToString());
                    md.AppendLine($"| {TableCell(n.Name)} | {TableCell(n.ViaMarker ?? "INotification")} | " +
                        $"{TableCell(handlers)} | " + $"{TableCell(n.ProjectName ?? "—")} | {source} |");
                }
            }
            md.AppendLine();
        }
        private static string NotificationLegend()
            => "**Legend:** fuchsia = notification · amber dashed = orphan notification (`OrphanNotification` finding) · " +
               "gray stadium = handler · indigo parallelogram = publisher.";
    }

    internal static class MarkdownOverviewWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var rootName = new DirectoryInfo(result.RootPath).Name;
            md.AppendLine("# Architecture Report");
            md.AppendLine();
            md.AppendLine($"Generated by **CqrsLens {ToolInfo.Version}** on " +
                $"{result.GeneratedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC · " + $"{InlineText(result.ScannerName)} scanner · Source: {CodeSpan(rootName)}" +
                (result.Conventions.Count > 0 ? $" · Conventions: {InlineText(string.Join(", ", result.Conventions))}" : ""));
            md.AppendLine();
            if (!string.IsNullOrWhiteSpace(result.Watermark)) {
                md.AppendLine("```text");
                md.AppendLine(ConsoleArtwork.RenderWatermarkStamp(result.Watermark, useColor: false));
                md.AppendLine("```");
                md.AppendLine();
            }
            var isZeroCqrsSystem = result.Requests.Count == 0 && result.Handlers.Count == 0 &&
                                   result.Behaviors.Count == 0 && result.SystemEntrypoints.Count > 0;
            md.AppendLine("## Overview");
            md.AppendLine();
            md.AppendLine("| Metric | Count |");
            md.AppendLine("| --- | ---: |");
            md.AppendLine($"| Projects | {result.Projects.Count} |");
            if (result.ArchitectureStyles.Count > 0)
                md.AppendLine($"| Architecture styles | {TableCell(string.Join(", ", result.ArchitectureStyles))} |");
            foreach (var solution in result.SolutionStyles)
                md.AppendLine($"| Solution `{TableCell(solution.Path)}` | {TableCell($"{solution.Projects.Count} project(s), {solution.HostCount} service(s): {string.Join(", ", solution.Styles)}")} |");
            var hasNonEfStores = result.DataStores.Count > result.DbContexts.Count ||
                result.DataStores.Any(d => d.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6);
            if (isZeroCqrsSystem) {
                md.AppendLine($"| System entrypoints | {result.SystemEntrypoints.Count} |");
                md.AppendLine($"| Integration flows | {result.IntegrationFlows.Count} |");
                if (result.Validators.Count > 0)
                    md.AppendLine($"| Validators | {result.Validators.Count} |");
                if (result.DbContexts.Count == 0 && result.DataStores.Count > 0) {
                    md.AppendLine($"| Data stores | {result.DataStores.Count} |");
                } else {
                    md.AppendLine($"| DbContexts | {result.DbContexts.Count} |");
                    if (hasNonEfStores)
                        md.AppendLine($"| Data stores | {result.DataStores.Count} |");
                }
            } else {
                md.AppendLine($"| Requests (commands + queries) | {result.Requests.Count} |");
                md.AppendLine($"| Handlers | {result.Handlers.Count} |");
                md.AppendLine($"| Validators | {result.Validators.Count} |");
                md.AppendLine($"| Pipeline behaviors | {result.Behaviors.Count} |");
                md.AppendLine($"| DbContexts | {result.DbContexts.Count} |");
                if (hasNonEfStores)
                    md.AppendLine($"| Data stores | {result.DataStores.Count} |");
            }
            if (result.Notifications.Count > 0 || result.NotificationHandlers.Count > 0) {
                md.AppendLine($"| Notifications (domain events) | {result.Notifications.Count} |");
                md.AppendLine($"| Notification handlers | {result.NotificationHandlers.Count} |");
            }
            if (!isZeroCqrsSystem && (result.SystemEntrypoints.Count > 0 || result.IntegrationFlows.Count > 0)) {
                md.AppendLine($"| System entrypoints | {result.SystemEntrypoints.Count} |");
                md.AppendLine($"| Integration flows | {result.IntegrationFlows.Count} |");
            }
            var checkErrors = result.Checks.Count(c => !c.IsKnown && c.Severity == CheckSeverity.Error);
            var checkWarnings = result.Checks.Count(c => !c.IsKnown && c.Severity == CheckSeverity.Warning);
            md.AppendLine($"| Architecture checks | {checkErrors} error(s), {checkWarnings} warning(s) |");
            md.AppendLine();
            WorkspaceTopologyRenderer.AppendMarkdown(md, result);
        }
    }

    internal static class MarkdownReportWriter {
        internal static string Generate(AnalysisResult result)
            => Generate(result, CqrsMapSplitMode.Count, ReportViewMode.Full, focusService: null, excludeTests: false);
        internal static string Generate(AnalysisResult result, CqrsMapSplitMode cqrsMapSplit)
            => Generate(result, cqrsMapSplit, ReportViewMode.Full, focusService: null, excludeTests: false);
        internal static string Generate(AnalysisResult result, CqrsMapSplitMode cqrsMapSplit, ReportViewMode viewMode,
            string? focusService, bool excludeTests) {
            ArgumentNullException.ThrowIfNull(result);
            var md = new StringBuilder();
            var isZeroCqrsSystem = result.Requests.Count == 0 && result.Handlers.Count == 0 &&
                                   result.Behaviors.Count == 0 && result.SystemEntrypoints.Count > 0;
            if (viewMode == ReportViewMode.Overview) {
                MarkdownOverviewWriter.Write(md, result);
                SystemOverviewMarkdownWriter.Write(md, result, focusService, excludeTests);
                if (isZeroCqrsSystem) {
                    MarkdownDirectFlowWriter.Write(md, result, focusService, excludeTests);
                    MarkdownDirectSequenceWriter.Write(md, result, focusService, excludeTests, "Operation Sequences");
                }
                MarkdownChecksWriter.WriteSummary(md, result);
                WriteFooter(md, result);
                return md.ToString();
            }
            MarkdownOverviewWriter.Write(md, result);
            MarkdownConfigurationWriter.Write(md, result);
            SystemOverviewMarkdownWriter.Write(md, result, focusService, excludeTests);
            MarkdownDiagramWriter.WriteProjectGraph(md, result, excludeTests, focusService);
            MarkdownDiagramWriter.WriteLayers(md, result, excludeTests, focusService);
            if (isZeroCqrsSystem) {
                MarkdownDirectFlowWriter.Write(md, result, focusService, excludeTests);
                MarkdownDirectSequenceWriter.Write(md, result, focusService, excludeTests, "Operation Sequences");
                MarkdownComponentMetricsWriter.Write(md, result);
            } else {
                MarkdownCqrsWriter.Write(md, result, cqrsMapSplit);
                MarkdownValidationCoverageWriter.Write(md, result);
                MarkdownFailurePathsWriter.Write(md, result);
                MarkdownHandlerMetricsWriter.Write(md, result);
                MarkdownComponentMetricsWriter.Write(md, result);
                MarkdownDiagramWriter.WriteFlow(md, result);
                MarkdownDirectFlowWriter.Write(md, result, focusService, excludeTests);
                MarkdownSequenceWriter.Write(md, result);
                MarkdownDirectSequenceWriter.Write(md, result, focusService, excludeTests, "Direct Operation Sequences");
                MarkdownEndpointWriter.Write(md, result);
                MarkdownCqrsWriter.WriteRequestsTable(md, result);
            }
            MarkdownNotificationWriter.Write(md, result);
            if (!isZeroCqrsSystem) MarkdownBehaviorWriter.Write(md, result);
            MarkdownDbContextWriter.Write(md, result);
            MarkdownDiagnosticsWriter.WriteScanDiagnostics(md, result);
            MarkdownDiagnosticsWriter.WriteAnalysisDiagnostics(md, result);
            MarkdownChecksWriter.Write(md, result);
            WriteFooter(md, result);
            return md.ToString();
        }
        private static void WriteFooter(StringBuilder md, AnalysisResult result) {
            md.AppendLine("---");
            md.AppendLine($"_{TimingFooter(result)}_");
            md.AppendLine("_Report generated by [CqrsLens](https://github.com/AbdullahHakima/cqrslens) — static analysis only; the target solution was not built._");
        }
        internal static string TimingFooter(AnalysisResult result) {
            if (result.SkippedFiles.Count > 0) {
                return $"Generated by CqrsLens {ToolInfo.Version} in {result.ElapsedMilliseconds} ms — " +
                       $"{result.FileCount} of {result.DiscoveredFileCount} files scanned; " + $"{result.SkippedFiles.Count} skipped.";
            }
            return $"Generated by CqrsLens {ToolInfo.Version} in {result.ElapsedMilliseconds} ms — " + $"{result.FileCount} files scanned.";
        }
    }

    internal static class MarkdownSequenceWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var sequences = RequestSequenceBuilder.Build(result);
            if (sequences.Count == 0) return;
            md.AppendLine("## Request sequences");
            md.AppendLine();
            md.AppendLine("_One sequence diagram per request with a resolved handler, built only from data " +
                          "the scan model holds. Participants: endpoint → mediator → pipeline behaviors " +
                          "(registered order) → handler → DbContext → published notifications. A DbContext " +
                          "participant appears only when the model holds a handler → DbContext edge; behavior " + "order is registered order, not execution order._");
            md.AppendLine();
            foreach (var sequence in sequences) {
                md.AppendLine($"### {MarkdownText(sequence.RequestName)}");
                md.AppendLine();
                MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, sequence.Source, "request sequence");
                md.AppendLine();
                md.AppendLine($"_{MarkdownText(sequence.Caption)}_");
                md.AppendLine();
            }
        }
    }

    internal static class MarkdownValidationCoverageWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var view = ValidationCoverageView.Build(result);
            md.AppendLine("## Validation Coverage");
            md.AppendLine();
            md.AppendLine("_The share of requests with a linked validator (the model's request→validator linkage). " +
                          "A request with no linked validator is also reported individually by the " + "command-without-validator check._");
            md.AppendLine();
            md.AppendLine("| Project | Requests | With linked validator | Coverage | Validators |");
            md.AppendLine("| --- | ---: | ---: | ---: | ---: |");
            foreach (var row in view.Projects) {
                md.AppendLine($"| {TableCell(row.Project)} | {row.Requests} | {row.Covered} | " +
                              $"{TableCell(ValidationCoverageView.CoverageText(row))} | {row.Validators} |");
            }
            var solution = view.Solution;
            md.AppendLine($"| **{TableCell(solution.Project)}** | **{solution.Requests}** | " +
                          $"**{solution.Covered}** | **{TableCell(ValidationCoverageView.CoverageText(solution))}** | " + $"**{solution.Validators}** |");
            md.AppendLine();
        }
    }

    internal static class MarkdownFailurePathsWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var requests = FailurePathText.RequestsWithFailures(result).ToList();
            if (requests.Count == 0) return;
            md.AppendLine("## Failure Paths");
            md.AppendLine();
            md.AppendLine("_How each slice can fail and the HTTP status the caller sees. Statuses come from mappings found in source " +
                          "(mapped), library defaults when no mapping exists (convention), or ASP.NET Core's 500 for an exception nothing maps (unhandled)._");
            md.AppendLine();
            md.AppendLine("| Slice | Failure | Raised by | HTTP | Where |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var request in requests)
                foreach (var path in request.FailurePaths)
                    md.AppendLine($"| {TableCell(request.Name)} | `{TableCell(path.Failure)}` | {TableCell(FailurePathText.Origin(path))} | " +
                                  $"{TableCell(FailurePathText.Status(path))} | {TableCell(path.Location?.ToString() ?? "")} |");
            md.AppendLine();
        }
    }

    internal static class MarkdownHandlerMetricsWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var rows = HandlerMetricsView.Rows(result);
            if (rows.Count == 0) return;
            md.AppendLine("## Handler Metrics");
            md.AppendLine();
            var limits = HandlerMetricsView.DescribeThresholds(result.MetricThresholds);
            md.AppendLine($"_Measured from syntax, no build. Complexity is the highest McCabe count of any member. " +
                          (limits is null ? "No limits are configured (`metrics` in .cqrslens.json)." : $"Limits: {MarkdownText(limits)}.") +
                          (rows.Count > HandlerMetricsView.MaxRows ? $" The {HandlerMetricsView.MaxRows} most complex of {rows.Count} handlers are shown." : "") + "_");
            md.AppendLine();
            md.AppendLine("| Handler | Lines | Ctor deps | Fan-out | Complexity | Over limit | Where |");
            md.AppendLine("| --- | ---: | ---: | ---: | ---: | --- | --- |");
            foreach (var row in rows.Take(HandlerMetricsView.MaxRows)) {
                var m = row.Metrics;
                md.AppendLine($"| {TableCell(row.Name)} | {m.Lines} | {m.ConstructorDependencies} | {TableCell(HandlerMetricsView.FanOut(m))} | {TableCell(HandlerMetricsView.Complexity(m))} | " +
                              $"{(row.Breaches.Count == 0 ? "" : "⚠ " + TableCell(string.Join(", ", row.Breaches)))} | {TableCell(row.Location?.ToString() ?? "")} |");
            }
            md.AppendLine();
        }
    }

    internal static class MarkdownComponentMetricsWriter {
        internal static void Write(StringBuilder md, AnalysisResult result) {
            var rows = ComponentMetricsView.Rows(result);
            if (rows.Count == 0) return;
            md.AppendLine("## Component Metrics");
            md.AppendLine();
            var limits = ComponentMetricsView.DescribeThresholds(result.MetricThresholds);
            md.AppendLine($"_Services, entities and aggregate roots, endpoint classes and controllers, and DbContexts, measured like handlers. " +
                          (limits is null ? "No limits are configured (`metrics.components` in .cqrslens.json)." : $"Limits: {MarkdownText(limits)}.") +
                          (rows.Count > ComponentMetricsView.MaxRows ? $" The {ComponentMetricsView.MaxRows} most complex of {rows.Count} types are shown." : "") + "_");
            md.AppendLine();
            md.AppendLine("| Type | Kind | Lines | Ctor deps | Fan-out | Complexity | Over limit | Where |");
            md.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | --- | --- |");
            foreach (var row in rows.Take(ComponentMetricsView.MaxRows)) {
                var m = row.Component.Metrics;
                md.AppendLine($"| {TableCell(row.Component.Name)} | {TableCell(row.KindLabel)} | {m.Lines} | {m.ConstructorDependencies} | " +
                              $"{TableCell(HandlerMetricsView.FanOut(m))} | {TableCell(HandlerMetricsView.Complexity(m))} | " +
                              $"{(row.Breaches.Count == 0 ? "" : "⚠ " + TableCell(string.Join(", ", row.Breaches)))} | {TableCell(row.Component.Location?.ToString() ?? "")} |");
            }
            md.AppendLine();
        }
    }

    internal static class SystemOverviewMarkdownWriter {
        internal static void Write(StringBuilder md, AnalysisResult result, string? focusService = null, bool excludeTests = false) {
            if (!SystemViewFilter.HasVisibleSystemOverview(result, focusService, excludeTests)) return;
            md.AppendLine("## System at a Glance");
            md.AppendLine();
            var filterNote = SystemViewFilter.DescribeFilters(result, excludeTests, focusService);
            if (filterNote is not null) {
                md.AppendLine($"_Filtered view: {MarkdownText(filterNote)}._");
                md.AppendLine();
            }
            var profiles = SystemViewFilter.VisibleProfiles(result, focusService, includeTests: false);
            WriteServicesTable(md, result, profiles);
            var landscape = DiagramBuilder.SystemLandscape(result, focusService);
            if (landscape is not null) {
                md.AppendLine("### System Landscape");
                md.AppendLine();
                MarkdownDiagramWriter.AppendDiagramOrLimitNote(md, landscape, "system landscape");
                md.AppendLine();
                md.AppendLine("**Legend:** purple = UI · blue = API · amber = Worker · violet = Orchestrator · " +
                              "green = Data store · gold stadium = Message broker · red = Focused service.");
                md.AppendLine();
            }
            var flows = SystemViewFilter.VisibleFlows(result, focusService, excludeTests);
            if (flows.Count > 0) WriteIntegrationFlows(md, flows);
            var dataStores = SystemViewFilter.VisibleNonEfDataStores(result, focusService, excludeTests);
            if (dataStores.Count > 0) WriteDataStores(md, dataStores);
            var entrypoints = SystemViewFilter.VisibleEntrypoints(result, focusService, excludeTests);
            if (entrypoints.Count > 0) WriteEntrypointsCatalog(md, entrypoints);
        }
        private static void WriteServicesTable(StringBuilder md, AnalysisResult result, IReadOnlyList<ServiceProfileInfo> profiles) {
            if (profiles.Count == 0) return;
            md.AppendLine("### Services & Capabilities");
            md.AppendLine();
            md.AppendLine("| Service | Role | Tech Stack | Endpoints (CQRS / Direct / gRPC) | Workers & Consumers | Data / Events | Start Here |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var profile in profiles) {
                var tech = profile.Technologies.Count > 0 ? TableCell(string.Join(", ", profile.Technologies)) : "—";
                var (cqrs, direct) = SystemViewFilter.EndpointStyleCounts(result, profile.ProjectName);
                var endpoints = cqrs == 0 && direct == 0 && profile.GrpcEndpointCount == 0 ? "—" : $"{cqrs} / {direct} / {profile.GrpcEndpointCount}";
                var workers = profile.WorkerCount == 0 && profile.MessageConsumerCount == 0 ? "—" : $"{profile.WorkerCount}w / {profile.MessageConsumerCount}c";
                var dataParts = new List<string>();
                if (profile.DbContextCount > 0)
                    dataParts.Add($"{profile.DbContextCount} DbCtx");
                var nonEfStoreCount = Math.Max(0, profile.DataStoreCount - profile.DbContextCount);
                if (nonEfStoreCount > 0)
                    dataParts.Add($"{nonEfStoreCount} Store{(nonEfStoreCount == 1 ? "" : "s")}");
                if (profile.PublishedEventCount > 0)
                    dataParts.Add($"{profile.PublishedEventCount} pub");
                if (profile.ConsumedEventCount > 0)
                    dataParts.Add($"{profile.ConsumedEventCount} sub");
                var dataEvents = dataParts.Count > 0 ? string.Join(", ", dataParts) : "—";
                var startHere = profile.EntryFiles.Count > 0 ? string.Join(", ", profile.EntryFiles.Select(TableCode)) : "—";
                md.AppendLine($"| {TableCode(profile.ProjectName)} | " + $"{TableCell(SystemViewFilter.RoleLabel(profile.RuntimeRole))} | " +
                              $"{tech} | {endpoints} | {workers} | {dataEvents} | {startHere} |");
            }
            md.AppendLine();
        }
        private static void WriteIntegrationFlows(StringBuilder md, IReadOnlyList<IntegrationFlowEdge> flows) {
            md.AppendLine("### Cross-Service Integration Flows");
            md.AppendLine();
            md.AppendLine("| From | To | Kind | Details | Source |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var flow in flows) {
                var detail = !string.IsNullOrWhiteSpace(flow.MessageType) && !string.Equals(flow.MessageType, flow.Label, StringComparison.Ordinal)
                    ? $"{flow.Label} ({flow.MessageType})" : flow.Label;
                var source = flow.Location is null ? "—" : TableCode($"{flow.Location.File}:{flow.Location.Line}");
                md.AppendLine($"| {TableCode(flow.FromProject)} | {TableCode(flow.ToProject)} | " + $"{TableCell(SystemViewFilter.FlowKindLabel(flow.Kind))} | " +
                              $"{TableCell(detail)} | {source} |");
            }
            md.AppendLine();
        }
        private static void WriteDataStores(StringBuilder md, IReadOnlyList<DataStoreInfo> stores) {
            md.AppendLine("### Data Stores & Persistence");
            md.AppendLine();
            md.AppendLine("| Store | Technology | Provider | Project | Entities / Tables | Accessed By |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var store in stores) {
                var provider = string.IsNullOrWhiteSpace(store.Provider) ? "—" : TableCell(store.Provider);
                var project = string.IsNullOrWhiteSpace(store.ProjectName) ? "—" : TableCode(store.ProjectName);
                var entities = store.Entities.Count > 0 ? TableCell(FormatLimited(store.Entities, 10)) : "—";
                var accessed = store.AccessedBy.Count > 0 ? TableCell(FormatLimited(store.AccessedBy.Select(CSharpScanner.SimpleName), 5)) : "—";
                md.AppendLine($"| {TableCode(store.Name)} | {TableCell(store.Technology)} | {provider} | {project} | {entities} | {accessed} |");
            }
            md.AppendLine();
        }
        private static string FormatLimited(IEnumerable<string> values, int limit) {
            var items = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).ToList();
            if (items.Count <= limit) return string.Join(", ", items);
            return string.Join(", ", items.Take(limit)) + $" +{items.Count - limit} more";
        }
        private static void WriteEntrypointsCatalog(StringBuilder md, IReadOnlyList<SystemEntrypointInfo> entrypoints) {
            md.AppendLine("### System Entrypoints Catalog");
            md.AppendLine();
            var groups = entrypoints.GroupBy(e => string.IsNullOrWhiteSpace(e.ProjectName) ? MermaidDiagramText.UnassignedProject : e.ProjectName!)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups) {
                var ordered = group.OrderBy(e => e.Kind)
                    .ThenBy(e => e.RouteOrTrigger, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Method, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
                md.AppendLine($"#### {CodeSpan(group.Key)} ({ordered.Count})");
                md.AppendLine();
                md.AppendLine("| Method | Route / Trigger | Entrypoint | Style | Target Requests | Services & Data |");
                md.AppendLine("| --- | --- | --- | --- | --- | --- |");
                foreach (var entry in ordered) {
                    var route = string.IsNullOrWhiteSpace(entry.RouteOrTrigger) ? "—" : TableCode(entry.RouteOrTrigger);
                    var name = entry.IsInferred ? $"{entry.Name} (inferred)" : entry.Name;
                    var targets = entry.TargetRequests.Count > 0 ? TableCell(SystemViewFilter.JoinShort(entry.TargetRequests, 4)) : "—";
                    var downstreamParts = SystemViewFilter.DownstreamParts(entry);
                    var downstream = downstreamParts.Count > 0 ? TableCell(string.Join(" · ", downstreamParts)) : "—";
                    md.AppendLine($"| {TableCell(entry.Method)} | {route} | " + $"{TableCell(name)} | " +
                                  $"{TableCell(SystemViewFilter.StyleLabel(entry.ExecutionStyle))} | " + $"{targets} | {downstream} |");
                }
                md.AppendLine();
            }
        }
        private static string TableCode(string? value) => CodeSpan(value).Replace("|", "\\|", StringComparison.Ordinal);
    }
}
