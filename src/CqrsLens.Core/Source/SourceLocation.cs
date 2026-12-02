using System.Runtime.CompilerServices;

namespace CqrsLens;

/// <summary>A 1-based source location. File paths are relative to the scan root when possible.</summary>
public sealed record SourceLocation(string File, int Line, int Column) {
    private static readonly ConditionalWeakTable<string, int[]> LineStartsCache = new();
    public string FilePath => File;
    public override string ToString() => $"{File}:{Line}:{Column}";
    public static SourceLocation? Create(string? filePath, string rootPath, string code, int index) {
        if (string.IsNullOrEmpty(filePath) || index < 0 || index > code.Length) return null;
        var lineStarts = LineStartsCache.GetValue(code, static source => BuildLineStarts(source));
        var pos = Array.BinarySearch(lineStarts, index);
        var lineIndex = pos >= 0 ? pos : (~pos - 1);
        var lineStart = lineStarts[lineIndex];
        return new SourceLocation(RelativeFile(filePath, rootPath), lineIndex + 1, index - lineStart + 1);
    }
    private static int[] BuildLineStarts(string code) {
        var starts = new List<int> { 0 };
        var span = code.AsSpan();
        var offset = 0;
        while (true) {
            var nl = span[offset..].IndexOf('\n');
            if (nl < 0) break;
            offset += nl + 1;
            starts.Add(offset);
        }
        return starts.ToArray();
    }
    public static SourceLocation? FromLine(string? filePath, string rootPath, int line, int column) {
        if (string.IsNullOrEmpty(filePath)) return null;
        return new SourceLocation(RelativeFile(filePath, rootPath), Math.Max(1, line), Math.Max(1, column));
    }
    private static string RelativeFile(string filePath, string rootPath) {
        var relative = Path.GetRelativePath(rootPath, filePath).Replace(Path.DirectorySeparatorChar, '/');
        return relative;
    }
}
