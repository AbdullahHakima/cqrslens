using System.Security;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Xml;
using static CqrsLens.CliParser;
using static CqrsLens.ConsoleArtwork;

namespace CqrsLens;

/// <summary>Dispatches parsed commands and translates failures into process exit codes.</summary>
public static class CliRunner {
    public static int Run(string[] args, TextWriter? stdout = null, TextWriter? stderr = null) => Run(args, stdout, stderr, CancellationToken.None);

    /// <summary>Runs one command. A cancelled <paramref name="cancellationToken"/> surfaces as <see cref="OperationCanceledException"/>.</summary>
    public static int Run(string[] args, TextWriter? stdout, TextWriter? stderr, CancellationToken cancellationToken) =>
        Run(args, stdout, stderr, null, cancellationToken);

    /// <summary>Runs one command with unsaved editor buffers (path → text) overlaid on disk, as a <c>--serve</c> run does.</summary>
    internal static int Run(string[] args, TextWriter? stdout, TextWriter? stderr, IReadOnlyDictionary<string, string>? overlays,
        CancellationToken cancellationToken) {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        var command = CliParser.Parse(args);
        if (command.Options is not null) {
            command.Options.CancellationToken = cancellationToken;
            if (overlays is { Count: > 0 }) command.Options.SourceOverlays = overlays;
        }
        switch (command.Kind) {
            case CliCommandKind.Help:
                UsageWriter.Write(stdout, command.Options);
                return ExitCodes.Success;
            case CliCommandKind.Version:
                stdout.WriteLine($"CqrsLens {ToolInfo.Version}");
                return ExitCodes.Success;
            case CliCommandKind.Error:
                stderr.WriteLine(command.Error);
                if (command.ShowUsage) UsageWriter.Write(stderr);
                return ExitCodes.Usage;
        }
        try {
            if (command.Options!.Mcp) return McpServer.Run(command.Options, Console.In, stdout, stderr);
            if (command.Options.Serve) return ServeServer.Run(Console.In, stdout, stderr);
            if (command.Options.ProposalPath is not null) return ArchitectureProposalCommand.Run(command.Options, stdout);
            if (command.Options.SliceDesignPath is not null) return SliceDesignCommand.Run(command.Options, stdout);
            if (command.Options.DraftSliceRequest is not null) return DraftSliceCommand.Run(command.Options, stdout);
            if (command.Options.ImpactTarget is not null) return ChangeImpactCommand.Run(command.Options, stdout, stderr);
            if (command.Options.TddCheckPath is not null) return TddCycleCommand.Run(command.Options, stdout);
            if (command.Options.Hotspots) return HotspotsCommand.Run(command.Options, stdout);
            if (command.Options.Workspace) return WorkspaceCommand.Run(command.Options, stdout);
            return ScanCommand.Run(command.Options!, stdout, stderr);
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            throw;
        } catch (CliFailureException ex) {
            stderr.WriteLine($"error: {ex.Message}");
            return ex.ExitCode;
        } catch (Exception ex) when (ex is ConfigurationException or BaselineException or DiffException) {
            stderr.WriteLine($"error: {ex.Message}");
            return ExitCodes.Usage;
        } catch (Exception ex) {
            // Keep the CLI's failure output concise; never dump a stack trace on users.
            stderr.WriteLine($"error: {ex.Message}");
            return ExitCodes.Unexpected;
        }
    }

    internal static class ArchitectureProposalCommand {
        private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public static int Run(CliOptions options, TextWriter stdout) {
            var input = ReadInput(options.ProposalPath!);
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var evaluation = ArchitectureProposalEvaluator.Evaluate(current, input.Projects, input.References);
            var output = ModelingOutputWriter.ResolveFormat(options) switch {
                "md" => ProposalReportGenerator.GenerateMarkdown(current, evaluation),
                "html" => ProposalReportGenerator.GenerateHtml(current, evaluation, scan.RenderMode), _ => JsonSerializer.Serialize(evaluation, OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output);
            return options.Strict && evaluation.Status != "checks_passed" ? ExitCodes.StrictFailure : ExitCodes.Success;
        }
        private static ArchitectureProposalInput ReadInput(string path) {
            try {
                var json = BoundedFileReader.ReadAllText(path);
                if (JsonNode.Parse(json) is not JsonObject root) throw new ArgumentException("Expected a JSON object with 'projects' or 'references'.");
                ModelJson.ValidateKeys(root, "proposal", "projects", "references");
                return ArchitectureProposalInput.Read(root);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException) {
                throw new CliFailureException($"invalid proposal '{path}': {ex.Message}", ExitCodes.Usage);
            }
        }
    }

