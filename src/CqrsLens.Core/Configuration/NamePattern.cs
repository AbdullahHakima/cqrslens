using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// A wildcard pattern for type, namespace, project, layer and package names. <c>*</c> matches any run of characters
/// (dots included) and <c>?</c> one character; everything else is literal. A trailing <c>.*</c> also matches the bare prefix,
/// so <c>Shop.Domain.*</c> covers <c>Shop.Domain</c> and every namespace below it. Layer, project and package matching is
/// case-insensitive; type and namespace matching is case-sensitive, like C#.
/// </summary>
public sealed class NamePattern {
    private readonly Regex _caseSensitive;
    private readonly Regex _caseInsensitive;
    private NamePattern(string text) {
        Text = text;
        // "Ns.*" means "Ns or anything below it" (ArchUnit's ResideInNamespaceOrBelow), so the bare prefix matches too.
        var orBelow = text.Length > 2 && text.EndsWith(".*", StringComparison.Ordinal);
        var body = orBelow ? text[..^2] : text;
        var regex = "^" + string.Concat(body.Select(c => c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) })) + (orBelow ? @"(\..*)?$" : "$");
        _caseSensitive = new Regex(regex, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
        _caseInsensitive = new Regex(regex, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }
    public string Text { get; }
    public override string ToString() => Text;
    public bool IsMatch(string? value, bool ignoreCase) => value is not null && (ignoreCase ? _caseInsensitive : _caseSensitive).IsMatch(value);

    public static bool TryCreate(string? text, out NamePattern? pattern, out string? error) {
        pattern = null;
        error = null;
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) { error = "patterns cannot be empty"; return false; }
        if (trimmed.Length > 512 || trimmed.Any(char.IsControl)) { error = $"pattern '{trimmed}' is too long or contains control characters"; return false; }
        pattern = new NamePattern(trimmed);
        return true;
    }
}
