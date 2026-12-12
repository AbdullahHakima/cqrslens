namespace CqrsLens;

public sealed class AnalysisResult {
    public required string RootPath { get; init; } public List<ProjectInfo> Projects { get; } = new();
    public List<CqrsRequest> Requests { get; } = new(); public List<HandlerInfo> Handlers { get; } = new();

    /// <summary>
    /// Simple names of request declarations discovered as open generics. An open
    /// generic type is never dispatched as-is (MediatR closes it per inner
    /// request), so it is not a concrete request and is kept out of
    /// <see cref="Requests"/>. The identity is still recorded so a validator that
    /// targets such a wrapper is not misreported as an orphan.
    /// </summary>
    internal HashSet<string> NonConcreteRequestNames { get; } = new(StringComparer.Ordinal); public List<ValidatorInfo> Validators { get; } = new();
    public List<BehaviorInfo> Behaviors { get; } = new(); public List<DbContextInfo> DbContexts { get; } = new();

    /// <summary>Universal persistence stores discovered across EF Core, EF6, Dapper, Linq2Db, MongoDB, NHibernate, ADO.NET, Redis, Cosmos DB, and Document DBs.</summary>
    public List<DataStoreInfo> DataStores { get; } = new();

    /// <summary>
    /// Service-resolution index: interface → implementation, built from concrete class
    /// declarations and explicit MS-DI/Autofac registrations. Additive model data used
    /// by consumers to resolve constructor-injected interfaces through DI; it never
    /// changes an existing count, finding or report field on its own.
    /// </summary>
    public List<ServiceResolution> ServiceResolutions { get; } = new();
    public List<CqrsNotification> Notifications { get; } = new(); public List<NotificationHandlerInfo> NotificationHandlers { get; } = new();
    public List<EndpointInfo> Endpoints { get; } = new();

    /// <summary>System-wide entrypoints discovered across HTTP, gRPC, Blazor, Razor Pages, background workers, and message consumers. Additive model data kept separate from <see cref="Endpoints"/>.</summary>
    public List<SystemEntrypointInfo> SystemEntrypoints { get; } = new();

    /// <summary>Cross-project integration flows (integration events, Aspire references, typed HTTP/gRPC clients, and shared DbContexts).</summary>
    public List<IntegrationFlowEdge> IntegrationFlows { get; } = new();

    /// <summary>Runtime role, technology stack, and capability counts for every scanned project.</summary>
    public List<ServiceProfileInfo> ServiceProfiles { get; } = new();

    /// <summary>
    /// Resolved solution-wide flow edges (endpoint → request, request → handler,
    /// handler → request, handler → notification, handler → DbContext). Populated by
    /// the flow pass; the JSON report is the contract that exposes them.
    /// </summary>
    public List<FlowEdge> FlowEdges { get; } = new();

    /// <summary>
    /// Edges resolved through the service-resolution index rather than written directly
    /// in source (currently handler → DbContext through an injected interface). Kept
    /// separate from <see cref="FlowEdges"/> so every existing count, check and report
    /// surface is unchanged; the additive JSON section exposes them.
    /// </summary>
    public List<ResolvedEdge> ResolvedEdges { get; } = new();

    /// <summary>
    /// Method-body call edges between scanned classes: a handler or service invoking a method
    /// on one of its injected members, resolved through the service-resolution index when the
    /// member is an interface. Kept separate from <see cref="ResolvedEdges"/> (Stage 1
    /// dependency edges) and <see cref="FlowEdges"/> so every existing count, check and report
    /// surface is unchanged; the additive JSON section exposes them.
    /// </summary>
    public List<ServiceCallEdge> ServiceCallEdges { get; } = new();

    // Separate from method calls so stored dependencies do not appear in execution traces.
    internal List<(string From, string Via, string To, string? ProjectName, SourceLocation? Location)> ConstructorEdges { get; } = new();

