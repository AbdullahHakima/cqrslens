using System.Security.Cryptography;
using System.Text;

namespace CqrsLens;

/// <summary>
/// Unsaved editor buffers that replace on-disk file content for one scan (<see cref="AnalysisOptions.SourceOverlays"/>). Only existing
/// <c>.cs</c> files under the scan root are kept: a buffer for a file that is not on disk, outside the root, or of another type is
/// ignored, so an overlay can change what a file says but never which files are scanned.
/// </summary>
internal sealed class SourceOverlays {
    internal static readonly SourceOverlays None = new(new Dictionary<string, Entry>(PathComparer.Ordinal));

    internal sealed record Entry(string Content, byte[] Hash);

    private readonly Dictionary<string, Entry> _byPath;

    private SourceOverlays(Dictionary<string, Entry> byPath) => _byPath = byPath;

    internal int Count => _byPath.Count;

    internal static SourceOverlays Create(string root, IReadOnlyDictionary<string, string> raw) {
        if (raw.Count == 0) return None;
        var byPath = new Dictionary<string, Entry>(PathComparer.Ordinal);
        foreach (var (path, content) in raw) {
            if (ResolveInputPath(root, path) is not { } full) continue;
            // A disk read drops a UTF-8 byte-order mark; an editor buffer may still carry it as U+FEFF.
            var text = content.Length > 0 && content[0] == '\uFEFF' ? content[1..] : content;
            byPath[full] = new Entry(text, SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        }
        return byPath.Count == 0 ? None : new SourceOverlays(byPath);
    }

    internal bool TryGet(string fullPath, out Entry entry) => _byPath.TryGetValue(fullPath, out entry!);

    /// <summary>Resolve a buffer using the same eligibility rules for scanning and output protection.</summary>
    internal static string? ResolveInputPath(string root, string path) {
        string full;
        try { full = Path.GetFullPath(path, root); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return full.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && IsUnder(root, full) && File.Exists(full) ? full : null;
    }

    private static bool IsUnder(string root, string full) {
        var relative = Path.GetRelativePath(root, full);
        return relative != "." && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
