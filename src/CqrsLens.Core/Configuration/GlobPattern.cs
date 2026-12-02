using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// A root-relative glob used by .cqrslens.json. Patterns use '/' separators;
/// '**' crosses directories, '*' stays within one segment and '?' matches one
/// character. Matching is case-insensitive so configs behave the same on
/// Windows and Linux.
/// </summary>
public sealed class GlobPattern {
    private readonly Regex _regex;
    public GlobPattern(string pattern) {
        if (string.IsNullOrWhiteSpace(pattern)) throw new ArgumentException("Glob patterns cannot be empty.", nameof(pattern));
        Pattern = CollapseDoubleStars(Normalize(pattern));
        if (string.IsNullOrEmpty(Pattern)) throw new ArgumentException("Glob patterns cannot be empty.", nameof(pattern));
        _regex = new Regex(ToRegex(Pattern), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    }
    public string Pattern { get; }
    public bool IsMatch(string relativePath) => IsMatchNormalized(Normalize(relativePath));
    internal bool IsMatchNormalized(string normalizedRelativePath) => _regex.IsMatch(normalizedRelativePath);
    internal static string Normalize(string value) {
        var normalized = value.Replace('\\', '/').Trim().TrimStart('/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        if (normalized == ".") return string.Empty;
        return normalized;
    }
    private static string CollapseDoubleStars(string pattern) {
        while (pattern.Contains("**/**/", StringComparison.Ordinal)) pattern = pattern.Replace("**/**/", "**/", StringComparison.Ordinal);
        while (pattern.EndsWith("/**/**", StringComparison.Ordinal)) pattern = pattern[..^3];
        if (pattern == "**/**") return "**";
        return pattern;
    }
    private static string ToRegex(string pattern) {
        var regex = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++) {
            var c = pattern[i];
            if (c == '*') {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*') {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/') {
                        i++;
                        regex.Append("(?:.*/)?");
                    } else { regex.Append(".*"); }
                } else { regex.Append("[^/]*"); }
            } else if (c == '?') {
                regex.Append("[^/]");
            } else { regex.Append(Regex.Escape(c.ToString())); }
        }
        return regex.Append('$').ToString();
    }
}
