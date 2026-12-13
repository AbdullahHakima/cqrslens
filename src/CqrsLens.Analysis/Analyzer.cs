using System.Diagnostics;
using System.IO.Enumeration;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace CqrsLens;

/// <summary>Runs the full static analysis over a directory tree.</summary>
public static class Analyzer {
    private static readonly IArchitectureScanner DefaultScanner = new TextArchitectureScanner();
    private static readonly IArchitectureScanner RoslynScanner = new RoslynArchitectureScanner();
    public static AnalysisResult Analyze(string rootPath, IReadOnlySet<string>? markers = null, DateTimeOffset? generatedAt = null)
        => Analyze(rootPath, DefaultScanner, new AnalysisOptions {
                Markers = markers ?? new HashSet<string>(StringComparer.Ordinal), GeneratedAt = generatedAt,
            });
    public static AnalysisResult Analyze(string rootPath, AnalysisMode mode, IReadOnlySet<string>? markers = null,
        DateTimeOffset? generatedAt = null) => Analyze(rootPath, mode, new AnalysisOptions {
                Markers = markers ?? new HashSet<string>(StringComparer.Ordinal), GeneratedAt = generatedAt,
            });
    public static AnalysisResult Analyze(string rootPath, AnalysisMode mode, AnalysisOptions options)
        => Analyze(rootPath, mode == AnalysisMode.Roslyn ? RoslynScanner : DefaultScanner, options);
    internal static AnalysisResult Analyze(string rootPath, IArchitectureScanner scanner, AnalysisOptions options) {
        var stopwatch = Stopwatch.StartNew();
        var totalAllocatedStart = GC.GetTotalAllocatedBytes(precise: false);
        var root = Path.GetFullPath(rootPath);
        var scannerName = scanner.GetType().Name switch {
            nameof(TextArchitectureScanner) => "text", nameof(RoslynArchitectureScanner) => "roslyn", var name => name,
        };
        var cacheKey = AnalysisWorkspaceCache.BuildKey(root, scannerName, options);
        var overlays = SourceOverlays.Create(root, options.SourceOverlays);
        AnalysisResult? cachedHit = null;
        var preScanStats = AnalysisWorkspaceCache.IsDisabled ? null
            : AnalysisWorkspaceCache.TryGet(cacheKey, root, overlays, options, stopwatch, totalAllocatedStart, out cachedHit);
        if (preScanStats is null && cachedHit is not null) return cachedHit;
        var priorParsed = preScanStats is null ? null : AnalysisWorkspaceCache.GetPriorParsed(root);
        var markerSet = options.Markers;
        var result = new AnalysisResult {
            RootPath = root, ScannerName = scannerName, GeneratedAt = options.GeneratedAt ?? DateTimeOffset.UtcNow,
            Watermark = string.IsNullOrWhiteSpace(options.Watermark) ? null : options.Watermark.Trim(),
            LayerRuleOverrides = ProjectLayerChecks.CaptureLayerRuleOverrides(options.RuleSeverities),
            HasSourceFilters = options.Include.Count > 0 || options.Exclude.Count > 0,
        };
        options.CancellationToken.ThrowIfCancellationRequested();
        ScanFiles.Register(result, root, preScanStats);
        var phases = new PhaseRecorder(result, options.CancellationToken);
        DiscoverProjects(root, options, result, preScanStats);
        phases.Record("Discover projects");
        var pathFilter = new SourcePathFilter(options.Include, options.Exclude);
        var tryReuse = priorParsed is null || preScanStats is null ? null
            : AnalysisWorkspaceCache.CreateReuseLookup(priorParsed, preScanStats);
        var workspace = SourceWorkspace.Build(root, pathFilter, result, options.Progress, phases, tryReuse, CreateProjectScopeFilter(root, options, preScanStats), overlays);
        var cleanUsings = preScanStats is null ? null : AnalysisWorkspaceCache.CaptureCleanUsings(workspace);
        ScanShapes(workspace, scanner, markerSet, options, result);
        phases.Record("Scan shapes");
        // Resolve where each behavior is registered (source-text based, so identical
        // in text and Roslyn modes). Presentation-only: it sets no counts or findings.
        ShapeLinker.ResolveBehaviorRegistrations(workspace, result);
        phases.Record("Resolve behavior registrations");
        RecordSkippedSourceDiagnostics(root, result);
        options.Progress?.Invoke(new ScanProgress("Linking CQRS & checks", 3, 4, $"{result.Requests.Count} request(s)"));
        ShapeLinker.Link(result);
        phases.Record("Link shapes");
        DeepSliceAnalyzer.Analyze(workspace, result, pathFilter);
        phases.Record("Deep slice");
        // Build the interface → implementation index once, over the shared workspace,
        // so text and Roslyn modes agree by construction. It never feeds detection on
        // its own; the first consumer (handler → DbContext through DI) reads it.
        var parsedFiles = workspace.SuccessfullyParsed.OrderBy(f => f.File.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => (File: f.File, Scan: f.Scan!, Mask: f.Mask!)).ToList();
        // The three resolution consumers below share one hierarchy (and its memoised type
        // resolver). It is a pure function of the scanned declarations, so building it once
        // cannot change any output.
        var serviceHierarchy = new TypeHierarchy(parsedFiles.SelectMany(f => f.Scan.Classes), parsedFiles.SelectMany(f => f.Scan.InterfaceDecls));
        ServiceResolutionIndexBuilder.Build(parsedFiles, result, serviceHierarchy);
        phases.Record("Resolve services");
        // First consumer: handler → DbContext edges resolved through the index. These
        // are additive model records kept out of FlowEdges, so no existing count or
        // surface moves.
        HandlerDbContextResolver.Build(parsedFiles, result, serviceHierarchy);
        phases.Record("Resolve handler contexts");
        TransitiveEntityLineageResolver.Resolve(parsedFiles, result, serviceHierarchy);
        phases.Record("Resolve entity lineage");
        // Stage 2 consumer: method-body call edges between scanned classes, through injected
        // members. Additive model data; no existing count or surface reads it yet.
        ServiceCallEdgeResolver.Build(parsedFiles, result, serviceHierarchy);
        phases.Record("Resolve service calls");
        FailurePathAnalyzer.Analyze(parsedFiles, result, serviceHierarchy);
        phases.Record("Failure paths");
        HandlerMetricsAnalyzer.Analyze(parsedFiles, result);
        phases.Record("Handler metrics");
        FlowAnalyzer.Analyze(parsedFiles, result, serviceHierarchy);
        phases.Record("Flow graph");
        var systemContext = SystemEntrypointDiscovery.CreateContext(parsedFiles, result, serviceHierarchy, pathFilter);
        DataStoreDiscovery.Discover(systemContext);
        phases.Record("Data stores");
        SystemEntrypointDiscovery.Discover(systemContext);
        phases.Record("System entrypoints");
        SystemDependencyTracer.PopulateServiceClassEffects(systemContext);
        phases.Record("Service effects");
        DataStoreDiscovery.FinalizeAccessors(systemContext);
        phases.Record("Data store accessors");
        IntegrationFlowDiscovery.Discover(systemContext);
        phases.Record("Integration flows");
        ServiceProfileBuilder.Build(systemContext);
        phases.Record("Service profiles");
        ServiceProfileBuilder.DetectArchitectureStyles(systemContext, perSolution: options.ProjectScope is null);
        phases.Record("Architecture styles");
        if (options.ProjectScope is null || options.WorkspaceSolutions is not null) WorkspaceTopologyBuilder.Build(systemContext, options.WorkspaceSolutions);
        phases.Record("Workspace topology");
        ComponentMetricsAnalyzer.Analyze(parsedFiles, result);
        phases.Record("Component metrics");
        FrameworkFanOutAnalyzer.Apply(result);
        phases.Record("Framework fan-out");
        result.ArchitectureRules = options.ArchitectureRules;
        result.MetricThresholds = options.MetricThresholds;
        result.Checks.AddRange(ArchitectureChecker.ApplyRuleSeverities(
            ArchitectureChecker.RunChecks(result).Concat(CustomRuleChecker.Run(result, parsedFiles, options.ArchitectureRules))
                .Concat(MetricThresholdChecks.Run(result, options.MetricThresholds)), options.RuleSeverities));
        phases.Record("Architecture checks");
        options.Progress?.Invoke(new ScanProgress("Scan complete", 4, 4, $"{result.Requests.Count} request(s), {result.Handlers.Count} handler(s)"));
        stopwatch.Stop();
        result.ElapsedMilliseconds = options.GeneratedAt is null ? stopwatch.ElapsedMilliseconds : 0;
        result.AllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - totalAllocatedStart;
        if (preScanStats is not null) AnalysisWorkspaceCache.Store(cacheKey, root, overlays, preScanStats, result, workspace, cleanUsings);
        return result;
    }
    private static void DiscoverProjects(string root, AnalysisOptions options, AnalysisResult result, AnalysisWorkspaceCache.StatEntry[]? stats) {
        options.Progress?.Invoke(new ScanProgress("Discovering projects", 0, 4));
        var projects = ProjectDiscoveryMemo.Load(root, stats);
        result.Projects.AddRange(options.ProjectScope is { } scope ? projects.Where(p => scope.Contains(Path.GetFullPath(p.FilePath))) : projects);
        if (options.ProjectScope is { } listed) {
            foreach (var missing in listed.Where(p => !File.Exists(p)).OrderBy(p => p, StringComparer.Ordinal))
                result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.ProjectNotFoundCode, AnalysisDiagnosticSeverity.Warning,
                    $"The solution lists `{Path.GetRelativePath(root, missing).Replace(Path.DirectorySeparatorChar, '/')}`, which does not exist; its shapes are missing.", null, null));
        }
        SolutionDirectoryReferences.Bind(result, options);
        result.HasConfiguredLayers = options.LayerOverrides.Count > 0;
        foreach (var project in result.Projects) {
            project.Layer = options.LayerOverrides.TryGetValue(project.Name, out var layerOverride) ? layerOverride
                : LayerClassifier.Classify(project.Name, project.DirectoryPath, root);
        }
    }
    private static void ScanShapes(SourceWorkspace workspace, IArchitectureScanner scanner, IReadOnlySet<string> markerSet,
        AnalysisOptions options, AnalysisResult result) {
        options.Progress?.Invoke(new ScanProgress("Analyzing C# shapes", 2, 4, $"{workspace.Files.Count} file(s) · {result.ScannerName}"));
        result.Conventions.AddRange(MediatorConventions.Detect(result.Projects, workspace));
        markerSet = MediatorConventions.EffectiveMarkers(markerSet, result.Conventions);
        var handlerMarkerSet = MediatorConventions.EffectiveHandlerMarkers(options.HandlerMarkers, result.Conventions);
        scanner.Scan(workspace, markerSet, handlerMarkerSet, result);
        if (result.Conventions.Contains(MediatorConventions.WolverineName)) MediatorConventions.ApplyWolverine(workspace, result);
        MessageBusConventions.Apply(workspace, result);
        result.SkippedFiles.Sort(StringComparer.OrdinalIgnoreCase);
        result.FileCount = Math.Max(0, result.DiscoveredFileCount - result.SkippedFiles.Count);
    }
    /// <summary>With a project scope, a source file is scanned only when its owning project (judged against every project
    /// under the root, so files of an unlisted nested project are not credited to a listed parent) is in scope.</summary>
    private static Func<string, bool>? CreateProjectScopeFilter(string root, AnalysisOptions options, AnalysisWorkspaceCache.StatEntry[]? stats) {
        if (options.ProjectScope is not { } scope) return null;
        var ownership = new CompileItemOwnership(ProjectDiscoveryMemo.Load(root, stats));
        return file => ownership.TryResolve(file, out var owner) && owner is not null && scope.Contains(Path.GetFullPath(owner.FilePath));
    }
    private static void RecordSkippedSourceDiagnostics(string root, AnalysisResult result) {
        foreach (var skipped in result.SkippedFiles) {
            var fullPath = Path.Combine(root, skipped.Replace('/', Path.DirectorySeparatorChar));
            var project = ProjectLocator.FindOwningProject(result.Projects, fullPath);
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.SourceFileSkippedCode,
                AnalysisDiagnosticSeverity.Warning, $"Source file `{skipped}` could not be read or scanned; shapes in this file are missing.",
                SourceLocation.FromLine(fullPath, root, 1, 1), project?.Name));
        }
    }

    internal sealed class PhaseRecorder {
        private readonly AnalysisResult _result; private readonly Stopwatch _watch = Stopwatch.StartNew();
        private long _allocatedStart = GC.GetTotalAllocatedBytes(precise: false);
        public PhaseRecorder(AnalysisResult result, CancellationToken cancellationToken = default) { _result = result; Token = cancellationToken; }

        /// <summary>The scan's cancellation token; long loops inside a phase check it too.</summary>
        public CancellationToken Token { get; }

        /// <summary>Records a finished phase, then stops the scan if it was cancelled.</summary>
        public void Record(string name) {
            _watch.Stop();
            var allocated = GC.GetTotalAllocatedBytes(precise: false) - _allocatedStart;
            _result.PhaseTimings.Add(new AnalysisPhaseTiming(name, _watch.Elapsed.TotalMilliseconds, allocated));
            _watch.Restart();
            _allocatedStart = GC.GetTotalAllocatedBytes(precise: false);
            Token.ThrowIfCancellationRequested();
        }
    }

    internal static class AnalysisWorkspaceCache {
        private const int MaxEntries = 8;
        private const long RecentMtimeWindowTicks = 2 * TimeSpan.TicksPerSecond;
        private static readonly string[] PropsNames = { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" };
        private static readonly EnumerationOptions WalkOpts = new() {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false,
        };
        private static readonly object Gate = new();
        private static readonly List<CacheEntry> Entries = new();
        private static readonly Dictionary<string, Dictionary<string, CachedParsed>> ParsedByRoot = new(PathComparer.Ordinal);
        internal static bool IsDisabled => string.Equals(Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE"), "1", StringComparison.Ordinal);

        internal static string BuildKey(string root, string scannerName, AnalysisOptions opts) {
            var sb = new StringBuilder();
            sb.Append(PathComparer.Comparison == StringComparison.Ordinal ? root : root.ToLowerInvariant())
              .Append('\u001f').Append(scannerName).Append('\u001f')
              .Append(string.IsNullOrWhiteSpace(opts.Watermark) ? "" : opts.Watermark.Trim());
            foreach (var m in opts.Markers.OrderBy(x => x, StringComparer.Ordinal)) sb.Append("\u001eM:").Append(m);
            foreach (var h in opts.HandlerMarkers.OrderBy(x => x, StringComparer.Ordinal)) sb.Append("\u001eH:").Append(h);
            foreach (var i in opts.Include) sb.Append("\u001eI:").Append(i);
            foreach (var e in opts.Exclude) sb.Append("\u001eE:").Append(e);
            if (opts.ProjectScope is { } scope)
                foreach (var p in scope.OrderBy(x => x, StringComparer.Ordinal)) sb.Append("\u001eP:").Append(p);
            if (opts.SelectedSolutionDirectory is { } directory) sb.Append("\u001eD:").Append(directory);
            if (opts.WorkspaceSolutions is { } solutions)
                foreach (var s in solutions.OrderBy(x => x, StringComparer.Ordinal)) sb.Append("\u001eW:").Append(s);
            foreach (var kv in opts.LayerOverrides.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append("\u001eL:").Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value);
            foreach (var kv in opts.RuleSeverities.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append("\u001eR:").Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value?.ToString() ?? "off");
            // Custom rules change Checks, so a cached result is only reusable under the same rule set.
            foreach (var rule in opts.ArchitectureRules)
                sb.Append("\u001eA:").Append(rule.Id).Append('|').Append(rule.Kind).Append('|').Append(rule.Severity).Append('|').Append(rule.Because)
                  .Append('|').AppendJoin(',', rule.From).Append('|').AppendJoin(',', rule.MustNotDependOn).Append('|').Append(rule.Transitive)
                  .Append('|').Append(rule.Types).Append('|').AppendJoin(',', rule.In).Append('|').Append(rule.NameMatches).Append('|').Append(rule.NamespaceMatches);
            // Metric thresholds change Checks too.
            sb.Append("\u001eT:").Append(opts.MetricThresholds);
            return sb.ToString();
        }

        internal static StatEntry[]? TryGet(string key, string root, SourceOverlays overlays, AnalysisOptions opts, Stopwatch sw, long allocStart, out AnalysisResult? hit) {
            hit = null;
            var currentStats = CaptureStats(root, overlays, out var nowTicks);
            CacheEntry? entry = null;
            lock (Gate) {
                var idx = Entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.Ordinal));
                if (idx >= 0) { entry = Entries[idx]; Entries.RemoveAt(idx); Entries.Add(entry); }
            }
            if (entry is not null && StatsMatch(currentStats, entry.Stats, nowTicks)) {
                hit = CloneResult(entry.Result, opts, sw, allocStart);
                opts.Progress?.Invoke(new ScanProgress("Scan complete", 4, 4, $"{hit.Requests.Count} request(s), {hit.Handlers.Count} handler(s)"));
                return null;
            }
            return currentStats;
        }

        internal static Dictionary<string, CachedParsed>? GetPriorParsed(string root) {
            lock (Gate) return ParsedByRoot.TryGetValue(root, out var map) ? new Dictionary<string, CachedParsed>(map, PathComparer.Ordinal) : null;
        }

        internal static Dictionary<string, UsingDirective[]> CaptureCleanUsings(SourceWorkspace workspace) {
            var map = new Dictionary<string, UsingDirective[]>(workspace.ParsedFiles.Count, PathComparer.Ordinal);
            foreach (var pf in workspace.ParsedFiles) {
                if (pf.Scan is not null) map[pf.File.Path] = pf.Scan.Usings.ToArray();
            }
            return map;
        }

        private static CSharpScanner.FileScan CloneScan(CSharpScanner.FileScan src, UsingDirective[] origUsings) {
            var copy = new CSharpScanner.FileScan { Namespace = src.Namespace };
            copy.Classes.AddRange(src.Classes); copy.InterfaceDecls.AddRange(src.InterfaceDecls);
            copy.Usings.AddRange(origUsings);
            foreach (var kv in src.Interfaces) copy.Interfaces[kv.Key] = kv.Value;
            return copy;
        }

        internal static Func<string, string?, string, SourceWorkspace.ParsedSourceFile?>? CreateReuseLookup(
            Dictionary<string, CachedParsed> priorParsed, StatEntry[] preScanStats) {
            if (priorParsed.Count == 0 || preScanStats.Length == 0) return null;
            var nowTicks = DateTime.UtcNow.Ticks;
            var statByPath = new Dictionary<string, StatEntry>(preScanStats.Length, PathComparer.Ordinal);
            foreach (var s in preScanStats) statByPath[s.FullPath] = s;
            return (path, project, parseContext) => {
                if (!priorParsed.TryGetValue(path, out var prev) || !string.Equals(prev.ProjectName, project, StringComparison.Ordinal)) return null;
                // Same text under different preprocessor symbols parses differently (for example a DefineConstants edit).
                if (!string.Equals(prev.ParseContext, parseContext, StringComparison.Ordinal)) return null;
                if (!statByPath.TryGetValue(path, out var cur) || cur.Length != prev.Length || cur.MtimeTicks != prev.MtimeTicks) return null;
                if (prev.Hash is not null || Math.Abs(nowTicks - cur.MtimeTicks) < RecentMtimeWindowTicks) {
                    if (prev.Hash is null) return null;
                    var curHash = cur.Hash ?? TryComputeHash(path);
                    if (curHash is null || !curHash.AsSpan().SequenceEqual(prev.Hash)) return null;
                }
                var pf = prev.Parsed;
                return new SourceWorkspace.ParsedSourceFile(pf.File, CloneScan(pf.Scan!, prev.OrigUsings), pf.Mask);
            };
        }

        internal static void Store(string key, string root, SourceOverlays overlays, StatEntry[] stats, AnalysisResult result, SourceWorkspace workspace,
            Dictionary<string, UsingDirective[]>? cleanUsings) {
            var checkNow = CaptureStats(root, overlays, out var checkTicks);
            if (!StatsMatch(checkNow, stats, checkTicks)) return;
            var byPath = new Dictionary<string, StatEntry>(stats.Length, PathComparer.Ordinal);
            foreach (var s in stats) byPath[s.FullPath] = s;
            var parsedMap = new Dictionary<string, CachedParsed>(workspace.ParsedFiles.Count, PathComparer.Ordinal);
            foreach (var pf in workspace.ParsedFiles) {
                if (pf.Scan is not null && pf.Mask is not null && byPath.TryGetValue(pf.File.Path, out var st)
                    && cleanUsings is not null && cleanUsings.TryGetValue(pf.File.Path, out var origUsings)) {
                    var cleanPf = new SourceWorkspace.ParsedSourceFile(pf.File, CloneScan(pf.Scan, origUsings), pf.Mask);
                    parsedMap[pf.File.Path] = new CachedParsed(st.Length, st.MtimeTicks, st.Hash, pf.File.ProjectName,
                        workspace.ParseContextFor(pf.File.ProjectName), origUsings, cleanPf);
                }
            }
            var snapshot = CloneResult(result, new AnalysisOptions { GeneratedAt = result.GeneratedAt }, null, 0);
            lock (Gate) {
                Entries.RemoveAll(e => string.Equals(e.Key, key, StringComparison.Ordinal));
                if (Entries.Count >= MaxEntries) {
                    var evictedRoot = Entries[0].CanonicalRoot;
                    Entries.RemoveAt(0);
                    if (!Entries.Any(e => PathComparer.Ordinal.Equals(e.CanonicalRoot, evictedRoot))) ParsedByRoot.Remove(evictedRoot);
                }
                Entries.Add(new CacheEntry(key, root, stats, snapshot));
                ParsedByRoot[root] = parsedMap;
            }
        }

        /// <summary>
        /// The tracked inputs' identity. An overlaid file is identified by its buffer's hash alone (length -1, write time 0), so it
        /// never matches its on-disk identity or an earlier, different buffer.
        /// </summary>
        private static StatEntry[] CaptureStats(string root, SourceOverlays overlays, out long nowTicks) {
            var stats = CaptureDiskStats(root, out nowTicks);
            if (overlays.Count == 0) return stats;
            for (var i = 0; i < stats.Length; i++)
                if (overlays.TryGet(stats[i].FullPath, out var overlay)) stats[i] = new StatEntry(stats[i].FullPath, -1, 0, overlay.Hash);
            return stats;
        }

        private static StatEntry[] CaptureDiskStats(string root, out long nowTicks) {
            nowTicks = DateTime.UtcNow.Ticks;
            var cutoff = nowTicks;
            var list = new List<StatEntry>();
            if (Directory.Exists(root)) {
                try {
                    var e = new FileSystemEnumerable<StatEntry>(root,
                        (ref FileSystemEntry entry) => {
                            var fp = entry.ToFullPath();
                            var mt = entry.LastWriteTimeUtc.Ticks;
                            return new StatEntry(fp, entry.Length, mt, Math.Abs(cutoff - mt) < RecentMtimeWindowTicks ? TryComputeHash(fp) : null);
                        }, WalkOpts) {
                        ShouldRecursePredicate = static (ref FileSystemEntry entry) =>
                            (entry.Attributes & FileAttributes.ReparsePoint) == 0 && !IsSkippedFolder(entry.FileName),
                        ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                            !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0 && IsTrackedFile(entry.FileName),
                    };
                    list.AddRange(e);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
            }
            for (var parent = Directory.GetParent(root); parent is not null; parent = parent.Parent) {
                foreach (var name in PropsNames) {
                    var candidate = Path.Combine(parent.FullName, name);
                    try {
                        if (File.Exists(candidate)) {
                            var fi = new FileInfo(candidate);
                            var mt = fi.LastWriteTimeUtc.Ticks;
                            list.Add(new StatEntry(fi.FullName, fi.Length, mt, Math.Abs(cutoff - mt) < RecentMtimeWindowTicks ? TryComputeHash(fi.FullName) : null));
                        }
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
                }
            }
            list.Sort((a, b) => StringComparer.Ordinal.Compare(a.FullPath, b.FullPath));
            return list.ToArray();
        }

        private static bool IsSkippedFolder(ReadOnlySpan<char> n)
            => n.Equals("bin", StringComparison.OrdinalIgnoreCase) || n.Equals("obj", StringComparison.OrdinalIgnoreCase)
            || n.Equals(".git", StringComparison.OrdinalIgnoreCase) || n.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

        private static bool IsTrackedFile(ReadOnlySpan<char> name) {
            var ext = Path.GetExtension(name);
            if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) || ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) || ext.Equals(".cshtml", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".props", StringComparison.OrdinalIgnoreCase) || ext.Equals(".targets", StringComparison.OrdinalIgnoreCase)
                // Solution files and .cqrslens.json also reach the scan through its options (project scope, rules), which are in the key;
                // tracking them too means an edit can never be missed through an option the key does not cover.
                || ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".slnf", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".cqrslens.json", StringComparison.OrdinalIgnoreCase) || name.Equals("cqrslens.json", StringComparison.OrdinalIgnoreCase)
                // Project evaluation reads packages.config next to a project (MsBuildProjectLoader); P6.2 found an added one went unseen.
                || name.Equals("packages.config", StringComparison.OrdinalIgnoreCase)
                // Compose files, .proto files and Dockerfiles feed the workspace topology.
                || ScanFiles.IsWorkspaceInput(name)) return true;
            foreach (var p in PropsNames) if (name.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static bool StatsMatch(StatEntry[] current, StatEntry[] prev, long nowTicks) {
            if (current.Length != prev.Length) return false;
            for (var i = 0; i < current.Length; i++) {
                var c = current[i]; var p = prev[i];
                if (!string.Equals(c.FullPath, p.FullPath, StringComparison.Ordinal) || c.Length != p.Length || c.MtimeTicks != p.MtimeTicks) return false;
                if (p.Hash is null && Math.Abs(nowTicks - c.MtimeTicks) >= RecentMtimeWindowTicks) continue;
                if (p.Hash is null) return false;
                var curHash = c.Hash ?? TryComputeHash(c.FullPath);
                if (curHash is null || !curHash.AsSpan().SequenceEqual(p.Hash)) return false;
            }
            return true;
        }

        private static byte[]? TryComputeHash(string path) {
            try {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return SHA256.HashData(stream);
            } catch { return null; }
        }

        private static AnalysisResult CloneResult(AnalysisResult src, AnalysisOptions opts, Stopwatch? sw, long allocStart) {
            var copy = new AnalysisResult {
                RootPath = src.RootPath, ScannerName = src.ScannerName, GeneratedAt = opts.GeneratedAt ?? DateTimeOffset.UtcNow,
                Watermark = src.Watermark, HasSourceFilters = src.HasSourceFilters, HasConfiguredLayers = src.HasConfiguredLayers,
                FlowAnalyzed = src.FlowAnalyzed, DiscoveredFileCount = src.DiscoveredFileCount, FileCount = src.FileCount,
                LayerRuleOverrides = new Dictionary<string, CheckSeverity?>(src.LayerRuleOverrides, StringComparer.OrdinalIgnoreCase),
            };
            foreach (var p in src.Projects) {
                var pc = new ProjectInfo { Name = p.Name, FilePath = p.FilePath, DirectoryPath = p.DirectoryPath, Layer = p.Layer, ImplicitUsings = p.ImplicitUsings, Sdk = p.Sdk, OutputType = p.OutputType,
                    IsLegacyFormat = p.IsLegacyFormat, EnableDefaultCompileItems = p.EnableDefaultCompileItems, AssemblyName = p.AssemblyName, PackageId = p.PackageId };
                pc.ProtobufItems.AddRange(p.ProtobufItems); pc.DefineConstants.AddRange(p.DefineConstants);
                pc.CompileIncludes.AddRange(p.CompileIncludes); pc.CompileRemoves.AddRange(p.CompileRemoves);
                pc.SolutionReferencePaths = p.SolutionReferencePaths;
                pc.ReferenceIncludes.AddRange(p.ReferenceIncludes); pc.ReferenceNames.AddRange(p.ReferenceNames);
                pc.PackageReferences.AddRange(p.PackageReferences); pc.ProjectUsings.AddRange(p.ProjectUsings);
                pc.TargetFrameworks.AddRange(p.TargetFrameworks); pc.ConditionalReferences.AddRange(p.ConditionalReferences);
                copy.Projects.Add(pc);
            }
            copy.Requests.AddRange(src.Requests); copy.Handlers.AddRange(src.Handlers);
            copy.Validators.AddRange(src.Validators); copy.Behaviors.AddRange(src.Behaviors);
            copy.DbContexts.AddRange(src.DbContexts); copy.DataStores.AddRange(src.DataStores);
            copy.ServiceResolutions.AddRange(src.ServiceResolutions); copy.Notifications.AddRange(src.Notifications);
            copy.NotificationHandlers.AddRange(src.NotificationHandlers); copy.Endpoints.AddRange(src.Endpoints);
            copy.SystemEntrypoints.AddRange(src.SystemEntrypoints); copy.IntegrationFlows.AddRange(src.IntegrationFlows);
            copy.ServiceProfiles.AddRange(src.ServiceProfiles); copy.FlowEdges.AddRange(src.FlowEdges);
            copy.ResolvedEdges.AddRange(src.ResolvedEdges); copy.ServiceCallEdges.AddRange(src.ServiceCallEdges);
            copy.ConstructorEdges.AddRange(src.ConstructorEdges);
            copy.DispatchCallSites.AddRange(src.DispatchCallSites); copy.UnresolvedDispatches.AddRange(src.UnresolvedDispatches);
            copy.Checks.AddRange(src.Checks); copy.Conventions.AddRange(src.Conventions);
            copy.ArchitectureStyles.AddRange(src.ArchitectureStyles); copy.SolutionStyles.AddRange(src.SolutionStyles); copy.Workspace = src.Workspace; copy.ExceptionMappings.AddRange(src.ExceptionMappings); copy.ComponentMetrics.AddRange(src.ComponentMetrics); copy.MetricThresholds = src.MetricThresholds; copy.NonConcreteRequestNames.UnionWith(src.NonConcreteRequestNames);
            foreach (var s in src.SkippedFiles) copy.SkippedFiles.Add(s);
            foreach (var d in src.Diagnostics) copy.RecordDiagnostic(d);
            foreach (var kv in src.ServiceClassEffects) copy.ServiceClassEffects[kv.Key] = kv.Value;
            if (sw is not null) {
                sw.Stop();
                copy.ElapsedMilliseconds = opts.GeneratedAt is null ? sw.ElapsedMilliseconds : 0;
                copy.AllocatedBytes = GC.GetTotalAllocatedBytes(precise: false) - allocStart;
                copy.PhaseTimings.Add(new AnalysisPhaseTiming("Cache hit", sw.Elapsed.TotalMilliseconds, copy.AllocatedBytes));
            }
            return copy;
        }

        internal sealed record StatEntry(string FullPath, long Length, long MtimeTicks, byte[]? Hash);
        internal sealed record CachedParsed(long Length, long MtimeTicks, byte[]? Hash, string? ProjectName, string ParseContext, UsingDirective[] OrigUsings, SourceWorkspace.ParsedSourceFile Parsed);
        internal sealed record CacheEntry(string Key, string CanonicalRoot, StatEntry[] Stats, AnalysisResult Result);
    }
}
