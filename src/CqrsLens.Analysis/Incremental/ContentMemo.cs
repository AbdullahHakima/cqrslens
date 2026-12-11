using System.Collections.Concurrent;

namespace CqrsLens;

/// <summary>
/// Cross-scan memo for a pure function of a string (P6.2, docs/design/incremental-rescans.md).
/// <para>
/// For text that later phases cut out afresh on every scan (a method body, a masked slice), so there is no stable object to key
/// on. The key is the text itself: equal text gives an equal value, so there is nothing to invalidate. The memo is bounded (it is
/// emptied when it reaches <see cref="MaxEntries"/>), values must never be mutated by callers, and <c>CQRSLENS_DISABLE_CACHE=1</c>
/// bypasses it.
/// </para>
/// </summary>
internal sealed class ContentMemo<TValue> where TValue : class {
    internal const int MaxEntries = 100_000;
    private readonly ConcurrentDictionary<string, TValue> _byText = new(StringComparer.Ordinal);

    public TValue Get(string text, Func<string, TValue> compute) {
        if (Analyzer.AnalysisWorkspaceCache.IsDisabled) return compute(text);
        if (_byText.TryGetValue(text, out var cached)) return cached;
        var value = compute(text);
        if (_byText.Count >= MaxEntries) _byText.Clear();
        return _byText.GetOrAdd(text, value);
    }
}
