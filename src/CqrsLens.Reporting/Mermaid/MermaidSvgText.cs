using System.Globalization;
using System.Net;
using System.Text;

namespace CqrsLens;

/// <summary>Low-level SVG text encoding, deterministic numeric formatting, and shared SVG marker helpers.</summary>
internal static class MermaidSvgText {
    internal const string SansFont = "system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif";
    internal const string MonoFont = "ui-monospace, SFMono-Regular, Menlo, Consolas, monospace";
    internal static string Encode(string? value) {
        if (string.IsNullOrEmpty(value)) return "";
        return HasInvalidXmlChars(value.AsSpan()) ? WebUtility.HtmlEncode(SanitizeXml(value)) : WebUtility.HtmlEncode(value);
    }
    private static bool HasInvalidXmlChars(ReadOnlySpan<char> span) {
        for (var i = 0; i < span.Length; i++) {
            var c = span[i];
            if (c < 0x20) {
                if (c is not ('\t' or '\n' or '\r')) return true;
                continue;
            }
            if (char.IsHighSurrogate(c)) {
                if (i + 1 >= span.Length || !char.IsLowSurrogate(span[i + 1])) return true;
                i++;
                continue;
            }
            if (char.IsLowSurrogate(c) || c is '\uFFFE' or '\uFFFF') return true;
        }
        return false;
    }
    private static string SanitizeXml(string value) {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++) {
            var c = value[i];
            if (c < 0x20) {
                if (c is '\t' or '\n' or '\r') sb.Append(c);
                continue;
            }
            if (char.IsHighSurrogate(c)) {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { sb.Append(c).Append(value[i + 1]); i++; }
                continue;
            }
            if (!char.IsLowSurrogate(c) && c is not ('\uFFFE' or '\uFFFF')) sb.Append(c);
        }
        return sb.ToString();
    }

    internal sealed class SpatialRectGrid {
        private const double CellSize = 128.0; private readonly Dictionary<long, List<(double X, double Y, double W, double H)>> _cells = new();
        internal void Add(double x, double y, double w, double h) {
            var box = (x, y, w, h);
            var minX = (int)Math.Floor(x / CellSize);
            var maxX = (int)Math.Floor((x + w) / CellSize);
            var minY = (int)Math.Floor(y / CellSize);
            var maxY = (int)Math.Floor((y + h) / CellSize);
            for (var cx = minX; cx <= maxX; cx++) {
                for (var cy = minY; cy <= maxY; cy++) {
                    var key = ((long)cx << 32) | (uint)cy;
                    if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = new List<(double, double, double, double)>();
                    list.Add(box);
                }
            }
        }
        internal bool Overlaps(double x, double y, double w, double h, double margin) {
            var qx = x - margin;
            var qy = y - margin;
            var qw = w + margin * 2.0;
            var qh = h + margin * 2.0;
            var minX = (int)Math.Floor(qx / CellSize);
            var maxX = (int)Math.Floor((qx + qw) / CellSize);
            var minY = (int)Math.Floor(qy / CellSize);
            var maxY = (int)Math.Floor((qy + qh) / CellSize);
            for (var cx = minX; cx <= maxX; cx++) {
                for (var cy = minY; cy <= maxY; cy++) {
                    var key = ((long)cx << 32) | (uint)cy;
                    if (!_cells.TryGetValue(key, out var list)) continue;
                    foreach (var b in list) { if (qx < b.X + b.W && qx + qw > b.X && qy < b.Y + b.H && qy + qh > b.Y) return true; }
                }
            }
            return false;
        }
    }
    internal static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
    internal static string DecodeDisplayText(string? value) {
        if (string.IsNullOrEmpty(value)) return "";
        return WebUtility.HtmlDecode(MermaidSvgRenderer.MermaidEntityDecoder.Decode(value));
    }
    internal static string ComputeMarkerPrefix(IEnumerable<string?> tokens) {
        var hash = 14695981039346656037UL;
        foreach (var token in tokens) {
            if (token is not null) {
                foreach (var ch in token) { hash ^= ch; hash *= 1099511628211UL; }
            }
            hash ^= 0x1F;
            hash *= 1099511628211UL;
        }
        return $"d{(uint)(hash ^ (hash >> 32)):x8}-";
    }
    internal static void AppendArrowMarkers(StringBuilder svg, string prefix, bool includeViolation) {
        AppendMarker(svg, prefix + "arrow-default", "svg-arrow-default", "#64748b");
        if (includeViolation) AppendMarker(svg, prefix + "arrow-violation", "svg-arrow-violation", "#dc2626");
        AppendMarker(svg, prefix + "arrow-in", "svg-arrow-in", "#0284c7");
        AppendMarker(svg, prefix + "arrow-out", "svg-arrow-out", "#d97706");
        AppendMarker(svg, prefix + "arrow-active", "svg-arrow-active", "#2563eb");
    }
    private static void AppendMarker(StringBuilder svg, string id, string cssClass, string fill) => svg.Append(
            $"<marker id=\"{Encode(id)}\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" " + $"markerWidth=\"6\" markerHeight=\"6\" orient=\"auto-start-reverse\">" +
            $"<path class=\"{cssClass}\" d=\"M 0 1 L 10 5 L 0 9 z\" fill=\"{fill}\"/></marker>");
}