    internal sealed record ArchitectureProposalInput(IReadOnlyList<ArchitectureProposalProject> Projects,
        IReadOnlyList<ArchitectureProposalReference> References) {
        public static ArchitectureProposalInput Read(JsonObject input) {
            var projects = ReadItems(input, "projects", ReadProject);
            var references = ReadItems(input, "references", ReadReference);
            if (projects.Count == 0 && references.Count == 0) throw new ArgumentException("Provide at least one proposed project or reference change.");
            return new ArchitectureProposalInput(projects, references);
        }
        private static ArchitectureProposalProject ReadProject(JsonObject input, string label) {
            ModelJson.ValidateKeys(input, label, "name", "layer");
            return new ArchitectureProposalProject(ReadString(input, label, "name"), ReadString(input, label, "layer"));
        }
        private static ArchitectureProposalReference ReadReference(JsonObject input, string label) {
            ModelJson.ValidateKeys(input, label, "from", "to", "operation");
            return new ArchitectureProposalReference(ReadString(input, label, "from"), ReadString(input, label, "to"),
                ReadString(input, label, "operation", "add"));
        }
        private static IReadOnlyList<T> ReadItems<T>(JsonObject input, string key, Func<JsonObject, string, T> read) {
            if (!input.TryGetPropertyValue(key, out var value)) return [];
            if (value is not JsonArray array)
                throw new ArgumentException($"'{key}' must be an array.");
            var items = new List<T>(array.Count);
            for (var i = 0; i < array.Count; i++) {
                var label = $"{key}[{i}]";
                if (array[i] is not JsonObject item)
                    throw new ArgumentException($"'{label}' must be an object.");
                items.Add(read(item, label));
            }
            return items;
        }
        private static string ReadString(JsonObject input, string label, string key, string? fallback = null) {
            if (!input.TryGetPropertyValue(key, out var value) && fallback is not null) return fallback;
            if (value is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text.Trim();
            throw new ArgumentException($"'{label}.{key}' must be a non-empty string.");
        }
    }

    internal static class BaselineProcessor {
        public static void Apply(CliOptions options, AnalysisResult result) {
            if (options.WriteBaselinePath is not null) {
                BaselineStore.Write(result.Checks, options.WriteBaselinePath);
                BaselineMatcher.MarkAllKnown(result, options.WriteBaselinePath);
                return;
            }
            if (options.BaselinePath is not null) {
                var baseline = BaselineStore.Read(options.BaselinePath);
                BaselineMatcher.Apply(result, baseline, options.BaselinePath);
            }
        }
    }

    internal static class ChangeImpactCommand {
        private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public static int Run(CliOptions options, TextWriter stdout, TextWriter stderr) {
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            ChangeImpactReport report;
            try {
                report = ChangeImpactAnalyzer.Analyze(current, options.ImpactTarget!, options.ImpactKind);
            } catch (ArgumentException ex) { throw new CliFailureException(ex.Message, ExitCodes.Usage); }
            if (report.Status == "not_found") {
                // The report stays a successful, machine-readable answer; the hint is for the person at the terminal.
                var suggestions = NameSuggester.Suggest(options.ImpactTarget!, current.Requests.Select(r => r.FullName)
                    .Concat(current.Notifications.Select(n => n.FullName)).Concat(current.DbContexts.Select(c => c.FullName))
                    .Concat(current.Projects.Select(p => p.Name)));
                var hint = suggestions.Count == 0 ? "" : $" Did you mean: {string.Join(", ", suggestions)}?";
                stderr.WriteLine($"warning: impact target '{options.ImpactTarget!.Trim()}' was not found.{hint}");
            }
            var output = ModelingOutputWriter.ResolveFormat(options) switch {
                "md" => ImpactReportGenerator.GenerateMarkdown(report), "html" => ImpactReportGenerator.GenerateHtml(report, scan.RenderMode),
                _ => JsonSerializer.Serialize(report, OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output);
            return ExitCodes.Success;
        }
    }

    internal static class HotspotsCommand {
        public static int Run(CliOptions options, TextWriter stdout) {
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var report = HotspotAnalyzer.Analyze(current, options.HotspotsSince ?? HotspotAnalyzer.DefaultSince);
            var output = ModelingOutputWriter.ResolveFormat(options) == "md" ? HotspotReportGenerator.GenerateMarkdown(report) : HotspotReportGenerator.GenerateJson(report);
            ModelingOutputWriter.Write(options, scan, stdout, output);
            return ExitCodes.Success;
        }
    }

    internal static class WorkspaceCommand {
        public static int Run(CliOptions options, TextWriter stdout) {
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var result = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var json = options.Format == "json" || (options.Format is null && options.Output?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) == true);
            ModelingOutputWriter.Write(options, scan, stdout, json ? JsonReportGenerator.GenerateWorkspace(result) : WorkspaceTopologyRenderer.GenerateMarkdown(result));
            return ExitCodes.Success;
        }
    }

    internal static class DiffProcessor {
        public static ArchitectureDiff? Run(string? diffPath, string? diffOutputPath, AnalysisMode analysisMode,
            AnalysisOptions analysisOptions, AnalysisResult result, string? ciRoot, bool analysisModeSpecified = false, string? baselinePath = null,
            bool legacyJson = false, ScanTarget? baseTarget = null) {
            if (diffPath is null) return null;
            // Keep the folder scan for path-level evidence: snapshot references contain only project names.
            var (baseline, scan) = ArchitectureDiffer.ArchitectureSnapshotLoader.LoadSnapshot(
                diffPath, analysisMode, analysisOptions, analysisModeSpecified, baselinePath, baseTarget);
            var diff = ArchitectureDiffer.Compare(baseline, JsonReportGenerator.CreateDocument(result));
            diff.CycleEvidence = ProjectCycleDiff.Compare(scan, result, analysisOptions.ProjectScope is not null,
                diff.Checks.NewFindings.Any(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode));
            if (diffOutputPath is not null) {
                var content = diffOutputPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? ArchitectureDiffer.GenerateJson(diff, legacyJson)
                    : ArchitectureDiffer.GenerateMarkdown(diff, result, ciRoot);
                OutputFileWriter.Write(diffOutputPath, content);
            }
            return diff;
        }
    }

    internal static class DraftSliceCommand {
        private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public static int Run(CliOptions options, TextWriter stdout) {
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var draft = SliceDesignDrafter.Draft(current, options.DraftSliceRequest!);
            if (options.Output is null) stdout.WriteLine(JsonSerializer.Serialize(draft, OutputOptions));
            else {
                if (draft.Design is null)
                    throw new CliFailureException($"Cannot draft '{draft.Request}' ({draft.Status}). {string.Join(" ", draft.OpenQuestions)}", ExitCodes.Usage);
                ModelingOutputWriter.Write(options, scan, stdout, JsonSerializer.Serialize(draft.Design, OutputOptions));
            }
            return ExitCodes.Success;
        }
    }

    internal static class ModelJson {
        internal static void ValidateKeys(JsonObject input, string label, params string[] expected) {
            foreach (var property in input) {
                if (!expected.Contains(property.Key, StringComparer.Ordinal))
                    throw new ArgumentException($"Unexpected field '{property.Key}' in {label}.");
            }
        }
    }

    internal static class ModelingOutputWriter {
        private static readonly EnumerationOptions DiscoveryOptions = new() {
            RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, ReturnSpecialDirectories = false,
        };
        public static string ResolveFormat(CliOptions options) {
            if (!string.IsNullOrWhiteSpace(options.Format)) return options.Format;
            if (!string.IsNullOrWhiteSpace(options.Output)) {
                if (options.Output.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || options.Output.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
                    return "html";
                if (options.Output.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return "md";
            }
            return "json";
        }
        public static void Write(CliOptions options, PreparedScan scan, TextWriter stdout, string content, IEnumerable<string>? designs = null) {
            if (string.IsNullOrWhiteSpace(options.Output)) { stdout.WriteLine(content.TrimEnd()); return; }
            InputProtection.Validate(options, scan, [options.Output], designs);
            OutputFileWriter.Write(Path.GetFullPath(options.Output), content);
        }
        public static List<(string FullPath, string DisplayPath)> DiscoverSliceDesignFiles(string fullDesignDir, string rootBase) {
            try {
                return Directory.EnumerateFiles(fullDesignDir, "*.slice.json", DiscoveryOptions)
                    .Where(file => !CsprojParser.IsSkippedPath(file, fullDesignDir)).Select(file => (
                        FullPath: file, DisplayPath: Path.GetRelativePath(rootBase, file).Replace('\\', '/')))
                    .OrderBy(entry => entry.DisplayPath, StringComparer.Ordinal).ToList();
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) {
                throw new CliFailureException($"failed to enumerate slice designs in '{fullDesignDir}': {ex.Message}", ExitCodes.Usage);
            }
        }
        public static bool IsWithinRoot(string rootPath, string candidatePath) {
            var relative = Path.GetRelativePath(Path.GetFullPath(rootPath), Path.GetFullPath(candidatePath));
            if (string.Equals(relative, ".", StringComparison.Ordinal)) return true;
            return !Path.IsPathRooted(relative) && !string.Equals(relative, "..", StringComparison.Ordinal) &&
                   !relative.StartsWith("../", StringComparison.Ordinal) && !relative.StartsWith("..\\", StringComparison.Ordinal);
        }
        public static SliceDesign ReadSliceDesign(string path) {
            try {
                var json = BoundedFileReader.ReadAllText(path);
                if (JsonNode.Parse(json) is not JsonObject root) throw new ArgumentException("Expected a slice design JSON object.");
                return SliceDesignInput.Read(root);
            } catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException) {
                throw new CliFailureException($"invalid slice design '{path}': {ex.Message}", ExitCodes.Usage);
            }
        }
    }

    internal static class OutputFileWriter {
        public static void Write(string fullPath, string content) { EnsureDirectory(fullPath); File.WriteAllText(fullPath, content); }
        public static void EnsureDirectory(string fullPath) {
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
    }

    internal sealed record PreparedScan(string RootPath, string DisplayPath, string? CiRoot,
        CqrsLensSettings Settings, AnalysisMode AnalysisMode, DiagramRenderMode RenderMode, IReadOnlySet<string> Markers,
        IReadOnlySet<string> HandlerMarkers, string? Watermark, DateTimeOffset? GeneratedAt, CqrsMapSplitMode CqrsMapSplit) {
        /// <summary>Projects listed by a solution/project file passed as the scan path; null scans the whole folder.</summary>
        public IReadOnlySet<string>? ProjectScope { get; init; }

        /// <summary>The solution files passed together (<c>cqrslens A.sln B.slnx</c>); null for a single path.</summary>
        public IReadOnlyList<string>? WorkspaceSolutions { get; init; }
        internal string? SelectedSolutionDirectory { get; init; }

        /// <summary>Cancels the scan; set by <c>--serve</c>, none for a one-shot run.</summary>
        public CancellationToken CancellationToken { get; init; }

        /// <summary>Unsaved editor buffers (<c>--overlays</c> or a <c>--serve</c> run's <c>overlays</c>).</summary>
        public IReadOnlyDictionary<string, string> SourceOverlays { get; init; } = SourceOverlayFile.Empty;
        public AnalysisOptions CreateAnalysisOptions(Action<ScanProgress>? progress = null) => new() {
            SelectedSolutionDirectory = SelectedSolutionDirectory,
            ProjectScope = ProjectScope, WorkspaceSolutions = WorkspaceSolutions, CancellationToken = CancellationToken, SourceOverlays = SourceOverlays,
            Markers = Markers, HandlerMarkers = HandlerMarkers, GeneratedAt = GeneratedAt, Watermark = Watermark,
            Progress = progress, Include = Settings.Include, Exclude = Settings.Exclude, LayerOverrides = Settings.LayerOverrides,
            RuleSeverities = Settings.RuleSeverities, ArchitectureRules = Settings.ArchitectureRules, MetricThresholds = Settings.MetricThresholds,
        };
    }

    internal static class ProfileWriter {
        public static void Write(AnalysisResult result, TextWriter writer) {
            static string Bytes(long value) => value >= 1_048_576 ? $"{value / 1_048_576.0:0.0} MB" : $"{value / 1024.0:0.0} KB";
            writer.WriteLine($"Profile ({result.ScannerName}): {result.ElapsedMilliseconds} ms, " + $"{Bytes(result.AllocatedBytes)} allocated");
            foreach (var phase in result.PhaseTimings)
                writer.WriteLine($"  {phase.Name,-30} {phase.ElapsedMilliseconds,8:0.00} ms {Bytes(phase.AllocatedBytes),10}");
        }
    }

    internal enum ReportFormat { Markdown, Html, Json, Agent, }

    internal static class ReportFormatResolver {
        public static ReportFormat Resolve(CliOptions options) {
            if (options.Format == "html" || HasOutputExtension(options, ".html")) return ReportFormat.Html;
            if (options.Format == "json" || HasOutputExtension(options, ".json")) return ReportFormat.Json;
            if (options.Format == "agent" || options.SliceFilter is not null || HasOutputExtension(options, ".agent.md")) return ReportFormat.Agent;
            return ReportFormat.Markdown;
        }
        public static string DefaultFileName(ReportFormat format) => format switch {
            ReportFormat.Html => "ARCHITECTURE.html", ReportFormat.Json => "ARCHITECTURE.json",
            ReportFormat.Agent => "ARCHITECTURE.agent.md", _ => "ARCHITECTURE.md",
        };
        private static bool HasOutputExtension(CliOptions options, string extension) => options.Format is null &&
               options.Output is not null && options.Output.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ReportOutputPaths(string Report, string? Sarif, string? Summary, string? Diff);

    internal static class ReportOutputPathsResolver {
        public static ReportOutputPaths Resolve(CliOptions options, ReportFormat format) {
            var output = options.Output ?? Path.Combine(Directory.GetCurrentDirectory(), ReportFormatResolver.DefaultFileName(format));
            var fullReport = options.StreamsSlice ? string.Empty : ResolveFullPath(output, "output");
            var fullSarif = ResolveOptional(options.SarifPath, "SARIF");
            var fullSummary = ResolveOptional(options.SummaryPath, "summary");
            var fullDiff = ResolveOptional(options.DiffOutputPath, "diff output");
            var fullWriteBaseline = ResolveOptional(options.WriteBaselinePath, "write-baseline");
            var comparison = PathComparer.Comparison;
            if (fullSarif is not null && string.Equals(fullSarif, fullReport, comparison))
                throw new CliFailureException("--sarif and the report output must be different files.", ExitCodes.Usage);
            if (fullSummary is not null && (string.Equals(fullSummary, fullReport, comparison) || string.Equals(fullSummary, fullSarif, comparison))) {
                throw new CliFailureException("--summary and the other output paths must be different files.", ExitCodes.Usage);
            }
            if (fullDiff is not null && (string.Equals(fullDiff, fullReport, comparison) ||
                 string.Equals(fullDiff, fullSarif, comparison) || string.Equals(fullDiff, fullSummary, comparison))) {
                throw new CliFailureException("--diff-output and the other output paths must be different files.", ExitCodes.Usage);
            }
            if (fullWriteBaseline is not null && (string.Equals(fullWriteBaseline, fullReport, comparison) ||
                 string.Equals(fullWriteBaseline, fullSarif, comparison) || string.Equals(fullWriteBaseline, fullSummary, comparison) ||
                 string.Equals(fullWriteBaseline, fullDiff, comparison))) {
                throw new CliFailureException("--write-baseline and the other output paths must be different files.", ExitCodes.Usage);
            }
            return new ReportOutputPaths(fullReport, fullSarif, fullSummary, fullDiff);
        }
        private static string? ResolveOptional(string? raw, string label) => raw is null ? null : ResolveFullPath(raw, label);
        private static string ResolveFullPath(string raw, string label) {
            if (raw.Contains('\0'))
                throw new CliFailureException($"invalid {label} path '{raw}'.", ExitCodes.Usage);
            string full;
            try {
                full = Path.GetFullPath(raw);
            } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
                throw new CliFailureException($"invalid {label} path '{raw}': {ex.Message}", ExitCodes.Usage);
            }
            if (IsDirectoryOutput(raw, full))
                throw new CliFailureException($"{label} path is a directory: {raw}", ExitCodes.Usage);
            return full;
        }
        private static bool IsDirectoryOutput(string raw, string fullPath) => Directory.Exists(fullPath) ||
               raw.EndsWith(Path.DirectorySeparatorChar) || raw.EndsWith(Path.AltDirectorySeparatorChar);
    }

    internal static class ReportWriter {
        public static void Write(AnalysisResult result, CliOptions options, PreparedScan scan,
            ReportOutputPaths outputs, ReportFormat format, ArchitectureDiff? diff) {
            if (!options.StreamsSlice) OutputFileWriter.Write(outputs.Report, Render(result, options, format, scan.RenderMode, scan.CqrsMapSplit));
            if (outputs.Sarif is not null) OutputFileWriter.Write(outputs.Sarif, SarifReportGenerator.Generate(result, scan.CiRoot));
            if (outputs.Summary is not null) OutputFileWriter.Write(outputs.Summary, SummaryGenerator.Generate(result, scan.CiRoot, diff));
        }
        private static string Render(AnalysisResult result, CliOptions options, ReportFormat format,
            DiagramRenderMode renderMode, CqrsMapSplitMode cqrsMapSplit) => format switch {
                ReportFormat.Html => HtmlReportGenerator.Generate(result, renderMode, cqrsMapSplit,
                    options.ViewMode, options.FocusService, options.ExcludeTests), ReportFormat.Json => JsonReportGenerator.Generate(result),
                ReportFormat.Agent => AgentReportGenerator.Generate(result, options.SliceFilter), _ => ReportGenerator.Generate(result, cqrsMapSplit,
                    options.ViewMode, options.FocusService, options.ExcludeTests),
            };
    }

    internal static class ScanCommand {
        private static void WarnWhenFocusMatchesNothing(string? focus, AnalysisResult result, TextWriter stderr) {
            if (string.IsNullOrWhiteSpace(focus) || SystemViewFilter.ResolveFocus(result, focus).Count > 0) return;
            var suggestions = NameSuggester.Suggest(focus, SystemViewFilter.KnownProjectNames(result));
            var hint = suggestions.Count == 0 ? "" : $" Did you mean: {string.Join(", ", suggestions)}?";
            stderr.WriteLine($"warning: --focus '{focus.Trim()}' matches no project or service, so views are not focused.{hint}");
        }
        public static int Run(CliOptions options, TextWriter stdout, TextWriter stderr) {
            var scan = ScanPreparer.Prepare(options);
            var diffScope = DiffScope.Resolve(options, scan);
            var console = new ScanConsole(options, stdout);
            console.WriteBanner(scan.Watermark);
            var analysisOptions = scan.CreateAnalysisOptions(console.CreateProgressCallback());
            var result = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, analysisOptions);
            // Record the resolved configuration for the reports' declared-vs-actual view.
            // Facts the scan already resolved; nothing here feeds detection.
            result.Configuration = new ConfigurationProvenance {
                ConfigFilePath = scan.Settings.ConfigPath, DeclaredMarkers = MediatorConventions.EffectiveMarkers(scan.Markers, result.Conventions)
                    .OrderBy(m => m, StringComparer.Ordinal).ToList(),
                DeclaredHandlerMarkers = MediatorConventions.EffectiveHandlerMarkers(scan.HandlerMarkers, result.Conventions)
                    .OrderBy(m => m, StringComparer.Ordinal).ToList(), LayerOverrides = scan.Settings.LayerOverrides
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase), IncludeGlobs = scan.Settings.Include.ToList(),
                ExcludeGlobs = scan.Settings.Exclude.ToList(), RuleOverrides = scan.Settings.RuleSeverities
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase),
            };
            if (options.Profile) ProfileWriter.Write(result, stderr);
            WarnWhenFocusMatchesNothing(options.FocusService, result, stderr);
            IReadOnlyList<(string Name, string Source)> diagrams = [];
            if (options.ExportSvgDirectory is not null || options.ExportMermaidDirectory is not null)
                diagrams = SvgExporter.BuildDiagrams(result, scan.CqrsMapSplit, options.FocusService, options.ExcludeTests);
            console.ClearProgress();
            var format = ReportFormatResolver.Resolve(options);
            var outputs = ReportOutputPathsResolver.Resolve(options, format);
            InputProtection.ValidateScan(options, scan, outputs, diagrams, diffScope);
            BaselineProcessor.Apply(options, result);
            var diff = DiffProcessor.Run(options.DiffPath, outputs.Diff, scan.AnalysisMode, analysisOptions, result, scan.CiRoot, options.AnalysisModeSpecified,
                options.BaselinePath, options.LegacyDiffJson, diffScope?.Target);
            ReportWriter.Write(result, options, scan, outputs, format, diff);
            if (options.ExportSvgDirectory is not null)
                SvgExporter.Export(diagrams, options.ExportSvgDirectory);
            if (options.ExportMermaidDirectory is not null)
                MermaidExporter.Export(diagrams, options.ExportMermaidDirectory);
            if (options.GitHubAnnotations) GitHubAnnotations.Write(result, stdout, scan.CiRoot);
            if (console.StreamsSlice) stdout.Write(AgentReportGenerator.Generate(result, options.SliceFilter));
            else {
                console.WriteSummaryCard(result, outputs.Report);
                ScanReporter.Write(result, options, outputs, diff, stdout, stderr);
            }
            return ScanReporter.StrictExitCode(result, options, stderr);
        }
    }

