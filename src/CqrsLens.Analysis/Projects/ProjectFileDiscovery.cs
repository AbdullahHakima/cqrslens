using System.IO.Enumeration;
using System.Security;

namespace CqrsLens;

/// <summary>Zero-allocation filesystem discovery of project and source files, skipping build/tooling folders and reparse points.</summary>
internal static class ProjectFileDiscovery {
    private static readonly EnumerationOptions WalkOptions = new() {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false,
    };

    /// <summary>True when any path segment is a build/tooling folder. Callers scanning a specific root should use the root-relative overload so that a root located beneath a folder named bin/obj is still scanned.</summary>
    internal static bool IsSkippedPath(string path) {
        var span = path.AsSpan();
        while (!span.IsEmpty) {
            var sep = span.IndexOfAny('/', '\\');
            var segment = sep < 0 ? span : span[..sep];
            if (!segment.IsEmpty && IsSkippedFolderName(segment)) return true;
            if (sep < 0) break;
            span = span[(sep + 1)..];
        }
        return false;
    }

    /// <summary>True when a path is skipped relative to <paramref name="root"/>.</summary>
    internal static bool IsSkippedPath(string path, string root) => IsSkippedPath(Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path)));
    internal static List<string> FindProjectFiles(string root) => FindWithExtension(root, ".csproj");
    internal static List<string> FindSourceFiles(string root) => FindWithExtension(root, ".cs");
    internal static List<string> FindRazorFiles(string root) => FindWithExtension(root, ".razor");
    internal static List<string> FindFilesByExtensions(string rootDir, IReadOnlySet<string> extensions)
        => FindMatchingFiles(rootDir, extensions, fileNames: null);
    internal static List<string> FindMatchingFiles(string rootDir, IReadOnlySet<string>? extensions, IReadOnlySet<string>? fileNames) {
        if (!Directory.Exists(rootDir)) return new List<string>();
        var fullRoot = Path.GetFullPath(rootDir);
        try {
            var enumerable = new FileSystemEnumerable<string>(fullRoot, static (ref FileSystemEntry entry) => entry.ToFullPath(), WalkOptions) {
                ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    !IsSkippedFolderName(entry.FileName), ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    ((extensions is not null && extensions.Contains(Path.GetExtension(entry.FileName).ToString())) ||
                     (fileNames is not null && fileNames.Contains(entry.FileName.ToString()))),
            };
            var results = new List<string>(enumerable);
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return new List<string>(); }
    }
    internal delegate bool FileNamePredicate(ReadOnlySpan<char> fileName);

    /// <summary>Every file under the root (same folder rules as the other walks) whose name satisfies the predicate, unsorted.</summary>
    internal static List<string> FindFiles(string rootDir, FileNamePredicate include) {
        if (!Directory.Exists(rootDir)) return new List<string>();
        var fullRoot = Path.GetFullPath(rootDir);
        try {
            var enumerable = new FileSystemEnumerable<string>(fullRoot, static (ref FileSystemEntry entry) => entry.ToFullPath(), WalkOptions) {
                ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    !IsSkippedFolderName(entry.FileName), ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 && include(entry.FileName),
            };
            return new List<string>(enumerable);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return new List<string>(); }
    }
    private static List<string> FindWithExtension(string rootDir, string extension) {
        if (!Directory.Exists(rootDir)) return new List<string>();
        var fullRoot = Path.GetFullPath(rootDir);
        try {
            var enumerable = new FileSystemEnumerable<string>(fullRoot, static (ref FileSystemEntry entry) => entry.ToFullPath(), WalkOptions) {
                ShouldRecursePredicate = static (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    !IsSkippedFolderName(entry.FileName), ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    Path.GetExtension(entry.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase),
            };
            var results = new List<string>(enumerable);
            results.Sort(StringComparer.OrdinalIgnoreCase);
            return results;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { return new List<string>(); }
    }
    private static bool IsSkippedFolderName(ReadOnlySpan<char> name) => name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
           name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);
}