    /// <summary>
    /// Every resolved dispatch call site, including senders that are neither handlers
    /// nor endpoints. Drives production-reachability, so a service that sends a
    /// command still counts as a call site even though it is not a modelled edge.
    /// </summary>
    public List<DispatchCallSite> DispatchCallSites { get; } = new();

    /// <summary>Dispatch-looking call sites whose target type could not be resolved. Reported as the population that could reach shapes with no resolved call site.</summary>
    public List<UnresolvedDispatch> UnresolvedDispatches { get; } = new();

    /// <summary>
    /// True once the flow pass has run over a scanned solution. Reachability checks
    /// are only meaningful for a result produced by a scan; a hand-built model with
    /// no flow data is not treated as a solution where nothing is ever dispatched.
    /// </summary>
    internal bool FlowAnalyzed { get; set; }
    public List<CheckFinding> Checks { get; } = new();

    /// <summary>User-defined rules evaluated for <see cref="Checks"/>, so reports can describe their codes. Internal so JSON contracts stay unchanged.</summary>
    internal IReadOnlyList<ArchitectureRule> ArchitectureRules { get; set; } = [];

    /// <summary>Metrics for services, entities, aggregate roots, endpoint classes, controllers and DbContexts (P5.2), ordered by full name.</summary>
    public List<ComponentMetricsInfo> ComponentMetrics { get; } = new();

    /// <summary>Handler metric limits the checks used, so reports can mark breaches.</summary>
    public MetricThresholds MetricThresholds { get; set; } = MetricThresholds.None;

    /// <summary>True when checks were compared with a baseline file.</summary>
    public bool BaselineApplied { get; set; }

    /// <summary>Baseline file used for this analysis, when any.</summary>
    public string? BaselinePath { get; set; }
    public List<AnalysisDiagnostic> Diagnostics { get; } = new();

    /// <summary>Scanner implementation that produced the shape model.</summary>
    public string ScannerName { get; set; } = "unknown";

    /// <summary>One timestamp shared by every report artifact.</summary>
    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Built-in mediator conventions detected in the source (e.g. Mediator, Wolverine).</summary>
    public List<string> Conventions { get; } = new();

    /// <summary>Architecture styles inferred across the scanned system.</summary>
    public List<string> ArchitectureStyles { get; } = new();
    /// <summary>Per-solution styles; filled only for a folder scan that contains two or more solutions with scanned projects.</summary>
    public List<SolutionStyleInfo> SolutionStyles { get; } = new();
    /// <summary>Cross-solution topology; null unless the scan covers two or more solutions (docs/design/cross-solution-microservices.md).</summary>
    public WorkspaceTopologyInfo? Workspace { get; set; }

    /// <summary>Failure → HTTP status mappings declared in source (R8).</summary>
    public List<ExceptionMappingInfo> ExceptionMappings { get; } = new();

    /// <summary>Internal per-service dependency and persistence summary populated during system scanning for universal change-impact traversal. Kept internal so JSON contracts stay unchanged.</summary>
    internal Dictionary<string, ServiceClassEffect> ServiceClassEffects { get; } = new(StringComparer.Ordinal);

    /// <summary>True when the caller supplied explicit project layer overrides, so the layer model is configured rather than name-guessed and must not be second-guessed by the confidence heuristic.</summary>
    internal bool HasConfiguredLayers { get; set; }

    /// <summary>True when the scan was restricted by include or exclude patterns.</summary>
    internal bool HasSourceFilters { get; init; }

    /// <summary>Resolved overrides for layer checks, reused when evaluating project proposals.</summary>
    internal IReadOnlyDictionary<string, CheckSeverity?> LayerRuleOverrides { get; set; } = new Dictionary<string, CheckSeverity?>(StringComparer.Ordinal);

    /// <summary>The resolved configuration this scan ran under, for the reports' declared-vs-actual view. Populated from the CLI scan path; it never feeds detection and is not part of the JSON contract.</summary>
    public ConfigurationProvenance Configuration { get; set; } = ConfigurationProvenance.Empty;