    internal sealed class ScanConsole {
        private readonly CliOptions _options; private readonly TextWriter _stdout;
        private readonly bool _useColor; private readonly bool? _ascii;
        private readonly bool _showBanner; private readonly bool _isInteractive;
        private int _lastProgressLength;
        public ScanConsole(CliOptions options, TextWriter stdout) {
            _options = options;
            _stdout = stdout;
            StreamsSlice = options.StreamsSlice;
            _useColor = ConsoleArtwork.ShouldUseColor(stdout, options.Color);
            _ascii = options.Ascii;
            _showBanner = !StreamsSlice && ConsoleArtwork.ShouldShowBanner(stdout, options.Banner, options.GitHubAnnotations);
            _isInteractive = !StreamsSlice && ReferenceEquals(stdout, Console.Out) && !Console.IsOutputRedirected && !options.GitHubAnnotations;
        }
        public bool StreamsSlice { get; }
        public void WriteBanner(string? watermark) {
            if (_showBanner) {
                _stdout.WriteLine(ConsoleArtwork.RenderLogoBanner(ToolInfo.Version, _useColor, _ascii));
                if (!string.IsNullOrWhiteSpace(watermark)) {
                    _stdout.WriteLine(ConsoleArtwork.RenderWatermarkStamp(watermark, _useColor, _ascii));
                    _stdout.WriteLine();
                }
                return;
            }
            if (!StreamsSlice && !string.IsNullOrWhiteSpace(watermark) && _options.WatermarkSpecified && _options.Banner != false && !_options.GitHubAnnotations) {
                _stdout.WriteLine(ConsoleArtwork.RenderWatermarkStamp(watermark, _useColor, _ascii));
                _stdout.WriteLine();
            }
        }
        public Action<ScanProgress>? CreateProgressCallback() {
            if (!_isInteractive) return null;
            return progress => {
                var line = ConsoleArtwork.FormatProgressBar(progress, _useColor, ascii: _ascii);
                var padding = Math.Max(0, _lastProgressLength - line.Length);
                _lastProgressLength = line.Length;
                _stdout.Write("\r" + line + new string(' ', padding));
                _stdout.Flush();
            };
        }
        public void ClearProgress() {
            if (!_isInteractive || _lastProgressLength == 0) return;
            _stdout.Write("\r" + new string(' ', _lastProgressLength) + "\r");
            _stdout.Flush();
        }
        public void WriteSummaryCard(AnalysisResult result, string reportPath) {
            if (!_showBanner) return;
            _stdout.WriteLine(ConsoleArtwork.RenderSummaryCard(result, reportPath, _useColor, _ascii));
            _stdout.WriteLine();
        }
    }

