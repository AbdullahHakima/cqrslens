namespace CqrsLens;

/// <summary>
/// One side of a custom rule, written <c>kind:pattern</c> in .cqrslens.json: <c>layer:Domain</c>, <c>project:*.Infrastructure</c>,
/// <c>namespace:Shop.Domain.*</c> or <c>package:Microsoft.EntityFrameworkCore*</c>. See <see cref="NamePattern"/> for wildcards.
/// </summary>
public sealed record RuleSelector(RuleSelectorKind Kind, NamePattern Pattern) {
    public override string ToString() => $"{Kind.ToString().ToLowerInvariant()}:{Pattern}";

    public static bool TryParse(string text, out RuleSelector? selector, out string? error) {
        selector = null;
        error = null;
        var colon = text.IndexOf(':');
        if (colon <= 0 || colon == text.Length - 1) { error = $"selector '{text}' must be written kind:pattern (layer, project, namespace or package)"; return false; }
        var kind = text[..colon].Trim().ToLowerInvariant() switch {
            "layer" => RuleSelectorKind.Layer, "project" => RuleSelectorKind.Project, "namespace" => RuleSelectorKind.Namespace,
            "package" => RuleSelectorKind.Package, _ => (RuleSelectorKind?)null,
        };
        if (kind is null) { error = $"selector '{text}' has unknown kind '{text[..colon]}' - use layer, project, namespace or package"; return false; }
        if (!NamePattern.TryCreate(text[(colon + 1)..], out var pattern, out error)) return false;
        selector = new RuleSelector(kind.Value, pattern!);
        return true;
    }
}
