using static CqrsLens.CliRunner;
namespace CqrsLens;

/// <summary>Validates scan inputs and merges command-line flags with .cqrslens.json.</summary>
internal static class ScanPreparer {
    public static PreparedScan Prepare(CliOptions options, bool requireProjects = true) {
        var target = options.ExtraPaths.Count > 0 ? ResolveWorkspaceTarget([options.Path!, .. options.ExtraPaths]) : ResolveScanTarget(options.Path!);
        var (root, configRoot, projectScope) = target;
        var path = options.ExtraPaths.Count > 0 ? string.Join(" ", options.ExtraPaths.Prepend(options.Path!)) : options.Path!;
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
            SelectedSolutionDirectory = target.SelectedSolutionDirectory,
            ProjectScope = projectScope, WorkspaceSolutions = target.WorkspaceSolutions, CancellationToken = options.CancellationToken,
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
        return new ScanTarget(scope.RootPath, fileDir, scope.ProjectPaths.Concat(scope.MissingProjectPaths).ToHashSet(PathComparer.Ordinal)) {
            SelectedSolutionDirectory = full.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase) ? null : fileDir,
        };
    }
    /// <summary>
    /// Several solutions scanned as one workspace: the union of their projects, scanned from the solutions' common directory, with the
    /// solution list kept so the workspace topology reads exactly these solutions.
    /// </summary>
    internal static ScanTarget ResolveWorkspaceTarget(IReadOnlyList<string> paths) {
        var solutions = new List<string>();
        var targets = new List<ScanTarget>();
        foreach (var path in paths) {
            if (!File.Exists(path) || !SolutionFileReader.IsSolutionFile(path))
                throw new CliFailureException(File.Exists(path) || Directory.Exists(path)
                    ? $"'{path}' is not a solution; several paths must all be .sln/.slnx/.slnf solutions." : $"path not found: {path}",
                    File.Exists(path) || Directory.Exists(path) ? ExitCodes.Usage : ExitCodes.PathNotFound);
            var full = Path.GetFullPath(path);
            if (solutions.Contains(full, PathComparer.Ordinal)) continue;
            solutions.Add(full);
            targets.Add(ResolveScanTarget(full));
        }
        var root = CommonDirectory(targets.Select(t => t.Root).Concat(solutions.Select(s => Path.GetDirectoryName(s)!)).ToList())
            ?? throw new CliFailureException("the solutions share no common directory (different drives).", ExitCodes.Usage);
        var scope = targets.SelectMany(t => t.ProjectScope!).ToHashSet(PathComparer.Ordinal);
        return new ScanTarget(root, root, scope) { WorkspaceSolutions = solutions };
    }

    /// <summary>The deepest directory containing every path, or null when they share no root.</summary>
    internal static string? CommonDirectory(IReadOnlyList<string> directories) {
        var common = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directories[0]));
        foreach (var directory in directories.Skip(1)) {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            while (!IsSameOrUnder(full, common)) {
                if (Path.GetDirectoryName(common) is not { } parent) return null;
                common = parent;
            }
        }
        return common;
    }
    private static bool IsSameOrUnder(string path, string directory) => PathComparer.Ordinal.Equals(path, directory) ||
        path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar, PathComparer.Comparison);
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
