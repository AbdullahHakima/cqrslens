using System.Text.Json.Nodes;
using System.Xml;
using static CqrsLens.CliRunner;
using static CqrsLens.McpServer;

namespace CqrsLens;

/// <summary>Validates one tools/call request, runs the scan and formats the tool result.</summary>
internal static class McpToolInvoker {
    public static string Call(JsonNode? idNode, JsonObject? parameters, CliOptions defaultOptions, McpScanCache cache) {
        var toolName = McpResponses.ReadString(parameters?["name"]);
        if (string.IsNullOrEmpty(toolName)) return McpResponses.BuildError(idNode, -32602, "Invalid params: missing tool name");
        if (!McpToolCatalog.KnownTools.Contains(toolName))
            return McpResponses.BuildError(idNode, -32602, $"Unknown tool: {toolName}");
        var input = parameters?["arguments"];
        if (input is not null and not JsonObject) return McpResponses.BuildError(idNode, -32602, "Invalid params: 'arguments' must be an object");
        var rawArguments = input as JsonObject ?? new JsonObject();
        if (!McpToolArguments.TryRead(rawArguments, out var arguments, out var error)) return McpResponses.BuildError(idNode, -32602, error!);
        var validationError = Validate(toolName, arguments);
        if (validationError is not null) return McpResponses.BuildToolResult(idNode, validationError, isError: true);
        if (toolName == "get_system_overview") return McpSystemOverviewTool.Execute(idNode, arguments, defaultOptions, cache);
        Func<AnalysisResult, string>? modelingTool = null;
        (SliceDesign Design, string? TestResultsPath)? tddSetup = null;
        try {
            switch (toolName) {
                case McpModelingTools.EvaluateArchitectureProposal: modelingTool = McpModelingTools.PrepareProposal(idNode, rawArguments); break;
                case McpModelingTools.PlanSliceTests: modelingTool = McpModelingTools.PrepareTestPlan(idNode, rawArguments, arguments.Request); break;
                case McpModelingTools.VerifySliceDesign: modelingTool = McpModelingTools.PrepareSliceDesign(idNode, rawArguments); break;
                case McpModelingTools.DraftSliceDesign: modelingTool = McpModelingTools.PrepareDraftSlice(idNode, rawArguments); break;
                case McpModelingTools.AnalyzeChangeImpact: modelingTool = McpModelingTools.PrepareChangeImpact(idNode, rawArguments, arguments); break;
                case McpModelingTools.VerifyTddCycle: tddSetup = McpModelingTools.PrepareVerifyTddCycle(rawArguments); break;
            }
        } catch (ArgumentException ex) {
            return McpResponses.BuildToolResult(idNode, $"error: {ex.Message}", isError: true);
        }
        var workspaceRoot = defaultOptions.Path ?? Directory.GetCurrentDirectory();
        if (!McpPathGuard.TryValidateScanTarget(arguments.Path, workspaceRoot, defaultOptions.AllowedRoots,
                defaultOptions.AllowExternalPaths, out var scanTarget, out var pathError)) {
            return McpResponses.BuildToolResult(idNode, $"error: {pathError}", isError: true);
        }
        var targetPath = scanTarget.Root;
        string? validatedBasePath = null;
        if (toolName == "diff_architecture") {
            if (!McpPathGuard.TryValidatePath(arguments.Base!, workspaceRoot, defaultOptions.AllowedRoots,
                    defaultOptions.AllowExternalPaths, out validatedBasePath, out var baseError)) {
                return McpResponses.BuildToolResult(idNode, $"error: {baseError}", isError: true);
            }
        }
        if (tddSetup is { } tdd) {
            TrxTestSummary? runtimeResults = null;
            if (tdd.TestResultsPath is { } rawTrxPath) {
                if (!McpPathGuard.TryValidatePath(rawTrxPath, workspaceRoot, defaultOptions.AllowedRoots,
                        defaultOptions.AllowExternalPaths, out var fullTrxPath, out var trxError)) {
                    return McpResponses.BuildToolResult(idNode, $"error: {trxError}", isError: true);
                }
                try {
                    if (!File.Exists(fullTrxPath))
                        return McpResponses.BuildToolResult(idNode, $"error: test results file not found: {rawTrxPath}", isError: true);
                    runtimeResults = TrxTestResultsParser.ParseFile(fullTrxPath);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or ArgumentException) {
                    return McpResponses.BuildToolResult(idNode, $"error: invalid testResultsPath '{rawTrxPath}': {ex.Message}", isError: true);
                }
            }
            modelingTool = result => McpResponses.BuildStructuredToolResult(idNode, TddCycleEvaluator.Evaluate(result, tdd.Design, runtimeResults));
        }
        AnalysisResult result;
        try {
            result = McpScanProvider.GetOrRun(scanTarget, arguments.Analysis, defaultOptions,
                cache, refresh: toolName is McpModelingTools.VerifySliceDesign or McpModelingTools.VerifyTddCycle);
        } catch (Exception ex) {
            return McpResponses.BuildToolResult(idNode, $"error: {ex.Message}", isError: true);
        }
        if (toolName == "diff_architecture" && scanTarget.ProjectScope is not null && Directory.Exists(validatedBasePath))
            // A scoped head against an unscoped base folder would report every out-of-scope project as removed.
            return McpResponses.BuildToolResult(idNode, "error: diff_architecture compares folders; pass a folder path (or a JSON snapshot as base) instead of a solution or project file.", isError: true);
        if (toolName == "diff_architecture") return RunDiffTool(idNode, arguments, validatedBasePath!, targetPath, result, defaultOptions);
        if (modelingTool is not null) return modelingTool(result);
        return toolName switch {
            "get_architecture_dna" => McpResponses.BuildToolResult(idNode,
                AgentReportGenerator.GenerateDnaAndIndex(result, arguments.IncludeIndex), isError: false),
            "trace_slice" => TraceSlice(idNode, result, arguments), "get_data_model" => DataModel(idNode, result, arguments),
            "get_workspace_topology" => IsJsonFormat(arguments.Format)
                ? McpResponses.BuildStructuredToolResult(idNode, JsonNode.Parse(JsonReportGenerator.GenerateWorkspace(result))!.AsObject())
                : McpResponses.BuildToolResult(idNode, WorkspaceTopologyRenderer.GenerateMarkdown(result), isError: false), "trace_entity_impact" => McpResponses.BuildToolResult(
                idNode, AgentReportGenerator.GenerateEntityImpact(result, arguments.Entity!,
                    string.Equals(arguments.Match, "contains", StringComparison.OrdinalIgnoreCase), arguments.Limit),
                isError: false), "check_architecture" => McpResponses.BuildToolResult(idNode, IsGrouped(arguments.GroupBy)
                    ? AgentReportGenerator.GenerateChecksGrouped(result, new CheckFilter(arguments.Rules ?? Array.Empty<string>(),
                            arguments.Severity, arguments.CheckTarget, arguments.Limit), arguments.GroupBy!)
                    : AgentReportGenerator.GenerateChecksSummary(result, new CheckFilter(arguments.Rules ?? Array.Empty<string>(),
                            arguments.Severity, arguments.CheckTarget, arguments.Limit)), isError: false),
            "trace_request_impact" => McpResponses.BuildToolResult(idNode, AgentReportGenerator.GenerateRequestImpact(result,
                    arguments.Request!, string.Equals(arguments.Match, "contains", StringComparison.OrdinalIgnoreCase), arguments.Limit), isError: false),
            "verify_claim" => McpResponses.BuildToolResult(idNode,
                AgentReportGenerator.VerifyClaim(result, arguments.Subject, arguments.Relation, arguments.ClaimObject), isError: false),
            _ => McpResponses.BuildError(idNode, -32602, $"Unknown tool: {toolName}"),
        };
    }
    private static string DataModel(JsonNode? idNode, AnalysisResult result, McpToolArguments arguments) {
        var contains = string.Equals(arguments.Match, "contains", StringComparison.OrdinalIgnoreCase);
        return IsJsonFormat(arguments.Format)
            ? McpResponses.BuildStructuredToolResult(idNode, AgentDataModelGenerator.GenerateJson(result, arguments.DbContext, arguments.Entity, contains, arguments.Limit))
            : McpResponses.BuildToolResult(idNode, AgentDataModelGenerator.GenerateText(result, arguments.DbContext, arguments.Entity, contains, arguments.Limit), isError: false);
    }
    private static string TraceSlice(JsonNode? idNode, AnalysisResult result, McpToolArguments arguments) {
        if (IsJsonFormat(arguments.Format)) {
            var sliceJson = AgentReportGenerator.GenerateSliceData(result, arguments.Query, arguments.Limit);
            return McpResponses.BuildStructuredToolResult(idNode, JsonNode.Parse(sliceJson)!.AsObject());
        }
        return McpResponses.BuildToolResult(idNode, AgentReportGenerator.Generate(result, arguments.Query, arguments.Limit), isError: false);
    }

