namespace CqrsLens;

/// <summary>
/// Reads the parts of a docker-compose file the workspace topology needs: each service's build (context and Dockerfile),
/// <c>depends_on</c> targets, and environment values. A deliberately small line-based reader for the block-style YAML compose files
/// use; flow-style mappings (<c>{ a: b }</c>), anchors and merges are skipped rather than guessed.
/// </summary>
internal static class ComposeFileReader {
    internal sealed class ComposeService {
        public required string Name { get; init; }
        public int Line { get; init; }
        public string? BuildContext { get; set; }
        public string? Dockerfile { get; set; }
        public List<(string Target, int Line)> DependsOn { get; } = new();
        public List<(string Value, int Line)> Environment { get; } = new();
    }

    /// <summary>True for <c>docker-compose*.yml|yaml</c> and <c>compose*.yml|yaml</c> file names.</summary>
    internal static bool IsComposeFileName(ReadOnlySpan<char> name) {
        var ext = Path.GetExtension(name);
        if (!ext.Equals(".yml", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase)) return false;
        return name.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase) || name.StartsWith("compose", StringComparison.OrdinalIgnoreCase);
    }

    internal static List<ComposeService> Parse(string text) {
        var services = new List<ComposeService>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        int servicesIndent = -1, serviceIndent = -1, keyIndent = -1, sectionIndent = -1;
        ComposeService? current = null;
        string? section = null; // build | depends_on | environment
        for (var i = 0; i < lines.Length; i++) {
            var raw = StripComment(lines[i]);
            if (raw.Trim().Length == 0) continue;
            var indent = raw.Length - raw.TrimStart(' ').Length;
            var line = raw.Trim();
            if (servicesIndent < 0 || indent <= servicesIndent) {
                // Top-level key: only "services:" opens the section this reader walks.
                if (indent == 0 || servicesIndent >= 0) {
                    servicesIndent = line == "services:" ? indent : -1;
                    serviceIndent = keyIndent = -1; current = null; section = null;
                }
                continue;
            }
            if (serviceIndent < 0 || indent <= serviceIndent) {
                serviceIndent = indent; keyIndent = -1; section = null; current = null;
                if (TrySplitKey(line, out var name, out var rest) && rest.Length == 0 && !name.StartsWith("x-", StringComparison.Ordinal)) {
                    current = new ComposeService { Name = name, Line = i + 1 };
                    services.Add(current);
                }
                continue;
            }
            if (current is null) continue;
            if (keyIndent < 0 || indent <= keyIndent) {
                keyIndent = indent; section = null; sectionIndent = -1;
                if (!TrySplitKey(line, out var key, out var value)) continue;
                switch (key) {
                    case "build":
                        if (value.Length > 0) current.BuildContext = Unquote(value); else section = "build";
                        break;
                    case "depends_on":
                        if (value.StartsWith('[')) foreach (var t in SplitFlowList(value)) current.DependsOn.Add((t, i + 1));
                        else section = "depends_on";
                        break;
                    case "environment":
                        if (value.Length == 0) section = "environment";
                        break;
                }
                continue;
            }
            // Only the section's direct children count; deeper lines (depends_on.<svc>.condition) are details.
            if (sectionIndent < 0) sectionIndent = indent;
            if (indent != sectionIndent) continue;
            switch (section) {
                case "build": {
                    if (!TrySplitKey(line, out var k, out var v)) break;
                    if (k == "context") current.BuildContext = Unquote(v);
                    else if (k == "dockerfile") current.Dockerfile = Unquote(v);
                    break;
                }
                case "depends_on": {
                    if (line.StartsWith("- ", StringComparison.Ordinal)) current.DependsOn.Add((Unquote(line[2..].Trim()), i + 1));
                    else if (TrySplitKey(line, out var k, out _)) current.DependsOn.Add((k, i + 1));
                    break;
                }
                case "environment": {
                    string value;
                    if (line.StartsWith("- ", StringComparison.Ordinal)) {
                        var entry = Unquote(line[2..].Trim());
                        var eq = entry.IndexOf('=');
                        value = eq > 0 ? entry[(eq + 1)..] : "";
                    } else value = TrySplitKey(line, out _, out var v) ? Unquote(v) : "";
                    if (value.Length > 0) current.Environment.Add((value, i + 1));
                    break;
                }
            }
        }
        return services;
    }

    private static bool TrySplitKey(string line, out string key, out string rest) {
        key = rest = "";
        if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith('&') || line.StartsWith("<<", StringComparison.Ordinal)) return false;
        var colon = FindKeyColon(line);
        if (colon <= 0) return false;
        key = Unquote(line[..colon].Trim());
        rest = line[(colon + 1)..].Trim();
        if (rest.StartsWith('&')) rest = ""; // an anchor on a mapping key
        return key.Length > 0;
    }

    private static int FindKeyColon(string line) {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++) {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == ':' && (i + 1 == line.Length || line[i + 1] == ' ')) return i;
        }
        return -1;
    }

    private static string StripComment(string line) {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++) {
            var c = line[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '#' && (i == 0 || line[i - 1] is ' ' or '\t')) return line[..i].TrimEnd();
        }
        return line.Replace('\t', ' ').TrimEnd();
    }

    private static IEnumerable<string> SplitFlowList(string value)
        => value.Trim('[', ']', ' ').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Unquote).Where(s => s.Length > 0);

    private static string Unquote(string value) {
        var v = value.Trim();
        return v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')) ? v[1..^1] : v;
    }
}
