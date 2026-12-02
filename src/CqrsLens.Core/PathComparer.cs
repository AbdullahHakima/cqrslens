namespace CqrsLens;

/// <summary>OS-aware file-system path comparison helpers.</summary>
internal static class PathComparer {
    public static StringComparer Ordinal { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static StringComparison Comparison { get; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
