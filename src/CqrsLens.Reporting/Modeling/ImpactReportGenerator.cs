using System.Text;
using static CqrsLens.HtmlReportGenerator;
using static CqrsLens.ReportGenerator.MarkdownEscaping;

namespace CqrsLens;

/// <summary>Renders <see cref="ChangeImpactReport"/> as visual Markdown or HTML/SVG.</summary>
public static class ImpactReportGenerator {
    public static string GenerateMarkdown(ChangeImpactReport report) {
        ArgumentNullException.ThrowIfNull(report);
        var targetTitle = report.Target is null ? "Unresolved Target" : $"{report.Target.Kind}: {report.Target.FullName ?? report.Target.Name}";
        var sb = new StringBuilder();
        sb.AppendLine($"# Change Impact Report — {CodeSpan(targetTitle)}");
        sb.AppendLine();
        sb.AppendLine($"- **Status**: `{InlineText(report.Status)}`");
        sb.AppendLine($"- **Confidence**: `{InlineText(report.Confidence)}`");
        sb.AppendLine($"- **Max Depth**: {report.MaxDepth}");
        sb.AppendLine($"- **Affected Projects**: {report.AffectedProjects.Count}");
        sb.AppendLine($"- **Impacted Items**: {report.ImpactedItems.Count}");
        sb.AppendLine($"- **Uncovered Hotspots**: {report.UncoveredHotspots.Count}");
        sb.AppendLine($"- **Existing Test References**: {report.ExistingTestReferences.Count}");
        sb.AppendLine($"- **Blind Spots**: {report.BlindSpots.Count}");
        sb.AppendLine();
        if (report.Candidates.Count > 0) {
            sb.AppendLine("## Disambiguation Candidates");
            sb.AppendLine();
            foreach (var c in report.Candidates)
                sb.AppendLine($"- `{InlineText(c.Kind)}` {CodeSpan(c.FullName ?? c.Name)}");
            sb.AppendLine();
        }
        var diagram = ImpactDiagramBuilder.BuildMermaid(report);
        if (diagram is not null) {
            sb.AppendLine("## Blast-Radius Diagram");
            sb.AppendLine();
            if (DiagramBuilder.IsWithinMermaidLimits(diagram)) {
                sb.AppendLine("```mermaid");
                sb.AppendLine(diagram);
                sb.AppendLine("```");
            } else { sb.AppendLine("_Diagram omitted: exceeds Mermaid safety limits._"); }
            sb.AppendLine();
        }
        if (report.UncoveredHotspots.Count > 0) {
            sb.AppendLine("## Uncovered Hotspots");
            sb.AppendLine();
            foreach (var hotspot in report.UncoveredHotspots)
                sb.AppendLine($"- {CodeSpan(hotspot)} (no matching test reference discovered)");
            sb.AppendLine();
        }
        sb.AppendLine("## Impacted Items");
        sb.AppendLine();
        if (report.ImpactedItems.Count == 0) {
            sb.AppendLine("_No impacted downstream or upstream items recorded._");
        } else {
            sb.AppendLine("| Direction | Depth | Kind | Target | Project | Reason |");
            sb.AppendLine("| :--- | ---: | :--- | :--- | :--- | :--- |");
            foreach (var item in report.ImpactedItems) {
                sb.AppendLine($"| {TableCell(item.Direction)} | {item.Depth} | `{TableCell(item.Kind)}` | " +
                    $"{CodeSpan(item.FullName)} | {TableCell(item.ProjectName ?? "-")} | {TableCell(item.Reason)} |");
            }
        }
        sb.AppendLine();
        if (report.ExistingTestReferences.Count > 0) {
            sb.AppendLine("## Existing Test References");
            sb.AppendLine();
            sb.AppendLine("| Project | Class.Method | Target | Reference Kind | Location |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- |");
            foreach (var testRef in report.ExistingTestReferences) {
                sb.AppendLine($"| {TableCell(testRef.ProjectName)} | {CodeSpan($"{testRef.ClassName}.{testRef.MethodName}")} | " +
                    $"{CodeSpan(testRef.TargetFullName)} | `{TableCell(testRef.ReferenceKind)}` | {CodeSpan($"{testRef.File}:{testRef.Line}")} |");
            }
            sb.AppendLine();
        }
        if (report.BlindSpots.Count > 0) {
            sb.AppendLine("## Static Analysis Blind Spots");
            sb.AppendLine();
            foreach (var b in report.BlindSpots)
                sb.AppendLine($"- `{InlineText(b.Code)}`: {MarkdownText(b.Message)}");
            sb.AppendLine();
        }
        sb.AppendLine($"> Scope: {MarkdownText(report.Scope)}");
        return sb.ToString();
    }
    public static string GenerateHtml(ChangeImpactReport report, DiagramRenderMode renderMode = DiagramRenderMode.Mermaid) {
        ArgumentNullException.ThrowIfNull(report);
        var targetTitle = report.Target is null ? "Unresolved Target" : $"{report.Target.Kind}: {report.Target.FullName ?? report.Target.Name}";
        var diagram = ImpactDiagramBuilder.BuildMermaid(report);
        return ModelingHtmlDocument.Render($"Change Impact — {targetTitle}",
            $"Status: {report.Status} · Confidence: {report.Confidence} · Depth: {report.MaxDepth}", renderMode, html => {
                html.AppendLine("<p>Status: " + ModelingHtmlDocument.Badge(report.Status) + $" · Confidence: <strong>{Encode(report.Confidence)}</strong></p>");
                html.AppendLine("<section class=\"cards\">");
                AppendCard(html, "Affected Projects", report.AffectedProjects.Count);
                AppendCard(html, "Impacted Items", report.ImpactedItems.Count);
                AppendCard(html, "Uncovered Hotspots", report.UncoveredHotspots.Count);
                AppendCard(html, "Test References", report.ExistingTestReferences.Count);
                AppendCard(html, "Blind Spots", report.BlindSpots.Count);
                html.AppendLine("</section>");
                ModelingHtmlDocument.AppendDiagram(html, "Blast-Radius Diagram", diagram,
                    "Target could not be uniquely resolved; inspect candidates below.", renderMode);
                if (report.UncoveredHotspots.Count > 0) {
                    html.AppendLine("<div class=\"callout callout-err\"><strong>Uncovered Hotspots:</strong><ul>");
                    foreach (var hotspot in report.UncoveredHotspots)
                        html.AppendLine($"<li><code>{Encode(hotspot)}</code></li>");
                    html.AppendLine("</ul></div>");
                }
                if (report.Candidates.Count > 0) {
                    html.AppendLine("<h2>Candidates</h2><ul>");
                    foreach (var c in report.Candidates)
                        html.AppendLine($"<li><code>{Encode(c.Kind)}</code> <code>{Encode(c.FullName ?? c.Name)}</code></li>");
                    html.AppendLine("</ul>");
                }
                html.AppendLine("<h2>Impacted Items</h2>");
                if (report.ImpactedItems.Count == 0) {
                    html.AppendLine("<p><em>No impacted items recorded.</em></p>");
                } else {
                    html.AppendLine("<table><thead><tr><th>Direction</th><th>Depth</th><th>Kind</th><th>Target</th><th>Project</th><th>Reason</th></tr></thead><tbody>");
                    foreach (var item in report.ImpactedItems) {
                        html.AppendLine($"<tr><td>{Encode(item.Direction)}</td><td>{item.Depth}</td><td><code>{Encode(item.Kind)}</code></td>" +
                            $"<td><code>{Encode(item.FullName)}</code></td><td>{Encode(item.ProjectName ?? "-")}</td><td>{Encode(item.Reason)}</td></tr>");
                    }
                    html.AppendLine("</tbody></table>");
                }
                if (report.ExistingTestReferences.Count > 0) {
                    html.AppendLine("<h2>Existing Test References</h2>");
                    html.AppendLine("<table><thead><tr><th>Project</th><th>Method</th><th>Target</th><th>Kind</th><th>Location</th></tr></thead><tbody>");
                    foreach (var testRef in report.ExistingTestReferences) {
                        html.AppendLine(
                            $"<tr><td>{Encode(testRef.ProjectName)}</td><td><code>{Encode($"{testRef.ClassName}.{testRef.MethodName}")}</code></td>" +
                            $"<td><code>{Encode(testRef.TargetFullName)}</code></td><td><code>{Encode(testRef.ReferenceKind)}</code></td>" +
                            $"<td><code>{Encode($"{testRef.File}:{testRef.Line}")}</code></td></tr>");
                    }
                    html.AppendLine("</tbody></table>");
                }
                if (report.BlindSpots.Count > 0) {
                    html.AppendLine("<div class=\"callout callout-warn\"><strong>Static Blind Spots:</strong><ul>");
                    foreach (var b in report.BlindSpots)
                        html.AppendLine($"<li><code>{Encode(b.Code)}</code>: {Encode(b.Message)}</li>");
                    html.AppendLine("</ul></div>");
                }
                html.AppendLine($"<p class=\"note\">{Encode(report.Scope)}</p>");
            });
    }
    private static void AppendCard(StringBuilder html, string label, int value)
        => html.AppendLine($"<div class=\"card\"><div class=\"card-value\">{value}</div><div class=\"card-label\">{Encode(label)}</div></div>");

