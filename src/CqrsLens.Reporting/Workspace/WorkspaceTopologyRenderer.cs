using System.Text;

namespace CqrsLens;

/// <summary>
/// The "Workspace Topology" section shared by the Markdown and HTML reports: which solutions are units, duplicates, subsets or
/// aggregates, the deployable units they form, and the evidence links that make two units one distributed system.
/// </summary>
internal static class WorkspaceTopologyRenderer {
    internal const int MaxLinkRows = 200;
    internal const string AnchorId = "workspace-topology";

    internal static string Summary(WorkspaceTopologyInfo ws) {
        var services = ws.Units.Count(u => u.Kind == WorkspaceUnitKind.Service);
        var distributed = ws.Systems.Count(s => s.Distributed);
        return $"{ws.Solutions.Count} solution(s), {ws.Units.Count} unit(s) ({services} service(s)), {ws.Links.Count} link(s), " +
               $"{ws.Systems.Count} system(s)" + (distributed > 0 ? $", {distributed} distributed" : "");
    }

    internal static string KindLabel(WorkspaceLinkKind kind) => kind switch {
        WorkspaceLinkKind.IntegrationEvent => "integration event", WorkspaceLinkKind.HttpClient => "HTTP client",
        WorkspaceLinkKind.GrpcClient => "gRPC client", WorkspaceLinkKind.GrpcProto => "gRPC proto",
        WorkspaceLinkKind.AspireReference => "Aspire reference", WorkspaceLinkKind.AspireOrchestration => "Aspire orchestration",
        WorkspaceLinkKind.Compose => "compose", WorkspaceLinkKind.ContractPackage => "contract package",
        WorkspaceLinkKind.ContractProject => "contract project", WorkspaceLinkKind.SharedDbContext => "shared DbContext",
        _ => kind.ToString(),
    };

    /// <summary>A left-to-right flowchart: one node per unit, one edge per linked unit pair labelled with its evidence kinds.</summary>
    internal static string Mermaid(WorkspaceTopologyInfo ws) {
        var sb = new StringBuilder("flowchart LR\n");
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var unit in ws.Units) {
            var id = "ws_" + DiagramBuilder.MermaidId(unit.Name);
            while (ids.ContainsValue(id)) id += "_";
            ids[unit.Name] = id;
            var label = DiagramBuilder.MermaidLabel($"{unit.Name} ({unit.Kind.ToString().ToLowerInvariant()})");
            sb.Append("    ").Append(id).Append(unit.Kind switch {
                WorkspaceUnitKind.Service => $"[\"{label}\"]", WorkspaceUnitKind.Orchestration => $"{{{{\"{label}\"}}}}",
                _ => $"([\"{label}\"])",
            }).Append('\n');
        }
        foreach (var pair in ws.Links.GroupBy(l => (l.FromUnit, l.ToUnit)).OrderBy(g => g.Key.FromUnit, StringComparer.Ordinal)
                     .ThenBy(g => g.Key.ToUnit, StringComparer.Ordinal)) {
            if (!ids.TryGetValue(pair.Key.FromUnit, out var from) || !ids.TryGetValue(pair.Key.ToUnit, out var to)) continue;
            var kinds = string.Join(", ", pair.Select(l => l.Kind).Distinct().Order().Select(KindLabel));
            var count = pair.Count();
            var label = DiagramBuilder.MermaidLabel(count == 1 ? kinds : $"{kinds} ×{count}");
            sb.Append("    ").Append(from).Append(" -->|\"").Append(label).Append("\"| ").Append(to).Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static string RoleText(WorkspaceSolutionInfo s) => s.Role switch {
        WorkspaceSolutionRole.Duplicate => $"duplicate of {string.Join(", ", s.Of)}",
        WorkspaceSolutionRole.Subset => $"subset of {string.Join(", ", s.Of)}",
        WorkspaceSolutionRole.Aggregate => $"aggregate of {string.Join(", ", s.Of)}",
        _ => "unit",
    };

    private static string RefusedText(WorkspaceTopologyInfo ws) => string.Join(", ", ws.RefusedLinks.Select(r => $"{r.Key} ({r.Value})"));

    /// <summary>The topology as a standalone Markdown document (<c>--workspace</c>).</summary>
    internal static string GenerateMarkdown(AnalysisResult result) {
        if (result.Workspace is null)
            return "## Workspace Topology\n\n_No workspace topology: the scan found fewer than two solutions. Scan a folder holding several " +
                   "solutions, or pass several solution files (cqrslens A.sln B.slnx)._\n";
        var md = new StringBuilder();
        AppendMarkdown(md, result);
        return md.ToString();
    }

    internal static void AppendMarkdown(StringBuilder md, AnalysisResult result) {
        if (result.Workspace is not { } ws) return;
        md.AppendLine("## Workspace Topology");
        md.AppendLine();
        md.AppendLine($"_{Summary(ws)}. Units are linked only by evidence (messages, HTTP/gRPC clients, Aspire, compose, contracts); " +
                      "a shared library or co-deployment alone is not a link._");
        md.AppendLine();
        if (ws.Units.Count > 0) {
            var source = Mermaid(ws);
            if (DiagramBuilder.IsWithinMermaidLimits(source)) { md.AppendLine("```mermaid"); md.AppendLine(source); md.AppendLine("```"); }
            else md.AppendLine("_The topology diagram exceeds Mermaid's limits; the tables below list every unit and link._");
            md.AppendLine();
        }
        md.AppendLine("| Solution | Role | Unit | Projects |");
        md.AppendLine("| --- | --- | --- | ---: |");
        foreach (var s in ws.Solutions)
            md.AppendLine($"| {ReportGenerator.TableCell(s.Path)} | {ReportGenerator.TableCell(RoleText(s))} | {ReportGenerator.TableCell(s.Unit ?? "—")} | {s.ProjectCount} |");
        md.AppendLine();
        md.AppendLine("| Unit | Kind | Hosts | Solutions |");
        md.AppendLine("| --- | --- | --- | --- |");
        foreach (var u in ws.Units)
            md.AppendLine($"| {ReportGenerator.TableCell(u.Name)} | {u.Kind.ToString().ToLowerInvariant()} | " +
                          $"{ReportGenerator.TableCell(u.Hosts.Count > 0 ? string.Join(", ", u.Hosts) : "—")} | {ReportGenerator.TableCell(string.Join(", ", u.Solutions))} |");
        md.AppendLine();
        if (ws.Links.Count > 0) {
            md.AppendLine("| From | To | Evidence | Label | Location |");
            md.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var l in ws.Links.Take(MaxLinkRows))
                md.AppendLine($"| {ReportGenerator.TableCell($"{l.FromUnit} / {l.FromProject}")} | {ReportGenerator.TableCell($"{l.ToUnit} / {l.ToProject}")} | " +
                              $"{KindLabel(l.Kind)} | {ReportGenerator.TableCell(l.Label)} | {ReportGenerator.TableCell(l.Location?.ToString() ?? "")} |");
            if (ws.Links.Count > MaxLinkRows) md.AppendLine($"\n_{ws.Links.Count - MaxLinkRows} more link(s) in the JSON report._");
            md.AppendLine();
        }
        if (ws.RefusedLinks.Count > 0) {
            md.AppendLine($"_Refused (ambiguous evidence, not linked): {RefusedText(ws)}._");
            md.AppendLine();
        }
    }