    /// <summary>
    /// Runs the <c>diff_architecture</c> tool: load the base operand with the CLI's own snapshot
    /// loader, diff it against the head scan with the CLI's own calculator, then render the answer.
    /// A base that cannot be read or parsed is a clean tool error, never a partial delta.
    /// </summary>
    private static string RunDiffTool(JsonNode? idNode, McpToolArguments arguments, string validatedBasePath,
        string headPath, AnalysisResult head, CliOptions defaultOptions) {
        var baseDisplay = arguments.Base!;
        JsonReportDocument baseline;
        try {
            var (mode, options) = McpScanProvider.ResolveScanInputs(Path.GetFullPath(headPath), arguments.Analysis, defaultOptions);
            baseline = ArchitectureDiffer.LoadSnapshot(validatedBasePath, mode, options);
        } catch (Exception ex) when (ex is DiffException or IOException or UnauthorizedAccessException or InvalidDataException) {
            return McpResponses.BuildToolResult(idNode, $"error: {ex.Message}", isError: true);
        }
        var diff = ArchitectureDiffer.Compare(baseline, JsonReportGenerator.CreateDocument(head));
        var text = McpDiffAnswerGenerator.Generate(diff, baseDisplay, headPath, Directory.Exists(validatedBasePath), arguments.Limit);
        return McpResponses.BuildToolResult(idNode, text, isError: false);
    }
    private static string? Validate(string toolName, McpToolArguments arguments) {
        if (toolName == "trace_slice" && string.IsNullOrWhiteSpace(arguments.Query)) return "error: 'query' argument is required for trace_slice.";
        if (toolName == "trace_entity_impact" && string.IsNullOrWhiteSpace(arguments.Entity))
            return "error: 'entity' argument is required for trace_entity_impact.";
        if (toolName == "trace_request_impact" && string.IsNullOrWhiteSpace(arguments.Request))
            return "error: 'request' argument is required for trace_request_impact.";
        if (toolName == "diff_architecture" && string.IsNullOrWhiteSpace(arguments.Base)) return "error: 'base' argument is required for diff_architecture.";
        if (toolName == "verify_claim" && string.IsNullOrWhiteSpace(arguments.Subject)) return "error: 'subject' argument is required for verify_claim.";
        if (toolName == "verify_claim" && string.IsNullOrWhiteSpace(arguments.Relation)) return "error: 'relation' argument is required for verify_claim.";
        if (!string.IsNullOrWhiteSpace(arguments.Analysis) && !string.Equals(arguments.Analysis, "text", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(arguments.Analysis, "roslyn", StringComparison.OrdinalIgnoreCase)) { return "error: 'analysis' must be 'text' or 'roslyn'."; }
        var maxLimit = toolName switch {
            "check_architecture" => AgentReportGenerator.MaxCheckLimit, "diff_architecture" => AgentReportGenerator.MaxDiffLimit,
            "trace_entity_impact" => 50, "trace_request_impact" => 50, "get_data_model" => AgentDataModelGenerator.MaxContextLimit, _ => 25,
        };
        if (arguments.RequestedLimit is { } limit && (limit < 1 || limit > maxLimit))
            return $"error: 'limit' must be between 1 and {maxLimit} (omit it for the default).";
        if (!string.IsNullOrWhiteSpace(arguments.Match) && !string.Equals(arguments.Match, "exact", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(arguments.Match, "contains", StringComparison.OrdinalIgnoreCase)) { return "error: 'match' must be 'exact' or 'contains'."; }
        if (toolName is "trace_slice" or "get_data_model" or "get_workspace_topology" && !string.IsNullOrWhiteSpace(arguments.Format) &&
            !string.Equals(arguments.Format, "text", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(arguments.Format, "json", StringComparison.OrdinalIgnoreCase)) { return "error: 'format' must be 'text' or 'json'."; }
        if (toolName == "check_architecture" && arguments.Rules is { Count: > 0 }) {
            var unknown = arguments.Rules.Where(r => !AgentReportGenerator.AllCheckRules.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0) {
                return $"error: unknown rule code(s): {string.Join(", ", unknown)}. " + $"Known codes: {string.Join(", ", AgentReportGenerator.AllCheckRules)}.";
            }
        }
        if (toolName == "check_architecture" && !string.IsNullOrWhiteSpace(arguments.Severity) &&
            !string.Equals(arguments.Severity, "error", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(arguments.Severity, "warning", StringComparison.OrdinalIgnoreCase)) { return "error: 'severity' must be 'error' or 'warning'."; }
        if (toolName == "check_architecture" && !string.IsNullOrWhiteSpace(arguments.GroupBy) && !IsGrouped(arguments.GroupBy)) {
            return "error: 'groupBy' must be 'project' (omit it for the flat finding list).";
        }
        return null;
    }
    private static bool IsJsonFormat(string? format) => string.Equals(format, "json", StringComparison.OrdinalIgnoreCase);
    private static bool IsGrouped(string? groupBy) => string.Equals(groupBy, "project", StringComparison.OrdinalIgnoreCase);

    internal static class McpModelingTools {
        public const string EvaluateArchitectureProposal = "evaluate_architecture_proposal"; public const string PlanSliceTests = "plan_slice_tests";
        public const string VerifySliceDesign = "verify_slice_design"; public const string DraftSliceDesign = "draft_slice_design";
        public const string AnalyzeChangeImpact = "analyze_change_impact"; public const string VerifyTddCycle = "verify_tdd_cycle";
        private static readonly HashSet<string> ValidImpactKinds = new(StringComparer.OrdinalIgnoreCase) {
            "project", "entity", "dbcontext", "datastore", "service", "notification", "handler", "request", "entrypoint", "event",
        };
        public static JsonObject ArchitectureProposalSchema() => new() {
            ["type"] = "object", ["additionalProperties"] = false, ["properties"] = new JsonObject
            {
                ["projects"] = ArrayOfObjects(new JsonObject
                {
                    ["name"] = StringProperty("Name of a proposed project."),
                    ["layer"] = StringProperty("Layer of the proposed project, such as Application or Domain."),
                }, new JsonArray("name", "layer"), allowExtraProperties: false), ["references"] = ArrayOfObjects(new JsonObject {
                    ["from"] = StringProperty("Name of the project declaring the reference, or the root-relative .csproj path for an existing project."),
                    ["to"] = StringProperty("Name of the project being referenced, or the root-relative .csproj path for an existing project."),
                    ["operation"] = new JsonObject
                    {
                        ["type"] = "string", ["enum"] = new JsonArray("add", "remove"), ["default"] = "add",
                    },
                }, new JsonArray("from", "to"), allowExtraProperties: false), ["path"] = McpToolCatalog.PathProperty(),
                ["analysis"] = McpToolCatalog.AnalysisProperty(),
            }, ["anyOf"] = new JsonArray(NonEmptyArray("projects"), NonEmptyArray("references")),
        };
        public static JsonObject SliceTestPlanSchema() {
            var scenarios = ArrayOfObjects(new JsonObject {
                ["name"] = StringProperty("A distinct name for the business scenario."),
                ["given"] = StringProperty("The starting state and relevant conditions."), ["when"] = StringProperty("The action that invokes the slice."),
                ["then"] = StringProperty("The observable result or invariant the test must assert."),
            }, new JsonArray("name", "given", "when", "then"));
            scenarios["minItems"] = 1;
            scenarios["maxItems"] = AgentSliceTestPlanGenerator.MaxScenarios;
            return new JsonObject {
                ["type"] = "object", ["properties"] = new JsonObject
                {
                    ["request"] = StringProperty("An exact existing or proposed target name: CQRS request, Minimal API/MVC endpoint (e.g. 'CatalogApi.CreateItem'), gRPC method (e.g. 'BasketService.UpdateBasket'), worker, consumer, or service."),
                    ["scenarios"] = scenarios, ["path"] = McpToolCatalog.PathProperty(), ["analysis"] = McpToolCatalog.AnalysisProperty(),
                }, ["required"] = new JsonArray("request", "scenarios"),
            };
        }
        public static JsonObject DraftSliceSchema() => new() {
            ["type"] = "object", ["additionalProperties"] = false, ["properties"] = new JsonObject
            {
                ["request"] = StringProperty("Target name or full type name to draft a slice design for (CQRS request, Minimal API/MVC endpoint, gRPC method, worker, consumer, or service)."),
                ["path"] = McpToolCatalog.PathProperty(), ["analysis"] = McpToolCatalog.AnalysisProperty(),
            }, ["required"] = new JsonArray("request"),
        };
        public static JsonObject ChangeImpactSchema() => new() {
            ["type"] = "object", ["additionalProperties"] = false, ["properties"] = new JsonObject
            {
                ["target"] = StringProperty("Target symbol, entrypoint, event, or project name to trace bidirectional dependency, slice, flow, and test impact for."),
                ["targetKind"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray("project", "entity", "dbcontext", "datastore", "service", "notification", "handler", "request", "entrypoint", "event"),
                    ["description"] = "Optional target kind used to disambiguate targets with the same name.",
                }, ["maxDepth"] = new JsonObject {
                    ["type"] = "integer", ["minimum"] = 1,
                    ["maximum"] = 10, ["description"] = "Maximum upstream and downstream traversal depth (1-10, default 5).",
                }, ["path"] = McpToolCatalog.PathProperty(), ["analysis"] = McpToolCatalog.AnalysisProperty(),
            }, ["required"] = new JsonArray("target"),
        };
        public static JsonObject SliceDesignSchema() => BuildDesignToolSchema();
        public static JsonObject VerifyTddCycleSchema() => BuildDesignToolSchema(new KeyValuePair<string, JsonNode>(
                "testResultsPath", StringProperty("Optional path to a Visual Studio .trx test results file inside allowed workspace roots.")));
        public static Func<AnalysisResult, string> PrepareProposal(JsonNode? id, JsonObject input) {
            ModelJson.ValidateKeys(input, "architecture proposal arguments", "projects", "references", "path", "analysis");
            var proposal = ArchitectureProposalInput.Read(input);
            return result => McpResponses.BuildStructuredToolResult(id, ArchitectureProposalEvaluator.Evaluate(result, proposal.Projects, proposal.References));
        }
        public static Func<AnalysisResult, string> PrepareSliceDesign(JsonNode? id, JsonObject input) {
            ModelJson.ValidateKeys(input, "slice design arguments", "design", "path", "analysis");
            if (input["design"] is not JsonObject document) throw new ArgumentException("'design' must be the saved slice design JSON object.");
            var design = SliceDesignInput.Read(document);
            return result => McpResponses.BuildStructuredToolResult(id, SliceDesignEvaluator.Evaluate(result, design));
        }
        public static Func<AnalysisResult, string> PrepareDraftSlice(JsonNode? id, JsonObject input) {
            ModelJson.ValidateKeys(input, "draft slice design arguments", "request", "path", "analysis");
            var request = McpResponses.ReadString(input["request"]);
            if (string.IsNullOrWhiteSpace(request)) throw new ArgumentException("'request' is required for draft_slice_design.");
            return result => McpResponses.BuildStructuredToolResult(id, SliceDesignDrafter.Draft(result, request));
        }
        public static Func<AnalysisResult, string> PrepareChangeImpact(JsonNode? id, JsonObject input, McpToolArguments arguments) {
            ModelJson.ValidateKeys(input, "change impact arguments", "target", "targetKind", "maxDepth", "path", "analysis");
            if (string.IsNullOrWhiteSpace(arguments.CheckTarget)) throw new ArgumentException("'target' is required for analyze_change_impact.");
            string? targetKind = null;
            if (input.TryGetPropertyValue("targetKind", out var kindNode) && kindNode is not null) {
                var rawKind = McpResponses.ReadString(kindNode);
                if (string.IsNullOrWhiteSpace(rawKind)) throw new ArgumentException("'targetKind' must be a non-empty string when supplied.");
                var trimmed = rawKind.Trim();
                if (!ValidImpactKinds.Contains(trimmed)) {
                    throw new ArgumentException(
                        $"Unsupported targetKind '{rawKind}'. Expected one of: project, entity, dbcontext, datastore, service, notification, handler, request, entrypoint, event.");
                }
                targetKind = trimmed;
            }
            if (arguments.MaxDepth is < 1 or > 10) throw new ArgumentException("'maxDepth' must be between 1 and 10 (omit it for the default).");
            var maxDepth = arguments.MaxDepth ?? 5;
            return result => McpResponses.BuildStructuredToolResult(id, ChangeImpactAnalyzer.Analyze(result, arguments.CheckTarget!, targetKind, maxDepth));
        }
        public static (SliceDesign Design, string? TestResultsPath) PrepareVerifyTddCycle(JsonObject input) {
            ModelJson.ValidateKeys(input, "TDD cycle verification arguments", "design", "testResultsPath", "path", "analysis");
            if (input["design"] is not JsonObject document) throw new ArgumentException("'design' must be the saved slice design JSON object.");
            var design = SliceDesignInput.Read(document);
            string? testResultsPath = null;
            if (input.TryGetPropertyValue("testResultsPath", out var trxNode) && trxNode is not null) {
                testResultsPath = McpResponses.ReadString(trxNode);
                if (string.IsNullOrWhiteSpace(testResultsPath)) throw new ArgumentException("'testResultsPath' must be a non-empty string when supplied.");
            }
            return (design, testResultsPath);
        }
        public static Func<AnalysisResult, string> PrepareTestPlan(JsonNode? id, JsonObject input, string? request) {
            if (string.IsNullOrWhiteSpace(request)) throw new ArgumentException("'request' is required for plan_slice_tests.");
            const int maxScenarios = AgentSliceTestPlanGenerator.MaxScenarios;
            if (input["scenarios"] is not JsonArray scenarios || scenarios.Count is 0 or > maxScenarios)
                throw new ArgumentException($"'scenarios' must contain between 1 and {maxScenarios} Given/When/Then scenarios.");
            var entries = new List<SliceTestScenario>(scenarios.Count);
            for (var index = 0; index < scenarios.Count; index++) {
                if (scenarios[index] is not JsonObject scenario)
                    throw new ArgumentException($"scenarios[{index}] must be an object.");
                entries.Add(new SliceTestScenario(ReadScenarioField(scenario, index, "name"),
                    ReadScenarioField(scenario, index, "given"), ReadScenarioField(scenario, index, "when"), ReadScenarioField(scenario, index, "then")));
            }
            return result => McpResponses.BuildStructuredToolResult(id, AgentSliceTestPlanGenerator.Generate(result, request, entries));
        }
        private static JsonObject BuildDesignToolSchema(params KeyValuePair<string, JsonNode>[] extraProperties) {
            var designSchema = SliceDesignInput.Schema();
            var dialect = designSchema["$schema"];
            designSchema.Remove("$schema");
            designSchema.Remove("$id");
            var definitions = designSchema["$defs"];
            designSchema.Remove("$defs");
            var properties = new JsonObject { ["design"] = designSchema, };
            foreach (var (key, value) in extraProperties) properties[key] = value;
            properties["path"] = McpToolCatalog.PathProperty();
            properties["analysis"] = McpToolCatalog.AnalysisProperty();
            var toolSchema = new JsonObject {
                ["type"] = "object", ["additionalProperties"] = false, ["properties"] = properties, ["required"] = new JsonArray("design"),
            };
            if (dialect is not null) toolSchema["$schema"] = dialect;
            // References within the embedded design schema start at the tool schema root.
            if (definitions is not null) toolSchema["$defs"] = definitions;
            return toolSchema;
        }
        private static string ReadScenarioField(JsonObject scenario, int index, string field) {
            var value = McpResponses.ReadString(scenario[field]);
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"scenarios[{index}].{field} must be a non-empty string.");
            return value;
        }
        private static JsonObject StringProperty(string description) => new() { ["type"] = "string", ["minLength"] = 1, ["description"] = description, };
        private static JsonObject ArrayOfObjects(JsonObject properties, JsonArray required, bool allowExtraProperties = true) => new() {
            ["type"] = "array", ["items"] = new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = allowExtraProperties, ["properties"] = properties, ["required"] = required,
            },
        };
        private static JsonObject NonEmptyArray(string property) => new() {
            ["required"] = new JsonArray(property), ["properties"] = new JsonObject
            {
                [property] = new JsonObject { ["minItems"] = 1 },
            },
        };
    }

    internal static class McpSystemOverviewTool {
        public static string Execute(JsonNode? idNode, McpToolArguments arguments, CliOptions defaultOptions, McpScanCache cache) {
            var workspaceRoot = defaultOptions.Path ?? Directory.GetCurrentDirectory();
            if (!McpPathGuard.TryValidateScanTarget(arguments.Path, workspaceRoot, defaultOptions.AllowedRoots,
                    defaultOptions.AllowExternalPaths, out var scanTarget, out var pathError)) {
                return McpResponses.BuildToolResult(idNode, $"error: {pathError}", isError: true);
            }
            AnalysisResult result;
            try {
                result = McpScanProvider.GetOrRun(scanTarget, arguments.Analysis, defaultOptions, cache);
            } catch (Exception ex) {
                return McpResponses.BuildToolResult(idNode, $"error: {ex.Message}", isError: true);
            }
            var serviceFilter = string.IsNullOrWhiteSpace(arguments.Service) ? null : arguments.Service.Trim();
            var overview = AgentSystemOverviewGenerator.Generate(result, serviceFilter, arguments.IncludeTests);
            return McpResponses.BuildToolResult(idNode, overview, isError: false);
        }
    }

    internal sealed record McpToolArguments(string? Path, string? Analysis, string? Query,
        string? Entity, string? Match, bool IncludeIndex, int? RequestedLimit,
        string? Subject, string? Relation, string? ClaimObject, IReadOnlyList<string>? Rules,
        string? Severity, string? CheckTarget, string? Format, string? Request, string? GroupBy, string? Base, string? TargetKind = null, int? MaxDepth = null,
        string? TestResultsPath = null, string? Service = null, bool IncludeTests = false, string? DbContext = null) {
        public int Limit => RequestedLimit.GetValueOrDefault();
        public static bool TryRead(JsonObject? raw, out McpToolArguments arguments, out string? error) {
            try {
                arguments = new McpToolArguments(raw?["path"]?.GetValue<string>(),
                    raw?["analysis"]?.GetValue<string>(), raw?["query"]?.GetValue<string>() ?? raw?["filter"]?.GetValue<string>(),
                    raw?["entity"]?.GetValue<string>(), raw?["match"]?.GetValue<string>(),
                    raw?["includeIndex"]?.GetValue<bool>() ?? false, raw?["limit"]?.GetValue<int>(),
                    raw?["subject"]?.GetValue<string>(), raw?["relation"]?.GetValue<string>(),
                    raw?["object"]?.GetValue<string>(), ReadStringList(raw?["rules"]), raw?["severity"]?.GetValue<string>(), raw?["target"]?.GetValue<string>(),
                    raw?["format"]?.GetValue<string>(), raw?["request"]?.GetValue<string>(),
                    raw?["groupBy"]?.GetValue<string>(), raw?["base"]?.GetValue<string>(),
                    raw?["targetKind"]?.GetValue<string>(), raw?["maxDepth"]?.GetValue<int>(),
                    raw?["testResultsPath"]?.GetValue<string>(), raw?["service"]?.GetValue<string>(), raw?["includeTests"]?.GetValue<bool>() ?? false,
                    raw?["dbContext"]?.GetValue<string>());
                error = null;
                return true;
            } catch (Exception ex) when (ex is InvalidOperationException or FormatException) {
                arguments = null!;
                error = "Invalid params: argument values have the wrong type";
                return false;
            }
        }
        private static IReadOnlyList<string>? ReadStringList(JsonNode? node) {
            switch (node) {
                case null: return null;
                case JsonArray array:
                    var items = new List<string>();
                    foreach (var element in array) {
                        if (element is null) continue;
                        var text = element.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(text)) items.Add(text.Trim());
                    }
                    return items;
                case JsonValue value:
                    var raw = value.GetValue<string>();
                    var split = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    return split;
                default: throw new InvalidOperationException("'rules' must be a string or an array of strings.");
            }
        }
    }
}
