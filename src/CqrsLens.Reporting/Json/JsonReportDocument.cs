using System.Text.Json.Serialization;

namespace CqrsLens;

internal sealed class JsonReportDocument {
    public int? SchemaVersion { get; set; } public string ToolVersion { get; set; } = "";
    public string Scanner { get; set; } = ""; public string GeneratedAt { get; set; } = "";
    public long ElapsedMilliseconds { get; set; } public string RootName { get; set; } = "";
    public int DiscoveredFileCount { get; set; } public int FileCount { get; set; }
    public string? Watermark { get; set; } public List<string>? Conventions { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ArchitectureStyles { get; set; }

    /// <summary>Additive section: styles per solution when a folder scan holds two or more solutions. Omitted otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SolutionStyleInfo>? Solutions { get; set; }

    /// <summary>Additive section (R8): failure → HTTP status mappings declared in source. Omitted when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonExceptionMapping>? ExceptionMappings { get; set; }
    public bool BaselineApplied { get; set; } public bool CanRunStrictChecks { get; set; }
    public JsonSummary Summary { get; set; } = new(); public List<JsonProject> Projects { get; set; } = new();
    public List<JsonRequest> Requests { get; set; } = new(); public List<JsonHandler> Handlers { get; set; } = new();
    public List<JsonValidator> Validators { get; set; } = new(); public List<JsonBehavior> Behaviors { get; set; } = new();
    public List<JsonDbContext> DbContexts { get; set; } = new(); public List<JsonCheckFinding> Checks { get; set; } = new();
    public List<JsonDiagnostic> Diagnostics { get; set; } = new(); public List<string> SkippedFiles { get; set; } = new();
    public List<JsonNotification> Notifications { get; set; } = new(); public List<JsonNotificationHandler> NotificationHandlers { get; set; } = new();
    public List<JsonEndpoint>? Endpoints { get; set; } public List<JsonFlowEdge>? FlowEdges { get; set; }

    /// <summary>Additive section: edges resolved through DI (today handler → DbContext via an injected interface). Emitted only when non-empty, so reports without resolved edges stay byte-identical to the base.</summary>
    public List<JsonResolvedEdge>? ResolvedEdges { get; set; }

    /// <summary>Additive section: method-body service-call edges (a handler or service invoking a method on one of its injected members). Emitted only when non-empty, so reports without call edges stay byte-identical to the base.</summary>
    public List<JsonServiceCallEdge>? ServiceCallEdges { get; set; }
    public List<JsonDispatchCallSite>? DispatchCallSites { get; set; } public List<JsonUnresolvedDispatch>? UnresolvedDispatches { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonSystemEntrypoint>? SystemEntrypoints { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonIntegrationFlow>? IntegrationFlows { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonServiceProfile>? ServiceProfiles { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonDataStore>? DataStores { get; set; }

    /// <summary>Additive section (P5.2): metrics for services, entities, aggregate roots, endpoint classes, controllers and DbContexts. Emitted only when non-empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<JsonComponentMetrics>? ComponentMetrics { get; set; }

    /// <summary>Additive section: cross-solution topology (units, links, systems). Emitted only when the scan covers two or more solutions.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonWorkspace? Workspace { get; set; }

    internal sealed class JsonDataStore {
        public string Name { get; set; } = ""; public string Kind { get; set; } = "";
        public string Technology { get; set; } = ""; public string? Provider { get; set; }
        public string? Project { get; set; } public List<string>? Entities { get; set; }
        public List<string>? AccessedBy { get; set; } public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonDiagnostic {
        public string Code { get; set; } = ""; public string Severity { get; set; } = "";
        public string Message { get; set; } = ""; public string? Project { get; set; }
        public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonDispatchCallSite {
        public string Target { get; set; } = ""; public string TargetKind { get; set; } = "";
        public string? Sender { get; set; } public string? Project { get; set; }
        public bool TestProject { get; set; } public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonEntity {
        public string Name { get; set; } = ""; public string? Namespace { get; set; }
        public string FullName { get; set; } = ""; public string? Project { get; set; }
        public JsonLocation? Location { get; set; } public List<JsonEntityProperty> Properties { get; set; } = new();
        public string? Table { get; set; } public string? View { get; set; } public bool? HasSqlQuery { get; set; }
        public bool? Keyless { get; set; } public string? Ownership { get; set; } public string? BaseEntity { get; set; }
    }

    internal sealed class JsonEntityProperty {
        public string Name { get; set; } = ""; public string Type { get; set; } = "";
        public bool IsKey { get; set; } public bool IsForeignKey { get; set; }
        public bool IsNavigation { get; set; } public bool IsCollection { get; set; }
        public string? TargetEntity { get; set; } public bool IsRequired { get; set; }
        public string? MappedFrom { get; set; } public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonFlowEdge {
        public string Kind { get; set; } = ""; public string From { get; set; } = "";
        public string To { get; set; } = ""; public string? Project { get; set; }
        public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonIntegrationFlow {
        public string Kind { get; set; } = ""; public string FromProject { get; set; } = "";
        public string ToProject { get; set; } = ""; public string Label { get; set; } = "";
        public string? MessageType { get; set; } public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonNotification {
        public string Name { get; set; } = ""; public string? Namespace { get; set; }
        public string FullName { get; set; } = ""; public string? ViaMarker { get; set; }
        public string? Project { get; set; } public List<string> Handlers { get; set; } = new();
        public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonNotificationHandler {
        public string Name { get; set; } = ""; public string? Namespace { get; set; }
        public string FullName { get; set; } = ""; public string NotificationName { get; set; } = "";
        public List<string>? Dependencies { get; set; } public List<string>? TouchedEntities { get; set; }
        public List<string>? PublishedNotifications { get; set; } public List<string>? DispatchedRequests { get; set; }
        public string? Project { get; set; } public JsonLocation? Location { get; set; }
        public JsonHandlerMetrics? Metrics { get; set; }
    }

    internal sealed class JsonRequestProperty { public string Name { get; set; } = ""; public string Type { get; set; } = ""; }

    internal sealed class JsonResolvedEdge {
        public string Kind { get; set; } = "";
        public string From { get; set; } = "";
        public string Via { get; set; } = "";

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? ViaChain { get; set; }
        public string To { get; set; } = ""; public string? Project { get; set; }
        public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonServiceProfile {
        public string ProjectName { get; set; } = ""; public string Layer { get; set; } = "Other";
        public string RuntimeRole { get; set; } = ""; public List<string> Technologies { get; set; } = new();
        public List<string> EntryFiles { get; set; } = new(); public int HttpEndpointCount { get; set; }
        public int GrpcEndpointCount { get; set; } public int WorkerCount { get; set; }
        public int MessageConsumerCount { get; set; } public int RequestCount { get; set; }
        public int DbContextCount { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int DataStoreCount { get; set; }
        public int PublishedEventCount { get; set; } public int ConsumedEventCount { get; set; }
    }

    internal sealed class JsonSummary {
        public int Projects { get; set; } public int Requests { get; set; }
        public int Handlers { get; set; } public int Validators { get; set; }
        public int Behaviors { get; set; } public int DbContexts { get; set; }
        public int Notifications { get; set; } public int NotificationHandlers { get; set; }
        public int Endpoints { get; set; } public int Errors { get; set; }
        public int Warnings { get; set; } public int KnownFindings { get; set; }
        public int Diagnostics { get; set; } public int FlowEdges { get; set; }
        public int DispatchCallSites { get; set; } public int UnresolvedDispatches { get; set; }
    }

    internal sealed class JsonSystemEntrypoint {
        public string Name { get; set; } = ""; public string Kind { get; set; } = "";
        public string ExecutionStyle { get; set; } = ""; public string Method { get; set; } = "";
        public string RouteOrTrigger { get; set; } = ""; public string? Project { get; set; }
        public bool Inferred { get; set; } public List<string>? TargetRequests { get; set; }
        public List<string>? CalledServices { get; set; } public List<string>? TouchedDbContexts { get; set; }
        public List<string>? TouchedDataStores { get; set; } public List<string>? TouchedEntities { get; set; }
        public List<string>? PublishedMessages { get; set; } public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonUnresolvedDispatch {
        public string Method { get; set; } = ""; public string? Receiver { get; set; }
        public string? Project { get; set; } public bool TestProject { get; set; }
        public JsonLocation? Location { get; set; }
    }
}
