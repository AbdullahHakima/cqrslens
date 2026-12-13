using System.Globalization;
using System.Text;
using static CqrsLens.ConfigurationLoader;
using static CqrsLens.ConsoleArtwork;

namespace CqrsLens;

/// <summary>Testable command-line parsing and validation.</summary>
public static class CliParser {
    private static readonly HashSet<string> SupportedFormats = new(StringComparer.Ordinal) { "md", "html", "json", "agent", };
    private static readonly HashSet<string> SupportedImpactKinds = new(StringComparer.Ordinal) {
        "project", "entity", "dbcontext", "datastore", "service", "notification", "handler", "request", "entrypoint", "event",
    };
    public static CliCommand Parse(string[] args) {
        try {
            return Parse(args, new ArgumentReader(args));
        } catch (CliParseException ex) { return new CliCommand(CliCommandKind.Error, Error: ex.Message, ShowUsage: ex.ShowUsage); }
    }
    private static CliCommand Parse(string[] args, ArgumentReader reader) {
        var options = new CliOptions();
        var helpRequested = false;
        var versionRequested = false;
        while (reader.MoveNext()) {
            switch (reader.Current) {
                case "-h" or "--help": helpRequested = true; break;
                case "--version": versionRequested = true; break;
                case "-o" or "--output": options.Output = reader.ReadValue("-o", "a value, e.g. -o ARCHITECTURE.md"); break;
                case "--config": options.ConfigPath = reader.ReadValue("--config", "a value, e.g. --config .cqrslens.json"); break;
                case "--format": options.Format = reader.ReadValue("--format", "a value: md, html, json or agent").ToLowerInvariant(); break;
                case "--slice": options.SliceFilter = ReadSliceFilter(reader); break;
                case "--proposal": options.ProposalPath = reader.ReadValue("--proposal", "a JSON file, e.g. --proposal proposal.json"); break;
                case "--slice-design":
                    options.SliceDesignPath = reader.ReadValue("--slice-design", "a JSON file or directory, e.g. --slice-design feature.slice.json");
                    break;
                case "--draft-slice":
                    options.DraftSliceRequest = ReadNonEmptyValue(reader, "--draft-slice", "a value, e.g. --draft-slice CreateOrderCommand");
                    break;
                case "--impact": options.ImpactTarget = ReadNonEmptyValue(reader, "--impact", "a value, e.g. --impact Order"); break;
                case "--impact-kind":
                    options.ImpactKind = ParseImpactKind(
                        reader.ReadValue("--impact-kind", "a value: project, entity, dbcontext, datastore, service, notification, handler, request, entrypoint, or event"));
                    break;
                case "--hotspots": options.Hotspots = true; break;
                case "--since":
                    options.HotspotsSince = ReadNonEmptyValue(reader, "--since", "a value, e.g. --since \"6 months ago\"");
                    if (!HotspotAnalyzer.IsValidSince(options.HotspotsSince))
                        throw new CliParseException($"error: invalid --since value '{options.HotspotsSince}' - use e.g. \"6 months ago\" or 2026-01-01.");
                    break;
                case "--tdd-check": options.TddCheckPath = ReadNonEmptyValue(reader, "--tdd-check", "a value, e.g. --tdd-check feature.slice.json"); break;
                case "--test-results":
                    options.TestResultsPath = ReadNonEmptyValue(reader, "--test-results", "a value, e.g. --test-results TestResults/run.trx");
                    break;
                case "--render":
                    options.RenderMode = ParseRenderMode(reader.ReadValue("--render", "a value: mermaid, interactive, or svg"));
                    options.RenderModeSpecified = true;
                    break;
                case "--view":
                    options.ViewMode = ParseViewMode(reader.ReadValue("--view", "a value: overview or full"));
                    options.ViewModeSpecified = true;
                    break;
                case "--focus": options.FocusService = ReadNonEmptyValue(reader, "--focus", "a value, e.g. --focus Ordering.API"); break;
                case "--exclude-tests": options.ExcludeTests = true; break;
                case "--analysis":
                    options.AnalysisMode = ParseAnalysisMode(reader.ReadValue("--analysis", "a value: text or roslyn"));
                    options.AnalysisModeSpecified = true;
                    break;
                case "--generated-at": options.GeneratedAt = ReadGeneratedAt(reader); break;
                case "--markers":
                    options.MarkersSpecified = true;
                    AddMarkerNames(options.Markers, reader.ReadValue("--markers", "a value, e.g. --markers ICommand,IQuery"));
                    break;
                case "--handler-markers":
                    options.HandlerMarkersSpecified = true;
                    AddMarkerNames(options.HandlerMarkers,
                        reader.ReadValue("--handler-markers", "a value, e.g. --handler-markers ICommandHandler,IQueryHandler"));
                    break;
                case "--baseline": options.BaselinePath = reader.ReadValue("--baseline", "a value, e.g. --baseline cqrslens-baseline.json"); break;
                case "--write-baseline":
                    options.WriteBaselinePath = reader.ReadValue("--write-baseline", "a value, e.g. --write-baseline cqrslens-baseline.json");
                    break;
                case "--diff": options.DiffPath = reader.ReadValue("--diff", "a value, e.g. --diff base-architecture.json"); break;
                case "--legacy-diff-json": options.LegacyDiffJson = true; break;
                case "--diff-output": options.DiffOutputPath = reader.ReadValue("--diff-output", "a value, e.g. --diff-output cqrslens-diff.md"); break;
                case "--sarif": options.SarifPath = reader.ReadValue("--sarif", "a value, e.g. --sarif cqrslens.sarif"); break;
                case "--summary": options.SummaryPath = reader.ReadValue("--summary", "a value, e.g. --summary cqrslens-summary.md"); break;
                case "--export-svg": options.ExportSvgDirectory = ReadExportSvgDirectory(reader); break;
                case "--export-mermaid": options.ExportMermaidDirectory = ReadExportMermaidDirectory(reader); break;
                case "--cqrs-map-split":
                    options.CqrsMapSplit = ParseCqrsMapSplit(reader.ReadValue("--cqrs-map-split", "a value: count, feature or unsplit"));
                    options.CqrsMapSplitSpecified = true;
                    break;
                case "--overlays": options.OverlaysPath = reader.ReadValue("--overlays", "a JSON file, e.g. --overlays buffers.json"); break;
                case "--ci-root": options.CiRoot = reader.ReadValue("--ci-root", "a value, e.g. --ci-root $GITHUB_WORKSPACE"); break;
                case "--github-annotations": options.GitHubAnnotations = true; break;
                case "--strict": options.Strict = true; break;
                case "--watermark":
                    options.Watermark = ReadWatermark(reader);
                    options.WatermarkSpecified = true;
                    break;
                case "--banner": options.Banner = true; break;
                case "--no-banner": options.Banner = false; break;
                case "--color": options.Color = true; break;
                case "--no-color": options.Color = false; break;
                case "--ascii": options.Ascii = true; break;
                case "--unicode": options.Ascii = false; break;
                case "--mcp": options.Mcp = true; break;
                case "--serve": options.Serve = true; break;
                case "--allow-root": options.AllowedRoots.Add(ReadNonEmptyValue(reader, "--allow-root", "a value, e.g. --allow-root ../shared")); break;
                case "--allow-external-paths": options.AllowExternalPaths = true; break;
                case "--profile": options.Profile = true; break;
                case "--workspace": options.Workspace = true; break;
                default:
                    // Help and version are decided after parsing so that the
                    // display flags around them still apply; stray arguments
                    // after --help must not turn it into a usage error.
                    if (helpRequested || versionRequested) break;
                    var positional = ReadPath(reader.Current);
                    if (options.Path is null) options.Path = positional; else options.ExtraPaths.Add(positional);
                    break;
            }
        }
        if (helpRequested) return new CliCommand(CliCommandKind.Help, options);
        if (versionRequested) return new CliCommand(CliCommandKind.Version, options);
        if (options.Serve) {
            if (args.Length != 1) throw new CliParseException("error: --serve takes no other arguments; send each scan as a run request.");
            options.Path = Directory.GetCurrentDirectory();
            return new CliCommand(CliCommandKind.Run, options);
        }
        Validate(options);
        return new CliCommand(CliCommandKind.Run, options);
    }
    private static string ReadPath(string value) {
        if (value.StartsWith('-'))
            throw new CliParseException($"error: unknown option '{value}'", showUsage: true);
        return value;
    }
    private static string ReadSliceFilter(ArgumentReader reader) {
        var slice = reader.ReadValue("--slice", "a filter value, e.g. --slice Order").Trim();
        if (slice.Length == 0) throw new CliParseException("error: --slice filter cannot be empty.");
        return slice;
    }
    private static string ReadNonEmptyValue(ArgumentReader reader, string flag, string hint) {
        var value = reader.ReadValue(flag, hint).Trim();
        if (value.Length == 0)
            throw new CliParseException($"error: {flag} cannot be empty.");
        return value;
    }
    private static string ParseImpactKind(string value) {
        var normalized = value.Trim().ToLowerInvariant();
        if (!SupportedImpactKinds.Contains(normalized)) {
            throw new CliParseException(
                $"error: unknown --impact-kind value '{value}' - use project, entity, dbcontext, datastore, service, notification, handler, request, entrypoint, or event.");
        }
        return normalized;
    }
    private static string ReadExportSvgDirectory(ArgumentReader reader) {
        var directory = reader.ReadValue("--export-svg", "a directory, e.g. --export-svg diagrams").Trim();
        if (directory.Length == 0) throw new CliParseException("error: --export-svg directory cannot be empty.");
        return directory;
    }
    private static string ReadExportMermaidDirectory(ArgumentReader reader) {
        var directory = reader.ReadValue("--export-mermaid", "a directory, e.g. --export-mermaid diagrams").Trim();
        if (directory.Length == 0) throw new CliParseException("error: --export-mermaid directory cannot be empty.");
        return directory;
    }
    private static string ReadWatermark(ArgumentReader reader) {
        var watermark = reader.ReadValue("--watermark", "a value, e.g. --watermark \"ACME CORP\"");
        if (string.IsNullOrWhiteSpace(watermark)) throw new CliParseException("error: --watermark cannot be empty.");
        return watermark.Trim();
    }
    private static DateTimeOffset ReadGeneratedAt(ArgumentReader reader) {
        var raw = reader.ReadValue("--generated-at", "an ISO-8601 timestamp.");
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var generatedAt)) {
            throw new CliParseException($"error: invalid --generated-at timestamp '{raw}'.");
        }
        return generatedAt;
    }
    private static CqrsMapSplitMode ParseCqrsMapSplit(string value) => CqrsMapSplitValues.TryParse(value, out var mode) ? mode : throw new CliParseException(
                $"error: unknown --cqrs-map-split value '{value}' - use {CqrsMapSplitValues.Accepted}.");
    private static DiagramRenderMode ParseRenderMode(string value) => value.ToLowerInvariant() switch {
            "mermaid" => DiagramRenderMode.Mermaid, "interactive" => DiagramRenderMode.Interactive,
            "svg" => DiagramRenderMode.Svg, _ => throw new CliParseException($"error: unknown render mode '{value}' - use mermaid, interactive, or svg."),
        };
    private static ReportViewMode ParseViewMode(string value) => value.Trim().ToLowerInvariant() switch {
            "full" => ReportViewMode.Full, "overview" => ReportViewMode.Overview,
            _ => throw new CliParseException($"error: unknown view mode '{value}' - use overview or full."),
        };
    private static AnalysisMode ParseAnalysisMode(string value) => value.ToLowerInvariant() switch {
            "text" => AnalysisMode.Text, "roslyn" => AnalysisMode.Roslyn,
            _ => throw new CliParseException($"error: unknown analysis mode '{value}' - use text or roslyn."),
        };
    private static void AddMarkerNames(HashSet<string> target, string value) {
        foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            target.Add(CSharpScanner.SimpleName(name));
    }
    private static void Validate(CliOptions options) {
        if (options.Path is null && options.Mcp) options.Path = Directory.GetCurrentDirectory();
        if (options.Path is null) throw new CliParseException("error: pass a folder to scan (or a .sln/.slnx/.slnf solution or .csproj file).", showUsage: true);
        if (options.ExtraPaths.Count > 0) {
            if (options.Mcp) throw new CliParseException("error: --mcp takes at most one path.");
            if (!options.ExtraPaths.Prepend(options.Path).All(SolutionFileReader.IsSolutionFile))
                throw new CliParseException("error: pass exactly one folder or project to scan; several paths must all be .sln/.slnx/.slnf solutions.");
        }
        if (options.Format is not null && !SupportedFormats.Contains(options.Format))
            throw new CliParseException($"error: unknown format '{options.Format}' - use md, html, json or agent.");
        if (options.StreamsSlice && options.GitHubAnnotations)
            throw new CliParseException("error: --github-annotations requires -o when streaming a slice.");
        if (options.BaselinePath is not null && options.WriteBaselinePath is not null)
            throw new CliParseException("error: use either --baseline or --write-baseline, not both.");
        if (options.LegacyDiffJson && options.DiffOutputPath?.EndsWith(".json", StringComparison.OrdinalIgnoreCase) != true)
            throw new CliParseException("error: --legacy-diff-json requires --diff-output FILE.json.");
        if (options.DiffOutputPath is not null && options.DiffPath is null) throw new CliParseException("error: --diff-output requires --diff <path-or-json>.");
        if (options.ImpactKind is not null && options.ImpactTarget is null) throw new CliParseException("error: --impact-kind requires --impact <target>.");
        if (options.TestResultsPath is not null && options.TddCheckPath is null)
            throw new CliParseException("error: --test-results requires --tdd-check <file>.");
        if (options.HotspotsSince is not null && !options.Hotspots) throw new CliParseException("error: --since requires --hotspots.");
        var activeJsonModes = (options.ProposalPath is not null ? 1 : 0) + (options.SliceDesignPath is not null ? 1 : 0) + (options.DraftSliceRequest is not null ? 1 : 0) +
            (options.ImpactTarget is not null ? 1 : 0) + (options.TddCheckPath is not null ? 1 : 0) + (options.Hotspots ? 1 : 0) + (options.Workspace ? 1 : 0);
        if (activeJsonModes > 1)
            throw new CliParseException("error: use only one of --proposal, --slice-design, --draft-slice, --impact, --tdd-check, --hotspots, or --workspace.");
        if (options.ProposalPath is not null) ValidateModelingCommand(options, "--proposal", allowStrict: true);
        if (options.SliceDesignPath is not null) ValidateModelingCommand(options, "--slice-design", allowStrict: true);
        if (options.DraftSliceRequest is not null && (options.Format is not (null or "json") ||
            options.RenderModeSpecified || HasScanOnlyOptions(options) || options.Strict))
            throw new CliParseException("error: --draft-slice supports JSON and optional -o, without scan, CI, or MCP options.");
        if (options.ImpactTarget is not null) ValidateModelingCommand(options, "--impact", allowStrict: false);
        if (options.TddCheckPath is not null) ValidateModelingCommand(options, "--tdd-check", allowStrict: true);
        if (options.Hotspots) {
            ValidateModelingCommand(options, "--hotspots", allowStrict: false);
            if (options.Format is not null && options.Format is not ("json" or "md"))
                throw new CliParseException("error: --hotspots supports --format json or md.");
        }
        if (options.Workspace) {
            ValidateModelingCommand(options, "--workspace", allowStrict: false);
            if (options.Format is not null && options.Format is not ("json" or "md"))
                throw new CliParseException("error: --workspace supports --format json or md.");
        }
    }
    private static void ValidateModelingCommand(CliOptions options, string flag, bool allowStrict) {
        if (!allowStrict && options.Strict)
            throw new CliParseException($"error: {flag} cannot be combined with --strict.");
        if (string.Equals(options.Format, "agent", StringComparison.Ordinal))
            throw new CliParseException($"error: {flag} supports --format json, md, or html (not agent).");
        if (HasScanOnlyOptions(options))
            throw new CliParseException($"error: {flag} cannot be combined with full-scan report, CI diff/baseline, or MCP options.");
    }
    private static bool HasScanOnlyOptions(CliOptions options) => options.Mcp || options.SliceFilter is not null ||
           options.ViewModeSpecified || options.FocusService is not null || options.ExcludeTests ||
           options.CqrsMapSplitSpecified || options.DiffPath is not null || options.BaselinePath is not null || options.WriteBaselinePath is not null ||
           options.SarifPath is not null || options.SummaryPath is not null || options.GitHubAnnotations ||
           options.CiRoot is not null || options.ExportSvgDirectory is not null || options.ExportMermaidDirectory is not null ||
           options.Profile || options.WatermarkSpecified || options.GeneratedAt is not null;

    internal sealed class ArgumentReader {
        private readonly string[] _args;
        private int _index = -1;
        public ArgumentReader(string[] args) => _args = args;
        public bool MoveNext() => ++_index < _args.Length;
        public string Current => _args[_index];
        public string ReadValue(string option, string expected) {
            if (_index + 1 >= _args.Length || _args[_index + 1].StartsWith("--", StringComparison.Ordinal)
                || _args[_index + 1] is "-o" or "-h")
                throw new CliParseException($"error: {option} needs {expected}");
            return _args[++_index];
        }
    }

    internal sealed class CliParseException : Exception {
        public CliParseException(string message, bool showUsage = false) : base(message) { ShowUsage = showUsage; }
        public bool ShowUsage { get; }
    }

    internal static class UsageWriter {
        private const int FlagWidth = 24; private const int Indent = 2;
        public static void Write(TextWriter writer, CliOptions? options = null) {
            var useColor = ConsoleArtwork.ShouldUseColor(writer, options?.Color);
            var palette = ConsolePalette.Resolve();
            var glyphs = ConsoleGlyphs.Resolve(options?.Ascii);
            var width = ConsoleWidth.Resolve();
            if (ConsoleArtwork.ShouldShowBanner(writer, options?.Banner, false))
                writer.WriteLine(ConsoleArtwork.RenderLogoBanner(ToolInfo.Version, useColor, options?.Ascii));
            WriteLine(writer, $"NOCTUA {ToolInfo.Version} - architectural intelligence for any .NET codebase.", useColor, palette.Ink, bold: true);
            writer.WriteLine();
            WriteLine(writer, "Usage: cqrslens <path> [options]", useColor, palette.Ink, bold: false);
            WriteLine(writer, "       <path> is a folder, a .sln/.slnx/.slnf solution (scans the projects it lists), or a .csproj.", useColor, palette.Ink, bold: false);
            WriteLine(writer, "       Several solution paths (a.sln b.slnx ...) scan those solutions together as one workspace.", useColor, palette.Ink, bold: false);
            writer.WriteLine();
            foreach (var (heading, entries) in Sections()) {
                WriteLine(writer, heading, useColor, palette.Accent, bold: true);
                foreach (var (flag, description) in entries) WriteEntry(writer, flag, description, width, useColor, palette);
                writer.WriteLine();
            }
            WriteLine(writer, "Exit codes", useColor, palette.Accent, bold: true);
            foreach (var line in new[] {
                         $"0 ok  {glyphs.Separator}  1 usage error  {glyphs.Separator}  2 path not found",
                         $"3 no projects found  {glyphs.Separator}  4 strict check failure  {glyphs.Separator}  5 unexpected failure",
                     }) { writer.Write(new string(' ', Indent)); WriteLine(writer, line, useColor, palette.InkMuted, bold: false); }
        }
        private static (string Heading, (string Flag, string Description)[] Entries)[] Sections() => new[] {
                ("Report", new[] {
                    ("-o, --output FILE", "Report path. Default: ARCHITECTURE.md (.html or .json) in the current directory."),
                    ("--format FORMAT", "md (default), html, json, or agent. A matching -o extension implies the format."),
                    ("--render MODE", "HTML diagrams: mermaid (default), interactive (offline interactive SVG), or svg (zero-JS inline SVG)."),
                    ("--view MODE", "full (default) or overview (detected architecture styles, C4 landscape, service capabilities, entrypoints, and flows)."),
                    ("--focus NAME", "Focus reports and system/project graphs on one project or service and its neighbors."),
                    ("--exclude-tests", "Exclude test projects from system overview and architecture graphs."),
                    ("--export-svg DIR", "Also write every diagram as a standalone .svg file into DIR (created when missing)."),
                    ("--export-mermaid DIR", "Also write every diagram as a standalone .mmd file into DIR (created when missing)."),
                    ("--summary FILE", "Also write a compact Markdown job summary."),
                    ("--generated-at ISO8601", "Fixed timestamp for reproducible reports; timing is reported as 0 ms."),
                }), ("Analysis", new[] {
                    ("--analysis MODE", "text (default) or roslyn (opt-in)."),
                    ("--slice FILTER", "Trace CQRS vertical slices or direct operations (Minimal API/MVC, gRPC, workers, consumers, services) " +
                        "matching FILTER. Streams to stdout when -o is omitted."), ("--proposal FILE",
                        "Evaluate proposed projects and references from FILE against the scan (--format json|md|html, -o, --render, --strict)."),
                    ("--slice-design PATH", "Compare a saved *.slice.json file or directory against the scan across Command, Query, Request, " +
                        "Endpoint, Grpc, Worker, Consumer, or Service kinds (--format json|md|html, -o, --render, --strict)."), ("--draft-slice REQUEST",
                        "Draft a schema-valid v1 slice design JSON from scanned facts for REQUEST (CQRS request, direct endpoint, " +
                        "gRPC method, worker, consumer, or service). Writes draft JSON to stdout or a ready-to-verify design with -o."), ("--impact TARGET",
                        "Trace bidirectional dependency, slice, entrypoint, cross-service flow, and test-coverage impact for " +
                        "TARGET (--format json|md|html, -o, --render)."), ("--impact-kind KIND",
                        "Optional target kind for --impact: project, entity, dbcontext, datastore, service, notification, handler, request, entrypoint, or event."),
                    ("--hotspots", "Rank slices by git churn x handler size (--since WHEN, --format json|md, -o). Works without git: ranks by size."),
                    ("--since WHEN", "History window for --hotspots, as git understands it (default: 12 months ago)."),
                    ("--workspace", "Print only the workspace topology: solution roles, deployable units, evidence links, systems (--format json|md, -o)."),
                    ("--tdd-check FILE|DIR", "Evaluate the closed-loop TDD phase for a *.slice.json file or directory across CQRS or universal kinds " +
                        "(Endpoint, Grpc, Worker, Consumer, Service; --format json|md|html, -o, --render, --strict)."), ("--test-results FILE",
                        "Optional Visual Studio .trx runtime test results file passed to --tdd-check."), ("--markers LIST",
                        "Extra CQRS request roots, e.g. ICommand,IQuery,IMessage. Optional: Layered/N-Tier, MVC, Minimal APIs, " +
                        "gRPC, Blazor/Razor, Workers, Event-Driven, and MediatR/Wolverine codebases work automatically."), ("--handler-markers LIST",
                        "Extra CQRS handler roots for external wrappers, e.g. ICommandHandler,IQueryHandler."), ("--cqrs-map-split MODE",
                        "count (default), feature, or unsplit. Overrides the cqrsMapSplit config key."), ("--config FILE",
                        "Config file. Default: <path>/.cqrslens.json when present. Holds analysis, render, " + "watermark, markers, layers, and rules."),
                    ("--overlays FILE", "JSON object of path -> text: unsaved editor buffers scanned instead of those .cs files on disk."),
                }), ("Checks and CI", new[] {
                    ("--strict", "Exit 4 when architecture checks report an error and the scan is complete."),
                    ("--baseline FILE", "Compare checks with a baseline; --strict then fails only on new errors."),
                    ("--write-baseline FILE", "Record current checks as the baseline, then continue."),
                    ("--sarif FILE", "Also write SARIF 2.1.0 for code scanning."),
                    ("--diff PATH_OR_JSON", "Compare against base JSON, a matching checkout folder, or the same solution/project file."),
                    ("--legacy-diff-json", "Use schema 1 JSON without endpoint changes. Requires --diff-output FILE.json."),
                    ("--diff-output FILE", "Write the architecture diff report (.md for PR comments, or .json)."),
                    ("--github-annotations", "Emit file/line GitHub Actions annotations."),
                    ("--ci-root DIR", "Repository root used to rebase annotation and SARIF paths."),
                }), ("Console", new[] {
                    ("--banner / --no-banner", "Force or suppress the logo banner and summary card."),
                    ("--color / --no-color", "Force or disable ANSI TrueColor output (also respects NO_COLOR)."),
                    ("--ascii / --unicode", "Use single-width ASCII chrome. For CJK terminals, which draw box-drawing and " +
                        "block characters two cells wide. Also honours CQRSLENS_ASCII."), ("--watermark TEXT",
                        "Custom watermark rendered as block art in the console and as a stamp in reports."), ("--profile",
                        "Print per-stage timing and allocation totals to stderr."),
                }), ("Other", new[] {
                    ("--mcp", "Start the built-in Model Context Protocol server over JSON-RPC 2.0 stdio."),
                    ("--allow-root DIR", "Allow an extra root directory for --mcp tool path arguments (repeatable)."),
                    ("--allow-external-paths", "Allow --mcp tool path arguments outside the workspace and configured roots."),
                    ("--serve", "Long-lived mode for editors: runs CLI invocations sent as JSON-RPC over stdio, reusing the scan cache between them."),
                    ("-h, --help", "Show this help."), ("--version", "Print the tool version and exit."),
                }),
            };
        private static void WriteEntry(TextWriter writer, string flag, string description, int width, bool useColor, ConsolePalette palette) {
            var descriptionColumn = Indent + FlagWidth + 2;
            var available = Math.Max(24, width - descriptionColumn);
            var lines = Wrap(description, available);
            var head = new string(' ', Indent) + flag.PadRight(FlagWidth) + "  ";
            Write(writer, head, useColor, palette.Ink, bold: true);
            WriteLine(writer, lines[0], useColor, palette.InkMuted, bold: false);
            for (var i = 1; i < lines.Count; i++) {
                writer.Write(new string(' ', descriptionColumn));
                WriteLine(writer, lines[i], useColor, palette.InkMuted, bold: false);
            }
        }
        private static List<string> Wrap(string text, int width) {
            var lines = new List<string>();
            var current = new StringBuilder();
            foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                if (current.Length == 0) { current.Append(word); continue; }
                if (current.Length + 1 + word.Length <= width) { current.Append(' ').Append(word); continue; }
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word);
            }
            if (current.Length > 0) lines.Add(current.ToString());
            if (lines.Count == 0) lines.Add(string.Empty);
            return lines;
        }
        private static void WriteLine(TextWriter writer, string text, bool useColor, (byte R, byte G, byte B) color, bool bold) {
            writer.Write(useColor ? AnsiColor.Colorize(text, color, bold) : text);
            writer.WriteLine();
        }
        private static void Write(TextWriter writer, string text, bool useColor,
            (byte R, byte G, byte B) color, bool bold) => writer.Write(useColor ? AnsiColor.Colorize(text, color, bold) : text);
    }
}
