using System.Globalization;
using System.Text;

namespace CqrsLens;

/// <summary>Deterministic, zero-dependency .NET renderer that compiles CqrsLens Mermaid diagrams (<c>flowchart TD</c>, <c>flowchart LR</c>, and <c>erDiagram</c>) to self-contained inline SVG.</summary>
public static class MermaidSvgRenderer {
    public static string Render(string mermaidCode) {
        ArgumentNullException.ThrowIfNull(mermaidCode);
        var lines = mermaidCode.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var firstLine = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
        if (firstLine.StartsWith("sequenceDiagram", StringComparison.Ordinal)) return MermaidSequenceRenderer.Render(lines);
        return firstLine.StartsWith("erDiagram", StringComparison.Ordinal) ? MermaidErRenderer.Render(lines) : MermaidFlowchartRenderer.Render(lines);
    }
    internal static string DecodeMermaidEntities(string? value) => MermaidEntityDecoder.Decode(value);

    internal static class MermaidEntityDecoder {
        internal static string Decode(string? value) {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length;) {
                if (value[i] == '#') {
                    if (MatchEntity(value, i, "#38;", out var next)) { sb.Append('&'); i = next; continue; }
                    if (MatchEntity(value, i, "#quot;", out next)) { sb.Append('"'); i = next; continue; }
                    if (MatchEntity(value, i, "#lt;", out next)) { sb.Append('<'); i = next; continue; }
                    if (MatchEntity(value, i, "#gt;", out next)) { sb.Append('>'); i = next; continue; }
                    if (MatchEntity(value, i, "#124;", out next)) { sb.Append('|'); i = next; continue; }
                    if (MatchEntity(value, i, "#35;", out next)) { sb.Append('#'); i = next; continue; }
                }
                sb.Append(value[i]);
                i++;
            }
            return sb.ToString();
        }
        private static bool MatchEntity(string input, int index, string entity, out int nextIndex) {
            if (input.AsSpan(index).StartsWith(entity.AsSpan(), StringComparison.Ordinal)) { nextIndex = index + entity.Length; return true; }
            nextIndex = index;
            return false;
        }
    }

    internal static class MermaidNodeSyntax {
        internal static void ParseIdAndLabel(string raw, out string id, out string label, out bool isStadium, out string? className) {
            isStadium = false;
            className = null;
            var working = raw.Trim();
            var classSep = working.LastIndexOf(":::", StringComparison.Ordinal);
            if (classSep > 0) { className = working[(classSep + 3)..].Trim(); working = working[..classSep].Trim(); }
            var stadiumStart = working.IndexOf("([\"", StringComparison.Ordinal);
            if (stadiumStart > 0 && working.EndsWith("\"])", StringComparison.Ordinal)) {
                id = working[..stadiumStart].Trim();
                label = working[(stadiumStart + 3)..^3];
                isStadium = true;
                return;
            }
            var parallelogramStart = working.IndexOf("[/\"", StringComparison.Ordinal);
            if (parallelogramStart > 0 && working.EndsWith("\"/]", StringComparison.Ordinal)) {
                id = working[..parallelogramStart].Trim();
                label = working[(parallelogramStart + 3)..^3];
                return;
            }
            var rectStart = working.IndexOf("[\"", StringComparison.Ordinal);
            if (rectStart > 0 && working.EndsWith("\"]", StringComparison.Ordinal)) {
                id = working[..rectStart].Trim();
                label = working[(rectStart + 2)..^2];
                return;
            }
            id = working;
            label = working;
        }
    }

    internal sealed record ErAttributeRow(string Type, string Name, string Keys);

    internal sealed class ErEntityBox {
        public ErEntityBox(string id, string label) { Id = id; Label = label; }
        public string Id { get; } public string Label { get; }
        public List<ErAttributeRow> Attributes { get; } = new(); public double X { get; set; }
        public double Y { get; set; } public double Width { get; set; }
        public double Height { get; set; }
    }

    internal sealed record ErRelationshipEdge(string PrincipalId, string DependentId, string Connector, string Label);

    internal sealed class ErDiagramModel {
        public string? AccTitle { get; set; } public string? AccDescr { get; set; }
        public List<ErEntityBox> Entities { get; } = new(); public Dictionary<string, ErEntityBox> EntityById { get; } = new(StringComparer.Ordinal);
        public List<ErRelationshipEdge> Relationships { get; } = new();
    }

    internal static class ErDiagramParser {
        internal static ErDiagramModel Parse(string[] rawLines) {
            var model = new ErDiagramModel();
            ErEntityBox? currentEntity = null;
            foreach (var raw in rawLines) {
                var line = raw.Trim();
                if (line.Length == 0 || string.Equals(line, "erDiagram", StringComparison.Ordinal) || line.StartsWith("%%", StringComparison.Ordinal)) continue;
                if (line.StartsWith("accTitle:", StringComparison.Ordinal)) {
                    model.AccTitle = MermaidEntityDecoder.Decode(line["accTitle:".Length..].Trim());
                    continue;
                }
                if (line.StartsWith("accDescr:", StringComparison.Ordinal)) {
                    model.AccDescr = MermaidEntityDecoder.Decode(line["accDescr:".Length..].Trim());
                    continue;
                }
                if (currentEntity is not null) {
                    if (string.Equals(line, "}", StringComparison.Ordinal)) { currentEntity = null; continue; }
                    var tokens = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (tokens.Length >= 2) {
                        var attrType = tokens[0];
                        var attrName = tokens[1];
                        var keys = tokens.Length == 3 ? tokens[2] : "";
                        currentEntity.Attributes.Add(new ErAttributeRow(attrType, attrName, keys));
                    }
                    continue;
                }
                if (TryParseRelationship(line, out var relationship)) { model.Relationships.Add(relationship!); continue; }
                var opensBlock = line.EndsWith('{');
                var headerPart = opensBlock ? line[..^1].Trim() : line;
                MermaidNodeSyntax.ParseIdAndLabel(headerPart, out var entId, out var entLabel, out _, out _);
                var decodedLabel = MermaidEntityDecoder.Decode(entLabel);
                if (!model.EntityById.TryGetValue(entId, out var entity)) {
                    entity = new ErEntityBox(entId, decodedLabel);
                    model.EntityById[entId] = entity;
                    model.Entities.Add(entity);
                }
                if (opensBlock) currentEntity = entity;
            }
            return model;
        }
        private static bool TryParseRelationship(string line, out ErRelationshipEdge? edge) {
            edge = null;
            string[] connectors = { "||--o{", "|o--o{", "||--o|", "|o--o|", "}o--o{" };
            foreach (var connector in connectors) {
                var idx = line.IndexOf(connector, StringComparison.Ordinal);
                if (idx <= 0) continue;
                var principalId = line[..idx].Trim();
                var rest = line[(idx + connector.Length)..].Trim();
                var colonIdx = rest.IndexOf(':');
                if (colonIdx <= 0) continue;
                var dependentId = rest[..colonIdx].Trim();
                var rawLabel = rest[(colonIdx + 1)..].Trim();
                if (rawLabel.Length >= 2 && rawLabel.StartsWith('"') && rawLabel.EndsWith('"')) rawLabel = rawLabel[1..^1];
                edge = new ErRelationshipEdge(principalId, dependentId, connector, MermaidEntityDecoder.Decode(rawLabel));
                return true;
            }
            return false;
        }
    }

    internal static class ErDiagramLayout {
        internal const double HeaderHeight = 32.0; internal const double RowHeight = 24.0;
        private const double OuterMargin = 24.0; private const double ColumnGap = 112.0;
        private const double RowGap = 76.0;
        internal const double SelfLoopTopPadding = 48.0;
        internal static (double Width, double Height) Apply(ErDiagramModel model) {
            // Reserve stacked vertical headroom above/between rows when an entity has self-loops.
            var maxSelfLoopsPerEntity = model.Relationships
                .Where(r => string.Equals(r.PrincipalId, r.DependentId, StringComparison.Ordinal))
                .GroupBy(r => r.PrincipalId, StringComparer.Ordinal)
                .Select(g => g.Count())
                .DefaultIfEmpty(0)
                .Max();
            var topPadding = maxSelfLoopsPerEntity == 0 ? 0.0 : SelfLoopTopPadding + Math.Max(0, maxSelfLoopsPerEntity - 1) * 28.0;
            var rowGap = maxSelfLoopsPerEntity > 1 ? Math.Max(RowGap, topPadding + 16.0) : RowGap;
            foreach (var entity in model.Entities) {
                var headerW = entity.Label.Length * 7.8 + 28.0;
                var maxAttrW = 0.0;
                foreach (var attr in entity.Attributes) {
                    var w = (attr.Type.Length + attr.Name.Length + attr.Keys.Length) * 7.0 + 48.0;
                    if (w > maxAttrW) maxAttrW = w;
                }
                entity.Width = Math.Max(160.0, Math.Ceiling(Math.Max(headerW, maxAttrW)));
                entity.Height = HeaderHeight + Math.Max(1, entity.Attributes.Count) * RowHeight;
                if (entity.Attributes.Count == 0) entity.Height = HeaderHeight;
            }
            var columns = Math.Max(1, Math.Min(3, model.Entities.Count));
            var colWidths = new double[columns];
            var rowCount = (model.Entities.Count + columns - 1) / columns;
            var rowHeights = new double[Math.Max(1, rowCount)];
            for (var i = 0; i < model.Entities.Count; i++) {
                var col = i % columns;
                var row = i / columns;
                if (model.Entities[i].Width > colWidths[col]) colWidths[col] = model.Entities[i].Width;
                if (model.Entities[i].Height > rowHeights[row]) rowHeights[row] = model.Entities[i].Height;
            }
            var maxNonSelfLabelW = model.Relationships.Where(r => !string.Equals(r.PrincipalId, r.DependentId, StringComparison.Ordinal))
                .Select(r => Math.Ceiling((r.Label.Length + 12) * 6.8 + 16.0)).DefaultIfEmpty(0.0).Max();
            var colGap = Math.Clamp(Math.Max(ColumnGap, maxNonSelfLabelW + 40.0), ColumnGap, 260.0);
            for (var i = 0; i < model.Entities.Count; i++) {
                var col = i % columns;
                var row = i / columns;
                var x = OuterMargin;
                for (var c = 0; c < col; c++) x += colWidths[c] + colGap;
                var y = OuterMargin + topPadding;
                for (var r = 0; r < row; r++) y += rowHeights[r] + rowGap;
                model.Entities[i].X = x + (colWidths[col] - model.Entities[i].Width) / 2.0;
                model.Entities[i].Y = y;
            }
            var canvasWidth = Math.Max(240.0, OuterMargin * 2 + colWidths.Sum() + Math.Max(0, columns - 1) * colGap);
            var canvasHeight = Math.Max(100.0, OuterMargin * 2 + topPadding + rowHeights.Sum() + Math.Max(0, rowCount - 1) * rowGap);
            return (canvasWidth, canvasHeight);
        }
    }

    internal static class ErDiagramSvgWriter {
        private static string E(string? value) => MermaidSvgText.Encode(value);
        private static string F(double value) => MermaidSvgText.Format(value);
        internal static string Write(ErDiagramModel model, double canvasWidth, double canvasHeight) {
            var svg = new StringBuilder();
            svg.Append("<div class=\"svg-diagram\">");
            svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(canvasWidth)} {F(canvasHeight)}\" " +
                $"width=\"{F(canvasWidth)}\" height=\"{F(canvasHeight)}\" role=\"img\">");
            if (!string.IsNullOrEmpty(model.AccTitle))
                svg.Append($"<title>{E(model.AccTitle)}</title>");
            if (!string.IsNullOrEmpty(model.AccDescr))
                svg.Append($"<desc>{E(model.AccDescr)}</desc>");
            // Connector lines first, entities next, collision-free labels last.
            var curveData = WriteRelationshipLines(svg, model);
            WriteEntities(svg, model);
            WriteRelationshipLabels(svg, model, curveData, canvasWidth, canvasHeight);
            svg.Append("</svg></div>");
            return svg.ToString();
        }
        private static Dictionary<int, (double X1, double Y1, double C1X, double C1Y, double C2X, double C2Y, double X2, double Y2)>
            WriteRelationshipLines(StringBuilder svg, ErDiagramModel model) {
            var curves = new Dictionary<int, (double X1, double Y1, double C1X, double C1Y, double C2X, double C2Y, double X2, double Y2)>();
            var selfCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < model.Relationships.Count; i++) {
                var rel = model.Relationships[i];
                if (!model.EntityById.TryGetValue(rel.PrincipalId, out var principal) || !model.EntityById.TryGetValue(rel.DependentId, out var dependent))
                    continue;
                var displayLabel = $"{rel.Label} ({FormatCardinality(rel.Connector)})";
                svg.Append($"<g class=\"er-relationship\" data-edge-index=\"{i}\" data-principal=\"{E(rel.PrincipalId)}\" " +
                    $"data-dependent=\"{E(rel.DependentId)}\" data-connector=\"{E(rel.Connector)}\" data-label=\"{E(displayLabel)}\">");
                if (string.Equals(rel.PrincipalId, rel.DependentId, StringComparison.Ordinal)) {
                    // Self-referential relationship: stacked nested loop above the entity box.
                    selfCounts.TryGetValue(rel.PrincipalId, out var k);
                    selfCounts[rel.PrincipalId] = k + 1;
                    var inset = Math.Max(0.12, 0.30 - k * 0.06);
                    var loopLeftX = principal.X + principal.Width * inset;
                    var loopRightX = principal.X + principal.Width * (1.0 - inset);
                    var loopTopY = Math.Max(4.0, principal.Y - 28.0 - k * 28.0);
                    var loopPath = $"M {F(loopLeftX)} {F(principal.Y)} L {F(loopLeftX)} {F(loopTopY)} " + $"L {F(loopRightX)} {F(loopTopY)} L {F(loopRightX)} {F(principal.Y)}";
                    svg.Append($"<path class=\"svg-edge-hit\" d=\"{loopPath}\" fill=\"none\" stroke=\"transparent\" stroke-width=\"14\"/>");
                    svg.Append($"<path class=\"svg-er-line\" d=\"{loopPath}\" fill=\"none\" stroke=\"#64748b\" stroke-width=\"1.25\"/>");
                } else {
                    ComputePerimeterAnchors(principal, dependent, out var x1, out var y1, out var c1x, out var c1y, out var c2x, out var c2y, out var x2, out var y2);
                    curves[i] = (x1, y1, c1x, c1y, c2x, c2y, x2, y2);
                    var curvePath = $"M {F(x1)} {F(y1)} C {F(c1x)} {F(c1y)}, {F(c2x)} {F(c2y)}, {F(x2)} {F(y2)}";
                    svg.Append($"<path class=\"svg-edge-hit\" d=\"{curvePath}\" fill=\"none\" stroke=\"transparent\" stroke-width=\"14\"/>");
                    svg.Append($"<path class=\"svg-er-line\" d=\"{curvePath}\" fill=\"none\" stroke=\"#64748b\" stroke-width=\"1.25\"/>");
                }
                svg.Append("</g>");
            }
            return curves;
        }
        private static void ComputePerimeterAnchors(ErEntityBox principal, ErEntityBox dependent, out double x1,
            out double y1, out double c1x, out double c1y, out double c2x, out double c2y, out double x2, out double y2) {
            var pCx = principal.X + principal.Width / 2.0;
            var pCy = principal.Y + principal.Height / 2.0;
            var dCx = dependent.X + dependent.Width / 2.0;
            var dCy = dependent.Y + dependent.Height / 2.0;
            var dx = dCx - pCx;
            var dy = dCy - pCy;
            if (Math.Abs(dy) <= Math.Abs(dx) * 0.75) {
                if (dx >= 0) {
                    x1 = principal.X + principal.Width;
                    x2 = dependent.X;
                } else { x1 = principal.X; x2 = dependent.X + dependent.Width; }
                y1 = pCy;
                y2 = dCy;
                var span = (x2 - x1) * 0.45;
                c1x = x1 + span;
                c1y = y1;
                c2x = x2 - span;
                c2y = y2;
            } else {
                if (dy >= 0) {
                    y1 = principal.Y + principal.Height;
                    y2 = dependent.Y;
                } else { y1 = principal.Y; y2 = dependent.Y + dependent.Height; }
                x1 = pCx;
                x2 = dCx;
                var span = (y2 - y1) * 0.45;
                c1x = x1;
                c1y = y1 + span;
                c2x = x2;
                c2y = y2 - span;
            }
        }
        private static void WriteRelationshipLabels(StringBuilder svg,
            ErDiagramModel model, IReadOnlyDictionary<int, (double X1, double Y1, double C1X, double C1Y, double C2X, double C2Y, double X2, double Y2)> curves,
            double canvasWidth, double canvasHeight) {
            var entityGrid = new MermaidSvgText.SpatialRectGrid();
            foreach (var e in model.Entities) entityGrid.Add(e.X - 4.0, e.Y - 4.0, e.Width + 8.0, e.Height + 8.0);
            var pillGrid = new MermaidSvgText.SpatialRectGrid();
            var selfCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < model.Relationships.Count; i++) {
                var rel = model.Relationships[i];
                if (!model.EntityById.TryGetValue(rel.PrincipalId, out var principal) || !model.EntityById.TryGetValue(rel.DependentId, out var dependent))
                    continue;
                var displayLabel = $"{rel.Label} ({FormatCardinality(rel.Connector)})";
                var pillWidth = Math.Max(64.0, Math.Ceiling(displayLabel.Length * 6.8 + 16.0));
                const double pillHeight = 20.0;
                double px;
                double py;
                if (string.Equals(rel.PrincipalId, rel.DependentId, StringComparison.Ordinal)) {
                    selfCounts.TryGetValue(rel.PrincipalId, out var k);
                    selfCounts[rel.PrincipalId] = k + 1;
                    var baseMidX = principal.X + principal.Width / 2.0;
                    var baseMidY = principal.Y - 36.0 - k * 28.0;
                    px = Math.Clamp(baseMidX - pillWidth / 2.0, 4.0, Math.Max(4.0, canvasWidth - 4.0 - pillWidth));
                    py = Math.Clamp(baseMidY - pillHeight / 2.0, 4.0, Math.Max(4.0, canvasHeight - 4.0 - pillHeight));
                    var placedSelf = false;
                    foreach (var dy in new[] { 0.0, -24.0, 24.0, -48.0, 48.0 }) {
                        foreach (var dx in new[] { 0.0, pillWidth + 8.0, -(pillWidth + 8.0) }) {
                            var candX = Math.Clamp(baseMidX + dx - pillWidth / 2.0, 4.0, Math.Max(4.0, canvasWidth - 4.0 - pillWidth));
                            var candY = Math.Clamp(baseMidY + dy - pillHeight / 2.0, 4.0, Math.Max(4.0, canvasHeight - 4.0 - pillHeight));
                            if (!entityGrid.Overlaps(candX, candY, pillWidth, pillHeight, 0.0) &&
                                !pillGrid.Overlaps(candX, candY, pillWidth, pillHeight, 4.0)) {
                                px = candX;
                                py = candY;
                                placedSelf = true;
                                break;
                            }
                        }
                        if (placedSelf) break;
                    }
                    pillGrid.Add(px, py, pillWidth, pillHeight);
                } else if (!curves.TryGetValue(i, out var c)) {
                    continue;
                } else {
                    var placed = false;
                    px = 4.0;
                    py = 4.0;
                    foreach (var dy in new[] { 0.0, -32.0, 32.0, -56.0, 56.0, -84.0, 84.0 }) {
                        foreach (var t in new[] { 0.50, 0.35, 0.65, 0.25, 0.75 }) {
                            var u = 1.0 - t;
                            var bx = u * u * u * c.X1 + 3 * u * u * t * c.C1X + 3 * u * t * t * c.C2X + t * t * t * c.X2;
                            var by = u * u * u * c.Y1 + 3 * u * u * t * c.C1Y + 3 * u * t * t * c.C2Y + t * t * t * c.Y2;
                            var candX = Math.Clamp(bx - pillWidth / 2.0, 4.0, Math.Max(4.0, canvasWidth - 4.0 - pillWidth));
                            var candY = Math.Clamp(by + dy - pillHeight / 2.0, 4.0, Math.Max(4.0, canvasHeight - 4.0 - pillHeight));
                            if (!entityGrid.Overlaps(candX, candY, pillWidth, pillHeight, 0.0) && !pillGrid.Overlaps(candX, candY, pillWidth, pillHeight, 4.0))
                            {
                                px = candX;
                                py = candY;
                                placed = true;
                                break;
                            }
                        }
                        if (placed) break;
                    }
                    if (!placed) {
                        var midBx = 0.125 * c.X1 + 0.375 * c.C1X + 0.375 * c.C2X + 0.125 * c.X2;
                        var midBy = 0.125 * c.Y1 + 0.375 * c.C1Y + 0.375 * c.C2Y + 0.125 * c.Y2;
                        px = Math.Clamp(midBx - pillWidth / 2.0, 4.0, Math.Max(4.0, canvasWidth - 4.0 - pillWidth));
                        py = Math.Clamp(midBy - pillHeight / 2.0, 4.0, Math.Max(4.0, canvasHeight - 4.0 - pillHeight));
                    }
                    pillGrid.Add(px, py, pillWidth, pillHeight);
                }
                var textX = px + pillWidth / 2.0;
                var textY = py + pillHeight / 2.0 + 4.0;
                svg.Append($"<g class=\"er-relationship-label\" data-edge-index=\"{i}\" data-principal=\"{E(rel.PrincipalId)}\" " +
                    $"data-dependent=\"{E(rel.DependentId)}\" data-label=\"{E(displayLabel)}\">");
                svg.Append($"<rect class=\"svg-er-pill\" x=\"{F(px)}\" y=\"{F(py)}\" " +
                    $"width=\"{F(pillWidth)}\" height=\"{F(pillHeight)}\" rx=\"4\" " + "fill=\"#ffffff\" fill-opacity=\"0.96\" stroke=\"#cbd5e1\" stroke-width=\"1\"/>");
                svg.Append($"<text class=\"svg-er-pill-text\" x=\"{F(textX)}\" y=\"{F(textY)}\" text-anchor=\"middle\" " +
                    $"fill=\"#334155\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(displayLabel)}</text>");
                svg.Append("</g>");
            }
        }
        private static void WriteEntities(StringBuilder svg, ErDiagramModel model) {
            foreach (var entity in model.Entities) {
                svg.Append($"<g class=\"er-entity\" data-id=\"{E(entity.Id)}\">");
                svg.Append($"<rect class=\"svg-er-box\" x=\"{F(entity.X)}\" y=\"{F(entity.Y)}\" width=\"{F(entity.Width)}\" height=\"{F(entity.Height)}\" " +
                    "rx=\"6\" fill=\"#ffffff\" stroke=\"#cbd5e1\" stroke-width=\"1\"/>");
                svg.Append(
                    $"<rect class=\"svg-er-header\" x=\"{F(entity.X)}\" y=\"{F(entity.Y)}\" width=\"{F(entity.Width)}\" height=\"{F(ErDiagramLayout.HeaderHeight)}\" " +
                    "rx=\"6\" fill=\"#f8fafc\" stroke=\"#cbd5e1\" stroke-width=\"1\"/>");
                svg.Append($"<text class=\"svg-er-title\" x=\"{F(entity.X + entity.Width / 2.0)}\" y=\"{F(entity.Y + 20)}\" " +
                    "text-anchor=\"middle\" fill=\"#0f172a\" " + $"font-family=\"{MermaidSvgText.SansFont}\" " +
                    $"font-size=\"12.5\" font-weight=\"600\">{E(entity.Label)}</text>");
                for (var r = 0; r < entity.Attributes.Count; r++) {
                    var attr = entity.Attributes[r];
                    var rowY = entity.Y + ErDiagramLayout.HeaderHeight + r * ErDiagramLayout.RowHeight;
                    if (r > 0) {
                        svg.Append($"<line class=\"svg-er-sep\" x1=\"{F(entity.X)}\" y1=\"{F(rowY)}\" x2=\"{F(entity.X + entity.Width)}\" y2=\"{F(rowY)}\" " +
                            "stroke=\"#e2e8f0\" stroke-width=\"1\"/>");
                    }
                    var textY = rowY + 16.0;
                    svg.Append($"<text class=\"svg-er-attr\" x=\"{F(entity.X + 10)}\" y=\"{F(textY)}\" fill=\"#475569\" " +
                        $"font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"11\">{E(attr.Type)} {E(attr.Name)}</text>");
                    if (!string.IsNullOrEmpty(attr.Keys)) {
                        svg.Append($"<text class=\"svg-er-key\" x=\"{F(entity.X + entity.Width - 10)}\" y=\"{F(textY)}\" text-anchor=\"end\" " +
                            $"fill=\"#92400e\" font-family=\"{MermaidSvgText.MonoFont}\" " +
                            $"font-size=\"10\" font-weight=\"600\">{E(attr.Keys)}</text>");
                    }
                }
                svg.Append("</g>");
            }
        }
        private static string FormatCardinality(string connector) => connector switch {
                "||--o{" => "1..*", "|o--o{" => "0..1..*", "||--o|" => "1..0..1", "|o--o|" => "0..1..0..1", "}o--o{" => "*..*", _ => connector,
            };
    }

    internal static class MermaidErRenderer {
        internal static string Render(string[] rawLines) {
            var model = ErDiagramParser.Parse(rawLines);
            var (canvasWidth, canvasHeight) = ErDiagramLayout.Apply(model);
            return ErDiagramSvgWriter.Write(model, canvasWidth, canvasHeight);
        }
    }

    internal sealed record FlowchartEdge(string SourceId, string TargetId, string? Label, bool IsDotted);

    internal sealed class FlowNode {
        public FlowNode(string id, string label) { Id = id; Label = label; }
        public string Id { get; } public string Label { get; set; }
        public bool IsStadium { get; set; } public string? ClassName { get; set; }
        public FlowSubgraph? Subgraph { get; set; } public double X { get; set; }
        public double Y { get; set; } public double Width { get; set; }
        public double Height { get; set; }
    }

    internal sealed class FlowSubgraph {
        public FlowSubgraph(string id, string label) { Id = id; Label = label; }
        public string Id { get; } public string Label { get; }
        public List<FlowNode> Nodes { get; } = new(); public double X { get; set; }
        public double Y { get; set; } public double Width { get; set; }
        public double Height { get; set; }
    }

    internal sealed class FlowchartModel {
        public bool IsLeftToRight { get; set; } public string? AccTitle { get; set; }
        public string? AccDescr { get; set; } public Dictionary<string, FlowNode> Nodes { get; } = new(StringComparer.Ordinal);
        public List<FlowNode> NodeOrder { get; } = new(); public List<FlowSubgraph> Subgraphs { get; } = new();
        public List<FlowchartEdge> Edges { get; } = new(); public Dictionary<string, StyleProps> ClassDefs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, StyleProps> NodeStyles { get; } = new(StringComparer.Ordinal); public Dictionary<int, StyleProps> LinkStyles { get; } = new();
        public FlowSubgraph? CurrentSubgraph { get; set; }
    }

    internal static class FlowchartParser {
        internal static FlowchartModel Parse(string[] rawLines) {
            var model = new FlowchartModel();
            foreach (var raw in rawLines) {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("%%", StringComparison.Ordinal)) continue;
                if (line.StartsWith("flowchart ", StringComparison.Ordinal) || line.StartsWith("graph ", StringComparison.Ordinal)) {
                    var dir = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "TD";
                    model.IsLeftToRight = string.Equals(dir, "LR", StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(dir, "RL", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (line.StartsWith("accTitle:", StringComparison.Ordinal)) {
                    model.AccTitle = MermaidEntityDecoder.Decode(line["accTitle:".Length..].Trim());
                    continue;
                }
                if (line.StartsWith("accDescr:", StringComparison.Ordinal)) {
                    model.AccDescr = MermaidEntityDecoder.Decode(line["accDescr:".Length..].Trim());
                    continue;
                }
                if (line.StartsWith("subgraph ", StringComparison.Ordinal)) {
                    var rest = line["subgraph ".Length..].Trim();
                    MermaidNodeSyntax.ParseIdAndLabel(rest, out var sgId, out var sgLabel, out _, out _);
                    var sg = new FlowSubgraph(sgId, MermaidEntityDecoder.Decode(sgLabel));
                    model.Subgraphs.Add(sg);
                    model.CurrentSubgraph = sg;
                    continue;
                }
                if (string.Equals(line, "end", StringComparison.Ordinal)) { model.CurrentSubgraph = null; continue; }
                if (line.StartsWith("classDef ", StringComparison.Ordinal)) {
                    var rest = line["classDef ".Length..].Trim();
                    var spaceIdx = rest.IndexOf(' ');
                    if (spaceIdx > 0) { var className = rest[..spaceIdx].Trim(); model.ClassDefs[className] = ParseStyleProps(rest[(spaceIdx + 1)..]); }
                    continue;
                }
                if (line.StartsWith("style ", StringComparison.Ordinal)) {
                    var rest = line["style ".Length..].Trim();
                    var spaceIdx = rest.IndexOf(' ');
                    if (spaceIdx > 0) { var targetId = rest[..spaceIdx].Trim(); model.NodeStyles[targetId] = ParseStyleProps(rest[(spaceIdx + 1)..]); }
                    continue;
                }
                if (line.StartsWith("linkStyle ", StringComparison.Ordinal)) {
                    var rest = line["linkStyle ".Length..].Trim();
                    var spaceIdx = rest.IndexOf(' ');
                    if (spaceIdx > 0 && int.TryParse(rest[..spaceIdx].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var edgeIdx))
                        model.LinkStyles[edgeIdx] = ParseStyleProps(rest[(spaceIdx + 1)..]);
                    continue;
                }
                if (TryParseEdge(line, out var srcSpec, out var dstSpec, out var edgeLabel, out var isDotted)) {
                    var srcNode = EnsureNode(srcSpec, model);
                    var dstNode = EnsureNode(dstSpec, model);
                    model.Edges.Add(new FlowchartEdge(srcNode.Id, dstNode.Id, edgeLabel is null ? null : MermaidEntityDecoder.Decode(edgeLabel), isDotted));
                    continue;
                }
                EnsureNode(line, model);
            }
            return model;
        }
        private static FlowNode EnsureNode(string spec, FlowchartModel model) {
            MermaidNodeSyntax.ParseIdAndLabel(spec, out var id, out var rawLabel, out var isStadium, out var className);
            var decodedLabel = MermaidEntityDecoder.Decode(rawLabel);
            if (!model.Nodes.TryGetValue(id, out var node)) {
                node = new FlowNode(id, decodedLabel) { IsStadium = isStadium, ClassName = className, Subgraph = model.CurrentSubgraph, };
                model.Nodes[id] = node;
                model.NodeOrder.Add(node);
                model.CurrentSubgraph?.Nodes.Add(node);
            } else {
                if (!string.Equals(rawLabel, id, StringComparison.Ordinal)) node.Label = decodedLabel;
                if (isStadium) node.IsStadium = true;
                if (className is not null) node.ClassName = className;
                if (node.Subgraph is null && model.CurrentSubgraph is not null) {
                    node.Subgraph = model.CurrentSubgraph;
                    model.CurrentSubgraph.Nodes.Add(node);
                }
            }
            return node;
        }
        private static bool TryParseEdge(string line, out string srcSpec, out string dstSpec, out string? label, out bool isDotted) {
            srcSpec = "";
            dstSpec = "";
            label = null;
            isDotted = false;
            var arrowIdx = line.IndexOf("-.->", StringComparison.Ordinal);
            var arrowLen = 4;
            if (arrowIdx >= 0) {
                isDotted = true;
            } else { arrowIdx = line.IndexOf("-->", StringComparison.Ordinal); arrowLen = 3; }
            if (arrowIdx <= 0) return false;
            srcSpec = line[..arrowIdx].Trim();
            var rhs = line[(arrowIdx + arrowLen)..].Trim();
            if (rhs.StartsWith('|')) {
                var closePipe = rhs.IndexOf('|', 1);
                if (closePipe > 0) { label = rhs[1..closePipe]; rhs = rhs[(closePipe + 1)..].Trim(); }
            }
            dstSpec = rhs;
            return srcSpec.Length > 0 && dstSpec.Length > 0;
        }
        private static StyleProps ParseStyleProps(string raw) {
            var props = new StyleProps();
            var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts) {
                var colon = part.IndexOf(':');
                if (colon <= 0) continue;
                var key = part[..colon].Trim();
                var val = part[(colon + 1)..].Trim();
                switch (key) {
                    case "fill": props.Fill = val; break;
                    case "stroke": props.Stroke = val; break;
                    case "stroke-width":
                        props.StrokeWidth = val.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? val[..^2]
                            : val;
                        break;
                    case "stroke-dasharray": props.StrokeDasharray = val; break;
                    case "color": props.Color = val; break;
                }
            }
            return props;
        }
    }

    internal static class FlowchartLayout {
        internal const double CharWidth = 7.8; internal const double NodeHeight = 40.0;
        private const double NodeMinWidth = 116.0; private const double NodeHorizontalPadding = 32.0;
        private const double MaxRowWidth = 1200.0; private const double InnerRowGap = 24.0;
        private const double OuterMargin = 24.0; private const double SubColumnGap = 24.0;
        private const double InnerVGap = 16.0; private const double SgPadX = 20.0;
        private const double SgPadTop = 40.0; private const double SgPadBottom = 20.0;
        internal static (IReadOnlyList<string> Lines, double Width, double Height) MeasureEdgeLabel(string? label) {
            if (string.IsNullOrWhiteSpace(label)) return (Array.Empty<string>(), 0.0, 0.0);
            var normalized = label.Trim();
            IReadOnlyList<string> lines;
            if (normalized.Length <= 30) {
                lines = new[] { normalized };
            } else {
                var splitAt = FindWrapSplit(normalized, 34);
                string line1;
                string rest;
                if (splitAt > 0) {
                    line1 = normalized[..splitAt].TrimEnd();
                    rest = normalized[splitAt..].TrimStart();
                } else { line1 = normalized[..32].TrimEnd(); rest = normalized[32..].TrimStart(); }
                if (string.IsNullOrEmpty(rest)) {
                    lines = new[] { TruncateLine(line1, 36) };
                } else
                    lines = new[] { TruncateLine(line1, 34), TruncateLine(rest, 36) };
            }
            var maxLen = lines.Max(l => l.Length);
            var width = Math.Max(48.0, Math.Ceiling(maxLen * 6.8 + 16.0));
            var height = lines.Count == 1 ? 20.0 : 36.0;
            return (lines, width, height);
        }
        private static int FindWrapSplit(string text, int maxFirstLine) {
            var ideal = Math.Min(maxFirstLine, text.Length / 2 + 4);
            var best = -1;
            var bestDist = int.MaxValue;
            for (var i = 10; i <= Math.Min(maxFirstLine, text.Length - 4); i++) {
                var ch = text[i];
                if (ch is ' ' or ',' or '/' or '-') {
                    var split = ch == ' ' ? i : i + 1;
                    var dist = Math.Abs(split - ideal);
                    if (dist < bestDist) { bestDist = dist; best = split; }
                } else if (ch == '→' && i > 10) {
                    var dist = Math.Abs(i - ideal);
                    if (dist < bestDist) { bestDist = dist; best = i; }
                }
            }
            return best;
        }
        private static string TruncateLine(string text, int maxChars) => text.Length <= maxChars ? text : text[..(maxChars - 1)].TrimEnd() + "…";
        internal static (double Width, double Height) Apply(FlowchartModel model) {
            foreach (var node in model.NodeOrder) {
                var textWidth = node.Label.Length * CharWidth + NodeHorizontalPadding;
                node.Width = Math.Max(NodeMinWidth, Math.Ceiling(textWidth));
                node.Height = NodeHeight;
            }
            return Layout(model.IsLeftToRight, model.NodeOrder, model.Subgraphs, model.Edges);
        }
        private static (double Width, double Height) Layout(bool isLeftToRight, List<FlowNode> nodeOrder, List<FlowSubgraph> subgraphs,
            List<FlowchartEdge> edges) {
            const double hGap = 40.0;
            const double vGap = 44.0;
            if (nodeOrder.Count == 0) return (240.0, 80.0);
            var populatedSubgraphs = subgraphs.Where(s => s.Nodes.Count > 0).ToList();
            if (!isLeftToRight && populatedSubgraphs.Count > 0) return LayoutTopDownBands(nodeOrder, populatedSubgraphs, edges, hGap, 56.0);
            if (isLeftToRight && populatedSubgraphs.Count >= 2 && nodeOrder.All(n => n.Subgraph is not null))
                return LayoutLeftToRightSubgraphs(nodeOrder, populatedSubgraphs, edges);
            if (isLeftToRight && populatedSubgraphs.Count > 0 && nodeOrder.Any(n => n.Subgraph is null))
                return LayoutLeftToRightMap(nodeOrder, populatedSubgraphs, edges);
            return LayoutByRank(isLeftToRight, nodeOrder, populatedSubgraphs, edges, hGap, vGap);
        }
        private static List<List<FlowNode>> WrapIntoRows(IReadOnlyList<FlowNode> nodes, double hGap, double maxRowWidth = MaxRowWidth) {
            var rows = new List<List<FlowNode>>();
            if (nodes.Count == 0) return rows;
            var currentRow = new List<FlowNode>();
            var currentWidth = 0.0;
            foreach (var node in nodes) {
                var addedWidth = currentRow.Count == 0 ? node.Width : hGap + node.Width;
                if (currentRow.Count > 0 && currentWidth + addedWidth > maxRowWidth) {
                    rows.Add(currentRow);
                    currentRow = new List<FlowNode> { node };
                    currentWidth = node.Width;
                } else { currentRow.Add(node); currentWidth += addedWidth; }
            }
            if (currentRow.Count > 0) rows.Add(currentRow);
            return rows;
        }
        private static (double Width, double Height) LayoutTopDownBands(List<FlowNode> nodeOrder,
            List<FlowSubgraph> populatedSubgraphs, List<FlowchartEdge> edges, double hGap, double vGap) {
            var ungrouped = nodeOrder.Where(n => n.Subgraph is null).ToList();
            var bands = populatedSubgraphs.Select(s => s.Nodes.ToList()).ToList();
            if (ungrouped.Count > 0) bands.Add(ungrouped);
            OrderByBarycenter(bands, edges);
            var sgWrappedRows = new List<List<List<FlowNode>>>(populatedSubgraphs.Count);
            var rowWidths = new List<double>();
            for (var i = 0; i < populatedSubgraphs.Count; i++) {
                var sg = populatedSubgraphs[i];
                sg.Nodes.Clear();
                sg.Nodes.AddRange(bands[i]);
                var wrapped = WrapIntoRows(sg.Nodes, hGap);
                sgWrappedRows.Add(wrapped);
                var nodesWidth = wrapped.Select(r => r.Sum(n => n.Width) + Math.Max(0, r.Count - 1) * hGap).DefaultIfEmpty(0.0).Max();
                var labelWidth = sg.Label.Length * CharWidth + 36.0;
                rowWidths.Add(Math.Max(nodesWidth + SgPadX * 2, labelWidth));
            }
            var ungroupedRows = ungrouped.Count > 0 ? WrapIntoRows(bands[^1], hGap) : new List<List<FlowNode>>();
            if (ungroupedRows.Count > 0) {
                var ungroupedWidth = ungroupedRows.Select(r => r.Sum(n => n.Width) + Math.Max(0, r.Count - 1) * hGap).DefaultIfEmpty(0.0).Max();
                rowWidths.Add(ungroupedWidth);
            }
            var maxRowWidth = Math.Max(260.0, rowWidths.DefaultIfEmpty(260.0).Max());
            var canvasWidth = maxRowWidth + OuterMargin * 2;
            var currentY = OuterMargin;
            for (var i = 0; i < populatedSubgraphs.Count; i++) {
                var sg = populatedSubgraphs[i];
                var rows = sgWrappedRows[i];
                var rowGap = InnerRowGap;
                if (rows.Count > 1) {
                    var rowOf = new Dictionary<string, int>(StringComparer.Ordinal);
                    for (var rIdx = 0; rIdx < rows.Count; rIdx++) {
                        foreach (var n in rows[rIdx]) rowOf[n.Id] = rIdx;
                    }
                    if (edges.Any(e => rowOf.TryGetValue(e.SourceId, out var r1) && rowOf.TryGetValue(e.TargetId, out var r2) && r1 != r2)) rowGap = 44.0;
                }
                var sgWidth = rowWidths[i];
                sg.X = (canvasWidth - sgWidth) / 2.0;
                sg.Y = currentY;
                sg.Width = sgWidth;
                var rowsHeight = rows.Count * NodeHeight + Math.Max(0, rows.Count - 1) * rowGap;
                sg.Height = SgPadTop + rowsHeight + SgPadBottom;
                var nodeY = sg.Y + SgPadTop;
                foreach (var row in rows) {
                    var totalNodesW = row.Sum(n => n.Width) + Math.Max(0, row.Count - 1) * hGap;
                    var startX = sg.X + (sg.Width - totalNodesW) / 2.0;
                    foreach (var node in row) { node.X = startX; node.Y = nodeY; startX += node.Width + hGap; }
                    nodeY += NodeHeight + rowGap;
                }
                currentY += sg.Height + vGap;
            }
            if (ungroupedRows.Count > 0) {
                for (var rIdx = 0; rIdx < ungroupedRows.Count; rIdx++) {
                    var row = ungroupedRows[rIdx];
                    var totalNodesW = row.Sum(n => n.Width) + Math.Max(0, row.Count - 1) * hGap;
                    var startX = (canvasWidth - totalNodesW) / 2.0;
                    foreach (var node in row) { node.X = startX; node.Y = currentY; startX += node.Width + hGap; }
                    currentY += NodeHeight + (rIdx < ungroupedRows.Count - 1 ? InnerRowGap : vGap);
                }
            }
            var canvasHeight = Math.Max(100.0, currentY - vGap + OuterMargin);
            return (canvasWidth, canvasHeight);
        }
        private static (double Width, double Height) LayoutLeftToRightSubgraphs(List<FlowNode> nodeOrder,
            List<FlowSubgraph> populatedSubgraphs, List<FlowchartEdge> edges) {
            var columns = populatedSubgraphs.Select(s => s.Nodes.ToList()).ToList();
            OrderByBarycenter(columns, edges);
            var colSubCols = new List<List<List<FlowNode>>>(populatedSubgraphs.Count);
            var sgWidths = new double[populatedSubgraphs.Count];
            var sgHeights = new double[populatedSubgraphs.Count];
            var maxSgHeight = 0.0;
            for (var i = 0; i < populatedSubgraphs.Count; i++) {
                var sg = populatedSubgraphs[i];
                sg.Nodes.Clear();
                sg.Nodes.AddRange(columns[i]);
                var subCols = SplitColumnIfTall(columns[i], threshold: 10);
                colSubCols.Add(subCols);
                var innerW = subCols.Sum(sc => sc.Max(n => n.Width)) + Math.Max(0, subCols.Count - 1) * SubColumnGap;
                var maxRows = subCols.Max(sc => sc.Count);
                var innerH = maxRows * NodeHeight + Math.Max(0, maxRows - 1) * InnerVGap;
                sgWidths[i] = Math.Max(innerW + SgPadX * 2, sg.Label.Length * CharWidth + 36.0);
                sgHeights[i] = SgPadTop + innerH + SgPadBottom;
                if (sgHeights[i] > maxSgHeight) maxSgHeight = sgHeights[i];
            }
            var colGapAfter = ComputeCrossColumnGaps(columns, edges, minGap: 96.0, maxGap: 230.0);
            var currentX = OuterMargin;
            for (var i = 0; i < populatedSubgraphs.Count; i++) {
                var sg = populatedSubgraphs[i];
                var subCols = colSubCols[i];
                sg.X = currentX;
                sg.Y = OuterMargin + (maxSgHeight - sgHeights[i]) / 2.0;
                sg.Width = sgWidths[i];
                sg.Height = sgHeights[i];
                var innerW = subCols.Sum(sc => sc.Max(n => n.Width)) + Math.Max(0, subCols.Count - 1) * SubColumnGap;
                var subX = sg.X + (sg.Width - innerW) / 2.0;
                var maxRows = subCols.Max(sc => sc.Count);
                var innerHeight = maxRows * NodeHeight + Math.Max(0, maxRows - 1) * InnerVGap;
                foreach (var subCol in subCols) {
                    var scW = subCol.Max(n => n.Width);
                    var scH = subCol.Count * NodeHeight + Math.Max(0, subCol.Count - 1) * InnerVGap;
                    var y = sg.Y + SgPadTop + (innerHeight - scH) / 2.0;
                    foreach (var node in subCol) { node.X = subX + (scW - node.Width) / 2.0; node.Y = y; y += NodeHeight + InnerVGap; }
                    subX += scW + SubColumnGap;
                }
                currentX += sg.Width + (i < populatedSubgraphs.Count - 1 ? colGapAfter[i] : 0.0);
            }
            var canvasWidth = Math.Max(260.0, currentX + OuterMargin);
            var canvasHeight = Math.Max(120.0, maxSgHeight + OuterMargin * 2);
            return (canvasWidth, canvasHeight);
        }
        private static (double Width, double Height) LayoutLeftToRightMap(List<FlowNode> nodeOrder,
            List<FlowSubgraph> populatedSubgraphs, List<FlowchartEdge> edges) {
            var subgraphNodeIds = populatedSubgraphs.SelectMany(s => s.Nodes).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var rightIds = edges.Where(e => subgraphNodeIds.Contains(e.SourceId) && !subgraphNodeIds.Contains(e.TargetId))
                .Select(e => e.TargetId).ToHashSet(StringComparer.Ordinal);
            var leftIds = edges.Where(e => !subgraphNodeIds.Contains(e.SourceId) && subgraphNodeIds.Contains(e.TargetId))
                .Select(e => e.SourceId).ToHashSet(StringComparer.Ordinal);
            var nodesById = nodeOrder.ToDictionary(n => n.Id, StringComparer.Ordinal);
            foreach (var bothId in leftIds.Intersect(rightIds, StringComparer.Ordinal).ToList()) {
                if (nodesById.TryGetValue(bothId, out var n) && (n.IsStadium || string.Equals(n.ClassName, "clsHandler", StringComparison.Ordinal))) {
                    leftIds.Remove(bothId);
                } else
                    rightIds.Remove(bothId);
            }
            foreach (var n in nodeOrder.Where(n => n.Subgraph is null)) {
                if (!leftIds.Contains(n.Id) && !rightIds.Contains(n.Id)) {
                    if (n.IsStadium || string.Equals(n.ClassName, "clsHandler", StringComparison.Ordinal)) rightIds.Add(n.Id);
                    else leftIds.Add(n.Id);
                }
            }
            var leftNodes = nodeOrder.Where(n => leftIds.Contains(n.Id)).ToList();
            var middleNodes = populatedSubgraphs.SelectMany(s => s.Nodes).ToList();
            var rightNodes = nodeOrder.Where(n => rightIds.Contains(n.Id)).ToList();
            var columns = new List<List<FlowNode>>();
            if (leftNodes.Count > 0) columns.Add(leftNodes);
            columns.Add(middleNodes);
            if (rightNodes.Count > 0) columns.Add(rightNodes);
            OrderByBarycenter(columns, edges);
            var colGapAfter = ComputeCrossColumnGaps(columns, edges, minGap: 96.0, maxGap: 230.0);
            var colIdx = 0;
            var middleOrder = columns[leftNodes.Count > 0 ? 1 : 0]
                .Select((n, idx) => (n.Id, idx)).ToDictionary(x => x.Id, x => x.idx, StringComparer.Ordinal);
            foreach (var sg in populatedSubgraphs) {
                var sorted = sg.Nodes.OrderBy(n => middleOrder.GetValueOrDefault(n.Id, 0)).ToList();
                sg.Nodes.Clear();
                sg.Nodes.AddRange(sorted);
            }
            var sgColWidth = populatedSubgraphs.Select(sg => Math.Max(sg.Nodes.Max(n => n.Width) + SgPadX * 2, sg.Label.Length * CharWidth + 36.0))
                .DefaultIfEmpty(200.0).Max();
            var middleHeight = populatedSubgraphs.Sum(sg => SgPadTop + sg.Nodes.Count * NodeHeight + Math.Max(0, sg.Nodes.Count - 1) * InnerVGap + SgPadBottom)
                + Math.Max(0, populatedSubgraphs.Count - 1) * 24.0;
            var currentX = OuterMargin;
            if (leftNodes.Count > 0) {
                var leftWidth = leftNodes.Max(n => n.Width);
                var leftH = leftNodes.Count * NodeHeight + Math.Max(0, leftNodes.Count - 1) * InnerVGap;
                var y = OuterMargin + Math.Max(SgPadTop, (middleHeight - leftH) / 2.0);
                foreach (var node in leftNodes) { node.X = currentX + (leftWidth - node.Width) / 2.0; node.Y = y; y += NodeHeight + InnerVGap; }
                currentX += leftWidth + colGapAfter[colIdx++];
            }
            var sgY = OuterMargin;
            foreach (var sg in populatedSubgraphs) {
                sg.X = currentX;
                sg.Y = sgY;
                sg.Width = sgColWidth;
                var nodesH = sg.Nodes.Count * NodeHeight + Math.Max(0, sg.Nodes.Count - 1) * InnerVGap;
                sg.Height = SgPadTop + nodesH + SgPadBottom;
                var ny = sg.Y + SgPadTop;
                foreach (var node in sg.Nodes) { node.X = sg.X + (sg.Width - node.Width) / 2.0; node.Y = ny; ny += NodeHeight + InnerVGap; }
                sgY += sg.Height + 24.0;
            }
            currentX += sgColWidth;
            if (rightNodes.Count > 0) {
                currentX += colGapAfter[colIdx];
                var rightWidth = rightNodes.Max(n => n.Width);
                var rightH = rightNodes.Count * NodeHeight + Math.Max(0, rightNodes.Count - 1) * InnerVGap;
                var y = OuterMargin + Math.Max(SgPadTop, (middleHeight - rightH) / 2.0);
                foreach (var node in rightNodes) { node.X = currentX + (rightWidth - node.Width) / 2.0; node.Y = y; y += NodeHeight + InnerVGap; }
                currentX += rightWidth;
            }
            var canvasWidth = currentX + OuterMargin;
            var maxNodeBottom = nodeOrder.Max(n => n.Y + n.Height);
            var maxSgBottom = populatedSubgraphs.Max(s => s.Y + s.Height);
            var canvasHeight = Math.Max(maxNodeBottom, maxSgBottom) + OuterMargin;
            return (canvasWidth, canvasHeight);
        }
        private static (double Width, double Height) LayoutByRank(bool isLeftToRight, List<FlowNode> nodeOrder, List<FlowSubgraph> populatedSubgraphs,
            List<FlowchartEdge> edges, double hGap, double vGap) {
            var ranks = ComputeRanks(nodeOrder, edges);
            var rankGroups = nodeOrder.GroupBy(n => ranks[n.Id]).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
            OrderByBarycenter(rankGroups, edges);
            if (!isLeftToRight) {
                var wrappedRanks = rankGroups.Select(g => WrapIntoRows(g, hGap)).ToList();
                var maxWidth = wrappedRanks.SelectMany(rows => rows).Select(r => r.Sum(n => n.Width) + Math.Max(0, r.Count - 1) * hGap).DefaultIfEmpty(200.0)
                    .Max();
                var canvasWidth = Math.Max(220.0, maxWidth + OuterMargin * 2);
                var y = OuterMargin;
                foreach (var rows in wrappedRanks) {
                    for (var rIdx = 0; rIdx < rows.Count; rIdx++) {
                        var row = rows[rIdx];
                        var rowW = row.Sum(n => n.Width) + Math.Max(0, row.Count - 1) * hGap;
                        var x = (canvasWidth - rowW) / 2.0;
                        foreach (var node in row) { node.X = x; node.Y = y; x += node.Width + hGap; }
                        y += NodeHeight + (rIdx < rows.Count - 1 ? InnerRowGap : vGap);
                    }
                }
                var canvasHeight = Math.Max(80.0, y - vGap + OuterMargin);
                return (canvasWidth, canvasHeight);
            }
            var hasSubgraphs = populatedSubgraphs.Count > 0;
            var padX = hasSubgraphs ? SgPadX : 0.0;
            var padTop = hasSubgraphs ? SgPadTop : 0.0;
            var padBottom = hasSubgraphs ? SgPadBottom : 0.0;
            var splitRanks = rankGroups.Select(g => SplitColumnIfTall(g, threshold: 14)).ToList();
            var maxHeight = splitRanks.Select(subCols => {
                    var maxRows = subCols.Max(sc => sc.Count);
                    return maxRows * NodeHeight + Math.Max(0, maxRows - 1) * 18.0;
                }).DefaultIfEmpty(NodeHeight).Max();
            var colGapAfter = ComputeCrossColumnGaps(rankGroups, edges, minGap: 96.0, maxGap: 260.0);
            var canvasHeightLr = Math.Max(100.0, maxHeight + padTop + padBottom + OuterMargin * 2);
            var xLr = OuterMargin + padX;
            for (var r = 0; r < splitRanks.Count; r++) {
                var subCols = splitRanks[r];
                var totalRankWidth = subCols.Sum(sc => sc.Max(n => n.Width)) + Math.Max(0, subCols.Count - 1) * SubColumnGap;
                var subX = xLr;
                foreach (var subCol in subCols) {
                    var scW = subCol.Max(n => n.Width);
                    var colH = subCol.Count * NodeHeight + Math.Max(0, subCol.Count - 1) * 18.0;
                    var y = hasSubgraphs ? OuterMargin + padTop + (maxHeight - colH) / 2.0 : (canvasHeightLr - colH) / 2.0;
                    foreach (var node in subCol) { node.X = subX + (scW - node.Width) / 2.0; node.Y = y; y += NodeHeight + 18.0; }
                    subX += scW + SubColumnGap;
                }
                xLr += totalRankWidth + (r < splitRanks.Count - 1 ? colGapAfter[r] : 0.0);
            }
            if (hasSubgraphs) {
                foreach (var sg in populatedSubgraphs) {
                    var minX = sg.Nodes.Min(n => n.X);
                    var maxX = sg.Nodes.Max(n => n.X + n.Width);
                    var minY = sg.Nodes.Min(n => n.Y);
                    var maxY = sg.Nodes.Max(n => n.Y + n.Height);
                    var labelW = sg.Label.Length * CharWidth + 36.0;
                    sg.X = minX - SgPadX;
                    sg.Y = minY - SgPadTop;
                    sg.Width = Math.Max(maxX - minX + SgPadX * 2, labelW);
                    sg.Height = (maxY - minY) + SgPadTop + SgPadBottom;
                }
                var minSgX = populatedSubgraphs.Min(s => s.X);
                if (minSgX < OuterMargin) {
                    var shift = OuterMargin - minSgX;
                    foreach (var n in nodeOrder) n.X += shift;
                    foreach (var s in populatedSubgraphs) s.X += shift;
                }
                var rightEdge = Math.Max(nodeOrder.Max(n => n.X + n.Width), populatedSubgraphs.Max(s => s.X + s.Width));
                var bottomEdge = Math.Max(nodeOrder.Max(n => n.Y + n.Height), populatedSubgraphs.Max(s => s.Y + s.Height));
                return (Math.Max(240.0, rightEdge + OuterMargin), Math.Max(100.0, bottomEdge + OuterMargin));
            }
            var canvasWidthLr = Math.Max(240.0, xLr + OuterMargin);
            return (canvasWidthLr, canvasHeightLr);
        }
        private static List<List<FlowNode>> SplitColumnIfTall(List<FlowNode> column, int threshold) {
            if (column.Count <= threshold)
                return new List<List<FlowNode>> { column };
            var mid = (column.Count + 1) / 2;
            return new List<List<FlowNode>> { column.Take(mid).ToList(), column.Skip(mid).ToList(), };
        }
        private static double[] ComputeCrossColumnGaps(IReadOnlyList<List<FlowNode>> columns, IReadOnlyList<FlowchartEdge> edges, double minGap,
            double maxGap) {
            var count = Math.Max(0, columns.Count - 1);
            var gaps = new double[count];
            if (count == 0) return gaps;
            var colOf = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var c = 0; c < columns.Count; c++) {
                foreach (var node in columns[c]) colOf[node.Id] = c;
            }
            for (var c = 0; c < count; c++) gaps[c] = minGap;
            foreach (var edge in edges) {
                if (!colOf.TryGetValue(edge.SourceId, out var c1) || !colOf.TryGetValue(edge.TargetId, out var c2) || c1 == c2) continue;
                var (_, pillW, _) = MeasureEdgeLabel(edge.Label);
                if (pillW <= 0) continue;
                var lo = Math.Min(c1, c2);
                var hi = Math.Max(c1, c2);
                var needed = Math.Clamp(pillW + 52.0, minGap, maxGap);
                if (hi - lo == 1) {
                    if (needed > gaps[lo]) gaps[lo] = needed;
                } else {
                    var perCut = Math.Clamp(pillW / (hi - lo) + 42.0, minGap, maxGap);
                    for (var c = lo; c < hi; c++) { if (perCut > gaps[c]) gaps[c] = perCut; }
                }
            }
            return gaps;
        }
        private static void OrderByBarycenter(IReadOnlyList<List<FlowNode>> groups, IReadOnlyList<FlowchartEdge> edges) {
            if (groups.Count < 2 || edges.Count == 0) return;
            var groupOf = new Dictionary<string, int>(StringComparer.Ordinal);
            var neighbors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var g = 0; g < groups.Count; g++) {
                foreach (var n in groups[g]) { groupOf[n.Id] = g; neighbors[n.Id] = new List<string>(); }
            }
            foreach (var e in edges) {
                if (neighbors.TryGetValue(e.SourceId, out var srcList) && neighbors.TryGetValue(e.TargetId, out var dstList) &&
                    !string.Equals(e.SourceId, e.TargetId, StringComparison.Ordinal)) { srcList.Add(e.TargetId); dstList.Add(e.SourceId); }
            }
            var normPos = new Dictionary<string, double>(StringComparer.Ordinal);
            void RefreshPositions(int gIdx) {
                var grp = groups[gIdx];
                var denom = Math.Max(1, grp.Count - 1);
                for (var i = 0; i < grp.Count; i++) normPos[grp[i].Id] = grp.Count == 1 ? 0.5 : (double)i / denom;
            }
            for (var g = 0; g < groups.Count; g++) RefreshPositions(g);
            void ReorderGroup(int gIdx, Func<int, bool> neighborFilter) {
                var grp = groups[gIdx];
                if (grp.Count <= 1) return;
                var scored = grp.Select((node, origIdx) => {
                    var nbrCoords = neighbors[node.Id]
                        .Where(id => groupOf.TryGetValue(id, out var ng) && neighborFilter(ng)).Select(id => normPos[id]).ToList();
                    var key = nbrCoords.Count > 0 ? nbrCoords.Average() : normPos[node.Id] + 0.0001 * origIdx;
                    return (node, key, origIdx);
                }).OrderBy(x => x.key).ThenBy(x => x.origIdx).Select(x => x.node).ToList();
                grp.Clear();
                grp.AddRange(scored);
                RefreshPositions(gIdx);
            }
            for (var sweep = 0; sweep < 2; sweep++) {
                for (var g = 1; g < groups.Count; g++) { var cur = g; ReorderGroup(g, ng => ng < cur); }
                for (var g = groups.Count - 2; g >= 0; g--) { var cur = g; ReorderGroup(g, ng => ng > cur); }
            }
        }
        private static Dictionary<string, int> ComputeRanks(List<FlowNode> nodeOrder, List<FlowchartEdge> edges) {
            var ranks = nodeOrder.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
            var outgoing = nodeOrder.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.Ordinal);
            foreach (var edge in edges) {
                if (outgoing.TryGetValue(edge.SourceId, out var list) && ranks.ContainsKey(edge.TargetId) &&
                    !string.Equals(edge.SourceId, edge.TargetId, StringComparison.Ordinal))
                    list.Add(edge.TargetId);
            }
            // Break cycles via iterative 3-color DFS so cyclic edges do not inflate ranks to N - 1.
            var color = new Dictionary<string, int>(nodeOrder.Count, StringComparer.Ordinal);
            var dagOutgoing = nodeOrder.ToDictionary(n => n.Id, _ => new List<string>(), StringComparer.Ordinal);
            var stack = new Stack<(string NodeId, int NextIdx)>();
            foreach (var start in nodeOrder) {
                if (color.ContainsKey(start.Id)) continue;
                color[start.Id] = 1;
                stack.Push((start.Id, 0));
                while (stack.Count > 0) {
                    var (u, idx) = stack.Pop();
                    var neighbors = outgoing[u];
                    if (idx < neighbors.Count) {
                        stack.Push((u, idx + 1));
                        var v = neighbors[idx];
                        if (!color.TryGetValue(v, out var vColor)) {
                            dagOutgoing[u].Add(v);
                            color[v] = 1;
                            stack.Push((v, 0));
                        } else if (vColor == 2)
                            dagOutgoing[u].Add(v);
                    } else
                        color[u] = 2;
                }
            }
            var inDegree = nodeOrder.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
            foreach (var kv in dagOutgoing)
                foreach (var target in kv.Value) inDegree[target]++;
            var queue = new Queue<string>(nodeOrder.Count);
            foreach (var node in nodeOrder)
                if (inDegree[node.Id] == 0) queue.Enqueue(node.Id);
            while (queue.Count > 0) {
                var u = queue.Dequeue();
                var nextRank = ranks[u] + 1;
                foreach (var targetId in dagOutgoing[u]) {
                    if (nextRank < nodeOrder.Count && ranks[targetId] < nextRank) ranks[targetId] = nextRank;
                    if (--inDegree[targetId] == 0) queue.Enqueue(targetId);
                }
            }
            return ranks;
        }
    }

    internal static class FlowchartSvgWriter {
        private const double NodeBoxMargin = 4.0; private const double PillGap = 4.0;
        private const double CanvasPad = 6.0;
        private static readonly double[] CandidateTs = { 0.50, 0.36, 0.64, 0.25, 0.75, 0.18, 0.82 };
        private static readonly double[] CandidateDys = { 0.0, -24.0, 24.0, -44.0, 44.0, -64.0, 64.0 };

        private enum PortSide { Left, Right, Top, Bottom, }

        private sealed record PlannedEdge(int Index, FlowNode Source, FlowNode Target, FlowchartEdge Edge, StyleProps? LinkStyle, bool IsViolation, double X1,
            double Y1, double C1X, double C1Y, double C2X, double C2Y, double X2, double Y2, string PathData);
        private static string E(string? value) => MermaidSvgText.Encode(value);
        private static string F(double value) => MermaidSvgText.Format(value);
        internal static string Write(FlowchartModel model, double canvasWidth, double canvasHeight) {
            var planned = PlanEdges(model, canvasWidth, canvasHeight);
            var effectiveWidth = Math.Max(canvasWidth, ComputeRequiredMaxRight(planned, canvasWidth));
            var effectiveHeight = Math.Max(canvasHeight, ComputeRequiredMaxBottom(planned, canvasHeight));
            var markerPrefix = MermaidSvgText.ComputeMarkerPrefix(new[] { model.AccTitle, model.AccDescr }
                    .Concat(model.NodeOrder.Select(n => n.Id + ":" + n.Label))
                    .Concat(planned.Select(p => p.Source.Id + "->" + p.Target.Id + ":" + p.Edge.Label)));
            var svg = new StringBuilder();
            svg.Append("<div class=\"svg-diagram\">");
            svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(effectiveWidth)} {F(effectiveHeight)}\" " +
                $"width=\"{F(effectiveWidth)}\" height=\"{F(effectiveHeight)}\" data-marker-prefix=\"{E(markerPrefix)}\" role=\"img\">");
            if (!string.IsNullOrEmpty(model.AccTitle))
                svg.Append($"<title>{E(model.AccTitle)}</title>");
            if (!string.IsNullOrEmpty(model.AccDescr))
                svg.Append($"<desc>{E(model.AccDescr)}</desc>");
            svg.Append("<defs>");
            MermaidSvgText.AppendArrowMarkers(svg, markerPrefix, includeViolation: true);
            svg.Append("</defs>");
            // Paint order: Subgraphs -> Edge curves -> Nodes -> Collision-free Edge Label Pills.
            WriteSubgraphs(svg, model);
            WriteEdgePaths(svg, planned, markerPrefix);
            WriteNodes(svg, model);
            WriteEdgeLabels(svg, model, planned, effectiveWidth, effectiveHeight);
            svg.Append("</svg></div>");
            return svg.ToString();
        }
        private static List<PlannedEdge> PlanEdges(FlowchartModel model, double canvasWidth, double canvasHeight) {
            var valid = new List<(int Index, FlowNode Src, FlowNode Dst, FlowchartEdge Edge, PortSide OutSide, PortSide InSide, bool SelfLoop)>();
            for (var i = 0; i < model.Edges.Count; i++) {
                var edge = model.Edges[i];
                if (!model.Nodes.TryGetValue(edge.SourceId, out var src) || !model.Nodes.TryGetValue(edge.TargetId, out var dst)) continue;
                if (string.Equals(src.Id, dst.Id, StringComparison.Ordinal)) { valid.Add((i, src, dst, edge, PortSide.Top, PortSide.Top, true)); continue; }
                DetermineSides(src, dst, model.IsLeftToRight, out var outSide, out var inSide);
                valid.Add((i, src, dst, edge, outSide, inSide, false));
            }
            // Distribute edge endpoints along the middle 65% of each node side sorted by counterpart coordinate.
            var outAnchors = new Dictionary<int, (double X, double Y)>();
            var inAnchors = new Dictionary<int, (double X, double Y)>();
            foreach (var group in valid.Where(v => !v.SelfLoop).GroupBy(v => (v.Src.Id, v.OutSide))) {
                var sorted = SortByCounterpart(group, isOutgoing: true, group.Key.OutSide);
                AssignPortPositions(sorted, group.Key.OutSide, isOutgoing: true, outAnchors);
            }
            foreach (var group in valid.Where(v => !v.SelfLoop).GroupBy(v => (v.Dst.Id, v.InSide))) {
                var sorted = SortByCounterpart(group, isOutgoing: false, group.Key.InSide);
                AssignPortPositions(sorted, group.Key.InSide, isOutgoing: false, inAnchors);
            }
            var planned = new List<PlannedEdge>(valid.Count);
            var selfLoopCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in valid) {
                model.LinkStyles.TryGetValue(item.Index, out var linkStyle);
                var isViolation = linkStyle?.Stroke is "#dc2626";
                if (item.SelfLoop) {
                    selfLoopCounts.TryGetValue(item.Src.Id, out var k);
                    selfLoopCounts[item.Src.Id] = k + 1;
                    var topClearanceY = item.Src.Subgraph is { } sg ? sg.Y + 32.0 : 8.0;
                    var candidateTopY = item.Src.Y - (34.0 + k * 16.0);
                    if (candidateTopY >= topClearanceY) {
                        var x1 = item.Src.X + item.Src.Width * 0.35;
                        var x2 = item.Src.X + item.Src.Width * 0.65;
                        var y1 = item.Src.Y;
                        var y2 = item.Src.Y;
                        var path = $"M {F(x1)} {F(y1)} C {F(x1)} {F(candidateTopY)}, {F(x2)} {F(candidateTopY)}, {F(x2)} {F(y2)}";
                        planned.Add(new PlannedEdge(item.Index, item.Src, item.Dst, item.Edge, linkStyle, isViolation, x1, y1, x1, candidateTopY, x2, candidateTopY, x2, y2, path));
                    } else {
                        var x1 = item.Src.X + item.Src.Width;
                        var y1 = item.Src.Y + item.Src.Height * 0.25;
                        var y2 = item.Src.Y + item.Src.Height * 0.75;
                        var loopX = x1 + 36.0 + k * 16.0;
                        var path = $"M {F(x1)} {F(y1)} C {F(loopX)} {F(y1)}, {F(loopX)} {F(y2)}, {F(x1)} {F(y2)}";
                        planned.Add(new PlannedEdge(item.Index, item.Src, item.Dst, item.Edge, linkStyle, isViolation, x1, y1, loopX, y1, loopX, y2, x1, y2, path));
                    }
                    continue;
                }
                var (p1x, p1y) = outAnchors[item.Index];
                var (p2x, p2y) = inAnchors[item.Index];
                BuildBezierControlPoints(model, item.Src, item.Dst, item.OutSide, item.InSide, p1x, p1y,
                    p2x, p2y, canvasWidth, canvasHeight, out var c1x, out var c1y, out var c2x, out var c2y);
                var d = $"M {F(p1x)} {F(p1y)} C {F(c1x)} {F(c1y)}, {F(c2x)} {F(c2y)}, {F(p2x)} {F(p2y)}";
                planned.Add(new PlannedEdge(item.Index, item.Src, item.Dst, item.Edge, linkStyle, isViolation, p1x, p1y, c1x, c1y, c2x, c2y, p2x, p2y, d));
            }
            return planned;
        }
        private static List<(int Index, FlowNode Src, FlowNode Dst, FlowchartEdge Edge, PortSide OutSide, PortSide InSide, bool SelfLoop)>
            SortByCounterpart(IEnumerable<(int Index, FlowNode Src, FlowNode Dst, FlowchartEdge Edge, PortSide OutSide, PortSide InSide, bool SelfLoop)> group,
                bool isOutgoing, PortSide side) {
            return group.OrderBy(item => {
                var other = isOutgoing ? item.Dst : item.Src;
                return side is PortSide.Left or PortSide.Right ? other.Y + other.Height / 2.0 : other.X + other.Width / 2.0;
            }).ThenBy(item => item.Index).ToList();
        }
        private static void AssignPortPositions(
            List<(int Index, FlowNode Src, FlowNode Dst, FlowchartEdge Edge, PortSide OutSide, PortSide InSide, bool SelfLoop)> ordered, PortSide side,
            bool isOutgoing, Dictionary<int, (double X, double Y)> target) {
            var count = ordered.Count;
            for (var k = 0; k < count; k++) {
                var node = isOutgoing ? ordered[k].Src : ordered[k].Dst;
                var ratio = count == 1 ? 0.5 : 0.175 + 0.65 * k / (count - 1);
                (double X, double Y) pt = side switch {
                    PortSide.Left => (node.X, node.Y + node.Height * ratio), PortSide.Right => (node.X + node.Width, node.Y + node.Height * ratio),
                    PortSide.Top => (node.X + node.Width * ratio, node.Y), PortSide.Bottom => (node.X + node.Width * ratio, node.Y + node.Height),
                    _ => (node.X + node.Width / 2.0, node.Y + node.Height / 2.0),
                };
                target[ordered[k].Index] = pt;
            }
        }
        private static void DetermineSides(FlowNode src, FlowNode dst, bool isLeftToRight, out PortSide outSide, out PortSide inSide) {
            var srcCx = src.X + src.Width / 2.0;
            var srcCy = src.Y + src.Height / 2.0;
            var dstCx = dst.X + dst.Width / 2.0;
            var dstCy = dst.Y + dst.Height / 2.0;
            if (isLeftToRight) {
                if (Math.Abs(srcCx - dstCx) < 40.0 && Math.Abs(srcCy - dstCy) > 1.0) {
                    // Same-column vertical edge in LR flow: loop out on the right side cleanly.
                    outSide = PortSide.Right;
                    inSide = PortSide.Right;
                } else if (srcCx <= dstCx) {
                    outSide = PortSide.Right;
                    inSide = PortSide.Left;
                } else { outSide = PortSide.Left; inSide = PortSide.Right; }
            } else {
                if (Math.Abs(srcCy - dstCy) < 1.0) {
                    outSide = srcCx <= dstCx ? PortSide.Right : PortSide.Left;
                    inSide = srcCx <= dstCx ? PortSide.Left : PortSide.Right;
                } else if (srcCy < dstCy) {
                    outSide = PortSide.Bottom;
                    inSide = PortSide.Top;
                } else { outSide = PortSide.Top; inSide = PortSide.Bottom; }
            }
        }
        private static void BuildBezierControlPoints(FlowchartModel model, FlowNode src, FlowNode dst, PortSide outSide, PortSide inSide, double x1, double y1,
            double x2, double y2, double canvasWidth, double canvasHeight, out double c1x, out double c1y, out double c2x, out double c2y) {
            if (outSide == PortSide.Right && inSide == PortSide.Right) {
                var loopOut = Math.Clamp(Math.Abs(y2 - y1) * 0.35 + 24.0, 38.0, 88.0);
                c1x = x1 + loopOut;
                c1y = y1;
                c2x = x2 + loopOut;
                c2y = y2;
                return;
            }
            if (outSide is PortSide.Left or PortSide.Right && inSide is PortSide.Left or PortSide.Right) {
                var dx = (x2 - x1) * 0.45;
                c1x = x1 + dx;
                c1y = y1;
                c2x = x2 - dx;
                c2y = y2;
                // Long-span horizontal edge: check if midpoint hits an intermediate node box and arc gently clear.
                if (Math.Abs(x2 - x1) > 220.0) {
                    var midX = (x1 + x2) / 2.0;
                    var midY = (y1 + y2) / 2.0;
                    if (HitsIntermediateNode(model, src.Id, dst.Id, midX - 24.0, midY - 12.0, 48.0, 24.0)) {
                        foreach (var bend in new[] { -48.0, 48.0, -88.0, 88.0, -128.0, 128.0 }) {
                            var candMidY = midY + bend;
                            if (candMidY < 18.0 || candMidY > canvasHeight - 18.0) continue;
                            if (!HitsIntermediateNode(model, src.Id, dst.Id, midX - 24.0, candMidY - 12.0, 48.0, 24.0)) {
                                c1y = y1 + bend * 0.85;
                                c2y = y2 + bend * 0.85;
                                break;
                            }
                        }
                    }
                }
                return;
            }
            var dy = (y2 - y1) * 0.45;
            c1x = x1;
            c1y = y1 + dy;
            c2x = x2;
            c2y = y2 - dy;
            _ = canvasWidth;
        }
        private static bool HitsIntermediateNode(FlowchartModel model, string srcId, string dstId, double rx, double ry, double rw, double rh) {
            foreach (var node in model.NodeOrder) {
                if (string.Equals(node.Id, srcId, StringComparison.Ordinal) || string.Equals(node.Id, dstId, StringComparison.Ordinal)) continue;
                if (RectsOverlap(rx, ry, rw, rh, node.X - 2, node.Y - 2, node.Width + 4, node.Height + 4)) return true;
            }
            return false;
        }
        private static double ComputeRequiredMaxRight(List<PlannedEdge> planned, double canvasWidth) {
            var maxX = canvasWidth;
            foreach (var e in planned) {
                maxX = Math.Max(maxX, e.C1X + 16.0);
                maxX = Math.Max(maxX, e.C2X + 16.0);
                if (string.Equals(e.Source.Id, e.Target.Id, StringComparison.Ordinal) && e.C1X > e.X1) {
                    var (_, pillW, _) = FlowchartLayout.MeasureEdgeLabel(e.Edge.Label);
                    if (pillW > 0) maxX = Math.Max(maxX, e.C1X + pillW + 16.0);
                }
            }
            return maxX;
        }
        private static double ComputeRequiredMaxBottom(List<PlannedEdge> planned, double canvasHeight) {
            var maxY = canvasHeight;
            foreach (var e in planned) { maxY = Math.Max(maxY, e.C1Y + 12.0); maxY = Math.Max(maxY, e.C2Y + 12.0); }
            return maxY;
        }
        private static void WriteSubgraphs(StringBuilder svg, FlowchartModel model) {
            foreach (var sg in model.Subgraphs.Where(s => s.Nodes.Count > 0)) {
                model.NodeStyles.TryGetValue(sg.Id, out var sgStyle);
                var stroke = sgStyle?.Stroke ?? "#cbd5e1";
                var dash = sgStyle?.StrokeDasharray ?? "4 3";
                svg.Append($"<g class=\"subgraph\" data-id=\"{E(sg.Id)}\">");
                svg.Append($"<rect class=\"svg-sg-box\" x=\"{F(sg.X)}\" y=\"{F(sg.Y)}\" width=\"{F(sg.Width)}\" height=\"{F(sg.Height)}\" " +
                    $"rx=\"8\" fill=\"#f8fafc\" fill-opacity=\"0.72\" stroke=\"{E(stroke)}\" stroke-width=\"1\" stroke-dasharray=\"{E(dash)}\"/>");
                svg.Append($"<line class=\"svg-sg-divider\" x1=\"{F(sg.X + 8)}\" y1=\"{F(sg.Y + 28)}\" x2=\"{F(sg.X + sg.Width - 8)}\" y2=\"{F(sg.Y + 28)}\" " +
                    "stroke=\"#e2e8f0\" stroke-width=\"1\"/>");
                svg.Append($"<text class=\"svg-sg-label\" x=\"{F(sg.X + 12)}\" y=\"{F(sg.Y + 19)}\" fill=\"#475569\" " +
                    $"font-family=\"{MermaidSvgText.SansFont}\" " + $"font-size=\"11.5\" font-weight=\"600\">{E(sg.Label)}</text>");
                svg.Append("</g>");
            }
        }
        private static void WriteEdgePaths(StringBuilder svg, List<PlannedEdge> planned, string markerPrefix) {
            foreach (var item in planned) {
                var stroke = item.LinkStyle?.Stroke ?? "#64748b";
                var strokeWidth = item.LinkStyle?.StrokeWidth ?? (item.IsViolation ? "1.5" : "1.25");
                var dash = item.LinkStyle?.StrokeDasharray ?? (item.Edge.IsDotted ? "4 3" : null);
                var marker = item.IsViolation ? $"url(#{markerPrefix}arrow-violation)" : $"url(#{markerPrefix}arrow-default)";
                var violationCls = item.IsViolation ? " is-violation" : "";
                var labelAttr = string.IsNullOrWhiteSpace(item.Edge.Label) ? "" : $" data-label=\"{E(item.Edge.Label)}\"";
                svg.Append($"<g class=\"edge{violationCls}\" data-edge-index=\"{item.Index}\" data-source=\"{E(item.Source.Id)}\" data-target=\"{E(item.Target.Id)}\"{labelAttr}>");
                if (!string.IsNullOrWhiteSpace(item.Edge.Label))
                    svg.Append($"<title>{E(item.Edge.Label)}</title>");
                svg.Append($"<path class=\"svg-edge-hit\" d=\"{item.PathData}\" fill=\"none\" stroke=\"transparent\" stroke-width=\"14\"/>");
                svg.Append($"<path class=\"svg-edge-path{violationCls}\" d=\"{item.PathData}\" fill=\"none\" " + $"stroke=\"{E(stroke)}\" stroke-width=\"{E(strokeWidth)}\"");
                if (!string.IsNullOrEmpty(dash))
                    svg.Append($" stroke-dasharray=\"{E(dash)}\"");
                svg.Append($" marker-end=\"{marker}\"/>");
                svg.Append("</g>");
            }
        }
        private static void WriteNodes(StringBuilder svg, FlowchartModel model) {
            foreach (var node in model.NodeOrder) {
                StyleProps? style = null;
                if (node.ClassName is not null && model.ClassDefs.TryGetValue(node.ClassName, out var clsStyle)) style = clsStyle;
                if (model.NodeStyles.TryGetValue(node.Id, out var directStyle)) style = directStyle;
                var fill = style?.Fill ?? "#ffffff";
                var stroke = style?.Stroke ?? "#94a3b8";
                var strokeWidth = style?.StrokeWidth is not null && node.ClassName is null ? style.StrokeWidth : (node.ClassName is "clsMissing" or "clsImpHotspot" ? "1.5" : "1");
                var dash = style?.StrokeDasharray;
                var textColor = style?.Color ?? "#0f172a";
                var rx = node.IsStadium ? node.Height / 2.0 : 6.0;
                var roleAttr = string.IsNullOrEmpty(node.ClassName) ? "" : $" data-role=\"{E(node.ClassName)}\"";
                svg.Append($"<g class=\"node\" data-id=\"{E(node.Id)}\">");
                svg.Append($"<rect x=\"{F(node.X)}\" y=\"{F(node.Y)}\" width=\"{F(node.Width)}\" height=\"{F(node.Height)}\" " +
                    $"class=\"svg-node-box\"{roleAttr} rx=\"{F(rx)}\" fill=\"{E(fill)}\" stroke=\"{E(stroke)}\" stroke-width=\"{E(strokeWidth)}\"");
                if (!string.IsNullOrEmpty(dash))
                    svg.Append($" stroke-dasharray=\"{E(dash)}\"");
                svg.Append("/>");
                svg.Append($"<text class=\"svg-node-text\"{roleAttr} x=\"{F(node.X + node.Width / 2.0)}\" y=\"{F(node.Y + node.Height / 2.0 + 4.5)}\" " +
                    $"text-anchor=\"middle\" fill=\"{E(textColor)}\" " + $"font-family=\"{MermaidSvgText.SansFont}\" " +
                    $"font-size=\"12.5\" font-weight=\"500\">{E(node.Label)}</text>");
                svg.Append("</g>");
            }
        }
        private static void WriteEdgeLabels(StringBuilder svg, FlowchartModel model, List<PlannedEdge> planned, double canvasWidth, double canvasHeight) {
            var obstacleGrid = new MermaidSvgText.SpatialRectGrid();
            foreach (var n in model.NodeOrder)
                obstacleGrid.Add(n.X - NodeBoxMargin, n.Y - NodeBoxMargin, n.Width + NodeBoxMargin * 2, n.Height + NodeBoxMargin * 2);
            foreach (var sg in model.Subgraphs.Where(s => s.Nodes.Count > 0)) {
                var titleWidth = Math.Max(0.0, Math.Min(sg.Width - 8.0, Math.Max(84.0, sg.Label.Length * FlowchartLayout.CharWidth + 28.0)));
                obstacleGrid.Add(sg.X + 4.0, sg.Y, titleWidth, 30.0);
            }
            var pillGrid = new MermaidSvgText.SpatialRectGrid();
            foreach (var item in planned) {
                var (lines, pillW, pillH) = FlowchartLayout.MeasureEdgeLabel(item.Edge.Label);
                if (lines.Count == 0) continue;
                double bestX = 0, bestY = 0;
                var found = false;
                if (string.Equals(item.Source.Id, item.Target.Id, StringComparison.Ordinal) && item.C1X > item.X1) {
                    var candX = Math.Max(item.X1 + NodeBoxMargin + 2.0, item.C1X - 4.0);
                    var candY = (item.Y1 + item.Y2) / 2.0 - pillH / 2.0;
                    if (candX >= CanvasPad && candY >= CanvasPad && candX + pillW <= canvasWidth - CanvasPad && candY + pillH <= canvasHeight - CanvasPad &&
                        !obstacleGrid.Overlaps(candX, candY, pillW, pillH, margin: 0.0) && !pillGrid.Overlaps(candX, candY, pillW, pillH, margin: PillGap)) {
                        bestX = candX;
                        bestY = candY;
                        found = true;
                    }
                }
                if (!found) {
                    foreach (var dy in CandidateDys) {
                        foreach (var t in CandidateTs) {
                            EvaluateBezier(item, t, out var bx, out var by);
                            var px = Math.Clamp(bx - pillW / 2.0, CanvasPad, Math.Max(CanvasPad, canvasWidth - CanvasPad - pillW));
                            var py = Math.Clamp(by + dy - pillH / 2.0, CanvasPad, Math.Max(CanvasPad, canvasHeight - CanvasPad - pillH));
                            if (px < CanvasPad || py < CanvasPad || px + pillW > canvasWidth - CanvasPad || py + pillH > canvasHeight - CanvasPad) continue;
                            if (obstacleGrid.Overlaps(px, py, pillW, pillH, margin: 0.0)) continue;
                            if (pillGrid.Overlaps(px, py, pillW, pillH, margin: PillGap)) continue;
                            bestX = px;
                            bestY = py;
                            found = true;
                            break;
                        }
                        if (found) break;
                    }
                }
                if (!found) continue;
                pillGrid.Add(bestX, bestY, pillW, pillH);
                var midX = bestX + pillW / 2.0;
                var midY = bestY + pillH / 2.0;
                var labelStroke = item.IsViolation ? "#dc2626" : "#cbd5e1";
                var labelTextFill = item.IsViolation ? "#991b1b" : "#334155";
                var violationCls = item.IsViolation ? " is-violation" : "";
                svg.Append(
                    $"<g class=\"edge-label{violationCls}\" data-edge-index=\"{item.Index}\" data-source=\"{E(item.Source.Id)}\" data-target=\"{E(item.Target.Id)}\">");
                if (!string.IsNullOrWhiteSpace(item.Edge.Label))
                    svg.Append($"<title>{E(item.Edge.Label)}</title>");
                svg.Append($"<rect class=\"svg-edge-pill\" x=\"{F(bestX)}\" y=\"{F(bestY)}\" " +
                    $"width=\"{F(pillW)}\" height=\"{F(pillH)}\" rx=\"4\" " + $"fill=\"#ffffff\" fill-opacity=\"0.96\" stroke=\"{labelStroke}\" stroke-width=\"1\"/>");
                if (lines.Count == 1) {
                    svg.Append($"<text class=\"svg-edge-text\" x=\"{F(midX)}\" y=\"{F(midY + 4.0)}\" text-anchor=\"middle\" " +
                        $"fill=\"{labelTextFill}\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[0])}</text>");
                } else {
                    svg.Append($"<text class=\"svg-edge-text\" x=\"{F(midX)}\" y=\"{F(midY - 3.5)}\" text-anchor=\"middle\" " +
                        $"fill=\"{labelTextFill}\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[0])}</text>");
                    svg.Append($"<text class=\"svg-edge-text\" x=\"{F(midX)}\" y=\"{F(midY + 10.5)}\" text-anchor=\"middle\" " +
                        $"fill=\"{labelTextFill}\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[1])}</text>");
                }
                svg.Append("</g>");
            }
        }
                    private static bool RectsOverlap(double x1, double y1, double w1, double h1, double x2, double y2, double w2, double h2) => x1 < x2 + w2 && x1 + w1 > x2 && y1 < y2 + h2 && y1 + h1 > y2;
            private static void EvaluateBezier(PlannedEdge e, double t, out double x, out double y) {
            var u = 1.0 - t;
            var uu = u * u;
            var tt = t * t;
            var uuu = uu * u;
            var ttt = tt * t;
            x = uuu * e.X1 + 3.0 * uu * t * e.C1X + 3.0 * u * tt * e.C2X + ttt * e.X2;
            y = uuu * e.Y1 + 3.0 * uu * t * e.C1Y + 3.0 * u * tt * e.C2Y + ttt * e.Y2;
        }
    }

    internal static class MermaidFlowchartRenderer {
        internal static string Render(string[] rawLines) {
            var model = FlowchartParser.Parse(rawLines);
            var (canvasWidth, canvasHeight) = FlowchartLayout.Apply(model);
            return FlowchartSvgWriter.Write(model, canvasWidth, canvasHeight);
        }
    }

    internal static class MermaidSequenceRenderer {
        private const double Padding = 24.0; private const double BoxHeight = 40.0;
        private const double BoxGap = 32.0; private const double MessageHeight = 44.0;
        private const double NoteHeight = 32.0; private const double NoteAdvance = 52.0;
        private const double MinBoxWidth = 112.0; private const double CharWidth = 7.8;

        private sealed record Participant(string Id, string Label);

        private sealed record Message(string From, string To, string Text, bool Dashed);

        private sealed record Note(string From, string? To, string Text);

        private abstract record Row;

        private sealed record MessageRow(Message Message) : Row;

        private sealed record NoteRow(Note Note) : Row;
        private static string E(string? value) => MermaidSvgText.Encode(value);
        private static string F(double value) => MermaidSvgText.Format(value);
        internal static string Render(string[] rawLines) {
            var titlePrefix = "Request sequence";
            var title = "";
            var participants = new List<Participant>();
            var participantIds = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<Row>();
            foreach (var raw in rawLines) {
                var line = raw.Trim();
                if (line.Length == 0 || line == "sequenceDiagram") continue;
                if (line.StartsWith("%%", StringComparison.Ordinal)) {
                    const string reqMarker = "Request sequence:";
                    const string opMarker = "Operation sequence:";
                    var reqAt = line.IndexOf(reqMarker, StringComparison.Ordinal);
                    if (reqAt >= 0) {
                        titlePrefix = "Request sequence";
                        title = MermaidSvgText.DecodeDisplayText(line[(reqAt + reqMarker.Length)..].Trim());
                    } else {
                        var opAt = line.IndexOf(opMarker, StringComparison.Ordinal);
                        if (opAt >= 0) {
                            titlePrefix = "Operation sequence";
                            title = MermaidSvgText.DecodeDisplayText(line[(opAt + opMarker.Length)..].Trim());
                        }
                    }
                    continue;
                }
                if (line.StartsWith("participant ", StringComparison.Ordinal)) {
                    var rest = line["participant ".Length..];
                    var asAt = rest.IndexOf(" as ", StringComparison.Ordinal);
                    if (asAt < 0) continue;
                    var id = rest[..asAt].Trim();
                    var label = MermaidSvgText.DecodeDisplayText(rest[(asAt + 4)..].Trim());
                    if (id.Length == 0 || !participantIds.Add(id)) continue;
                    participants.Add(new Participant(id, label));
                    continue;
                }
                if (line.StartsWith("Note over ", StringComparison.Ordinal)) {
                    var rest = line["Note over ".Length..];
                    var colon = rest.IndexOf(':');
                    if (colon < 0) continue;
                    var ids = rest[..colon].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (ids.Length == 0) continue;
                    var noteText = MermaidSvgText.DecodeDisplayText(rest[(colon + 1)..].Trim());
                    rows.Add(new NoteRow(new Note(ids[0], ids.Length > 1 ? ids[1] : null, noteText)));
                    continue;
                }
                if (line.Contains("-->>", StringComparison.Ordinal)) { AddMessage(line, "-->>", dashed: true, rows); continue; }
                if (line.Contains("->>", StringComparison.Ordinal)) AddMessage(line, "->>", dashed: false, rows);
            }
            var fullTitle = string.IsNullOrEmpty(title) ? titlePrefix : $"{titlePrefix}: {title}";
            if (participants.Count == 0) return Empty(fullTitle);
            return Write(fullTitle, participants, rows);
        }
        private static void AddMessage(string line, string separator, bool dashed, List<Row> rows) {
            var at = line.IndexOf(separator, StringComparison.Ordinal);
            if (at <= 0) return;
            var from = line[..at].Trim();
            var rest = line[(at + separator.Length)..];
            var colon = rest.IndexOf(':');
            if (colon < 0) return;
            var to = rest[..colon].Trim();
            var text = MermaidSvgText.DecodeDisplayText(rest[(colon + 1)..].Trim());
            if (from.Length == 0 || to.Length == 0) return;
            rows.Add(new MessageRow(new Message(from, to, text, dashed)));
        }
        internal static (IReadOnlyList<string> Lines, double PillWidth, double PillHeight) MeasureMessage(string? text) {
            if (string.IsNullOrWhiteSpace(text)) return (Array.Empty<string>(), 0.0, 0.0);
            var trimmed = MermaidSvgText.DecodeDisplayText(text).Trim();
            IReadOnlyList<string> lines;
            if (trimmed.Length <= 34) {
                lines = new[] { trimmed };
            } else {
                var split = FindSplitIndex(trimmed, 36);
                var line1 = split > 0 ? trimmed[..split].TrimEnd() : trimmed[..34].TrimEnd();
                var line2 = split > 0 ? trimmed[split..].TrimStart() : trimmed[34..].TrimStart();
                if (line1.Length > 38) line1 = line1[..37].TrimEnd() + "…";
                if (line2.Length > 38) line2 = line2[..37].TrimEnd() + "…";
                lines = string.IsNullOrEmpty(line2) ? new[] { line1 } : new[] { line1, line2 };
            }
            var maxLen = lines.Max(l => l.Length);
            var width = Math.Max(44.0, Math.Ceiling(maxLen * 6.8 + 16.0));
            var height = lines.Count == 1 ? 20.0 : 36.0;
            return (lines, width, height);
        }
        private static int FindSplitIndex(string text, int maxFirstLine) {
            var ideal = Math.Min(maxFirstLine, text.Length / 2 + 2);
            var best = -1;
            var bestDist = int.MaxValue;
            for (var i = 10; i <= Math.Min(maxFirstLine, text.Length - 4); i++) {
                if (text[i] is ' ' or ',' or '/' or '-') {
                    var split = text[i] == ' ' ? i : i + 1;
                    var dist = Math.Abs(split - ideal);
                    if (dist < bestDist) { bestDist = dist; best = split; }
                }
            }
            return best;
        }
        private static string Write(string title, List<Participant> participants, List<Row> rows) {
            var widths = participants.Select(p => Math.Max(MinBoxWidth, Math.Ceiling(p.Label.Length * CharWidth) + 28.0)).ToList();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < participants.Count; i++) index[participants[i].Id] = i;
            var gapAfter = new double[Math.Max(0, participants.Count - 1)];
            Array.Fill(gapAfter, BoxGap);
            var x = new double[participants.Count];
            var center = new double[participants.Count];
            void RecomputeX() {
                var cur = Padding;
                for (var i = 0; i < participants.Count; i++) {
                    x[i] = cur;
                    center[i] = cur + widths[i] / 2.0;
                    if (i < gapAfter.Length) cur += widths[i] + gapAfter[i];
                }
            }
            RecomputeX();
            // Expand horizontal gap after any participant with a self-message so the loop + pill clear the adjacent lifeline.
            foreach (var mr in rows.OfType<MessageRow>()) {
                if (!index.TryGetValue(mr.Message.From, out var a) || !index.TryGetValue(mr.Message.To, out var b) || a != b) continue;
                if (a >= participants.Count - 1) continue;
                var (_, pillW, _) = MeasureMessage(mr.Message.Text);
                var requiredSpan = pillW > 0 ? 42.0 + 8.0 + pillW + 16.0 : 42.0 + 16.0;
                var actualSpan = center[a + 1] - center[a];
                if (actualSpan < requiredSpan) {
                    gapAfter[a] += requiredSpan - actualSpan;
                    RecomputeX();
                }
            }
            // Expand horizontal participant gaps dynamically so no message pill overflows its span.
            var spanMessages = rows.OfType<MessageRow>().Where(mr => index.ContainsKey(mr.Message.From) && index.ContainsKey(mr.Message.To)).Select(mr => {
                    var a = index[mr.Message.From];
                    var b = index[mr.Message.To];
                    var (_, pillW, _) = MeasureMessage(mr.Message.Text);
                    return (Lo: Math.Min(a, b), Hi: Math.Max(a, b), PillW: pillW);
                }).Where(s => s.Lo < s.Hi && s.PillW > 0).OrderBy(s => s.Hi - s.Lo).ToList();
            for (var pass = 0; pass < 2; pass++) {
                foreach (var (lo, hi, pillW) in spanMessages) {
                    var requiredSpan = pillW + 32.0;
                    var actualSpan = center[hi] - center[lo];
                    if (actualSpan < requiredSpan) {
                        var deficitPerGap = (requiredSpan - actualSpan) / (hi - lo);
                        for (var g = lo; g < hi; g++) gapAfter[g] += deficitPerGap;
                        RecomputeX();
                    }
                }
            }
            // Shift all participants right if a wide left note extends past Padding, preserving full note width.
            var leftOverhang = 0.0;
            foreach (var row in rows) {
                if (row is NoteRow(var note) && index.TryGetValue(note.From, out var nf)) {
                    var left = center[nf];
                    var right = note.To is not null && index.TryGetValue(note.To, out var nt) ? center[nt] : left;
                    var spanCenter = (left + right) / 2.0;
                    var minW = Math.Max(160.0, Math.Ceiling(note.Text.Length * 6.8 + 24.0));
                    var boxW = Math.Max(Math.Abs(right - left) + 120.0, minW);
                    var neededShift = Padding - (spanCenter - boxW / 2.0);
                    if (neededShift > leftOverhang) leftOverhang = neededShift;
                }
            }
            if (leftOverhang > 0.0) {
                for (var i = 0; i < participants.Count; i++) { x[i] += leftOverhang; center[i] += leftOverhang; }
            }
            // Compute required right edge accounting for self-messages & notes.
            var maxRight = x[^1] + widths[^1] + Padding;
            foreach (var row in rows) {
                if (row is MessageRow(var m) && index.TryGetValue(m.From, out var f) && index.TryGetValue(m.To, out var t) && f == t) {
                    var (_, pillW, _) = MeasureMessage(m.Text);
                    maxRight = Math.Max(maxRight, center[f] + 46.0 + pillW + 12.0 + Padding);
                } else if (row is NoteRow(var note) && index.TryGetValue(note.From, out var nf)) {
                    var left = center[nf];
                    var right = note.To is not null && index.TryGetValue(note.To, out var nt) ? center[nt] : left;
                    var spanCenter = (left + right) / 2.0;
                    var minW = Math.Max(160.0, Math.Ceiling(note.Text.Length * 6.8 + 24.0));
                    var boxW = Math.Max(Math.Abs(right - left) + 120.0, minW);
                    maxRight = Math.Max(maxRight, spanCenter + boxW / 2.0 + Padding);
                }
            }
            var canvasWidth = Math.Max(220.0, maxRight);
            var headerTop = Padding;
            var headerBottom = headerTop + BoxHeight;
            var rowY = new double[rows.Count];
            var cursorY = headerBottom + 36.0;
            var prevBottom = headerBottom + 8.0;
            for (var i = 0; i < rows.Count; i++) {
                double topExtent;
                double bottomExtent;
                if (rows[i] is MessageRow(var m)) {
                    var (_, _, pillH) = MeasureMessage(m.Text);
                    if (string.Equals(m.From, m.To, StringComparison.Ordinal)) {
                        topExtent = Math.Max(10.0, pillH / 2.0);
                        bottomExtent = Math.Max(12.0, pillH / 2.0);
                    } else { topExtent = pillH > 0 ? 6.0 + pillH : 4.0; bottomExtent = 6.0; }
                } else { topExtent = 0.0; bottomExtent = NoteHeight; }
                rowY[i] = Math.Max(cursorY, prevBottom + 10.0 + topExtent);
                prevBottom = rowY[i] + bottomExtent;
                cursorY = Math.Max(rowY[i] + (rows[i] is NoteRow ? NoteAdvance : MessageHeight), prevBottom + 12.0);
            }
            var showBottomBoxes = rows.Count >= 6;
            var lifelineBottom = Math.Max(cursorY, prevBottom) + 12.0;
            var canvasHeight = showBottomBoxes ? lifelineBottom + BoxHeight + Padding : lifelineBottom + Padding;
            var markerPrefix = MermaidSvgText.ComputeMarkerPrefix(new[] { title }
                    .Concat(participants.Select(p => p.Id + ":" + p.Label)).Concat(rows.Select(r => r switch {
                        MessageRow(var m) => m.From + "->" + m.To + ":" + m.Text, NoteRow(var n) => "note:" + n.From + ":" + n.To + ":" + n.Text, _ => "",
                    })));
            var svg = new StringBuilder();
            svg.Append("<div class=\"svg-diagram\">");
            svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {F(canvasWidth)} {F(canvasHeight)}\" " +
                $"width=\"{F(canvasWidth)}\" height=\"{F(canvasHeight)}\" data-marker-prefix=\"{E(markerPrefix)}\" role=\"img\">");
            svg.Append($"<title>{E(title)}</title>");
            svg.Append("<defs>");
            MermaidSvgText.AppendArrowMarkers(svg, markerPrefix, includeViolation: false);
            svg.Append("</defs>");
            // Lifelines.
            for (var i = 0; i < participants.Count; i++) {
                svg.Append($"<line class=\"svg-seq-lifeline\" data-participant=\"{E(participants[i].Id)}\" x1=\"{F(center[i])}\" y1=\"{F(headerBottom)}\" " +
                    $"x2=\"{F(center[i])}\" y2=\"{F(lifelineBottom)}\" " + "stroke=\"#cbd5e1\" stroke-width=\"1\" stroke-dasharray=\"4 4\"/>");
            }
            // Rows.
            var msgIdx = 0;
            for (var i = 0; i < rows.Count; i++) {
                switch (rows[i]) {
                    case MessageRow(var message): WriteMessage(svg, message, msgIdx++, index, center, rowY[i], markerPrefix); break;
                    case NoteRow(var note): WriteNote(svg, note, index, center, rowY[i], canvasWidth); break;
                }
            }
            // Top participant boxes (+ bottom repeaters for tall diagrams).
            WriteParticipants(svg, participants, x, widths, center, headerTop);
            if (showBottomBoxes) WriteParticipants(svg, participants, x, widths, center, lifelineBottom);
            svg.Append("</svg></div>");
            return svg.ToString();
        }
        private static void WriteParticipants(StringBuilder svg, List<Participant> participants, double[] x,
            List<double> widths, double[] center, double topY) {
            for (var i = 0; i < participants.Count; i++) {
                svg.Append($"<g class=\"seq-participant\" data-id=\"{E(participants[i].Id)}\">");
                svg.Append($"<rect class=\"svg-seq-box\" x=\"{F(x[i])}\" y=\"{F(topY)}\" width=\"{F(widths[i])}\" height=\"{F(BoxHeight)}\" " +
                    "rx=\"6\" fill=\"#ffffff\" stroke=\"#94a3b8\" stroke-width=\"1\"/>");
                svg.Append($"<text class=\"svg-seq-text\" x=\"{F(center[i])}\" y=\"{F(topY + BoxHeight / 2.0 + 4.5)}\" text-anchor=\"middle\" " +
                    $"fill=\"#0f172a\" font-family=\"{MermaidSvgText.SansFont}\" " +
                    $"font-size=\"12.5\" font-weight=\"600\">{E(participants[i].Label)}</text>");
                svg.Append("</g>");
            }
        }
        private static void WriteMessage(StringBuilder svg, Message message, int msgIdx,
            IReadOnlyDictionary<string, int> index, double[] center, double y, string markerPrefix) {
            if (!index.TryGetValue(message.From, out var from) || !index.TryGetValue(message.To, out var to)) return;
            var dash = message.Dashed ? " stroke-dasharray=\"5 3\"" : "";
            var labelAttr = string.IsNullOrWhiteSpace(message.Text) ? "" : $" data-label=\"{E(message.Text)}\"";
            svg.Append($"<g class=\"seq-message\" data-edge-index=\"{msgIdx}\" data-from=\"{E(message.From)}\" data-to=\"{E(message.To)}\"{labelAttr}>");
            if (!string.IsNullOrWhiteSpace(message.Text))
                svg.Append($"<title>{E(message.Text)}</title>");
            var (lines, pillW, pillH) = MeasureMessage(message.Text);
            if (from == to) {
                var cx = center[from];
                var loopX = cx + 42.0;
                var loopPath = $"M {F(cx)} {F(y - 10)} L {F(loopX)} {F(y - 10)} L {F(loopX)} {F(y + 10)} L {F(cx + 2)} {F(y + 10)}";
                svg.Append($"<path class=\"svg-edge-hit\" d=\"{loopPath}\" fill=\"none\" stroke=\"transparent\" stroke-width=\"14\"/>");
                svg.Append($"<path class=\"svg-seq-msg-line\" d=\"{loopPath}\" fill=\"none\" " +
                    $"stroke=\"#64748b\" stroke-width=\"1.25\"{dash} marker-end=\"url(#{markerPrefix}arrow-default)\"/>");
                if (lines.Count > 0) { var bgX = loopX + 8.0; var bgY = y - pillH / 2.0; WriteMessagePill(svg, lines, bgX + pillW / 2.0, bgY, pillW, pillH); }
            } else {
                var x1 = center[from];
                var x2 = center[to];
                svg.Append(
                    $"<line class=\"svg-edge-hit\" x1=\"{F(x1)}\" y1=\"{F(y)}\" x2=\"{F(x2)}\" y2=\"{F(y)}\" stroke=\"transparent\" stroke-width=\"14\"/>");
                svg.Append($"<line class=\"svg-seq-msg-line\" x1=\"{F(x1)}\" y1=\"{F(y)}\" x2=\"{F(x2)}\" y2=\"{F(y)}\" " +
                    $"stroke=\"#64748b\" stroke-width=\"1.25\"{dash} marker-end=\"url(#{markerPrefix}arrow-default)\"/>");
                if (lines.Count > 0) { var midX = (x1 + x2) / 2.0; var bgY = y - 6.0 - pillH; WriteMessagePill(svg, lines, midX, bgY, pillW, pillH); }
            }
            svg.Append("</g>");
        }
        private static void WriteMessagePill(StringBuilder svg, IReadOnlyList<string> lines, double midX, double topY, double pillW, double pillH) {
            var rectX = midX - pillW / 2.0;
            svg.Append($"<rect class=\"svg-seq-msg-bg\" x=\"{F(rectX)}\" y=\"{F(topY)}\" " +
                $"width=\"{F(pillW)}\" height=\"{F(pillH)}\" rx=\"4\" " + "fill=\"#ffffff\" fill-opacity=\"0.96\" stroke=\"#cbd5e1\" stroke-width=\"1\"/>");
            if (lines.Count == 1) {
                svg.Append($"<text class=\"svg-seq-msg-text\" x=\"{F(midX)}\" y=\"{F(topY + pillH / 2.0 + 4.0)}\" text-anchor=\"middle\" " +
                    $"fill=\"#334155\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[0])}</text>");
            } else {
                svg.Append($"<text class=\"svg-seq-msg-text\" x=\"{F(midX)}\" y=\"{F(topY + pillH / 2.0 - 3.5)}\" text-anchor=\"middle\" " +
                    $"fill=\"#334155\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[0])}</text>");
                svg.Append($"<text class=\"svg-seq-msg-text\" x=\"{F(midX)}\" y=\"{F(topY + pillH / 2.0 + 10.5)}\" text-anchor=\"middle\" " +
                    $"fill=\"#334155\" font-family=\"{MermaidSvgText.MonoFont}\" " + $"font-size=\"10.5\">{E(lines[1])}</text>");
            }
        }
        private static void WriteNote(StringBuilder svg, Note note, IReadOnlyDictionary<string, int> index, double[] center, double y, double canvasWidth) {
            if (!index.TryGetValue(note.From, out var from)) return;
            var left = center[from];
            var right = note.To is not null && index.TryGetValue(note.To, out var to) ? center[to] : left;
            var spanCenter = (left + right) / 2.0;
            var minW = Math.Max(160.0, Math.Ceiling(note.Text.Length * 6.8 + 24.0));
            var boxW = Math.Max(Math.Abs(right - left) + 120.0, minW);
            var x0 = Math.Clamp(spanCenter - boxW / 2.0, 8.0, Math.Max(8.0, canvasWidth - 8.0 - boxW));
            var x1 = Math.Min(canvasWidth - 8.0, x0 + boxW);
            svg.Append("<g class=\"seq-note\">");
            svg.Append($"<rect class=\"svg-seq-note-box\" x=\"{F(x0)}\" y=\"{F(y)}\" width=\"{F(x1 - x0)}\" height=\"{F(NoteHeight)}\" rx=\"4\" " +
                "fill=\"#fefce8\" stroke=\"#d97706\" stroke-width=\"1\"/>");
            svg.Append($"<text class=\"svg-seq-note-text\" x=\"{F((x0 + x1) / 2.0)}\" y=\"{F(y + NoteHeight / 2.0 + 4.0)}\" text-anchor=\"middle\" " +
                $"fill=\"#713f12\" font-family=\"{MermaidSvgText.SansFont}\" " + $"font-size=\"11\">{E(note.Text)}</text>");
            svg.Append("</g>");
        }
        private static string Empty(string title) {
            var svg = new StringBuilder();
            svg.Append("<div class=\"svg-diagram\">");
            svg.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 200 60\" width=\"200\" height=\"60\" role=\"img\">");
            svg.Append($"<title>{E(title)}</title>");
            svg.Append("</svg></div>");
            return svg.ToString();
        }
    }

    internal sealed class StyleProps {
        public string? Fill { get; set; } public string? Stroke { get; set; }
        public string? StrokeWidth { get; set; } public string? StrokeDasharray { get; set; }
        public string? Color { get; set; }
    }
}
