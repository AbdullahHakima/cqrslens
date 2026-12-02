namespace CqrsLens;

/// <summary>Deterministic one-to-one multiset pairing for diff comparers.</summary>
internal static class DiffPairing {
    public static IEnumerable<(T? Base, T? Head)> Pair<T>(IEnumerable<T> baseItems, IEnumerable<T> headItems, Func<T, string> keySelector,
        StringComparer keyComparer, Func<T, string> tieBreaker) where T : class {
        var baseQueues = new Dictionary<string, Queue<T>>(keyComparer);
        foreach (var item in baseItems.OrderBy(keySelector, keyComparer).ThenBy(tieBreaker, StringComparer.Ordinal)) {
            var key = keySelector(item);
            if (!baseQueues.TryGetValue(key, out var queue)) baseQueues[key] = queue = new Queue<T>();
            queue.Enqueue(item);
        }
        foreach (var head in headItems.OrderBy(keySelector, keyComparer).ThenBy(tieBreaker, StringComparer.Ordinal)) {
            var key = keySelector(head);
            if (baseQueues.TryGetValue(key, out var queue) && queue.TryDequeue(out var baseline)) yield return (baseline, head);
            else yield return (null, head);
        }
        foreach (var kvp in baseQueues.OrderBy(kv => kv.Key, keyComparer)) {
            while (kvp.Value.TryDequeue(out var leftover)) yield return (leftover, null);
        }
    }
}
