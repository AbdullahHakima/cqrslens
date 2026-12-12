namespace CqrsLens;

/// <summary>
/// A user-defined architecture rule from the <c>architectureRules</c> array of .cqrslens.json. Findings use <see cref="Id"/>
/// as their check code, so they flow through severities, baselines, SARIF and <c>--strict</c> like built-in checks.
/// </summary>
public sealed record ArchitectureRule(string Id, ArchitectureRuleKind Kind, CheckSeverity Severity, string? Because) {
    /// <summary>Dependency rules: the code the rule constrains.</summary>
    public IReadOnlyList<RuleSelector> From { get; init; } = [];

    /// <summary>Dependency rules: what <see cref="From"/> must not depend on.</summary>
    public IReadOnlyList<RuleSelector> MustNotDependOn { get; init; } = [];

    /// <summary>Dependency rules: follow project references transitively (default true).</summary>
    public bool Transitive { get; init; } = true;

    /// <summary>Convention rules: which shapes are checked.</summary>
    public RuleTypeSet? Types { get; init; }

    /// <summary>Convention rules: optional scope (layer, project or namespace selectors).</summary>
    public IReadOnlyList<RuleSelector> In { get; init; } = [];

    /// <summary>Convention rules: required simple-name pattern.</summary>
    public NamePattern? NameMatches { get; init; }

    /// <summary>Convention rules: required namespace pattern.</summary>
    public NamePattern? NamespaceMatches { get; init; }
}