    /// <summary>Optional custom watermark stamp rendered in console and generated reports.</summary>
    public string? Watermark { get; set; }

    /// <summary>Strict architecture errors are trustworthy only when scanning completed and linking was unambiguous. Incomplete scans are reported as diagnostics.</summary>
    public bool CanRunStrictChecks => !Diagnostics.Any(d => d.Severity == AnalysisDiagnosticSeverity.Error ||
        d.Code is SourceFileSkippedCode or RoslynScanFailureCode or
            RoslynUnresolvedContractsCode or AmbiguousLinkCode or ProjectNotFoundCode);

    /// <summary>Source files that sit in a project folder but are not compiled by it (legacy explicit &lt;Compile&gt; lists). Informational.</summary>
    public const string SourceNotCompiledCode = "SourceNotCompiled";

    /// <summary>A project listed by the scanned solution does not exist on disk, so its shapes are missing from the model.</summary>
    public const string ProjectNotFoundCode = "ProjectNotFound";
    public const string SourceFileSkippedCode = "SourceFileSkipped"; public const string RoslynScanFailureCode = "RoslynScanFailure";
    public const string RoslynUnresolvedContractsCode = "RoslynUnresolvedContracts"; public const string AmbiguousLinkCode = "AmbiguousLink";

    /// <summary>Roslyn mode found the same fully-qualified type declared in several projects, so bindings to it are ambiguous. A warning that explains a gap; it does not block strict checks.</summary>
    public const string RoslynDuplicateTypesCode = "RoslynDuplicateTypes";

    /// <summary>A shape contract has multiple source candidates and no local/using match. Informational only: it explains a gap without changing check severity.</summary>
    public const string AmbiguousContractCode = "AmbiguousContract";

    /// <summary>A CQRS-looking wrapper/base type is not declared in the scanned source. Informational only; external handler wrappers are tracked by #54.</summary>
    public const string UnresolvedContractCode = "UnresolvedContract";

    /// <summary>A DbSet entity type could not be resolved to scanned source.</summary>
    public const string EfEntityUnresolvedCode = "EfEntityUnresolved";

    /// <summary>A navigation points at a type that cannot safely be modeled as an entity.</summary>
    public const string EfNavigationUnresolvedCode = "EfNavigationUnresolved";

    /// <summary>An explicit EF Core configuration could not be associated with an entity.</summary>
    public const string EfConfigurationUnresolvedCode = "EfConfigurationUnresolved";

    /// <summary>Source files discovered before any read/scan failures.</summary>
    public int DiscoveredFileCount { get; set; }

    /// <summary>Source files successfully read and scanned.</summary>
    public int FileCount { get; set; }
    private readonly HashSet<string> _skippedFileSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AnalysisDiagnostic> _diagnosticSet = new();

    /// <summary>Root-relative paths that could not be read or scanned.</summary>
    public List<string> SkippedFiles { get; } = new();
    public long ElapsedMilliseconds { get; set; }

    /// <summary>Managed bytes allocated by the whole analysis (process-wide counter).</summary>
    public long AllocatedBytes { get; set; }

    /// <summary>Wall-clock and allocation cost of each analysis stage. Populated on every run; surfaced by <c>--profile</c> and the benchmark harness.</summary>
    public List<AnalysisPhaseTiming> PhaseTimings { get; } = new();
    internal void RecordSkippedFile(string path) {
        var relative = Path.GetRelativePath(RootPath, path).Replace(Path.DirectorySeparatorChar, '/');
        if (_skippedFileSet.Add(relative)) SkippedFiles.Add(relative);
    }
    internal void RecordDiagnostic(AnalysisDiagnostic diagnostic) { if (_diagnosticSet.Add(diagnostic)) Diagnostics.Add(diagnostic); }
}
