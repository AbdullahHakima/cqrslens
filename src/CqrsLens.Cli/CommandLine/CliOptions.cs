namespace CqrsLens;

/// <summary>Raw command-line values before configuration and defaults are merged.</summary>
public sealed class CliOptions {
    public string? Path { get; set; } public string? Output { get; set; }
    internal bool StreamsSlice => SliceFilter is not null && Output is null && Format is null;
    public string? Format { get; set; } public string? SliceFilter { get; set; }
    public string? ProposalPath { get; set; } public string? SliceDesignPath { get; set; }
    public string? DraftSliceRequest { get; set; } public string? ImpactTarget { get; set; }
    public string? ImpactKind { get; set; } public string? TddCheckPath { get; set; }
    public string? TestResultsPath { get; set; } public DiagramRenderMode RenderMode { get; set; } = DiagramRenderMode.Mermaid;
    public bool RenderModeSpecified { get; set; } public ReportViewMode ViewMode { get; set; } = ReportViewMode.Full;
    public bool ViewModeSpecified { get; set; } public string? FocusService { get; set; }
    public bool ExcludeTests { get; set; } public string? ConfigPath { get; set; }
    public string? BaselinePath { get; set; } public string? WriteBaselinePath { get; set; }
    public bool LegacyDiffJson { get; set; }
    public string? DiffPath { get; set; } public string? DiffOutputPath { get; set; }
    public string? SarifPath { get; set; } public string? SummaryPath { get; set; }
    public string? ExportSvgDirectory { get; set; } public string? ExportMermaidDirectory { get; set; }
    public string? CiRoot { get; set; } public bool GitHubAnnotations { get; set; }
    public AnalysisMode AnalysisMode { get; set; } = AnalysisMode.Text; public bool AnalysisModeSpecified { get; set; }
    public DateTimeOffset? GeneratedAt { get; set; } public bool Strict { get; set; }
    public CqrsMapSplitMode CqrsMapSplit { get; set; } = CqrsMapSplitMode.Count; public bool CqrsMapSplitSpecified { get; set; }
    public bool MarkersSpecified { get; set; } public HashSet<string> Markers { get; } = new(StringComparer.Ordinal);
    public bool HandlerMarkersSpecified { get; set; } public HashSet<string> HandlerMarkers { get; } = new(StringComparer.Ordinal);
    public string? Watermark { get; set; } public bool WatermarkSpecified { get; set; }
    public bool? Banner { get; set; } public bool? Color { get; set; }
    public bool? Ascii { get; set; } public bool Mcp { get; set; } public bool Serve { get; set; }

    /// <summary>Set by <c>--serve</c> for each run; never parsed from the command line. Flows into every scan's analysis options.</summary>
    public CancellationToken CancellationToken { get; set; }

    /// <summary><c>--overlays FILE</c>: a JSON object of path → unsaved buffer text that replaces the file on disk for this scan.</summary>
    public string? OverlaysPath { get; set; }

    /// <summary>Unsaved buffers sent with a <c>--serve</c> run; never parsed from the command line. Takes precedence over <see cref="OverlaysPath"/>.</summary>
    public IReadOnlyDictionary<string, string>? SourceOverlays { get; set; }
    public List<string> AllowedRoots { get; } = new(); public bool AllowExternalPaths { get; set; }
    public bool Profile { get; set; }
    public bool Hotspots { get; set; } public string? HotspotsSince { get; set; }

    /// <summary>Solution files after the first positional path: the solutions are scanned together as one workspace.</summary>
    public List<string> ExtraPaths { get; } = new();

    /// <summary><c>--workspace</c>: print only the workspace topology (solutions, units, links, systems) as Markdown or JSON.</summary>
    public bool Workspace { get; set; }
}
