using static CqrsLens.ArchitectureDiff;
namespace CqrsLens;

/// <summary>Matches handlers by full name and request name.</summary>
internal static class HandlerDiffComparer {
    public static HandlerDiffSection Compare(IReadOnlyList<JsonHandler> baseHandlers, IReadOnlyList<JsonHandler> headHandlers) {
        static string Key(JsonHandler handler) => DiffKey.Combine(handler.FullName, handler.RequestName);
        var added = new List<JsonHandler>();
        var removed = new List<JsonHandler>();
        foreach (var (baseline, head) in DiffPairing.Pair(baseHandlers, headHandlers, Key,
                     StringComparer.Ordinal, h => DiffKey.Combine(h.Project, h.Location?.File, h.Location?.Line.ToString()))) {
            if (baseline is null && head is not null) added.Add(head);
            else if (head is null && baseline is not null) removed.Add(baseline);
        }
        return new HandlerDiffSection {
            Added = added.OrderBy(handler => handler.FullName, StringComparer.Ordinal).ThenBy(handler => handler.RequestName, StringComparer.Ordinal).ToList(),
            Removed = removed.OrderBy(handler => handler.FullName, StringComparer.Ordinal)
                .ThenBy(handler => handler.RequestName, StringComparer.Ordinal).ToList(),
        };
    }
}
