using static CqrsLens.CliRunner;
namespace CqrsLens;

/// <summary>Validates scan inputs and merges command-line flags with .cqrslens.json.</summary>
internal static class ScanPreparer {
    public static PreparedScan Prepare(CliOptions options, bool requireProjects = true) {
        var path = options.Path!;
        var (root, configRoot, projectScope) = ResolveScanTarget(path);
        var settings = ConfigurationLoader.Load(configRoot, options.ConfigPath);
        var ciRoot = ResolveCiRoot(options.CiRoot);
        if (requireProjects && projectScope is null && CsprojParser.FindProjectFiles(root).Count == 0) {
            throw new CliFailureException($"no .csproj files found under: {path}{Environment.NewLine}" +
                "CqrsLens scans .NET solutions - point it at a folder containing at least one project.", ExitCodes.NoProjects);
        }
        return new PreparedScan(root, path, ciRoot,
            settings, options.AnalysisModeSpecified ? options.AnalysisMode : settings.AnalysisMode ?? options.AnalysisMode,
            options.RenderModeSpecified ? options.RenderMode
                : settings.RenderMode ?? options.RenderMode, options.MarkersSpecified ? options.Markers : settings.Markers,
            options.HandlerMarkersSpecified ? options.HandlerMarkers : settings.HandlerMarkers,
            options.WatermarkSpecified ? options.Watermark : settings.Watermark, options.GeneratedAt, options.CqrsMapSplitSpecified ? options.CqrsMapSplit
                : settings.CqrsMapSplit ?? options.CqrsMapSplit) {
            ProjectScope = projectScope, CancellationToken = options.CancellationToken,
            SourceOverlays = options.SourceOverlays ?? (options.OverlaysPath is { } overlays ? SourceOverlayFile.Read(overlays) : SourceOverlayFile.Empty),
        };
    }

    /// <summary>
    /// A folder scans every project beneath it. A <c>.sln</c>/<c>.slnx</c>/<c>.slnf</c> file scans exactly the C# projects it lists
    /// (from their common directory), and a <c>.csproj</c> file scans that one project.
    /// </summary>
    internal static ScanTarget ResolveScanTarget(string path) {
        if (Directory.Exists(path)) { var dir = Path.GetFullPath(path); return new ScanTarget(dir, dir, null); }
        if (!File.Exists(path)) throw new CliFailureException($"path not found: {path}", ExitCodes.PathNotFound);
        var full = Path.GetFullPath(path);
        var fileDir = Path.GetDirectoryName(full)!;
        if (full.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return new ScanTarget(fileDir, fileDir, new HashSet<string>(PathComparer.Ordinal) { full });
        if (!SolutionFileReader.IsSolutionFile(full))
            throw new CliFailureException($"'{path}' is a file; pass a folder, a .sln/.slnx/.slnf solution, or a .csproj project.", ExitCodes.Usage);
        SolutionScope scope;
        try { scope = SolutionFileReader.Read(full); }
        catch (InvalidDataException ex) { throw new CliFailureException(ex.Message, ExitCodes.NoProjects); }
        if (scope.ProjectPaths.Count == 0)
            throw new CliFailureException($"none of the C# projects listed in '{path}' exist on disk.", ExitCodes.NoProjects);
        // Missing projects stay in the scope so the analyzer reports them as ProjectNotFound diagnostics.
        return new ScanTarget(scope.RootPath, fileDir, scope.ProjectPaths.Concat(scope.MissingProjectPaths).ToHashSet(PathComparer.Ordinal));
    }
    private static string? ResolveCiRoot(string? raw) {
        if (raw is null) return null;
        string full;
        try {
            full = Path.GetFullPath(raw);
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
            throw new CliFailureException($"invalid --ci-root '{raw}': {ex.Message}", ExitCodes.Usage);
        }
        if (!Directory.Exists(full))
            throw new CliFailureException($"--ci-root directory not found: {raw}", ExitCodes.Usage);
        return full;
    }
}
