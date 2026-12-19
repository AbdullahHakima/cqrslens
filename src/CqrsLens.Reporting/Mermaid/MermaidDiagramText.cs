using System.Text;

namespace CqrsLens;

/// <summary>Shared Mermaid id, label and safety-limit helpers for diagram builders.</summary>
internal static class MermaidDiagramText {
    // GitHub's Mermaid configuration uses maxTextSize: 50000 and maxEdges: 500.
    // Leave headroom for the renderer's own preprocessing.
    private const int MaxMermaidTextLength = 45_000; internal const int MaxMermaidEdges = 400;
    internal const string UnassignedProject = "(unassigned)";

    /// <summary>Mermaid keywords that cannot be used as a bare node or subgraph id. The builders additionally role-prefix every id (req_, hdl_, val_, prj_, lyr_), so this set only protects callers of the public helper.</summary>
    private static readonly HashSet<string> ReservedMermaidIds = new(StringComparer.OrdinalIgnoreCase) {
        "end", "graph", "flowchart", "subgraph", "style", "linkStyle", "class", "classDef", "click", "default", "direction",
        "accTitle", "accDescr", "accDescrMultiline", "call", "href",
    };
    private static readonly HashSet<string> GenericTypeLeafNames = new(StringComparer.Ordinal) {
        "Handler", "Validator", "Command", "Query", "Request", "Notification", "CommandHandler", "QueryHandler", "RequestHandler", "NotificationHandler",
    };

    /// <summary>
    /// Returns a concise display name for a type. When the leaf segment is generic
    /// (e.g. <c>Handler</c>), includes the enclosing type (<c>CreateCustomerCommand.Handler</c>);
    /// when the leaf is already specific (<c>UpsertCategoryCommandHandler</c>), keeps it.
    /// </summary>
    internal static string ShortTypeName(string? fullName) {
        if (string.IsNullOrEmpty(fullName)) return "";
        var trimmed = fullName.Trim();
        var dot = trimmed.LastIndexOf('.');
        if (dot < 0) return trimmed;
        var leaf = trimmed[(dot + 1)..];
        if (!GenericTypeLeafNames.Contains(leaf)) return leaf;
        var prevDot = trimmed.LastIndexOf('.', dot - 1);
        var enclosing = prevDot < 0 ? trimmed[..dot] : trimmed[(prevDot + 1)..dot];
        return string.IsNullOrEmpty(enclosing) ? leaf : $"{enclosing}.{leaf}";
    }

    /// <summary>
    /// Returns <see cref="ShortTypeName(string?)"/> when unique within <paramref name="allFullNames"/>,
    /// or the minimal disambiguating suffix when multiple types share a leaf/short name.
    /// </summary>
    internal static string ShortTypeName(string? fullName, IEnumerable<string>? allFullNames) {
        var baseShort = ShortTypeName(fullName);
        if (string.IsNullOrEmpty(fullName) || allFullNames is null) return baseShort;
        var map = BuildShortNameMap(allFullNames);
        var trimmed = fullName.Trim();
        return map.TryGetValue(trimmed, out var resolved) ? resolved : baseShort;
    }

