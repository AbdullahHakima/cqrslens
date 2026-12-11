using static CqrsLens.McpServer;
using static CqrsLens.McpToolInvoker;
using System.Text.Json.Nodes;

namespace CqrsLens;

/// <summary>Declares the MCP tool catalog and its JSON input schemas.</summary>
internal static class McpToolCatalog {
    public static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal) {
        "get_architecture_dna", "get_system_overview", "trace_slice", "trace_entity_impact", "get_data_model", "get_workspace_topology",
        "check_architecture", "trace_request_impact", "verify_claim", "diff_architecture",
        McpModelingTools.EvaluateArchitectureProposal, McpModelingTools.PlanSliceTests, McpModelingTools.VerifySliceDesign, McpModelingTools.DraftSliceDesign,
        McpModelingTools.AnalyzeChangeImpact, McpModelingTools.VerifyTddCycle,
    };
    public static string List(JsonNode? idNode) {
        var tools = new JsonArray {
            Tool("get_architecture_dna",
                "Returns a compact, token-efficient Architectural DNA summary of any .NET solution: detected architecture styles (Layered / N-Tier, MVC + Service Layer, Minimal APIs, gRPC, Event-Driven / Microservices, Blazor / Razor, Workers, Clean Architecture, Modular Monolith, plus CQRS / MediatR / Wolverine when present), layer & project topology, direct entrypoint/flow counts, EF Core DbContexts, and CQRS conventions when used. Call this first to orient yourself. Set includeIndex=true only when you need the full one-line slice index.",
                Obj(new JsonObject {
                    ["path"] = PathProperty("Optional repository folder, .sln/.slnx/.slnf solution or .csproj project path. Defaults to the path configured when launching the MCP server."),
                    ["analysis"] = AnalysisProperty("Optional scanner backend: 'text' (default, fast) or 'roslyn'."),
                    ["includeIndex"] = BoolProp("Include the full one-line index of every slice (default false; the compact summary is usually enough)."),
                })), Tool("get_system_overview",
                "Returns a compact, high-signal system overview across any .NET solution: detected architecture styles, runtime service roles (Api, Worker, Ui, Orchestrator, Library), detected technologies, cross-service integration flows (integration events, Aspire wiring, HTTP/gRPC clients, shared DbContexts), all HTTP/gRPC/Blazor/Razor/worker/consumer entrypoints (both direct non-MediatR and CQRS paths), and uncovered blind spots. Optionally pass 'service' to zoom into one project/service or set includeTests=true to include test projects.",
                Obj(new JsonObject {
                    ["path"] = PathProperty("Optional repository folder, .sln/.slnx/.slnf solution or .csproj project path. Defaults to the path configured when launching the MCP server."),
                    ["analysis"] = AnalysisProperty("Optional scanner backend: 'text' (default, fast) or 'roslyn'."),
                    ["service"] = StrProp("Optional project or service name filter to zoom into one service/project."),
                    ["includeTests"] = BoolProp("Include test projects in the overview (default false)."),
                })), Tool("trace_slice",
                "Traces end-to-end CQRS vertical slices and direct non-MediatR operations matching a keyword (endpoint, gRPC/worker/consumer operation, service, request, handler, validator, entity, or event). Results are ranked exact > prefix > substring and capped. Returns File:Line source locations for CQRS slices (API Entrypoint -> Request(Payload) -> Validator -> Handler(DI Dependencies) -> Touched DbSets + Published Events -> Event Handlers) and Direct Operations (Entrypoint/gRPC/Worker/Consumer -> Services -> DbContexts/Entities + Published Events). Values marked (inferred) were guessed from a convention, not read from source. Set format='json' to receive structured typed data (CQRS slices plus directEntrypoints when present).",
                Obj(new JsonObject {
                    ["query"] = StrProp("Keyword or substring to filter vertical slices or direct operations (e.g. 'Order', 'TodoItem', '/api/orders', 'CatalogApi', 'BasketService', 'Checkout'). A bare kind such as 'Command' is rejected as too broad."),
                    ["limit"] = LimitProperty(25, "Maximum slices to return (default 5). Remaining matches are counted, not printed."),
                    ["format"] = StrProp("Output form: 'text' (default, the rendered slice trace) or 'json' (the same slice as structured typed data). Structured values come from the scan model alone.", "text", "json"),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                }, "query")), Tool("trace_entity_impact",
                "Traces an entity, SQL table, Mongo collection, or DbSet across the entire architecture (EF Core, Linq2Db, Dapper, MongoDB, NHibernate, ADO.NET, Cosmos DB, Marten/RavenDB, direct endpoints, gRPC, workers, consumers, services, and CQRS). By default the entity name must match exactly, so 'Order' never matches OrderItem or PurchaseOrder. Returns schema/store details and every Direct Entrypoint, Worker, Consumer, Command, Query, and Handler that reads, writes, or depends on it.",
                Obj(new JsonObject {
                    ["entity"] = StrProp("Entity or DbSet name to trace (e.g. 'Order', 'TodoItem', 'Contributor')."),
                    ["match"] = StrProp("Entity-name matching mode (default 'exact'). Use 'contains' only when you intentionally want substrings.", "exact", "contains"),
                    ["limit"] = LimitProperty(50, "Maximum impacted slices to return (default 25)."), ["path"] = PathProperty(),
                    ["analysis"] = AnalysisProperty(),
                }, "entity")), Tool("get_data_model",
                "Returns the EF Core data model per DbContext: a Mermaid erDiagram (entities with scalar properties, PK/FK markers, navigation relationships, owned/complex types and inheritance) plus how each entity maps (key, table, owned/complex, keyless, base entity) with File:Line sources. Filter by 'dbContext' and/or 'entity'; an entity filter keeps the matching entities and their direct neighbours. Set format='json' for the same entities, properties and relationships as structured data. Entities come from DbSets, Entity<T>()/ApplyConfiguration registrations and navigations; text and Roslyn analysis report the same model.",
                Obj(new JsonObject {
                    ["dbContext"] = StrProp("Optional DbContext name or full name (case-insensitive). Omit for every DbContext."),
                    ["entity"] = StrProp("Optional entity name or full name; keeps matching entities plus their direct neighbours."),
                    ["match"] = StrProp("Entity-name matching mode (default 'exact'). 'contains' matches substrings of the full name.", "exact", "contains"),
                    ["format"] = StrProp("Output form: 'text' (default, Mermaid diagram and mapping table) or 'json' (structured entities and relationships).", "text", "json"),
                    ["limit"] = LimitProperty(AgentDataModelGenerator.MaxContextLimit, "Maximum DbContexts to return (default 10). Remaining matches are counted, not printed."),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                })), Tool("get_workspace_topology",
                "Returns how the solutions under 'path' form deployable units and distributed systems: each solution's role (unit, duplicate, subset of another, or aggregate of others), the units (service, orchestration, library, tests) with their host projects, and the evidence links between units (integration events with the contract package or project the consumer references, HTTP/gRPC clients, .proto client/server stubs, Aspire references, docker-compose depends_on and service URLs) with File:Line sources. A system of two or more linked service units is distributed (Microservices). Ambiguous evidence is counted under refusedLinks instead of guessed. Set format='json' for structured data. Requires a folder holding two or more solutions.",
                Obj(new JsonObject {
                    ["format"] = StrProp("Output form: 'text' (default, Markdown tables and a Mermaid unit graph) or 'json'.", "text", "json"),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                })), Tool("check_architecture",
                "Runs CqrsLens static architecture rules (LayerViolation, ApplicationLayerViolation, CircularProjectDependency, CircularServiceDependency, MissingHandler, MultipleHandlers, CommandWithoutValidator, OrphanValidator, OrphanNotification, etc.) and returns all active findings with File:Line locations. Optionally filter by rule code, severity and target scope; filters compose (AND). A filtered query states the filter and the total matching count, then a page of findings. With no filter the answer is the unfiltered finding list. Set groupBy='project' to return counts first, grouped by project (module) with the per-project rule breakdown, ordered by count descending.",
                Obj(new JsonObject {
                    ["rules"] = new JsonObject
                    {
                        ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = RuleCodeEnum() },
                        ["description"] = "Optional rule-code filter: one or more supported architecture rules. A finding matches when its code is any of them. Composes (AND) with severity and target.",
                    }, ["severity"] = StrProp("Optional severity filter: 'error' or 'warning'. Composes (AND) with rules and target.", "error", "warning"),
                    ["target"] = StrProp("Optional target scope: a project name (matched exactly) or a substring matched against the finding's target. Composes (AND) with rules and severity."),
                    ["groupBy"] = StrProp("Optional grouping form: 'project' returns findings grouped by project (module), counts first (total, errors, warnings, rule breakdown), ordered by count descending and paged by 'limit'. Composes with rules/severity/target; a grouped reply states the filter. Omit for the flat (filtered) finding list, which is unchanged.", "project"),
                    ["limit"] = LimitProperty(AgentReportGenerator.MaxCheckLimit, "Maximum findings to return in a filtered query, or maximum project groups to return when groupBy is set (omit to return every match). Remaining matches are counted, not printed."),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                })), Tool("trace_request_impact",
                "Traces what one request touches and what touches it, across the architecture. By default the request name must match exactly, so 'CreateCustomerCommand' never matches another request. Returns the request's handler, validators, the pipeline behaviors in registered order (execution order is not claimed), the endpoints that dispatch it, the notifications it publishes and their handlers, and the handler→DbContext edges the model holds — plus reverse reach: every shape the model records as referencing the request. Absence is stated as absence; an unknown request name is a not-found answer, not an error.",
                Obj(new JsonObject {
                    ["request"] = StrProp("Request name to trace (e.g. 'CreateCustomerCommand', 'CreateOrderCommand', or a full type name)."),
                    ["match"] = StrProp("Request-name matching mode (default 'exact'). Use 'contains' only when you intentionally want substrings.", "exact", "contains"),
                    ["limit"] = LimitProperty(50, "Maximum impacted requests to return (default 25)."), ["path"] = PathProperty(),
                    ["analysis"] = AnalysisProperty(),
                }, "request")), Tool("verify_claim",
                "Verifies one structured design claim against the scan model and fails closed. Give a subject (a named request, handler, validator, behavior, DbContext, entity, direct entrypoint/worker/consumer, service, or project), a relation from the fixed vocabulary (e.g. 'has handler', 'has no validator', 'has validator', 'publishes', 'handled notification', 'uses DbContext', 'uses data store', 'touches entity', 'calls service', 'communicates with', 'depends on', 'references project', 'belongs to layer', 'dispatched by', 'has test reference', and their absence forms), and an object (or omit it for a bare existence/absence claim). Returns exactly one verdict — supported (with the model facts and File:Line provenance), not supported (with the contradicting facts), or not determinable (with the reason: unresolved dispatch, runtime-typed send, package-opaque wrapper, ambiguity, or outside the scan model). Claims about execution order or conventions are outside the model and return not determinable.",
                Obj(new JsonObject {
                    ["subject"] = StrProp("The named shape, entrypoint, or project the claim is about, e.g. 'CreateOrderCommand', 'CreateOrderCommandHandler', 'CatalogApi.CreateItem', 'BasketService.UpdateBasket', or 'Ordering.API'."),
                    ["relation"] = StrProp("The relation to verify, e.g. 'has handler', 'has no validator', 'publishes', 'handled notification', 'uses DbContext', 'uses data store', 'touches entity', 'calls service', 'communicates with', 'depends on', 'references project', 'belongs to layer', 'dispatched by', 'has test reference', or an absence form. Unknown relations return not determinable."),
                    ["object"] = StrProp("The named target, when the relation takes one, e.g. 'CreateOrderCommandHandler'. Omit for a bare existence/absence claim such as 'has no validator'."),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                }, "subject", "relation")), Tool("diff_architecture",
                "Diffs the current scan against a base, either a saved CqrsLens report JSON snapshot or a second folder to scan. Returns counts, the findings delta (new and resolved findings identified by their stable baseline keys), and changes to projects and their references, requests, handlers, validators, pipeline behaviors, DbContexts, and endpoints. Identical scans return an empty delta. A base that cannot be read or parsed returns an error.",
                Obj(new JsonObject {
                    ["base"] = StrProp("The base to compare against: a saved report JSON produced by this tool (-o ARCHITECTURE.json / --format json), or a folder to scan as the base. Same operand semantics as the CLI's --diff."),
                    ["limit"] = LimitProperty(AgentReportGenerator.MaxDiffLimit, "Maximum items to return per item list (omit to return every item). Remaining items are counted, not printed."),
                    ["path"] = PathProperty(), ["analysis"] = AnalysisProperty(),
                }, "base")), Tool(McpModelingTools.EvaluateArchitectureProposal,
                "Models project boundaries before implementation. Give proposed projects with layers, and project references to add or remove. The evaluator overlays the changes on the scanned project graph and reports dependency and layering feedback. Use this to compare design options before editing project files.",
                McpModelingTools.ArchitectureProposalSchema()), Tool(McpModelingTools.PlanSliceTests,
                "Turns user-confirmed Given/When/Then scenarios into a test-first plan for an existing or proposed vertical slice or direct operation (CQRS request, Minimal API/MVC endpoint, gRPC method, BackgroundService worker, message consumer, or service). The plan preserves acceptance criteria, uses discovered boundaries, collaborators, and source locations where available, and calls out questions to resolve. Use before writing or changing production code.",
                McpModelingTools.SliceTestPlanSchema()), Tool(McpModelingTools.VerifySliceDesign,
                "Compares a saved v1 slice design (CQRS Command/Query/Request or universal Endpoint/Grpc/Worker/Consumer/Service) with a fresh source scan. Before coding, inspect missing shapes and conflicts in the current implementation. After coding, run it again with the same design to verify the expected target, project, response type, handler/validator (when CQRS), endpoint/trigger, persistence, dependencies, publishes, and dispatches. Use the returned evidence to investigate mismatches and inconclusive checks. Run the scenario tests to verify behavior.",
                McpModelingTools.SliceDesignSchema()), Tool(McpModelingTools.DraftSliceDesign,
                "Drafts a schema-valid v1 slice design from scanned static facts for an existing CQRS request, direct entrypoint (Endpoint, Grpc, Worker, Consumer), or concrete service, surfacing missing links, inferred-only endpoint gaps, and open questions.",
                McpModelingTools.DraftSliceSchema()), Tool(McpModelingTools.AnalyzeChangeImpact,
                "Traces bounded bidirectional dependency impact across projects, direct entrypoints (Minimal API, MVC, gRPC, Blazor, Razor, workers, consumers), integration events and cross-service flows, CQRS slices, DI services, notifications, DbContexts, entities, and static test references (supporting targetKind: project, entity, dbcontext, service, notification, handler, request, entrypoint, event), reporting affected projects, uncovered hotspots, and explicit blind spots.",
                McpModelingTools.ChangeImpactSchema()), Tool(McpModelingTools.VerifyTddCycle,
                "Evaluates the closed-loop TDD phase (spec_draft, red, green_incomplete, verified, drifted, or inconclusive) for any CQRS or universal slice design (Command, Query, Request, Endpoint, Grpc, Worker, Consumer, Service) by combining a fresh static scan, slice-scoped architecture checks, static test discovery, and optional runtime .trx test results.",
                McpModelingTools.VerifyTddCycleSchema()),
        };
        return McpResponses.BuildResult(idNode, new JsonObject { ["tools"] = tools });
    }
    private static JsonObject Tool(string name, string description, JsonObject inputSchema) => new() {
        ["name"] = name, ["description"] = description, ["annotations"] = new JsonObject { ["readOnlyHint"] = true }, ["inputSchema"] = inputSchema,
    };
    private static JsonObject Obj(JsonObject properties, params string[] required) {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Length > 0) {
            var req = new JsonArray();
            foreach (var r in required) req.Add(r);
            schema["required"] = req;
        }
        return schema;
    }
    private static JsonObject BoolProp(string description) => new() { ["type"] = "boolean", ["description"] = description };
    private static JsonObject StrProp(string description, params string[] values) {
        var prop = new JsonObject { ["type"] = "string" };
        if (values.Length > 0) {
            var arr = new JsonArray();
            foreach (var v in values) arr.Add(v);
            prop["enum"] = arr;
        }
        prop["description"] = description;
        return prop;
    }
    internal static JsonObject PathProperty(string description = "Optional repository folder, .sln/.slnx/.slnf solution or .csproj project path.") => StrProp(description);
    internal static JsonObject AnalysisProperty(string description = "Optional scanner backend: 'text' or 'roslyn'.") => StrProp(description, "text", "roslyn");
    private static JsonObject LimitProperty(int maximum, string description)
        => new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = maximum, ["description"] = description };
    private static JsonArray RuleCodeEnum() {
        var codes = new JsonArray();
        foreach (var code in AgentReportGenerator.AllCheckRules) codes.Add(code);
        return codes;
    }
}
