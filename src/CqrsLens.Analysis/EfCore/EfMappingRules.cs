namespace CqrsLens;

/// <summary>Which source properties EF Core maps, shared by the text and Roslyn model builders so both modes agree.</summary>
internal static class EfMappingRules {
    /// <summary>
    /// A public instance property is mapped unless <c>[NotMapped]</c> or Fluent <c>Ignore</c> excludes it. A settable property
    /// (any setter or init accessor) is mapped by convention. A getter-only property is mapped when it is a collection navigation
    /// (EF Core discovers those without a setter and fills them through the backing field) or when Fluent configuration names it.
    /// </summary>
    public static bool IsMapped(string name, bool isPublic, bool isStatic, bool hasSetter, string type, IReadOnlyList<string> attributes,
        string entityFullName, string declaringFullName, EfCoreTextModelBuilder.FluentConfig fluent) {
        if (!isPublic || isStatic || EfCoreTextModelBuilder.IsIgnoredProperty(attributes)) return false;
        if (fluent.IgnoresMember(entityFullName, name) || fluent.IgnoresMember(declaringFullName, name)) return false;
        if (hasSetter) return true;
        return IsGetterOnlyCollectionType(type) || fluent.NamesMember(entityFullName, name) || fluent.NamesMember(declaringFullName, name);
    }

    /// <summary>A generic collection type (not an array: EF Core cannot add to an array it did not create).</summary>
    public static bool IsGetterOnlyCollectionType(string type) {
        var normalized = EfAnnotations.NormalizeType(type).TrimEnd('?');
        return !normalized.EndsWith(']') && EfAnnotations.TryGetCollectionElementType(normalized, out _);
    }
}
