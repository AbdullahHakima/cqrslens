using static CqrsLens.McpServer;
namespace CqrsLens;

/// <summary>Runs an analysis for an MCP tool call, reusing the cached scan when inputs are unchanged.</summary>
internal static class McpScanProvider {
    public static AnalysisResult GetOrRun(string path, string? analysisOverride, CliOptions defaultOptions, McpScanCache cache, bool refresh = false) {
        var fullRoot = Path.GetFullPath(path);
        return GetOrRun(new ScanTarget(fullRoot, fullRoot, null), analysisOverride, defaultOptions, cache, refresh);
    }

    /// <summary>Scans a validated target. The cache key includes the project scope, so a solution and its folder never share an entry.</summary>
    public static AnalysisResult GetOrRun(ScanTarget target, string? analysisOverride, CliOptions defaultOptions, McpScanCache cache, bool refresh = false) {
        var fullRoot = Path.GetFullPath(target.Root);
        var (mode, analysisOptions) = ResolveScanInputs(Path.GetFullPath(target.ConfigRoot), analysisOverride, defaultOptions, target.ProjectScope, target.SelectedSolutionDirectory);
        var cacheKey = $"{fullRoot}|{mode}|{target.ScopeKey}";
        var fingerprint = McpScanFingerprintCalculator.Calculate(fullRoot, defaultOptions.ConfigPath, defaultOptions.BaselinePath);
        if (!refresh && cache.TryGet(cacheKey, fingerprint, out var cached)) return cached;
        var result = Analyzer.Analyze(fullRoot, mode, analysisOptions);
        if (defaultOptions.BaselinePath is not null) {
            var baseline = BaselineStore.Read(defaultOptions.BaselinePath);
            BaselineMatcher.Apply(result, baseline, defaultOptions.BaselinePath);
        }
        cache.Set(cacheKey, result, fingerprint);
        return result;
    }

    /// <summary>
    /// Resolves the analysis mode and options the provider would use for a scan, without scanning.
    /// The MCP diff tool passes these to the CLI's snapshot loader when its base operand is a folder,
    /// exactly as the CLI's <c>--diff</c> passes the head scan's options.
    /// </summary>
    internal static (AnalysisMode Mode, AnalysisOptions Options) ResolveScanInputs(string fullRoot, string? analysisOverride, CliOptions defaultOptions,
        IReadOnlySet<string>? projectScope = null, string? selectedSolutionDirectory = null) {
        var settings = ConfigurationLoader.Load(fullRoot, defaultOptions.ConfigPath);
        var mode = ResolveAnalysisMode(analysisOverride, defaultOptions, settings);
        var markers = defaultOptions.MarkersSpecified ? defaultOptions.Markers : settings.Markers;
        var handlerMarkers = defaultOptions.HandlerMarkersSpecified ? defaultOptions.HandlerMarkers : settings.HandlerMarkers;
        var analysisOptions = new AnalysisOptions {
            Markers = markers, HandlerMarkers = handlerMarkers, Include = settings.Include, Exclude = settings.Exclude,
            LayerOverrides = settings.LayerOverrides, RuleSeverities = settings.RuleSeverities,
            ArchitectureRules = settings.ArchitectureRules, MetricThresholds = settings.MetricThresholds, ProjectScope = projectScope,
            SelectedSolutionDirectory = selectedSolutionDirectory, CancellationToken = McpRequestCancellation.Current,
        };
        return (mode, analysisOptions);
    }
    private static AnalysisMode ResolveAnalysisMode(string? analysisOverride, CliOptions defaultOptions, CqrsLensSettings settings) {
        if (!string.IsNullOrWhiteSpace(analysisOverride)) {
            return string.Equals(analysisOverride, "roslyn", StringComparison.OrdinalIgnoreCase) ? AnalysisMode.Roslyn : AnalysisMode.Text;
        }
        return defaultOptions.AnalysisModeSpecified ? defaultOptions.AnalysisMode : settings.AnalysisMode ?? defaultOptions.AnalysisMode;
    }
}