    internal static void AppendHtml(StringBuilder html, AnalysisResult result, DiagramRenderMode renderMode) {
        if (result.Workspace is not { } ws) return;
        static string E(string? v) => HtmlReportGenerator.Encode(v);
        html.AppendLine($"<section id=\"{AnchorId}\">");
        html.AppendLine("<details class=\"portal-section\" open>");
        html.AppendLine($"<summary class=\"portal-summary\">Workspace Topology ({E(Summary(ws))})</summary>");
        html.AppendLine("<div class=\"portal-body\">");
        html.AppendLine("<p class=\"meta\">Units are linked only by evidence (messages, HTTP/gRPC clients, Aspire, compose, contracts); " +
                        "a shared library or co-deployment alone is not a link.</p>");
        if (ws.Units.Count > 0) html.AppendLine(HtmlReportGenerator.RenderDiagram(Mermaid(ws), renderMode));
        html.AppendLine("<table><thead><tr><th>Solution</th><th>Role</th><th>Unit</th><th>Projects</th></tr></thead><tbody>");
        foreach (var s in ws.Solutions)
            html.AppendLine($"<tr><td><code>{E(s.Path)}</code></td><td>{E(RoleText(s))}</td><td>{E(s.Unit ?? "—")}</td><td>{s.ProjectCount}</td></tr>");
        html.AppendLine("</tbody></table>");
        html.AppendLine("<table><thead><tr><th>Unit</th><th>Kind</th><th>Hosts</th><th>Solutions</th></tr></thead><tbody>");
        foreach (var u in ws.Units)
            html.AppendLine($"<tr><td>{E(u.Name)}</td><td>{u.Kind.ToString().ToLowerInvariant()}</td>" +
                            $"<td>{E(u.Hosts.Count > 0 ? string.Join(", ", u.Hosts) : "—")}</td><td>{E(string.Join(", ", u.Solutions))}</td></tr>");
        html.AppendLine("</tbody></table>");
        if (ws.Links.Count > 0) {
            html.AppendLine("<table><thead><tr><th>From</th><th>To</th><th>Evidence</th><th>Label</th><th>Location</th></tr></thead><tbody>");
            foreach (var l in ws.Links.Take(MaxLinkRows))
                html.AppendLine($"<tr><td>{E(l.FromUnit)} / <code>{E(l.FromProject)}</code></td><td>{E(l.ToUnit)} / <code>{E(l.ToProject)}</code></td>" +
                                $"<td>{E(KindLabel(l.Kind))}</td><td>{E(l.Label)}</td><td><code>{E(l.Location?.ToString() ?? "")}</code></td></tr>");
            html.AppendLine("</tbody></table>");
            if (ws.Links.Count > MaxLinkRows) html.AppendLine($"<p class=\"meta\">{ws.Links.Count - MaxLinkRows} more link(s) in the JSON report.</p>");
        }
        if (ws.RefusedLinks.Count > 0) html.AppendLine($"<p class=\"meta\">Refused (ambiguous evidence, not linked): {E(RefusedText(ws))}.</p>");
        html.AppendLine("</div>");
        html.AppendLine("</details>");
        html.AppendLine("</section>");
    }
}
