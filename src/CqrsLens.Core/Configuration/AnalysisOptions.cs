namespace CqrsLens;

/// <summary>Optional analysis inputs after CLI/config resolution. The public Analyzer overloads use an empty instance, so in-process callers keep the old default behavior.</summary>
public sealed class AnalysisOptions {
    public IReadOnlySet<string> Markers { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Interface names that count as handler roots in addition to IRequestHandler. Useful for wrappers supplied by an external package whose inheritance chain is not part of the scanned source.</summary>
    public IReadOnlySet<string> HandlerMarkers { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public DateTimeOffset? GeneratedAt { get; init; }

    /// <summary>Optional custom watermark text rendered in console and generated reports.</summary>
    public string? Watermark { get; init; }

    /// <summary>Optional callback invoked with progress snapshots during scanning.</summary>
    public Action<ScanProgress>? Progress { get; init; }

    /// <summary>Root-relative include globs; empty means include everything.</summary>
    public IReadOnlyList<string> Include { get; init; } = Array.Empty<string>();

    /// <summary>Root-relative exclude globs applied after includes.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Full paths of the <c>.csproj</c> files to scan, typically read from a solution file. Null scans every project under
    /// the root. Projects outside the set, and source files they own (or that no project owns), are left out.
    /// </summary>
    public IReadOnlySet<string>? ProjectScope { get; init; }

    /// <summary>
    /// Full paths of the solution files that make up the workspace when the user named several (<c>cqrslens A.sln B.sln</c>). Null
    /// means every solution under the root for a folder scan, and no workspace for a single solution or project scan.
    /// </summary>
    public IReadOnlyList<string>? WorkspaceSolutions { get; init; }

    /// <summary>Directory of a selected .sln/.slnx, not the common scan root or a filter directory.</summary>
    internal string? SelectedSolutionDirectory { get; init; }

    /// <summary>Project name to layer overrides; names are matched case-insensitively.</summary>
    public IReadOnlyDictionary<string, string> LayerOverrides { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Rule code to severity. A null value turns the rule off. Rules omitted from the dictionary keep their built-in severity.</summary>
    public IReadOnlyDictionary<string, CheckSeverity?> RuleSeverities { get; init; } = new Dictionary<string, CheckSeverity?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>User-defined dependency and convention rules from .cqrslens.json.</summary>
    public IReadOnlyList<ArchitectureRule> ArchitectureRules { get; init; } = [];

    /// <summary>Handler metric limits from .cqrslens.json; each configured limit turns on one check.</summary>
    public MetricThresholds MetricThresholds { get; init; } = MetricThresholds.None;

    /// <summary>
    /// Unsaved editor buffers: full path → text that replaces the file's content on disk for this scan. Only existing <c>.cs</c> files
    /// under the scan root are overlaid; other entries are ignored. The analysis cache tells overlaid and on-disk content apart by
    /// content hash. Design: docs/design/unsaved-buffers.md.
    /// </summary>
    public IReadOnlyDictionary<string, string> SourceOverlays { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Cancels the scan cooperatively: checked at every phase boundary and inside the parallel read and parse loops. A cancelled scan
    /// throws <see cref="OperationCanceledException"/> and stores nothing in the analysis cache.
    /// </summary>
    public CancellationToken CancellationToken { get; init; }
}
