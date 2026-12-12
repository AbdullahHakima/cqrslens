namespace CqrsLens;

/// <summary>"Did you mean" suggestions for a name that matched nothing: names that contain the query (or are
/// contained by it) rank first, then names within a small case-insensitive edit distance.</summary>
public static class NameSuggester {
    // Users often type the noun ("CreateOrder") and leave off the role suffix the type carries.
    private static readonly string[] RoleSuffixes = ["Command", "Query", "Request", "Notification", "Event", "Handler", "DbContext", "Context"];
    public static IReadOnlyList<string> Suggest(string query, IEnumerable<string> candidates, int max = 3) {
        var needle = query.Trim();
        if (needle.Length == 0) return [];
        var threshold = Math.Max(2, needle.Length / 4);
        return candidates.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(c => (Name: c, Score: Score(needle, c, threshold)))
            .Where(x => x.Score >= 0).OrderBy(x => x.Score).ThenBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Take(max).Select(x => x.Name).ToList();
    }

    private static int Score(string needle, string candidate, int threshold) {
        var simple = candidate[(candidate.LastIndexOf('.') + 1)..];
        if (simple.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
            (simple.Length >= 3 && needle.Contains(simple, StringComparison.OrdinalIgnoreCase))) return 0;
        if (candidate.Contains(needle, StringComparison.OrdinalIgnoreCase)) return 1;
        var lowerNeedle = needle.ToLowerInvariant();
        // Project names contain dots too ("Ordering.Api"), so the full name is compared as well as the simple name.
        var distance = Math.Min(Distance(lowerNeedle, simple.ToLowerInvariant(), threshold), Distance(lowerNeedle, candidate.ToLowerInvariant(), threshold));
        foreach (var suffix in RoleSuffixes) {
            if (simple.Length > suffix.Length && simple.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                distance = Math.Min(distance, Distance(lowerNeedle, simple[..^suffix.Length].ToLowerInvariant(), threshold));
        }
        return distance <= threshold ? 1 + distance : -1;
    }

    private static int Distance(string a, string b, int cap) {
        if (Math.Abs(a.Length - b.Length) > cap) return cap + 1;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++) {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[b.Length];
    }
}
