namespace CqrsLens;

/// <summary>
/// Enriches linked CQRS shapes with deep vertical-slice metadata: API entrypoints
/// (Controllers, Minimal APIs, Method-Group EndpointGroups, FastEndpoints), request payload
/// properties (including immutable getter-only properties), handler constructor dependencies,
/// touched EF Core DbSets/entities, and published notifications.
/// Runs after <see cref="Analyzer"/> shape discovery and linking so both text and Roslyn modes
/// produce identical deep slice traces.
/// </summary>
internal static class DeepSliceAnalyzer {
    public static void Analyze(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        HandlerSliceAnalyzer.DbSetMappings mappings, AnalysisResult result, SourcePathFilter pathFilter) {
        if (parsedFiles.Count == 0 || (result.Requests.Count == 0 && result.Notifications.Count == 0)) return;
        var phases = new Analyzer.PhaseRecorder(result);
        RequestPropertyPopulator.Populate(parsedFiles, result);
        phases.Record("Deep: request properties");
        HandlerSliceAnalyzer.Run(parsedFiles, mappings, result);
        phases.Record("Deep: handler slices");
        ApiEndpointDiscovery.Discover(parsedFiles, result, pathFilter);
        phases.Record("Deep: api entrypoints");
    }
}
