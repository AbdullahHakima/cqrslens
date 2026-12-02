namespace CqrsLens;

/// <summary>
/// Deterministic presentation order for pipeline behaviors by registration site.
/// <para>
/// Registered sites are ordered by their source file (ordinal) then their first
/// source line; within a site, behaviors are ordered by their 1-based registration
/// ordinal, then name, project and source. Behaviors with no resolvable registration
/// site follow the registered groups, ordered by name, project then source. This is a
/// presentation order only — it is neither an execution order nor an order claim
/// across sites.
/// </para>
/// </summary>
internal static class BehaviorOrdering {
    internal sealed record SiteGroup(string Site, IReadOnlyList<BehaviorInfo> Behaviors);
    internal static IReadOnlyList<SiteGroup> Registered(IReadOnlyList<BehaviorInfo> behaviors) => behaviors
            .Where(b => b.RegistrationSite is not null).GroupBy(b => b.RegistrationSite!, StringComparer.Ordinal).Select(g => new SiteGroup(g.Key,
                g.OrderBy(b => b.RegistrationOrder ?? int.MaxValue).ThenBy(b => b.Name, StringComparer.Ordinal)
                    .ThenBy(b => b.ProjectName, StringComparer.Ordinal).ThenBy(b => b.Location?.File, StringComparer.Ordinal)
                    .ThenBy(b => b.Location?.Line ?? 0).ToList())).OrderBy(g => g.Behaviors.Min(b => b.Location?.File) ?? g.Site, StringComparer.Ordinal)
            .ThenBy(g => g.Behaviors.Min(b => b.Location?.Line ?? int.MaxValue)).ThenBy(g => g.Site, StringComparer.Ordinal).ToList();
    internal static IReadOnlyList<BehaviorInfo> Unregistered(IReadOnlyList<BehaviorInfo> behaviors) => behaviors
            .Where(b => b.RegistrationSite is null).OrderBy(b => b.Name, StringComparer.Ordinal)
            .ThenBy(b => b.ProjectName, StringComparer.Ordinal).ThenBy(b => b.Location?.File, StringComparer.Ordinal)
            .ThenBy(b => b.Location?.Line ?? 0).ToList();

    /// <summary>All behaviors in presentation order: registered groups, then unregistered.</summary>
    internal static IReadOnlyList<BehaviorInfo> Flattened(IReadOnlyList<BehaviorInfo> behaviors) => Registered(behaviors)
            .SelectMany(g => g.Behaviors).Concat(Unregistered(behaviors)).ToList();
    internal const string RegisteredOrderNote = "Behaviors are listed in registered order — the order of their DI registration " +
        "expressions in the scanned source. Execution order is not guaranteed and is not " + "proven by the scan.";
    internal const string UnregisteredHeading = "Registration site not found — order not determinable";
    internal static string ChainCaption(IReadOnlyList<BehaviorInfo> behaviors) {
        var unregistered = behaviors.Count(b => b.RegistrationSite is null);
        var caption = $"{MermaidDiagramText.CountText(behaviors.Count, "behavior")} in registered order. " + "Execution order is not guaranteed and is not proven by the scan.";
        if (unregistered > 0) {
            caption += unregistered == 1 ? " 1 behavior has no resolvable registration site and is appended after the registered ones."
                : $" {unregistered} behaviors have no resolvable registration site and are appended after the registered ones.";
            caption += " Their order is not determinable.";
        }
        return caption;
    }
}
