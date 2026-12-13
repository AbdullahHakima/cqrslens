namespace CqrsLens;

/// <summary>Builds <see cref="ServiceProfileInfo"/> summaries and infers system-wide <see cref="AnalysisResult.ArchitectureStyles"/>.</summary>
internal static class ServiceProfileBuilder {
    private const int MaxEntryFiles = 5;
    private static readonly string[] UiNameTokens = ["WebApp", "HybridApp", "ClientApp", "Blazor", "WinForms", "Wpf", "Maui", "Mobile", "Desktop"];
    private static readonly string[] UiPackages = ["Microsoft.AspNetCore.Components.WebAssembly", "Microsoft.Maui", "MudBlazor", "Radzen.Blazor", "Blazorise", "Avalonia", "Uno.UI", "Uno.WinUI"];
    private static readonly string[] MinimalApiMapVerbs = [".MapGet", ".MapPost", ".MapPut", ".MapDelete", ".MapPatch"];
    private static readonly string[] ModuleTokens = ["Module", "Modules"];
    private static readonly string[] ServiceTierTokens = ["Service", "Services", "Business", "BLL", "Logic"];
    private static readonly string[] DataTierTokens = ["Data", "DAL", "Infrastructure", "Persistence", "Repository", "Repositories"];

    private sealed record TechRule(string Name, string[]? PkgPrefixes = null, string[]? PkgExact = null, string[]? PkgContains = null,
        string[]? UsingPrefixes = null, string[]? UsingExact = null, string[]? Tokens = null);
    private static readonly TechRule[] StandardTechRules = [
        new("gRPC", PkgPrefixes: ["Grpc."], Tokens: ["AddGrpc", "MapGrpcService"]), new("Razor Pages", Tokens: ["MapRazorPages"]),
        new("Dapper", PkgPrefixes: ["Dapper"], UsingExact: ["Dapper"]),
        new("Linq2Db", PkgContains: ["linq2db"], UsingPrefixes: ["LinqToDB"], Tokens: ["LinqToDB."]),
        new("NHibernate", PkgPrefixes: ["NHibernate"], UsingPrefixes: ["NHibernate"]),
        new("Cosmos DB", PkgPrefixes: ["Microsoft.Azure.Cosmos"], UsingPrefixes: ["Microsoft.Azure.Cosmos"]),
        new("Marten", PkgPrefixes: ["Marten"], UsingPrefixes: ["Marten"]), new("RavenDB", PkgPrefixes: ["RavenDB."], UsingPrefixes: ["Raven.Client"]),
        new("MySQL", PkgContains: ["MySql"], Tokens: ["UseMySql", "MySqlConnection"]),
        new("PostgreSQL", PkgPrefixes: ["Npgsql", "Aspire.Npgsql"], Tokens: ["UseNpgsql", "AddPostgres", "NpgsqlConnection"]),
        new("SQL Server", PkgContains: ["SqlServer"], PkgExact: ["Microsoft.Data.SqlClient", "System.Data.SqlClient"], Tokens: ["UseSqlServer", "AddSqlServer", "SqlConnection"]),
        new("SQLite", PkgContains: ["Sqlite"], Tokens: ["UseSqlite", "SqliteConnection"]),
        new("Redis", PkgContains: ["Redis"], Tokens: ["AddRedis", "AddStackExchangeRedisCache", "IConnectionMultiplexer"]),
        new("MongoDB", PkgPrefixes: ["MongoDB."], PkgContains: ["MongoDB"], Tokens: ["AddMongoDB", "IMongoClient"]),
        new("RabbitMQ", PkgPrefixes: ["RabbitMQ."], PkgContains: ["RabbitMQ"], Tokens: ["AddRabbitMQ", "UsingRabbitMq"]),
        new("Kafka", PkgPrefixes: ["Confluent.Kafka"], PkgContains: ["Kafka"], Tokens: ["AddKafka"]),
        new("Azure Service Bus", PkgPrefixes: ["Azure.Messaging.ServiceBus", "Microsoft.Azure.ServiceBus"], PkgContains: ["ServiceBus"], Tokens: ["AddAzureServiceBus"]),
        new("MassTransit", PkgPrefixes: ["MassTransit"], UsingPrefixes: ["MassTransit"], Tokens: ["AddMassTransit"]),
        new("CAP", PkgPrefixes: ["DotNetCore.CAP"], Tokens: ["CapSubscribe"]),
        new("FastEndpoints", PkgPrefixes: ["FastEndpoints"], UsingPrefixes: ["FastEndpoints"]),];
    public static void Build(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, SourcePathFilter? pathFilter = null)
        => Build(SystemEntrypointDiscovery.CreateContext(parsedFiles, result, pathFilter: pathFilter));
    internal static void Build(SystemEntrypointDiscovery.Context context) {
        var result = context.Result;
        if (result.Projects.Count == 0) return;
        var testProjectsByPath = new Dictionary<string, TestProjectInfo>(PathComparer.Ordinal);
        var testProjectsByName = new Dictionary<string, List<TestProjectInfo>>(StringComparer.OrdinalIgnoreCase);
        foreach (var tp in TestProjectDiscovery.DiscoverTestProjects(result)) {
            if (!string.IsNullOrWhiteSpace(tp.FilePath)) testProjectsByPath.TryAdd(tp.FilePath.Replace('\\', '/'), tp);
            (testProjectsByName.TryGetValue(tp.Name, out var l) ? l : (testProjectsByName[tp.Name] = new())).Add(tp);
        }
        var filesByProj = GroupByProj(context.ParsedFiles.Where(p => !string.IsNullOrWhiteSpace(p.File.ProjectName)), p => p.File.ProjectName!);
        var epByProj = GroupByProj(result.SystemEntrypoints.Where(e => !string.IsNullOrWhiteSpace(e.ProjectName)), e => e.ProjectName!);
        var reqByProj = GroupByProj(result.Requests.Where(r => !string.IsNullOrWhiteSpace(r.ProjectName)), r => r.ProjectName!);
        var dbByProj = GroupByProj(result.DbContexts.Where(c => !string.IsNullOrWhiteSpace(c.ProjectName)), c => c.ProjectName!);
        var hByProj = GroupByProj(result.Handlers.Where(h => !string.IsNullOrWhiteSpace(h.ProjectName)), h => h.ProjectName!);
        var nhByProj = GroupByProj(result.NotificationHandlers.Where(nh => !string.IsNullOrWhiteSpace(nh.ProjectName)), nh => nh.ProjectName!);
        var valByProj = GroupByProj(result.Validators.Where(v => !string.IsNullOrWhiteSpace(v.ProjectName)), v => v.ProjectName!);
        var pubByProj = CollectPublishedEventsByProject(context);
        foreach (var project in result.Projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, PathComparer.Ordinal)) {
            var projFiles = filesByProj.GetValueOrDefault(project.Name) ?? [];
            var projEps = epByProj.GetValueOrDefault(project.Name) ?? [];
            var projReqs = reqByProj.GetValueOrDefault(project.Name) ?? [];
            var projDbs = dbByProj.GetValueOrDefault(project.Name) ?? [];
            var projHandlers = hByProj.GetValueOrDefault(project.Name) ?? [];
            var projNotifHandlers = nhByProj.GetValueOrDefault(project.Name) ?? [];
            var projValidators = valByProj.GetValueOrDefault(project.Name) ?? [];
            TestProjectInfo? testProj = null;
            if (!string.IsNullOrWhiteSpace(project.FilePath))
                testProjectsByPath.TryGetValue(TestProjectDiscovery.NormalizeRelativePath(project.FilePath, result.RootPath), out testProj);
            if (testProj is null && testProjectsByName.TryGetValue(project.Name, out var nt) && nt.Count == 1) testProj = nt[0];
            int http = projEps.Count(e => e.Kind == SystemEntrypointKind.Http), grpc = projEps.Count(e => e.Kind == SystemEntrypointKind.Grpc),
                worker = projEps.Count(e => e.Kind == SystemEntrypointKind.Worker),
                consumer = projEps.Count(e => e.Kind == SystemEntrypointKind.MessageConsumer),
                blazor = projEps.Count(e => e.Kind == SystemEntrypointKind.Blazor), razor = projEps.Count(e => e.Kind == SystemEntrypointKind.RazorPage);
            var consumedSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ep in projEps) if (ep.Kind == SystemEntrypointKind.MessageConsumer && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger)) consumedSet.Add(ep.RouteOrTrigger);
            foreach (var nh in projNotifHandlers) if (!string.IsNullOrWhiteSpace(nh.NotificationName)) consumedSet.Add(nh.NotificationName);
            var profile = new ServiceProfileInfo {
                ProjectName = project.Name, Layer = project.Layer, ProjectFilePath = project.FilePath,
                RuntimeRole = ClassifyRole(context, project, testProj, projFiles, http, grpc, worker, consumer, blazor, razor),
                HttpEndpointCount = http, GrpcEndpointCount = grpc, WorkerCount = worker, MessageConsumerCount = consumer,
                RequestCount = projReqs.Count, DbContextCount = projDbs.Count,
                DataStoreCount = result.DataStores.Count(d => string.Equals(d.ProjectName, project.Name, StringComparison.OrdinalIgnoreCase)),
                PublishedEventCount = pubByProj.TryGetValue(project.Name, out var ps) ? ps.Count : 0, ConsumedEventCount = consumedSet.Count,
            };
            profile.Technologies.AddRange(DetectTechnologies(context, project, testProj, projFiles, projEps, projReqs, projDbs, projValidators, http, blazor, razor));
            profile.EntryFiles.AddRange(SelectEntryFiles(result.RootPath, projFiles, projEps, projDbs, projReqs, projHandlers));
            result.ServiceProfiles.Add(profile);
        }
    }
    internal static void DetectArchitectureStyles(SystemEntrypointDiscovery.Context context, bool perSolution = true)
    { ArgumentNullException.ThrowIfNull(context); DetectArchitectureStylesCore(context.Result, context, perSolution); }
    internal static void DetectArchitectureStyles(AnalysisResult result)
    { ArgumentNullException.ThrowIfNull(result); DetectArchitectureStylesCore(result, null, perSolution: false); }
    private const string MicroservicesStyle = "Microservices / Distributed";
    private static void DetectArchitectureStylesCore(AnalysisResult result, SystemEntrypointDiscovery.Context? context, bool perSolution) {
        result.ArchitectureStyles.Clear();
        result.SolutionStyles.Clear();
        var groups = perSolution ? SolutionGroups(result) : [];
        HashSet<ProjectInfo>? controllerProjects = null;
        if (groups.Count < 2) { result.ArchitectureStyles.AddRange(ComputeStyles(result, HasMvcControllerSignals(result), out _)); return; }
        // Independent solutions in one repository (template + sample, book chapters, modules) are separate systems. Each
        // is classified on its own, and the repository's styles are the union of its solutions' styles (plus the styles
        // of projects no solution lists), so a style only appears when one system actually has it.
        var listed = new HashSet<ProjectInfo>(); // ProjectInfo has reference equality
        var union = new List<string>();
        foreach (var (path, projects) in groups) {
            var styles = StylesFor(projects, out var hosts);
            var info = new SolutionStyleInfo { Path = path, HostCount = hosts };
            info.Projects.AddRange(projects.Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase));
            info.Styles.AddRange(styles);
            result.SolutionStyles.Add(info);
            listed.UnionWith(projects);
            union.AddRange(styles);
        }
        var unlisted = result.Projects.Where(p => !listed.Contains(p)).ToHashSet();
        if (unlisted.Count > 0) union.AddRange(StylesFor(unlisted, out _));
        result.ArchitectureStyles.AddRange(StyleOrder.Where(union.Contains));

        List<string> StylesFor(IReadOnlySet<ProjectInfo> projects, out int hosts) {
            var view = CreateView(result, projects);
            return ComputeStyles(view, HasMvcControllerSignals(view, projects), out hosts);
        }

        bool HasMvcControllerSignals(AnalysisResult view, IReadOnlySet<ProjectInfo>? projects = null) {
            if (view.SystemEntrypoints.Any(e => e.Kind == SystemEntrypointKind.Http &&
                (e.Name.Contains("Controller.", StringComparison.Ordinal) || e.Name.Contains("ControllerBase.", StringComparison.Ordinal)))) return true;
            if (context is null) return false;
            // A single solution still short-circuits at the first signal, even in loose files. For multiple
            // solutions, index the matching files once by owning project (names can repeat across solutions).
            if (projects is null) return context.ParsedFiles.Any(HasSignal);
            controllerProjects ??= context.ParsedFiles.Where(HasSignal)
                .Select(f => ProjectLocator.FindOwningProject(result.Projects, f.File.Path)).OfType<ProjectInfo>().ToHashSet();
            return controllerProjects.Overlaps(projects);

            bool HasSignal((SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask) f) =>
                !context.IsTestFile(f.File) && HasControllerSourceSignal(f.File, f.Scan, f.Mask);
        }
    }
    private static readonly string[] StyleOrder = [
        MicroservicesStyle, "Modular Monolith", "Clean Architecture", "CQRS / Mediator", "Layered / N-Tier", "Event-Driven", "Minimal API",
        "MVC / Controllers", "gRPC Services", "Blazor / Razor UI", "Background Workers",
    ];

    /// <summary>Solution files (.sln/.slnx; filters are subsets and are skipped) mapped to the scanned projects they list. Identical project sets count once.</summary>
    private static List<(string Path, HashSet<ProjectInfo> Projects)> SolutionGroups(AnalysisResult result) {
        var groups = new List<(string Path, HashSet<ProjectInfo> Projects)>();
        if (string.IsNullOrWhiteSpace(result.RootPath) || !Directory.Exists(result.RootPath) || result.Projects.Count == 0) return groups;
        var byPath = new Dictionary<string, ProjectInfo>(PathComparer.Ordinal);
        foreach (var p in result.Projects) byPath.TryAdd(Path.GetFullPath(p.FilePath), p);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = ScanFiles.For(result).Matching(SolutionExtensions).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files) {
            SolutionScope scope;
            try { scope = SolutionFileReader.Read(file); } catch (InvalidDataException) { continue; }
            var projects = scope.ProjectPaths.Select(p => byPath.GetValueOrDefault(Path.GetFullPath(p))).OfType<ProjectInfo>()
                .ToHashSet();
            if (projects.Count == 0 || !seen.Add(string.Join(";", projects.Select(p => Path.GetFullPath(p.FilePath)).Order(StringComparer.Ordinal)))) continue;
            groups.Add((Path.GetRelativePath(result.RootPath, file).Replace(Path.DirectorySeparatorChar, '/'), projects));
        }
        return groups;
    }
    private static readonly HashSet<string> SolutionExtensions = new(StringComparer.OrdinalIgnoreCase) { ".sln", ".slnx" };

    /// <summary>
    /// The slice of a result that belongs to the given projects; only the collections style detection reads. Ownership is
    /// decided by project file or source location, because project names repeat across the solutions of one repository.
    /// </summary>
    private static AnalysisResult CreateView(AnalysisResult result, IReadOnlySet<ProjectInfo> projects) {
        var names = projects.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = projects.Select(p => Path.GetFullPath(p.FilePath)).ToHashSet(PathComparer.Ordinal);
        bool Owns(SourceLocation? location, string? projectName) {
            if (location is null || string.IsNullOrEmpty(location.File)) return projectName is not null && names.Contains(projectName);
            var full = Path.Combine(result.RootPath, location.File.Replace('/', Path.DirectorySeparatorChar));
            return ProjectLocator.FindOwningProject(result.Projects, full) is { } owner && projects.Contains(owner);
        }
        var view = new AnalysisResult { RootPath = result.RootPath, HasConfiguredLayers = result.HasConfiguredLayers };
        view.Projects.AddRange(result.Projects.Where(projects.Contains));
        view.ServiceProfiles.AddRange(result.ServiceProfiles.Where(p => p.ProjectFilePath is { } f ? files.Contains(Path.GetFullPath(f)) : names.Contains(p.ProjectName)));
        view.SystemEntrypoints.AddRange(result.SystemEntrypoints.Where(e => Owns(e.Location, e.ProjectName)));
        view.IntegrationFlows.AddRange(result.IntegrationFlows.Where(f => Owns(f.Location, f.FromProject) && names.Contains(f.ToProject)));
        view.Requests.AddRange(result.Requests.Where(r => Owns(r.Location, r.ProjectName)));
        view.Handlers.AddRange(result.Handlers.Where(h => Owns(h.Location, h.ProjectName)));
        view.Behaviors.AddRange(result.Behaviors.Where(b => Owns(b.Location, b.ProjectName)));
        view.DbContexts.AddRange(result.DbContexts.Where(d => Owns(d.Location, d.ProjectName)));
        if (view.Requests.Count > 0 || view.Handlers.Count > 0) view.Conventions.AddRange(result.Conventions);
        return view;
    }

    private static List<string> ComputeStyles(AnalysisResult result, bool hasMvcControllers, out int hostCount) {
        var nonTestProfiles = result.ServiceProfiles.Where(p => p.RuntimeRole != ServiceRuntimeRole.Tests).ToList();
        var nonTestProjects = result.Projects.Where(p => !IsTestProject(p, result.ServiceProfiles)).ToList();
        hostCount = nonTestProfiles.Count > 0 ? nonTestProfiles.Count(p => p.RuntimeRole is ServiceRuntimeRole.Api or ServiceRuntimeRole.Worker)
            : result.SystemEntrypoints.Where(e => e.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Grpc or SystemEntrypointKind.Worker && !string.IsNullOrWhiteSpace(e.ProjectName))
                .Select(e => e.ProjectName!).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        // Two or more runnable services make a distributed system. An orchestrator (Aspire AppHost) is not a service itself:
        // an AppHost plus one API is a single deployable with local dependencies, not microservices.
        var isMicro = hostCount >= 2;
        var isCqrs = result.Requests.Count > 0 || result.Handlers.Count > 0 || result.Behaviors.Count > 0 || result.Conventions.Count > 0 ||
                     nonTestProfiles.Any(p => HasTech(p, "MediatR") || HasTech(p, "Wolverine"));
        var isClean = (result.HasConfiguredLayers || LayerModelConfidence.IsAsserted(result.Projects)) &&
                      nonTestProjects.Any(p => string.Equals(p.Layer, "Domain", StringComparison.OrdinalIgnoreCase)) &&
                      nonTestProjects.Any(p => string.Equals(p.Layer, "Application", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Layer, "Infrastructure", StringComparison.OrdinalIgnoreCase));
        (bool Cond, string Label)[] styles = [
            (isMicro, MicroservicesStyle), (!isMicro && HasModularMonolithSignals(result, nonTestProjects), "Modular Monolith"),
            (isClean, "Clean Architecture"), (isCqrs, "CQRS / Mediator"),
            (!isCqrs && !isClean && HasLayeredNTierSignals(result, nonTestProjects, nonTestProfiles), "Layered / N-Tier"),
            (result.SystemEntrypoints.Any(e => e.Kind == SystemEntrypointKind.MessageConsumer) ||
             result.IntegrationFlows.Any(f => f.Kind == IntegrationFlowKind.IntegrationEvent) ||
             nonTestProfiles.Any(p => p.MessageConsumerCount > 0 || HasTech(p, "MassTransit") || HasTech(p, "CAP") ||
                                      HasTech(p, "RabbitMQ") || HasTech(p, "Kafka") || HasTech(p, "Azure Service Bus")), "Event-Driven"),
            (nonTestProfiles.Any(p => HasTech(p, "Minimal API")) || result.SystemEntrypoints.Any(e =>
                e.Kind == SystemEntrypointKind.Http && (e.Name.StartsWith("Map", StringComparison.Ordinal) || e.Name.Contains(".Map", StringComparison.Ordinal))), "Minimal API"),
            (hasMvcControllers, "MVC / Controllers"),
            (result.SystemEntrypoints.Any(e => e.Kind == SystemEntrypointKind.Grpc) || nonTestProfiles.Any(p => p.GrpcEndpointCount > 0), "gRPC Services"),
            (result.SystemEntrypoints.Any(e => e.Kind is SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage) || nonTestProfiles.Any(p => HasTech(p, "Blazor") || HasTech(p, "Razor Pages")), "Blazor / Razor UI"),
            (result.SystemEntrypoints.Any(e => e.Kind == SystemEntrypointKind.Worker) || nonTestProfiles.Any(p => p.WorkerCount > 0 || p.RuntimeRole == ServiceRuntimeRole.Worker), "Background Workers"),
        ];
        return styles.Where(s => s.Cond).Select(s => s.Label).ToList();
    }
    private static ServiceRuntimeRole ClassifyRole(SystemEntrypointDiscovery.Context context, ProjectInfo project, TestProjectInfo? testProj,
        List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> projFiles, int http, int grpc, int worker, int consumer, int blazor, int razor) {
        if (testProj is not null || context.IsTestProject(project)) return ServiceRuntimeRole.Tests;
        if ((!string.IsNullOrEmpty(project.Sdk) && project.Sdk.Contains("Aspire", StringComparison.OrdinalIgnoreCase)) ||
            HasPkgPrefix(project, "Aspire.Hosting") || AnyCodeToken(projFiles, "DistributedApplication.CreateBuilder"))
            return ServiceRuntimeRole.Orchestrator;
        var hasUiSdk = (!string.IsNullOrEmpty(project.Sdk) && (project.Sdk.Contains("BlazorWebAssembly", StringComparison.OrdinalIgnoreCase) || project.Sdk.Contains("WindowsDesktop", StringComparison.OrdinalIgnoreCase))) ||
                       string.Equals(project.OutputType, "WinExe", StringComparison.OrdinalIgnoreCase) || UiPackages.Any(p => HasPkgPrefix(project, p));
        if (hasUiSdk || ((blazor > 0 || razor > 0) && ((http == 0 && grpc == 0) || HasAnyToken(project.Name, UiNameTokens)))) return ServiceRuntimeRole.Ui;
        if (string.Equals(project.Sdk, "Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase) ||
            ((worker > 0 || consumer > 0) && http == 0 && grpc == 0 && IsExecutableHost(project, projFiles)))
            return ServiceRuntimeRole.Worker;
        // Endpoints mapped in a plain class library (modular-monolith modules, Aspire ServiceDefaults' health endpoints) are
        // served by whichever host references it; the library is not a runnable API.
        return string.Equals(project.Sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ||
               ((http > 0 || grpc > 0) && IsExecutableHost(project, projFiles))
            ? ServiceRuntimeRole.Api : ServiceRuntimeRole.Library;
    }
    private static List<string> DetectTechnologies(SystemEntrypointDiscovery.Context context, ProjectInfo project, TestProjectInfo? testProj,
        List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> projFiles,
        List<SystemEntrypointInfo> projEps, List<CqrsRequest> projReqs, List<DbContextInfo> projDbs, List<ValidatorInfo> projVals,
        int http, int blazor, int razor) {
        var tech = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projUsings = new HashSet<string>(StringComparer.Ordinal);
        var hasHub = false;
        foreach (var (_, scan, _) in projFiles) {
            foreach (var u in scan.Usings) projUsings.Add(u.Target);
            if (!hasHub && scan.Classes.Any(c => c.BaseRawNames.Contains("Hub"))) hasHub = true;
        }
        bool UsingExact(string ns) => projUsings.Contains(ns);
        bool UsingPfx(string pfx) => projUsings.Any(u => u.StartsWith(pfx, StringComparison.Ordinal));
        var tokenHits = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool AnyTok(params string[] tokens) => tokens.Any(t => tokenHits.TryGetValue(t, out var h) ? h : (tokenHits[t] = AnyCodeToken(projFiles, t)));
        foreach (var r in StandardTechRules)
            if ((r.PkgPrefixes?.Any(p => HasPkgPrefix(project, p)) ?? false) || (r.PkgExact?.Any(p => HasPkgExact(project, p)) ?? false) ||
                (r.PkgContains?.Any(p => HasPkgContains(project, p)) ?? false) || (r.UsingExact?.Any(UsingExact) ?? false) ||
                (r.UsingPrefixes?.Any(UsingPfx) ?? false) || (r.Tokens is not null && AnyTok(r.Tokens)))
                tech.Add(r.Name);
        if ((!string.IsNullOrEmpty(project.Sdk) && project.Sdk.Contains("Aspire", StringComparison.OrdinalIgnoreCase)) ||
            HasPkgPrefix(project, "Aspire.") || AnyTok("DistributedApplication.CreateBuilder", "AddServiceDefaults")) tech.Add(".NET Aspire");
        if (string.Equals(project.Sdk, "Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) || HasPkgPrefix(project, "Microsoft.AspNetCore.") ||
            http > 0 || blazor > 0 || razor > 0 || AnyTok("WebApplication.CreateBuilder", "ControllerBase")) tech.Add("ASP.NET Core");
        if (projEps.Any(e => e.Kind == SystemEntrypointKind.Http && (e.Name.StartsWith("Map", StringComparison.Ordinal) || e.Name.Contains(".Map", StringComparison.Ordinal))) ||
            projFiles.Any(f => f.File.Code.Contains(".Map", StringComparison.Ordinal) && MinimalApiMapVerbs.Any(v => ApiEndpointDiscovery.ContainsMaskedToken(f.File.Code, f.Mask, 0, f.File.Code.Length, v))))
            tech.Add("Minimal API");
        if (projEps.Any(e => e.Kind == SystemEntrypointKind.Grpc)) tech.Add("gRPC");
        if (razor > 0) tech.Add("Razor Pages");
        if (blazor > 0 || (!string.IsNullOrEmpty(project.Sdk) && project.Sdk.Contains("Blazor", StringComparison.OrdinalIgnoreCase)) ||
            HasPkgPrefix(project, "Microsoft.AspNetCore.Components") || AnyTok("MapRazorComponents")) tech.Add("Blazor");
        if (hasHub || HasPkgPrefix(project, "Microsoft.AspNetCore.SignalR") || AnyTok("AddSignalR", "MapHub<")) tech.Add("SignalR");
        var hasEf6 = HasPkgExact(project, "EntityFramework") || UsingExact("System.Data.Entity");
        if (hasEf6) tech.Add("Entity Framework 6");
        if (HasPkgPrefix(project, "Microsoft.EntityFrameworkCore") || (!hasEf6 && projDbs.Count > 0) || UsingPfx("Microsoft.EntityFrameworkCore")) tech.Add("EF Core");
        if (context.Result.DataStores.Any(d => d.Kind == DataStoreKind.AdoNet && string.Equals(d.ProjectName, project.Name, StringComparison.OrdinalIgnoreCase))) tech.Add("ADO.NET");
        if (HasPkgPrefix(project, "MediatR") || UsingExact("MediatR") ||
            (projReqs.Count > 0 && context.Result.Conventions.Contains(MediatorConventions.MediatorName) && projReqs.Any(r => r.ViaMarker is null))) tech.Add("MediatR");
        if (HasPkgPrefix(project, "Wolverine") || UsingPfx("Wolverine") || projReqs.Any(r => string.Equals(r.ViaMarker, MediatorConventions.WolverineName, StringComparison.Ordinal))) tech.Add("Wolverine");
        if (HasPkgPrefix(project, "FluentValidation") || projVals.Count > 0 || UsingPfx("FluentValidation")) tech.Add("FluentValidation");
        if (testProj is not null) foreach (var s in testProj.Frameworks.Concat(testProj.MockingLibraries).Concat(testProj.AssertionLibraries)) tech.Add(s);
        return tech.OrderBy(t => t, StringComparer.Ordinal).ToList();
    }
    private static List<string> SelectEntryFiles(string rootPath, List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> projFiles,
        List<SystemEntrypointInfo> projEps, List<DbContextInfo> projDbs, List<CqrsRequest> projReqs, List<HandlerInfo> projHandlers) {
        var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void AddScore(string? p, int delta) { if (!string.IsNullOrWhiteSpace(p)) { var n = p.Replace('\\', '/'); scores[n] = scores.GetValueOrDefault(n) + delta; } }
        foreach (var (file, scan, _) in projFiles) {
            var rel = Path.GetRelativePath(rootPath, file.Path).Replace(Path.DirectorySeparatorChar, '/');
            var fn = Path.GetFileName(rel);
            AddScore(rel, string.Equals(fn, "Program.cs", StringComparison.OrdinalIgnoreCase) ? 10_000
                : string.Equals(fn, "Startup.cs", StringComparison.OrdinalIgnoreCase) ? 9_000
                : fn.Contains("DependencyInjection", StringComparison.OrdinalIgnoreCase) || fn.EndsWith("Extensions.cs", StringComparison.OrdinalIgnoreCase) ? 1_200 : 0);
            AddScore(rel, scan.Classes.Count + scan.InterfaceDecls.Count);
        }
        var scoredEps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in projEps) {
            if (ep.Location is null) continue;
            var n = ep.Location.File.Replace('\\', '/');
            AddScore(n, scoredEps.Add(n) ? ep.Kind switch { SystemEntrypointKind.Http or SystemEntrypointKind.Grpc => 5_200, SystemEntrypointKind.Worker or SystemEntrypointKind.MessageConsumer => 5_100, _ => 4_800 } : 10);
        }
        void ScoreUnique(IEnumerable<SourceLocation?> locs, int w) {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var loc in locs) if (loc is not null && seen.Add(loc.File.Replace('\\', '/'))) AddScore(loc.File, w);
        }
        ScoreUnique(projDbs.Select(c => c.Location), 3_000);
        ScoreUnique(projHandlers.Select(h => h.Location), 1_500);
        ScoreUnique(projReqs.Select(r => r.Location), 1_400);
        return scores.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Take(MaxEntryFiles).Select(kv => kv.Key).ToList();
    }
    private static Dictionary<string, HashSet<string>> CollectPublishedEventsByProject(SystemEntrypointDiscovery.Context context) {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Record(string? proj, string ev) {
            if (!string.IsNullOrWhiteSpace(proj) && !string.IsNullOrWhiteSpace(ev) && !context.IsTestProject(proj))
                (map.TryGetValue(proj, out var s) ? s : (map[proj] = new(StringComparer.Ordinal))).Add(ev);
        }
        foreach (var h in context.GetPublishedEvents()) Record(h.ProjectName, h.ResolvedFullName ?? h.EventSimpleName);
        foreach (var s in context.Result.DispatchCallSites) if (!s.IsTestProject && s.TargetKind == DispatchTargetKind.Notification) Record(s.ProjectName, s.TargetFullName);
        foreach (var h in context.Result.Handlers) foreach (var pub in h.PublishedNotifications) Record(h.ProjectName, pub);
        foreach (var nh in context.Result.NotificationHandlers) foreach (var pub in nh.PublishedNotifications) Record(nh.ProjectName, pub);
        return map;
    }
    private static bool IsTestProject(ProjectInfo p, IReadOnlyList<ServiceProfileInfo> profiles)
        => string.Equals(p.Layer, "Tests", StringComparison.OrdinalIgnoreCase) ||
           profiles.FirstOrDefault(sp => string.Equals(sp.ProjectName, p.Name, StringComparison.OrdinalIgnoreCase))?.RuntimeRole == ServiceRuntimeRole.Tests;
    private static bool HasModularMonolithSignals(AnalysisResult result, List<ProjectInfo> nonTest) {
        var mods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void ScanSegs(string[] segs) { for (var i = 0; i < segs.Length - 1; i++) if (ModuleTokens.Contains(segs[i], StringComparer.OrdinalIgnoreCase)) mods.Add(segs[i + 1]); }
        foreach (var p in nonTest) {
            ScanSegs(p.Name.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries));
            if (!string.IsNullOrWhiteSpace(result.RootPath) && !string.IsNullOrWhiteSpace(p.DirectoryPath))
                ScanSegs(Path.GetRelativePath(result.RootPath, p.DirectoryPath).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries));
        }
        if (mods.Count >= 2) return true;
        if (result.DbContexts.Where(c => !string.IsNullOrWhiteSpace(c.ProjectName) && nonTest.Any(p => string.Equals(p.Name, c.ProjectName, StringComparison.OrdinalIgnoreCase)))
                .Select(c => c.ProjectName!).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2) return true;
        return result.Requests.Select(r => r.Namespace).Concat(result.DbContexts.Select(d => d.Namespace)).Where(ns => !string.IsNullOrWhiteSpace(ns))
            .Select(ns => { var parts = ns.Split('.', StringSplitOptions.RemoveEmptyEntries); for (var i = 0; i < parts.Length - 1; i++) if (ModuleTokens.Contains(parts[i], StringComparer.OrdinalIgnoreCase)) return parts[i + 1]; return null; })
            .Where(m => m is not null).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2;
    }
    private static bool HasLayeredNTierSignals(AnalysisResult result, List<ProjectInfo> nonTest, List<ServiceProfileInfo> profiles)
        => nonTest.Select(p => p.Layer).Where(LayerClassifier.IsConventionLayer).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2 ||
           (nonTest.Any(p => HasAnyToken(p.Name, ServiceTierTokens)) && (nonTest.Any(p => HasAnyToken(p.Name, DataTierTokens)) || result.DbContexts.Count > 0)) ||
           (profiles.Any(p => p.RuntimeRole is ServiceRuntimeRole.Api or ServiceRuntimeRole.Ui or ServiceRuntimeRole.Worker) && profiles.Any(p => p.RuntimeRole == ServiceRuntimeRole.Library)) ||
           result.SystemEntrypoints.Any(e => e.CalledServices.Count > 0 && (e.TouchedDbContexts.Count > 0 || result.DbContexts.Count > 0));
    private static bool HasControllerSourceSignal(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask)
        => scan.Classes.Any(d => !d.IsAbstract && d.BaseRawNames.Any(b => b is "ControllerBase" or "Controller" or "ApiController" or "BaseController")) ||
           ApiEndpointDiscovery.ContainsMaskedToken(file.Code, mask, 0, file.Code.Length, ".MapControllers(") ||
           ApiEndpointDiscovery.ContainsMaskedToken(file.Code, mask, 0, file.Code.Length, ".MapControllerRoute(") ||
           ApiEndpointDiscovery.ContainsMaskedToken(file.Code, mask, 0, file.Code.Length, ".MapDefaultControllerRoute(");
    /// <summary>
    /// A project that can run on its own. Class libraries often contain <c>BackgroundService</c> or consumer classes that
    /// a separate host registers (Infrastructure projects, modular-monolith modules); those are not deployable workers.
    /// </summary>
    private static bool IsExecutableHost(ProjectInfo project, List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> projFiles) {
        if (string.Equals(project.OutputType, "Exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(project.OutputType, "WinExe", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(project.Sdk) && (project.Sdk.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ||
            project.Sdk.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase))) return true;
        if (HasPkgPrefix(project, "Microsoft.NET.Sdk.Functions") || HasPkgPrefix(project, "Microsoft.Azure.Functions.Worker")) return true;
        return AnyCodeToken(projFiles, "Host.CreateDefaultBuilder") || AnyCodeToken(projFiles, "Host.CreateApplicationBuilder") ||
               AnyCodeToken(projFiles, "WebApplication.CreateBuilder") || AnyCodeToken(projFiles, "ServiceBase.Run") ||
               projFiles.Any(f => f.Scan.Classes.Any(c => c.Name == "Program") && MainMethodToken(f.File.Code, f.Mask));
    }
    private static bool MainMethodToken(string code, SourceMask mask)
        => ContainsWordToken(code, mask, "void Main") || ContainsWordToken(code, mask, "Task Main") || ContainsWordToken(code, mask, "int Main") ||
           ContainsWordToken(code, mask, "Task<int> Main");
    private static bool AnyCodeToken(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> projFiles, string token)
        => projFiles.Any(f => ContainsWordToken(f.File.Code, f.Mask, token));
    private static bool ContainsWordToken(string code, SourceMask mask, string token) {
        if (token.Length == 0 || code.Length < token.Length) return false;
        bool checkStart = IsIdentChar(token[0]), checkEnd = IsIdentChar(token[^1]);
        for (var start = 0; start < code.Length;) {
            var idx = code.IndexOf(token, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            var end = idx + token.Length;
            if ((!checkStart || idx == 0 || !IsIdentChar(code[idx - 1])) && (!checkEnd || end >= code.Length || !IsIdentChar(code[end])) && mask.IsCode(idx))
                return true;
            start = idx + 1;
        }
        return false;
    }
    private static Dictionary<string, List<T>> GroupByProj<T>(IEnumerable<T> items, Func<T, string> selector)
        => items.GroupBy(selector, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    private static bool IsIdentChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
    private static bool HasAnyToken(string name, string[] tokens) => name.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries).Any(seg => tokens.Contains(seg, StringComparer.OrdinalIgnoreCase));
    private static bool HasTech(ServiceProfileInfo p, string tech) => p.Technologies.Contains(tech, StringComparer.OrdinalIgnoreCase);
    private static bool HasPkgPrefix(ProjectInfo p, string pfx) => p.PackageReferences.Any(x => x.StartsWith(pfx, StringComparison.OrdinalIgnoreCase));
    private static bool HasPkgExact(ProjectInfo p, string name) => p.PackageReferences.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
    private static bool HasPkgContains(ProjectInfo p, string sub) => p.PackageReferences.Any(x => x.Contains(sub, StringComparison.OrdinalIgnoreCase));
}
