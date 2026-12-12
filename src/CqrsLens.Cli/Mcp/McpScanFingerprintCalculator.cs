using System.Security;

namespace CqrsLens;

/// <summary>
/// Cache invalidation must notice added/removed/renamed inputs as well as edits
/// whose timestamp is older than the newest file. Hash every source, project,
/// build-config, solution, explicit config and baseline file name with its size
/// and write time.
/// </summary>
internal static class McpScanFingerprintCalculator {
    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".cs", ".csproj", ".sln", ".slnx", ".razor", ".cshtml",
    };
    private static readonly HashSet<string> ScannedFileNames = new(StringComparer.OrdinalIgnoreCase) {
        "packages.config", "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".cqrslens.json", "cqrslens.json",
    };
    private static readonly HashSet<string> AncestorBuildFileNames = new(StringComparer.OrdinalIgnoreCase) {
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
    };
    private static readonly EnumerationOptions AncestorFileOptions = new() {
        RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false,
    };
    public static McpScanFingerprint Calculate(string fullRoot, string? configPath, string? baselinePath) {
        var fileCount = 0;
        var maxTicks = 0L;
        var hash = 14695981039346656037UL;
        void AddHash(ulong value) {
            for (var i = 0; i < 8; i++) { hash ^= (byte)(value >> (i * 8)); hash *= 1099511628211UL; }
        }
        void AddString(string value) {
            foreach (var character in value) { hash ^= character; hash *= 1099511628211UL; }
            AddHash(0xFFFF); // separator so "ab"+"c" != "a"+"bc"
        }
        void Include(string path) {
            try {
                var info = new FileInfo(Path.GetFullPath(path));
                if (!info.Exists) return;
                fileCount++;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (ticks > maxTicks) maxTicks = ticks;
                AddString(Path.GetRelativePath(fullRoot, info.FullName));
                AddHash((ulong)info.Length);
                AddHash((ulong)ticks);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
                // Unreadable inputs simply do not participate in the fingerprint.
            }
        }
        var uniquePaths = new HashSet<string>(PathComparer.Ordinal);
        // Compose, .proto and Dockerfile inputs feed the workspace topology, so they invalidate a cached scan too.
        var inputs = ProjectFileDiscovery.FindFiles(fullRoot, static name => ScannedExtensions.Contains(Path.GetExtension(name).ToString()) ||
            ScannedFileNames.Contains(name.ToString()) || ScanFiles.IsWorkspaceInput(name));
        inputs.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var file in inputs) uniquePaths.Add(Path.GetFullPath(file));
        try {
            var parent = Directory.GetParent(fullRoot);
            while (parent is not null) {
                try {
                    foreach (var entry in parent.EnumerateFiles("*", AncestorFileOptions)) {
                        if (AncestorBuildFileNames.Contains(entry.Name)) uniquePaths.Add(Path.GetFullPath(entry.FullName));
                    }
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) {
                    // Skip unreadable ancestor directories.
                }
                parent = parent.Parent;
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) {
            // Fall back to whatever was discovered beneath fullRoot.
        }
        if (!string.IsNullOrWhiteSpace(configPath)) {
            try { uniquePaths.Add(Path.GetFullPath(configPath)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        if (!string.IsNullOrWhiteSpace(baselinePath)) {
            try { uniquePaths.Add(Path.GetFullPath(baselinePath)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        foreach (var path in uniquePaths.OrderBy(p => p, StringComparer.Ordinal)) Include(path);
        return new McpScanFingerprint(fileCount, maxTicks, hash);
    }
}