    internal static class ScanReporter {
        public static void Write(AnalysisResult result, CliOptions options, ReportOutputPaths outputs,
            ArchitectureDiff? diff, TextWriter stdout, TextWriter stderr) {
            var palette = ConsolePalette.Resolve();
            var glyphs = ConsoleGlyphs.Resolve(options.Ascii);
            var useColor = ConsoleArtwork.ShouldUseColor(stdout, options.Color);
            var cardShown = ConsoleArtwork.ShouldShowBanner(stdout, options.Banner, options.GitHubAnnotations);
            if (!cardShown) WriteScanTotals(result, stdout, useColor, palette);
            WritePath(stdout, "Report", outputs.Report, useColor, palette);
            if (outputs.Sarif is not null) WritePath(stdout, "SARIF", outputs.Sarif, useColor, palette);
            if (outputs.Summary is not null) WritePath(stdout, "Summary", outputs.Summary, useColor, palette);
            if (diff is not null) stdout.WriteLine(ArchitectureDiffer.FormatConsoleSummary(diff));
            if (outputs.Diff is not null) WritePath(stdout, "Diff", outputs.Diff, useColor, palette);
            if (result.SkippedFiles.Count > 0) {
                WriteWarning(stderr, $"{result.SkippedFiles.Count} source file(s) skipped - see the report.", useColor, palette);
            }
            var nonSkipDiagnostics = result.Diagnostics.Count(d => d.Code != AnalysisResult.SourceFileSkippedCode);
            if (nonSkipDiagnostics > 0) {
                WriteWarning(stderr, $"{nonSkipDiagnostics} scan diagnostic(s) - see the report.", useColor, palette);
            }
            WriteCheckCounts(result, stdout, useColor, palette, glyphs);
            WriteBaselineStatus(result, options, stdout, useColor, palette);
        }
        public static int StrictExitCode(AnalysisResult result, CliOptions options, TextWriter stderr) {
            var newErrors = result.Checks.Count(c => c.Severity == CheckSeverity.Error && (!result.BaselineApplied || !c.IsKnown));
            if (!options.Strict || newErrors == 0) return ExitCodes.Success;
            var useColor = ConsoleArtwork.ShouldUseColor(stderr, options.Color);
            var palette = ConsolePalette.Resolve();
            if (!result.CanRunStrictChecks) {
                WriteWarning(stderr, "--strict skipped because the scan is incomplete or ambiguous; " + "see the diagnostics in the report.",
                    useColor, palette);
                return ExitCodes.Success;
            }
            var suffix = result.BaselineApplied ? "new architecture check error(s)" : "architecture check error(s)";
            WriteError(stderr, $"--strict - {newErrors} {suffix} found.", useColor, palette);
            return ExitCodes.StrictFailure;
        }
        private static void WriteScanTotals(AnalysisResult result, TextWriter stdout, bool useColor, ConsolePalette palette) {
            var totals = $"{result.Projects.Count} project(s), " + $"{result.Requests.Count} request(s), {result.Handlers.Count} handler(s), " +
                $"{result.Validators.Count} validator(s), {result.Behaviors.Count} behavior(s), " + $"{result.DbContexts.Count} DbContext(s).";
            if (!useColor) { stdout.WriteLine("Scanned " + totals); return; }
            stdout.WriteLine(AnsiColor.Colorize("Scanned", palette.InkMuted) + " " + AnsiColor.Colorize(totals, palette.InkDim));
        }
        private static void WritePath(TextWriter stdout, string label, string path, bool useColor, ConsolePalette palette) {
            if (!useColor) {
                stdout.WriteLine($"{label} written to {path}");
                return;
            }
            stdout.WriteLine(AnsiColor.Colorize(label + " written to", palette.InkMuted) + " " + AnsiColor.Colorize(path, palette.Ink));
        }
        private static void WriteCheckCounts(AnalysisResult result, TextWriter stdout, bool useColor, ConsolePalette palette, ConsoleGlyphs glyphs) {
            if (result.Checks.Count == 0) return;
            var errors = result.Checks.Count(c => c.Severity == CheckSeverity.Error);
            var warnings = result.Checks.Count - errors;
            if (!useColor) {
                stdout.WriteLine($"Architecture checks: {errors} error(s), {warnings} warning(s) - see the report.");
                return;
            }
            var (icon, color) = errors > 0 ? (glyphs.Fail, palette.Error) : warnings > 0 ? (glyphs.Warn, palette.Warn) : (glyphs.Pass, palette.Pass);
            stdout.WriteLine(AnsiColor.Colorize($"{icon} Architecture checks", color, bold: true) + " " +
                AnsiColor.Colorize($"{errors} error(s), {warnings} warning(s) - see the report.", palette.InkMuted));
        }
        private static void WriteBaselineStatus(AnalysisResult result, CliOptions options, TextWriter stdout, bool useColor, ConsolePalette palette) {
            if (!result.BaselineApplied) return;
            var known = result.Checks.Count(c => c.IsKnown);
            var newFindings = result.Checks.Count - known;
            if (options.WriteBaselinePath is not null) {
                if (!useColor) {
                    stdout.WriteLine($"Baseline written to {options.WriteBaselinePath}: {known} finding(s) recorded.");
                    return;
                }
                stdout.WriteLine(AnsiColor.Colorize("Baseline written to", palette.InkMuted) + " " +
                    AnsiColor.Colorize(options.WriteBaselinePath, palette.Ink) + " " + AnsiColor.Colorize($"{known} finding(s) recorded.", palette.InkMuted));
                return;
            }
            if (!useColor) {
                stdout.WriteLine($"Baseline: {known} known finding(s), {newFindings} new finding(s).");
                return;
            }
            stdout.WriteLine(AnsiColor.Colorize("Baseline:", palette.InkMuted) + " " +
                AnsiColor.Colorize($"{known} known finding(s), {newFindings} new finding(s).", palette.InkDim));
        }
        private static void WriteWarning(TextWriter stderr, string message, bool useColor, ConsolePalette palette) {
            if (!useColor) {
                stderr.WriteLine($"warning: {message}");
                return;
            }
            stderr.WriteLine(AnsiColor.Colorize("warning:", palette.Warn, bold: true) + " " + AnsiColor.Colorize(message, palette.InkDim));
        }
        private static void WriteError(TextWriter stderr, string message, bool useColor, ConsolePalette palette) {
            if (!useColor) {
                stderr.WriteLine($"error: {message}");
                return;
            }
            stderr.WriteLine(AnsiColor.Colorize("error:", palette.Error, bold: true) + " " + AnsiColor.Colorize(message, palette.InkDim));
        }
    }

