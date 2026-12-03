namespace CqrsLens;

/// <summary>What a custom architecture rule asserts.</summary>
public enum ArchitectureRuleKind {
    /// <summary>Code selected by <c>from</c> must not depend on anything selected by <c>mustNotDependOn</c>.</summary>
    Dependency,

    /// <summary>Shapes selected by <c>types</c> (optionally limited by <c>in</c>) must match a name and/or namespace pattern.</summary>
    Convention,
}
