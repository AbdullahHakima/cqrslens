using System.Runtime.CompilerServices;

namespace CqrsLens;

/// <summary>
/// Cross-scan memo for a file-local computation (P6.2, docs/design/incremental-rescans.md).
/// <para>
/// Keys are the parse objects the analysis cache hands to the next scan for an unchanged file: <see cref="SourceFile"/>,
/// <see cref="SourceMask"/> and <see cref="CSharpScanner.ClassDecl"/>. The cache reuses an instance only when the file's content
/// (or unsaved buffer) and its parse context are unchanged, and an edited file always gets new instances. So a value computed from
/// the key and the file it belongs to, and from nothing else, stays valid exactly as long as the key is alive; there is no
/// invalidation step to get wrong. Entries go away with their keys (weak references).
/// </para>
/// <para>
/// The compute function must read only the key's own file. Values are shared between scans and must never be mutated by callers.
/// <c>CQRSLENS_DISABLE_CACHE=1</c> bypasses the memo.
/// </para>
/// </summary>
internal sealed class FileMemo<TKey, TValue> where TKey : class where TValue : class {
    private readonly ConditionalWeakTable<TKey, TValue> _table = new();

    public TValue Get(TKey key, Func<TKey, TValue> compute) {
        if (Analyzer.AnalysisWorkspaceCache.IsDisabled) return compute(key);
        if (_table.TryGetValue(key, out var cached)) return cached;
        var value = compute(key);
        // Two threads may race to compute the same pure value; the first stored one wins and both are equal.
        return _table.GetValue(key, _ => value);
    }
}
