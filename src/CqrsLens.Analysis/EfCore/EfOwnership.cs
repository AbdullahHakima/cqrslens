namespace CqrsLens;

/// <summary>Owned and complex types (EF Core stores them with their owner), shared by both model builders.</summary>
internal static class EfOwnership {
    /// <summary>How <paramref name="ownerFullName"/>.<paramref name="navigation"/> (a property whose type or element type is <paramref name="targetFullName"/>) is owned, or <see langword="null"/> when it is a regular navigation.</summary>
    public static (bool IsMany, bool IsComplex)? Classify(string ownerFullName, string declaringFullName, string navigation, string targetFullName, bool isCollection,
        IReadOnlyList<string> targetAttributes, EfCoreTextModelBuilder.FluentConfig fluent) {
        if ((fluent.FindOwned(ownerFullName, navigation) ?? fluent.FindOwned(declaringFullName, navigation)) is { } configured &&
            string.Equals(configured.Target, targetFullName, StringComparison.Ordinal))
            return (configured.IsMany, configured.IsComplex);
        if (EfAnnotations.HasAttribute(targetAttributes, "ComplexType") && !isCollection) return (false, true);
        if (EfAnnotations.HasAttribute(targetAttributes, "Owned") || fluent.OwnedTypes.Contains(targetFullName)) return (isCollection, false);
        return null;
    }

    /// <summary>Adds one relationship per owned navigation (owner → owned type) ahead of convention inference, and marks owned entities.</summary>
    public static List<EfCoreTextModelBuilder.RelationshipConfig> Relationships(DbContextInfo context,
        IReadOnlyDictionary<(string Owner, string Navigation), (bool IsMany, bool IsComplex)> owned) {
        var configs = new List<EfCoreTextModelBuilder.RelationshipConfig>();
        var byName = context.Entities.ToDictionary(e => e.FullName, StringComparer.Ordinal);
        foreach (var ((owner, navigation), kind) in owned.OrderBy(o => o.Key.Owner, StringComparer.Ordinal).ThenBy(o => o.Key.Navigation, StringComparer.Ordinal)) {
            if (!byName.TryGetValue(owner, out var ownerEntity)) continue;
            var property = ownerEntity.Properties.FirstOrDefault(p => p.IsNavigation && string.Equals(p.Name, navigation, StringComparison.Ordinal));
            if (property?.TargetEntity is not { } target || !byName.TryGetValue(target, out var ownedEntity)) continue;
            ownedEntity.Ownership ??= kind.IsComplex ? "complex" : "owned";
            configs.Add(new EfCoreTextModelBuilder.RelationshipConfig(owner, target, navigation, null, null, kind.IsComplex,
                kind.IsMany ? EntityRelationshipKind.OneToMany : EntityRelationshipKind.OneToOne, kind.IsComplex ? "complex" : "owned"));
        }
        return configs;
    }
}