    /// <summary>Resolve each distinct name once. CQRS nodes keep short qualified names intact on collisions.</summary>
    internal static Dictionary<string, string> BuildShortNameMap(IEnumerable<string>? allFullNames, bool preserveShallowNames = false) {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (allFullNames is null) return result;
        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        var collisions = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var raw in allFullNames) {
            var full = raw?.Trim() ?? "";
            if (full.Length == 0 || result.ContainsKey(full)) continue;
            var label = ShortTypeName(full);
            result.Add(full, label);
            if (first.TryAdd(label, full)) continue;
            if (!collisions.TryGetValue(label, out var group)) collisions[label] = group = [first[label]];
            group.Add(full);
        }
        foreach (var (label, group) in collisions) {
            var start = label.Contains('.', StringComparison.Ordinal) ? 3 : 2;
            var peers = group.Select(n => n.Split('.', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            // Prefer the closest distinctive segment, then the shortest unique contiguous suffix.
            var counts = new Dictionary<(int Offset, string Segment), int>();
            foreach (var parts in peers)
                for (var n = start; n <= parts.Length; n++) {
                    var key = (n, parts[^n]);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            var suffixes = new Dictionary<int, HashSet<string>>();
            for (var i = 0; i < group.Count; i++) {
                var full = group[i];
                var parts = peers[i];
                result[full] = preserveShallowNames && full.Count(c => c == '.') <= 2 ? full : Resolve(parts) ?? full;
            }
            string? Resolve(string[] parts) {
                for (var n = start; n <= parts.Length; n++)
                    if (counts[(n, parts[^n])] == 1) return $"{parts[^n]}.{label}";
                for (var n = start; n <= parts.Length; n++) {
                    if (!suffixes.TryGetValue(n, out var unique)) {
                        unique = peers.Where(p => p.Length >= n).Select(p => string.Join(".", p, p.Length - n, n))
                            .GroupBy(s => s, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
                        suffixes[n] = unique;
                    }
                    var suffix = string.Join(".", parts, parts.Length - n, n);
                    if (unique.Contains(suffix)) return suffix;
                }
                return null;
            }
        }
        return result;
    }

    /// <summary>Makes an ASCII-only, Mermaid-safe base id from an arbitrary name. Reserved words are prefixed with <c>n_</c>; diagram builders add role prefixes.</summary>
    internal static string MermaidId(string? name) { var id = SanitizeMermaidId(name); return ReservedMermaidIds.Contains(id) ? "n_" + id : id; }

    /// <summary>
    /// Escapes text used inside a quoted Mermaid label. GitHub HTML-decodes its
    /// input before Mermaid sees it, so HTML entities such as <c>&amp;quot;</c>
    /// are unsafe. Mermaid's own <c>#...;</c> entities are decoded exactly once.
    /// The label must not be able to terminate its quote or inject a new line.
    /// </summary>
    internal static string MermaidLabel(string? value) {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ' ' or '-')) return value;
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.ReplaceLineEndings(" ")) {
            switch (c) {
                case '&': sb.Append("#38;"); break;
                case '"': sb.Append("#quot;"); break;
                case '<': sb.Append("#lt;"); break;
                case '>': sb.Append("#gt;"); break;
                case '|': sb.Append("#124;"); break;
                case '#': sb.Append("#35;"); break;
                default: sb.Append(char.IsControl(c) ? ' ' : c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Whether a Mermaid source is safely inside GitHub's renderer limits.</summary>
    internal static bool IsWithinMermaidLimits(string source) {
        if (source.Length > MaxMermaidTextLength) return false;
        var edges = 0;
        var lines = source.AsSpan();
        while (!lines.IsEmpty) {
            var end = lines.IndexOf('\n');
            if (IsMermaidEdgeLine(end < 0 ? lines : lines[..end]) && ++edges > MaxMermaidEdges) return false;
            if (end < 0) break;
            lines = lines[(end + 1)..];
        }
        return true;
    }
    internal static string CountText(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
    internal static string SanitizeMermaidId(string? name) {
        if (string.IsNullOrEmpty(name)) return "n";
        if (!char.IsAsciiDigit(name[0]) && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_')) return name;
        return string.Create(name.Length + (char.IsAsciiDigit(name[0]) ? 2 : 0), name, static (id, text) => {
            if (id.Length > text.Length) { id[0] = 'n'; id[1] = '_'; id = id[2..]; }
            for (var i = 0; i < text.Length; i++)
                id[i] = char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_' ? text[i] : '_';
        });
    }
    private static bool IsMermaidEdgeLine(ReadOnlySpan<char> line) => line.Contains("-->", StringComparison.Ordinal) ||
           line.Contains("-.->", StringComparison.Ordinal) || line.Contains("||--", StringComparison.Ordinal) ||
           line.Contains("|o--", StringComparison.Ordinal) || line.Contains("}o--", StringComparison.Ordinal);
}