    internal static class SliceDesignCommand {
        private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public static int Run(CliOptions options, TextWriter stdout) {
            var designPath = options.SliceDesignPath!;
            if (Directory.Exists(designPath)) return RunDirectory(options, designPath, stdout);
            var design = ModelingOutputWriter.ReadSliceDesign(designPath);
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var evaluation = SliceDesignEvaluator.Evaluate(current, design);
            var output = ModelingOutputWriter.ResolveFormat(options) switch {
                "md" => SliceDesignReportGenerator.GenerateMarkdown(evaluation), "html" => SliceDesignReportGenerator.GenerateHtml(evaluation, scan.RenderMode),
                _ => JsonSerializer.Serialize(evaluation, OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output);
            return options.Strict && evaluation.Status != SliceDesignEvaluator.Matched ? ExitCodes.StrictFailure : ExitCodes.Success;
        }
        private static int RunDirectory(CliOptions options, string designDirectory, TextWriter stdout) {
            var fullDesignDir = Path.GetFullPath(designDirectory);
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var rootBase = ModelingOutputWriter.IsWithinRoot(scan.RootPath, fullDesignDir) ? scan.RootPath : fullDesignDir;
            var designFiles = ModelingOutputWriter.DiscoverSliceDesignFiles(fullDesignDir, rootBase);
            if (designFiles.Count == 0)
                throw new CliFailureException($"no '*.slice.json' files found under '{designDirectory}'.", ExitCodes.Usage);
            var designs = designFiles.Select(entry => (entry.DisplayPath, Design: ModelingOutputWriter.ReadSliceDesign(entry.FullPath))).ToList();
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var evaluations = new List<(string File, SliceDesignEvaluation Evaluation)>(designs.Count);
            var resultsArray = new JsonArray();
            var statuses = new List<string>(designs.Count);
            var matched = 0;
            foreach (var (displayPath, design) in designs) {
                var evaluation = SliceDesignEvaluator.Evaluate(current, design);
                evaluations.Add((displayPath, evaluation));
                statuses.Add(evaluation.Status);
                if (evaluation.Status == SliceDesignEvaluator.Matched) matched++;
                resultsArray.Add(new JsonObject {
                    ["file"] = displayPath, ["evaluation"] = JsonSerializer.SerializeToNode(evaluation, OutputOptions),
                });
            }
            var overallStatus = new[] {
                SliceDesignEvaluator.Mismatch, SliceDesignEvaluator.Missing, SliceDesignEvaluator.NotDeterminable, SliceDesignEvaluator.Matched,
            }.First(candidate => statuses.Contains(candidate, StringComparer.Ordinal));
            var rootDisplay = ModelingOutputWriter.IsWithinRoot(scan.RootPath, fullDesignDir)
                ? Path.GetRelativePath(scan.RootPath, fullDesignDir).Replace('\\', '/') : fullDesignDir.Replace('\\', '/');
            var format = ModelingOutputWriter.ResolveFormat(options);
            var output = format switch {
                "md" => SliceDesignReportGenerator.GenerateMarkdown(rootDisplay, evaluations),
                "html" => SliceDesignReportGenerator.GenerateHtml(rootDisplay, evaluations, scan.RenderMode), _ => new JsonObject {
                    ["status"] = overallStatus, ["root"] = rootDisplay, ["total"] = designs.Count, ["matched"] = matched, ["results"] = resultsArray,
                }.ToJsonString(OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output, designFiles.Select(f => f.FullPath));
            return options.Strict && (designs.Count == 0 || matched != designs.Count) ? ExitCodes.StrictFailure : ExitCodes.Success;
        }
    }

    internal static class SliceDesignInput {
        public static JsonObject Schema() {
            using var stream = typeof(SliceDesignInput).Assembly.GetManifestResourceStream("CqrsLens.SliceDesignSchema")
                ?? throw new InvalidOperationException("The slice design schema is missing from the tool package.");
            return JsonNode.Parse(stream)!.AsObject();
        }
        public static SliceDesign Read(JsonObject input) {
            if (input["schemaVersion"] is not JsonValue version || !version.TryGetValue<int>(out var number) || number != SliceDesign.CurrentSchemaVersion)
                throw new ArgumentException($"'schemaVersion' must be the supported slice design version, {SliceDesign.CurrentSchemaVersion}.");
            ModelJson.ValidateKeys(input, "slice design", "$schema", "schemaVersion", "project", "request", "kind",
                "responseType", "handler", "validator", "endpoint", "scenarios", "properties", "publishes", "dispatches",
                "persistence", "dependencies", "forbiddenDependencies");
            _ = Optional(input, "$schema");
            if (!input.TryGetPropertyValue("responseType", out var responseType))
                throw new ArgumentException("'responseType' is required. Use null for a request without a response.");
            var design = new SliceDesign(number, Required(input, "project"), Required(input, "request"),
                Required(input, "kind"), responseType is null ? null : Required(input, "responseType"),
                Optional(input, "handler"), Optional(input, "validator"), ReadEndpoint(input), ReadScenarios(input),
                ReadProperties(input), ReadStringArray(input, "publishes"), ReadStringArray(input, "dispatches"), ReadPersistence(input),
                ReadStringArray(input, "dependencies"), ReadStringArray(input, "forbiddenDependencies"));
            SliceDesignEvaluator.Validate(design);
            return design;
        }
        private static SliceDesignEndpoint? ReadEndpoint(JsonObject input) {
            if (!input.TryGetPropertyValue("endpoint", out var value) || value is null) return null;
            if (value is not JsonObject endpoint) throw new ArgumentException("'endpoint' must be an object.");
            ModelJson.ValidateKeys(endpoint, "endpoint", "method", "route");
            return new SliceDesignEndpoint(Required(endpoint, "method", "endpoint."), Required(endpoint, "route", "endpoint."));
        }
        private static IReadOnlyList<SliceDesignScenario> ReadScenarios(JsonObject input) {
            const int max = SliceDesign.MaxScenarios;
            if (input["scenarios"] is not JsonArray scenarios || scenarios.Count is < 1 or > max)
                throw new ArgumentException($"'scenarios' must contain between 1 and {max} Given/When/Then scenarios.");
            var result = new List<SliceDesignScenario>(scenarios.Count);
            for (var i = 0; i < scenarios.Count; i++) {
                var path = $"scenarios[{i}]";
                if (scenarios[i] is not JsonObject item)
                    throw new ArgumentException($"'{path}' must be an object.");
                ModelJson.ValidateKeys(item, path, "name", "given", "when", "then");
                result.Add(new SliceDesignScenario(Required(item, "name", path + "."), Required(item, "given", path + "."),
                    Required(item, "when", path + "."), Required(item, "then", path + ".")));
            }
            return result;
        }
        private static IReadOnlyList<SliceDesignProperty>? ReadProperties(JsonObject input) {
            if (!input.TryGetPropertyValue("properties", out var value) || value is null) return null;
            if (value is not JsonArray properties) throw new ArgumentException("'properties' must be an array.");
            var result = new List<SliceDesignProperty>(properties.Count);
            for (var i = 0; i < properties.Count; i++) {
                var path = $"properties[{i}]";
                if (properties[i] is not JsonObject item)
                    throw new ArgumentException($"'{path}' must be an object.");
                ModelJson.ValidateKeys(item, path, "name", "type");
                result.Add(new SliceDesignProperty(Required(item, "name", path + "."), Optional(item, "type", path + ".")));
            }
            return result;
        }
        private static SliceDesignPersistence? ReadPersistence(JsonObject input) {
            if (!input.TryGetPropertyValue("persistence", out var value) || value is null) return null;
            if (value is not JsonObject persistence) throw new ArgumentException("'persistence' must be an object.");
            ModelJson.ValidateKeys(persistence, "persistence", "dbContexts", "entities");
            return new SliceDesignPersistence(ReadStringArray(persistence, "dbContexts", "persistence."),
                ReadStringArray(persistence, "entities", "persistence."));
        }
        private static IReadOnlyList<string>? ReadStringArray(JsonObject input, string field, string prefix = "") {
            if (!input.TryGetPropertyValue(field, out var value) || value is null) return null;
            if (value is not JsonArray array)
                throw new ArgumentException($"'{prefix}{field}' must be an array.");
            var result = new List<string>(array.Count);
            for (var i = 0; i < array.Count; i++) {
                if (array[i] is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) { result.Add(text); continue; }
                throw new ArgumentException($"'{prefix}{field}[{i}]' must be a non-empty string.");
            }
            return result;
        }
        private static string? Optional(JsonObject input, string field, string prefix = "")
            => input.TryGetPropertyValue(field, out var value) && value is not null ? Required(input, field, prefix) : null;
        private static string Required(JsonObject input, string field, string prefix = "") {
            if (input[field] is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) return text;
            throw new ArgumentException($"'{prefix}{field}' must be a non-empty string.");
        }
    }

    internal static class TddCycleCommand {
        private static readonly JsonSerializerOptions OutputOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        private static readonly string[] PhasePriority = { "drifted", "inconclusive", "red", "spec_draft", "green_incomplete", "verified", };
        public static int Run(CliOptions options, TextWriter stdout) {
            var tddPath = options.TddCheckPath!;
            if (Directory.Exists(tddPath)) return RunDirectory(options, tddPath, stdout);
            var design = ModelingOutputWriter.ReadSliceDesign(tddPath);
            var runtimeResults = ReadTestResults(options.TestResultsPath);
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var evaluation = TddCycleEvaluator.Evaluate(current, design, runtimeResults);
            var output = ModelingOutputWriter.ResolveFormat(options) switch {
                "md" => TddReportGenerator.GenerateMarkdown(evaluation), "html" => TddReportGenerator.GenerateHtml(evaluation, scan.RenderMode),
                _ => JsonSerializer.Serialize(evaluation, OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output);
            return options.Strict && evaluation.Phase != "verified" ? ExitCodes.StrictFailure : ExitCodes.Success;
        }
        private static int RunDirectory(CliOptions options, string designDirectory, TextWriter stdout) {
            var fullDesignDir = Path.GetFullPath(designDirectory);
            var scan = ScanPreparer.Prepare(options, requireProjects: false);
            var rootBase = ModelingOutputWriter.IsWithinRoot(scan.RootPath, fullDesignDir) ? scan.RootPath : fullDesignDir;
            var designFiles = ModelingOutputWriter.DiscoverSliceDesignFiles(fullDesignDir, rootBase);
            if (designFiles.Count == 0)
                throw new CliFailureException($"no '*.slice.json' files found under '{designDirectory}'.", ExitCodes.Usage);
            var designs = designFiles.Select(entry => (entry.DisplayPath, Design: ModelingOutputWriter.ReadSliceDesign(entry.FullPath))).ToList();
            var runtimeResults = ReadTestResults(options.TestResultsPath);
            var current = Analyzer.Analyze(scan.RootPath, scan.AnalysisMode, scan.CreateAnalysisOptions());
            var items = new List<TddBatchItem>(designs.Count);
            var verified = 0;
            foreach (var (displayPath, design) in designs) {
                var evaluation = TddCycleEvaluator.Evaluate(current, design, runtimeResults);
                items.Add(new TddBatchItem(displayPath, evaluation));
                if (string.Equals(evaluation.Phase, "verified", StringComparison.Ordinal)) verified++;
            }
            var overallPhase = PhasePriority.FirstOrDefault(p => items.Any(item => string.Equals(item.Evaluation.Phase, p, StringComparison.Ordinal)))
                ?? "verified";
            var rootDisplay = ModelingOutputWriter.IsWithinRoot(scan.RootPath, fullDesignDir)
                ? Path.GetRelativePath(scan.RootPath, fullDesignDir).Replace('\\', '/') : fullDesignDir.Replace('\\', '/');
            var batch = new TddBatchEvaluation(overallPhase, rootDisplay, items.Count, verified, items);
            var output = ModelingOutputWriter.ResolveFormat(options) switch {
                "md" => TddReportGenerator.GenerateMarkdown(batch), "html" => TddReportGenerator.GenerateHtml(batch, scan.RenderMode),
                _ => JsonSerializer.Serialize(batch, OutputOptions),
            };
            ModelingOutputWriter.Write(options, scan, stdout, output, designFiles.Select(f => f.FullPath));
            return options.Strict && (items.Count == 0 || verified != items.Count) ? ExitCodes.StrictFailure : ExitCodes.Success;
        }
        private static TrxTestSummary? ReadTestResults(string? path) {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try {
                return TrxTestResultsParser.ParseFile(path);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or ArgumentException) {
                throw new CliFailureException($"invalid test results '{path}': {ex.Message}", ExitCodes.Usage);
            }
        }
    }
}