    internal static class ModelingHtmlDocument {
        private const string ExtraCss = """
            .badge {
              display: inline-block;
              padding: 0.2rem 0.65rem;
              border-radius: 999px;
              font-size: 0.85rem;
              font-weight: 600;
              letter-spacing: 0.01em;
              vertical-align: middle;
            }
            .badge-ok { background: #dcfce7; color: #166534; border: 1px solid #86efac; }
            .badge-warn { background: #fef3c7; color: #92400e; border: 1px solid #fcd34d; }
            .badge-err { background: #fee2e2; color: #991b1b; border: 1px solid #fca5a5; }
            .badge-info { background: #dbeafe; color: #1e40af; border: 1px solid #93c5fd; }
            .badge-muted { background: #f1f5f9; color: #334155; border: 1px solid #cbd5e1; }
            .callout {
              padding: 0.85rem 1rem;
              border-radius: 0.5rem;
              margin: 1rem 0;
              border-left: 4px solid #0284c7;
              background: #f0f9ff;
            }
            .callout-warn { border-left-color: #d97706; background: #fffbeb; }
            .callout-err { border-left-color: #dc2626; background: #fef2f2; }
            .callout-ok { border-left-color: #16a34a; background: #f0fdf4; }
            .delta-pos { color: #15803d; font-weight: 600; }
            .delta-neg { color: #b91c1c; font-weight: 600; }
            ul.checklist { padding-left: 1.25rem; }
            ul.checklist li { margin: 0.3rem 0; }
            @media (prefers-color-scheme: dark) {
              .callout { background: #172554; border-left-color: #38bdf8; color: #e2e8f0; }
              .callout-warn { background: #383016; border-left-color: #fbbf24; }
              .callout-err { background: #3a1a22; border-left-color: #f87171; }
              .callout-ok { background: #052e16; border-left-color: #34d399; }
              .badge-ok { background: #064e3b; color: #d1fae5; border-color: #34d399; }
              .badge-warn { background: #422006; color: #fef3c7; border-color: #fbbf24; }
              .badge-err { background: #450a0a; color: #fecaca; border-color: #f87171; }
              .badge-info { background: #172554; color: #dbeafe; border-color: #60a5fa; }
              .badge-muted { background: #1e293b; color: #cbd5e1; border-color: #475569; }
              .delta-pos { color: #4ade80; }
              .delta-neg { color: #f87171; }
            }
            """;

        internal static string Render(string title, string subtitle, DiagramRenderMode renderMode, Action<StringBuilder> writeBody) {
            var html = new StringBuilder();
            html.AppendLine("<!DOCTYPE html>");
            html.AppendLine("<html lang=\"en\">");
            html.AppendLine("<head>");
            html.AppendLine("<meta charset=\"utf-8\">");
            html.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
            if (renderMode == DiagramRenderMode.Svg) {
                html.AppendLine("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:;\">");
            } else if (renderMode == DiagramRenderMode.Interactive) {
                html.AppendLine("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;\">");
            }
            html.AppendLine($"<title>{Encode(title)}</title>");
            html.AppendLine("<style>");
            html.AppendLine(HtmlReportGenerator.HtmlReportAssets.Css);
            html.AppendLine(ExtraCss);
            html.AppendLine("</style>");
            html.AppendLine("</head>");
            html.AppendLine("<body>");
            html.AppendLine("<main>");
            html.AppendLine($"<h1>{Encode(title)}</h1>");
            html.AppendLine($"<p class=\"meta\">{Encode(subtitle)}</p>");
            writeBody(html);
            html.AppendLine("<hr>");
            html.AppendLine("<p class=\"footer\">Generated by CqrsLens modeling engine — deterministic static analysis only.</p>");
            html.AppendLine("</main>");
            if (renderMode == DiagramRenderMode.Mermaid) {
                html.AppendLine(
                    $"<script src=\"https://cdn.jsdelivr.net/npm/mermaid@{HtmlReportGenerator.HtmlReportAssets.MermaidVersion}/dist/mermaid.min.js\" " +
                    $"integrity=\"{HtmlReportGenerator.HtmlReportAssets.MermaidIntegrity}\" crossorigin=\"anonymous\"></script>");
                html.AppendLine("<script>");
                html.AppendLine(HtmlReportGenerator.HtmlReportAssets.MermaidBootstrapScript);
                html.AppendLine("</script>");
            } else if (renderMode == DiagramRenderMode.Interactive) {
                html.AppendLine("<script>");
                html.AppendLine(HtmlReportGenerator.HtmlReportAssets.InteractiveDiagramScript);
                html.AppendLine("</script>");
            }
            html.AppendLine("</body>");
            html.AppendLine("</html>");
            return html.ToString();
        }
        internal static void AppendDiagram(StringBuilder html, string heading, string? mermaid,
            string emptyMessage, DiagramRenderMode renderMode, int headingLevel = 2) {
            html.AppendLine($"<h{headingLevel}>{Encode(heading)}</h{headingLevel}>");
            if (string.IsNullOrWhiteSpace(mermaid)) {
                html.AppendLine($"<p><em>{Encode(emptyMessage)}</em></p>");
                return;
            }
            if (!DiagramBuilder.IsWithinMermaidLimits(mermaid)) {
                html.AppendLine("<p class=\"note\"><em>Diagram omitted: exceeds safety limit (45,000 characters / 400 edges).</em></p>");
                return;
            }
            html.AppendLine("<figure class=\"diagram\">");
            html.AppendLine(HtmlReportGenerator.RenderDiagram(mermaid, renderMode));
            html.AppendLine("</figure>");
        }
        internal static string Badge(string status) {
            var cls = status.ToLowerInvariant() switch {
                "checks_passed" or "verified" or "matched" or "analyzed" => "badge-ok",
                "review" or "missing" or "spec_draft" or "green_incomplete" or "ambiguous" => "badge-warn",
                "conflicts" or "mismatch" or "red" or "drifted" or "invalid" or "not_found" => "badge-err",
                "not_determinable" or "inconclusive" => "badge-info", _ => "badge-muted",
            };
            return $"<span class=\"badge {cls}\">{Encode(status)}</span>";
        }
    }
}
