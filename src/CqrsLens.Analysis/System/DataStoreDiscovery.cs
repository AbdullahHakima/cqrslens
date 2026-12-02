using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Discovers persistence boundaries and entities across EF Core, EF6, Dapper, Linq2Db, MongoDB, NHibernate, ADO.NET, Redis, Cosmos DB, and Document DBs.</summary>
internal static partial class DataStoreDiscovery {
    [GeneratedRegex(@"\.\s*(?:QueryAsync|QueryFirstAsync|QueryFirstOrDefaultAsync|QuerySingleAsync|QuerySingleOrDefaultAsync|Query|QueryFirst|QueryFirstOrDefault|QuerySingle|QuerySingleOrDefault|ReadAsync|Read|GetAsync|Get|InsertAsync|Insert|UpdateAsync|Update|DeleteAsync|Delete)\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DapperGenericCallRegex();

    [GeneratedRegex(@"\.\s*(?:ExecuteAsync|ExecuteScalarAsync|QueryMultipleAsync|Execute|ExecuteScalar|QueryMultiple|QueryAsync|QueryFirst|QuerySingle)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DapperMethodCallRegex();

    [GeneratedRegex(@"(?:ITable|GetTable)\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex Linq2DbTableRegex();

    [GeneratedRegex(@"(?:IMongoCollection|GetCollection)\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>(?:\s*\(\s*@?""(?<collection>[A-Za-z_][A-Za-z0-9_.\-]{0,60})"")?", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MongoCollectionRegex();

    [GeneratedRegex(@"\.\s*(?:Query|QueryOver|Get|GetAsync|Load|LoadAsync)\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex GenericEntityQueryRegex();

    [GeneratedRegex(@"\.\s*(?:ReadItemAsync|UpsertItemAsync|CreateItemAsync|ReplaceItemAsync|GetItemQueryIterator|GetItemLinqQueryable)\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CosmosMethodRegex();

    [GeneratedRegex(@"\b(?:FROM|JOIN|INTO|UPDATE)\s+(?:\[|""|`)?(?:[A-Za-z_]\w*\s*\.\s*(?:\[|""|`)?)?(?<table>[A-Za-z_][A-Za-z0-9_]{1,60})(?:\]|""|`)?", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SqlTableRegex();

    [GeneratedRegex(@"\b(?:SELECT|INSERT|UPDATE|DELETE|MERGE)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SqlVerbRegex();
    private static readonly HashSet<string> IgnoredEntities = new(StringComparer.OrdinalIgnoreCase) {
        "object", "string", "bool", "boolean", "byte", "sbyte", "short", "ushort", "int", "int32", "int64", "uint", "long", "ulong",
        "float", "double", "decimal", "char", "nint", "nuint", "dynamic", "void", "unit", "guid", "datetime", "datetimeoffset", "dateonly",
        "timeonly", "timespan", "uri", "task", "valuetask", "bsondocument", "jobject", "jtoken", "jarray", "jsonelement", "jsonnode",
        "jsonobject", "jsondocument", "xmldocument", "xdocument", "datatable", "datarow", "dataset", "expandoobject", "dictionary",
        "keyvaluepair", "baseentity", "entity", "ientity", "ientitykey",
    };
    private static readonly string[] NonEntitySuffixes = [
        "Service", "Services", "Repository", "Repositories", "Repo", "Controller", "Handler", "Validator", "Middleware", "Options",
        "Settings", "Config", "Exception", "EventArgs", "Attribute", "Factory", "Provider", "Builder", "Client", "Manager", "Helper",
        "Extensions", "Processor", "Worker", "Consumer", "Command", "Query",];
    private static readonly HashSet<string> SqlStopWords = new(StringComparer.OrdinalIgnoreCase) {
        "select", "from", "where", "set", "values", "into", "join", "inner", "left", "right", "outer", "cross", "on", "as", "and",
        "or", "not", "null", "dual", "top", "deleted", "inserted", "output", "using", "when", "then", "else", "end", "case", "group",
        "order", "by", "having", "distinct", "limit", "offset", "fetch", "next", "only", "rows", "row", "openjson", "information_schema",
        "sys", "temp", "cte", "cache", "error", "data",
    };

    private sealed class ProjectCapabilities {
        public ProjectInfo Project { get; init; } = null!;
        public bool IsEf6, UsesDapper, UsesLinq2Db, UsesMongoDb, UsesNHibernate, UsesRedis, UsesCosmos, UsesMarten, UsesRaven, UsesSqlClient;
        public string? PrimaryDbProvider;
    }
    internal static void Discover(SystemEntrypointDiscovery.Context context) {
        ArgumentNullException.ThrowIfNull(context);
        var result = context.Result;
        var storesByKey = new Dictionary<(string Project, DataStoreKind Kind, string Name), DataStoreInfo>();
        DataStoreInfo GetOrAddStore(string proj, DataStoreKind kind, string tech, string name, string? provider, SourceLocation? loc) {
            var key = (proj, kind, name);
            if (storesByKey.TryGetValue(key, out var existing)) { existing.Provider ??= provider; existing.Location ??= loc; return existing; }
            return storesByKey[key] = new DataStoreInfo { Name = name, Kind = kind, Technology = tech, Provider = provider, ProjectName = string.IsNullOrEmpty(proj) ? null : proj, Location = loc };
        }
        var filesByProject = context.ParsedFiles.Where(e => !context.IsTestProject(e.File.ProjectName) && !string.IsNullOrWhiteSpace(e.File.ProjectName))
            .GroupBy(e => e.File.ProjectName!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var capsByProject = new Dictionary<string, ProjectCapabilities>(StringComparer.OrdinalIgnoreCase);
        foreach (var proj in result.Projects)
            if (!context.IsTestProject(proj.Name)) capsByProject[proj.Name] = BuildCapabilities(proj, filesByProject.GetValueOrDefault(proj.Name));
        foreach (var ctx in result.DbContexts) {
            var projName = ctx.ProjectName ?? "";
            capsByProject.TryGetValue(projName, out var caps);
            var isEf6 = caps?.IsEf6 ?? false;
            var store = GetOrAddStore(projName, isEf6 ? DataStoreKind.Ef6 : DataStoreKind.EfCore, isEf6 ? "EF6" : "EF Core", ctx.Name, caps?.PrimaryDbProvider, ctx.Location);
            foreach (var s in ctx.DbSets) DeepSliceSyntax.AddUnique(store.Entities, CSharpScanner.SimpleName(s.Entity));
            foreach (var e in ctx.Entities) DeepSliceSyntax.AddUnique(store.Entities, e.Name);
        }
        var linq2DbHosts = capsByProject.Values.Where(c => c.UsesLinq2Db).Select(c => c.Project.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        HashSet<string> linqHostSet = linq2DbHosts.ToHashSet(StringComparer.OrdinalIgnoreCase),
            dapperSet = capsByProject.Values.Where(c => c.UsesDapper).Select(c => c.Project.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            mongoSet = capsByProject.Values.Where(c => c.UsesMongoDb).Select(c => c.Project.Name).ToHashSet(StringComparer.OrdinalIgnoreCase),
            nhSet = capsByProject.Values.Where(c => c.UsesNHibernate).Select(c => c.Project.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var defaultLinqHost = linq2DbHosts.Count == 1 ? linq2DbHosts[0] : null;
        Dictionary<string, string?> lCache = new(StringComparer.OrdinalIgnoreCase), dCache = new(StringComparer.OrdinalIgnoreCase),
            mCache = new(StringComparer.OrdinalIgnoreCase), nCache = new(StringComparer.OrdinalIgnoreCase);
        string? Reach(string proj, IReadOnlySet<string> hosts, Dictionary<string, string?> cache)
            => string.IsNullOrWhiteSpace(proj) || hosts.Count == 0 ? null : cache.TryGetValue(proj, out var hit) ? hit : (cache[proj] = FindReachableHostProject(context, proj, hosts));
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file)) continue;
            var projName = file.ProjectName ?? "";
            capsByProject.TryGetValue(projName, out var caps);
            var provider = caps?.PrimaryDbProvider;
            bool uLinq = HasUsing(scan, "LinqToDB"), uDapper = HasUsing(scan, "Dapper"), uMongo = HasUsing(scan, "MongoDB"),
                 uNh = HasUsing(scan, "NHibernate"), uRedis = HasUsing(scan, "StackExchange.Redis"),
                 uCosmos = HasUsing(scan, "Microsoft.Azure.Cosmos"), uMarten = HasUsing(scan, "Marten"),
                 uRaven = HasUsing(scan, "Raven.Client"), uSysData = HasSystemDataUsing(scan);
            var linqHost = Reach(projName, linqHostSet, lCache) ?? (uLinq ? projName : defaultLinqHost);
            bool cLinq = linqHost is not null && (uLinq || ContainsAny(file.Code, "DataConnection", "GetTable", "ITable<", "IDataProvider", "INopDataProvider", "IRepository<", "IReadOnlyRepository<")),
                 cDapper = (uDapper || caps?.UsesDapper == true || Reach(projName, dapperSet, dCache) is not null) && (uDapper || ContainsAny(file.Code, "SqlMapper", "QueryAsync", "QueryFirst", "QuerySingle", "QueryMultiple", "ExecuteAsync", "ExecuteScalar")),
                 cMongo = (uMongo || caps?.UsesMongoDb == true || Reach(projName, mongoSet, mCache) is not null) ? ContainsAny(file.Code, "IMongoCollection", "IMongoDatabase", "IMongoClient", "MongoClient", "GetCollection") : ContainsAny(file.Code, "IMongoCollection", "IMongoDatabase", "IMongoClient"),
                 cNh = (uNh || caps?.UsesNHibernate == true || Reach(projName, nhSet, nCache) is not null) && (uNh || ContainsAny(file.Code, "ISessionFactory", "IStatelessSession", "QueryOver")),
                 cRedis = ContainsAny(file.Code, "IConnectionMultiplexer", "IRedisCacheClient") || ((uRedis || caps?.UsesRedis == true) && file.Code.Contains("IDatabase", StringComparison.Ordinal)),
                 cCosmos = file.Code.Contains("CosmosClient", StringComparison.Ordinal) || ((uCosmos || caps?.UsesCosmos == true) && ContainsAny(file.Code, "ReadItemAsync", "UpsertItemAsync", "CreateItemAsync", "GetItemQueryIterator")),
                 cMarten = (uMarten || caps?.UsesMarten == true) && ContainsAny(file.Code, "IDocumentSession", "IQuerySession", "DocumentStore"),
                 cRaven = (uRaven || caps?.UsesRaven == true) && ContainsAny(file.Code, "IDocumentStore", "IDocumentSession", "IAsyncDocumentSession"),
                 cAdo = HasAdoSignals(file.Code, uSysData || caps?.UsesSqlClient == true);
            if (!cLinq && !cDapper && !cMongo && !cNh && !cRedis && !cCosmos && !cMarten && !cRaven && !cAdo) continue;
            foreach (var decl in scan.Classes) {
                if (context.DbContextsByFullName.ContainsKey(decl.FullName)) continue;
                var bodyEnd = decl.BodySpan.End > decl.BodySpan.Start ? Math.Min(file.Code.Length, decl.BodySpan.End) : Math.Min(file.Code.Length, decl.DeclarationIndex + 300);
                var spanStart = Math.Min(Math.Max(0, decl.DeclarationIndex), bodyEnd);
                var rawSpan = file.Code[spanStart..bodyEnd];
                var maskedSpan = mask.CodeOnly(spanStart, bodyEnd - spanStart);
                var loc = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex);
                SystemEntrypointDiscovery.ClassDataAccess? access = null;
                void Emit(string hostProj, DataStoreKind kind, string tech, string? prov, List<string>? ents) {
                    var store = GetOrAddStore(hostProj, kind, tech, FormatStoreName(tech, hostProj), prov, loc);
                    access ??= context.GetOrCreateClassDataAccess(decl);
                    DeepSliceSyntax.AddUnique(access.DataStores, store.Name);
                    if (ents is null) return;
                    foreach (var e in ents) { DeepSliceSyntax.AddUnique(access.Entities, e); DeepSliceSyntax.AddUnique(store.Entities, e); }
                }
                List<string> EntitiesFor(Regex rx, bool withSql = false, bool mongo = false, bool genericRepo = false) {
                    var entities = new List<string>();
                    if (mongo) ExtractMongoEntities(maskedSpan, rawSpan, context, decl, entities);
                    else ExtractEntities(rx, maskedSpan, context, decl, entities);
                    if (genericRepo) ExtractGenericRepositoryEntities(maskedSpan, context, decl, entities);
                    if (withSql) ExtractSqlTableNames(rawSpan, entities);
                    return entities;
                }
                var matchedSqlOrm = false;
                if (cLinq && linqHost is not null) {
                    var hasDirect = decl.BaseRawNames.Contains("DataConnection", StringComparer.Ordinal) || ContainsAny(maskedSpan, "DataConnection", "GetTable", "ITable<", "INopDataProvider") || (uLinq && maskedSpan.Contains("IDataProvider", StringComparison.Ordinal));
                    var hasRepo = ContainsAny(maskedSpan, "IRepository<", "IReadOnlyRepository<");
                    var entities = (hasDirect || hasRepo) ? EntitiesFor(Linq2DbTableRegex(), withSql: hasDirect, genericRepo: true) : new List<string>();
                    if (hasDirect || entities.Count > 0) {
                        capsByProject.TryGetValue(linqHost, out var hostCaps);
                        Emit(linqHost, DataStoreKind.Linq2Db, "Linq2Db", hostCaps?.PrimaryDbProvider ?? provider, entities);
                        matchedSqlOrm = true;
                    }
                }
                if (cDapper && (uDapper || ContainsAny(maskedSpan, "SqlMapper", "QueryAsync", "QueryFirst", "QuerySingle", "QueryMultiple") || (caps?.UsesDapper == true && ContainsAny(maskedSpan, "ExecuteAsync", "ExecuteScalar"))) &&
                    (DeepSliceSyntax.SafeIsMatch(DapperMethodCallRegex(), maskedSpan) || DeepSliceSyntax.SafeIsMatch(DapperGenericCallRegex(), maskedSpan))) {
                    Emit(projName, DataStoreKind.Dapper, "Dapper", provider, EntitiesFor(DapperGenericCallRegex(), withSql: true));
                    matchedSqlOrm = true;
                }
                if (cMongo && (ContainsAny(maskedSpan, "IMongoCollection", "IMongoDatabase", "IMongoClient", "MongoClient") || (uMongo && maskedSpan.Contains("GetCollection", StringComparison.Ordinal))))
                    Emit(projName, DataStoreKind.MongoDb, "MongoDB", "MongoDB", EntitiesFor(MongoCollectionRegex(), mongo: true));
                if (cNh && (ContainsAny(maskedSpan, "ISessionFactory", "IStatelessSession", "QueryOver") || (uNh && ContainsAny(maskedSpan, "ISession", ".Query<", ".Get<", ".Load<"))))
                {
                    Emit(projName, DataStoreKind.NHibernate, "NHibernate", provider, EntitiesFor(GenericEntityQueryRegex()));
                    matchedSqlOrm = true;
                }
                if (cRedis && (ContainsAny(maskedSpan, "IConnectionMultiplexer", "IRedisCacheClient") || ((uRedis || caps?.UsesRedis == true) && maskedSpan.Contains("IDatabase", StringComparison.Ordinal))))
                    Emit(projName, DataStoreKind.Redis, "Redis", "Redis", null);
                if (cCosmos && (maskedSpan.Contains("CosmosClient", StringComparison.Ordinal) || ((uCosmos || caps?.UsesCosmos == true) && ContainsAny(maskedSpan, "ReadItemAsync", "UpsertItemAsync", "CreateItemAsync", "GetItemQueryIterator"))))
                    Emit(projName, DataStoreKind.CosmosDb, "Cosmos DB", "Cosmos DB", EntitiesFor(CosmosMethodRegex()));
                if (cMarten && ContainsAny(maskedSpan, "IDocumentSession", "IQuerySession", "DocumentStore"))
                    Emit(projName, DataStoreKind.DocumentDb, "Marten", "PostgreSQL", EntitiesFor(GenericEntityQueryRegex()));
                else if (cRaven && ContainsAny(maskedSpan, "IDocumentStore", "IDocumentSession", "IAsyncDocumentSession"))
                    Emit(projName, DataStoreKind.DocumentDb, "RavenDB", "RavenDB", EntitiesFor(GenericEntityQueryRegex()));
                if (cAdo && !matchedSqlOrm && !decl.IsAbstract && HasAdoSignals(maskedSpan, uSysData || caps?.UsesSqlClient == true)) {
                    var entities = new List<string>();
                    ExtractSqlTableNames(rawSpan, entities);
                    Emit(projName, DataStoreKind.AdoNet, "ADO.NET", InferAdoProvider(maskedSpan, provider), entities);
                }
            }
        }
        var nonEfByProj = storesByKey.Values.Where(s => s.Kind is not DataStoreKind.EfCore and not DataStoreKind.Ef6 && !string.IsNullOrEmpty(s.ProjectName))
            .GroupBy(s => s.ProjectName!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var proj in result.Projects) {
            if (context.IsTestProject(proj.Name)) continue;
            var reachLinq = FindReachableHostProject(context, proj.Name, linqHostSet);
            if (!string.IsNullOrWhiteSpace(reachLinq) && storesByKey.Values.FirstOrDefault(s => s.Kind == DataStoreKind.Linq2Db && string.Equals(s.ProjectName, reachLinq, StringComparison.OrdinalIgnoreCase)) is { } lq)
            { context.SetGenericRepoStoreForProject(proj.Name, lq.Name); continue; }
            if (nonEfByProj.TryGetValue(proj.Name, out var own) && own.Count == 1) { context.SetGenericRepoStoreForProject(proj.Name, own[0].Name); continue; }
            var refs = proj.ReferenceNames.Where(nonEfByProj.ContainsKey).SelectMany(r => nonEfByProj[r])
                .Where(s => s.Kind is DataStoreKind.Dapper or DataStoreKind.MongoDb or DataStoreKind.NHibernate or DataStoreKind.DocumentDb)
                .Select(s => s.Name).Distinct(StringComparer.Ordinal).ToList();
            if (refs.Count == 1) context.SetGenericRepoStoreForProject(proj.Name, refs[0]);
        }
        result.DataStores.AddRange(storesByKey.Values.OrderBy(d => d.Kind).ThenBy(d => d.Name, StringComparer.Ordinal).ThenBy(d => d.ProjectName ?? "", StringComparer.OrdinalIgnoreCase));
    }
    internal static bool TryResolveNonEfRepositoryEntity(SystemEntrypointDiscovery.Context context, string typeReference, CSharpScanner.ClassDecl? scopeDecl,
        string scopeNamespace, IReadOnlyList<UsingDirective> scopeUsings, IReadOnlyList<string> scopeContaining, out string? entityName, out string? storeName)
    {
        entityName = storeName = null;
        if (string.IsNullOrWhiteSpace(typeReference) || !typeReference.Contains('<', StringComparison.Ordinal)) return false;
        var m = DeepSliceSyntax.SafeMatch(DeepSliceSyntax.GenericRepositoryRegex(), typeReference);
        if (!m.Success) return false;
        var candidate = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
        if (!IsValidEntityCandidate(candidate, context, scopeDecl) || context.DbSetsByEntity.ContainsKey(candidate)) return false;
        var resolved = HandlerDbContextResolver.LookupInterfaceResolution(typeReference, scopeNamespace, scopeUsings, scopeContaining, context.Hierarchy, context.ResolutionBySignature, context.OpenResolutionByIdentity);
        if (resolved?.Implementation is not null && context.ClassByFullName.TryGetValue(resolved.Implementation, out var implDecl) && context.GetClassDataAccess(implDecl) is { DataStores.Count: > 0 } access)
        { (entityName, storeName) = (candidate, access.DataStores[0]); return true; }
        var scopeProj = scopeDecl is not null && context.FileByClass.TryGetValue(scopeDecl, out var entry) ? entry.File.ProjectName : null;
        if (context.GetGenericRepoStoreForProject(scopeProj) is { Length: > 0 } ps) { (entityName, storeName) = (candidate, ps); return true; }
        return false;
    }
    internal static void InspectMethodBody(SystemEntrypointDiscovery.Context context, SourceFile file, CSharpScanner.FileScan scan,
        CSharpScanner.ClassDecl? ownerClass, string maskedBody, int spanStart, int spanEnd, List<string> touchedDataStores, List<string> touchedEntities) {
        if (string.IsNullOrWhiteSpace(maskedBody) || context.Result.DataStores.Count == 0) return;
        var projName = file.ProjectName ?? "";
        var rawSpan = spanEnd > spanStart && spanStart >= 0 && spanEnd <= file.Code.Length ? file.Code[spanStart..spanEnd] : "";
        HashSet<string>? reachable = null;
        DataStoreInfo? FindStore(DataStoreKind kind) {
            var exact = context.Result.DataStores.FirstOrDefault(s => s.Kind == kind && string.Equals(s.ProjectName, projName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
            if (projName.Length == 0) return context.Result.DataStores.FirstOrDefault(s => s.Kind == kind);
            reachable ??= CollectReachableProjects(context, projName);
            return context.Result.DataStores.FirstOrDefault(s => s.Kind == kind && !string.IsNullOrWhiteSpace(s.ProjectName) && reachable.Contains(s.ProjectName));
        }
        void Check(DataStoreKind kind, bool cond, Regex? rx = null, bool sql = false, bool mongo = false, bool requireHitOrMethod = false) {
            if (!cond || FindStore(kind) is not { } store) return;
            var entities = new List<string>();
            if (mongo) ExtractMongoEntities(maskedBody, rawSpan, context, ownerClass, entities);
            else if (rx is not null) ExtractEntities(rx, maskedBody, context, ownerClass, entities);
            if (sql) ExtractSqlTableNames(rawSpan, entities);
            if (requireHitOrMethod && entities.Count == 0 && !DeepSliceSyntax.SafeIsMatch(DapperMethodCallRegex(), maskedBody)) return;
            DeepSliceSyntax.AddUnique(touchedDataStores, store.Name);
            foreach (var e in entities) DeepSliceSyntax.AddUnique(touchedEntities, e);
        }
        Check(DataStoreKind.Dapper, HasUsing(scan, "Dapper") || ContainsAny(maskedBody, "SqlMapper", "QueryAsync", "QueryFirst", "QuerySingle", "QueryMultiple", "ExecuteAsync", "ExecuteScalar"), DapperGenericCallRegex(), sql: true, requireHitOrMethod: true);
        Check(DataStoreKind.MongoDb, ContainsAny(maskedBody, "GetCollection", "IMongoCollection") || (HasUsing(scan, "MongoDB") && ContainsAny(maskedBody, "InsertOne", "Find")), mongo: true);
        Check(DataStoreKind.Linq2Db, ContainsAny(maskedBody, "GetTable", "ITable<") || (HasUsing(scan, "LinqToDB") && maskedBody.Contains("DataConnection", StringComparison.Ordinal)), Linq2DbTableRegex(), sql: true);
        Check(DataStoreKind.NHibernate, HasUsing(scan, "NHibernate") && ContainsAny(maskedBody, "Query", "QueryOver", ".Get", ".Load"), GenericEntityQueryRegex());
        Check(DataStoreKind.AdoNet, HasAdoSignals(maskedBody, HasSystemDataUsing(scan)), sql: true);
        Check(DataStoreKind.CosmosDb, ContainsAny(maskedBody, "ReadItemAsync", "UpsertItemAsync", "CreateItemAsync", "GetItemQueryIterator"), CosmosMethodRegex());
        Check(DataStoreKind.Redis, (HasUsing(scan, "StackExchange.Redis") || maskedBody.Contains("IConnectionMultiplexer", StringComparison.Ordinal)) && ContainsAny(maskedBody, "GetDatabase", "StringGet", "StringSet", "HashSet", "KeyDelete"));
        Check(DataStoreKind.DocumentDb, ContainsAny(maskedBody, ".Query<", ".LoadAsync<", ".Store("), GenericEntityQueryRegex());
    }
    internal static void FinalizeAccessors(SystemEntrypointDiscovery.Context context) {
        ArgumentNullException.ThrowIfNull(context);
        var result = context.Result;
        if (result.DataStores.Count == 0) return;
        var byName = result.DataStores.GroupBy(d => d.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        Dictionary<(string Name, string Project), DataStoreInfo> efByNameProj = new();
        Dictionary<string, DataStoreInfo?> efByUnique = new(StringComparer.Ordinal);
        foreach (var store in result.DataStores) {
            if (store.Kind is not (DataStoreKind.EfCore or DataStoreKind.Ef6)) continue;
            efByNameProj.TryAdd((store.Name, store.ProjectName ?? ""), store);
            efByUnique[store.Name] = efByUnique.ContainsKey(store.Name) ? null : store;
        }
        DataStoreInfo? ResolveEfStore(string dbFullName) {
            if (context.DbContextsByFullName.TryGetValue(dbFullName, out var ctx)) {
                if (efByNameProj.TryGetValue((ctx.Name, ctx.ProjectName ?? ""), out var scoped)) return scoped;
                if (efByUnique.TryGetValue(ctx.Name, out var unique) && unique is not null) return unique;
            }
            var shortCtx = CSharpScanner.SimpleName(dbFullName);
            return efByUnique.TryGetValue(shortCtx, out var uShort) && uShort is not null ? uShort : byName.TryGetValue(shortCtx, out var fb) && fb.Kind is DataStoreKind.EfCore or DataStoreKind.Ef6 ? fb : null;
        }
        foreach (var edge in result.FlowEdges) if (edge.Kind == FlowEdgeKind.HandlerToDbContext && ResolveEfStore(edge.To) is { } s) DeepSliceSyntax.AddUnique(s.AccessedBy, edge.From);
        foreach (var edge in result.ResolvedEdges) if (edge.Kind == FlowEdgeKind.HandlerToDbContextResolved && ResolveEfStore(edge.To) is { } s) DeepSliceSyntax.AddUnique(s.AccessedBy, edge.From);
        void RollupAccessor(string name, IReadOnlyList<string> dbs, IReadOnlyList<string> stores, IReadOnlyList<string> entities) {
            foreach (var db in dbs) if (ResolveEfStore(db) is { } efStore) DeepSliceSyntax.AddUnique(efStore.AccessedBy, name);
            foreach (var dsName in stores) {
                if (!byName.TryGetValue(dsName, out var store)) continue;
                DeepSliceSyntax.AddUnique(store.AccessedBy, name);
                if (stores.Count == 1 && dbs.Count == 0) foreach (var ent in entities) if (!ent.Contains('(', StringComparison.Ordinal)) DeepSliceSyntax.AddUnique(store.Entities, ent);
            }
        }
        foreach (var (svcName, eff) in result.ServiceClassEffects) RollupAccessor(svcName, eff.TouchedDbContexts, eff.TouchedDataStores, eff.TouchedEntities);
        foreach (var ep in result.SystemEntrypoints) RollupAccessor(ep.Name, ep.TouchedDbContexts, ep.TouchedDataStores, ep.TouchedEntities);
        foreach (var store in result.DataStores) { store.Entities.Sort(StringComparer.Ordinal); store.AccessedBy.Sort(StringComparer.Ordinal); }
    }
    private static ProjectCapabilities BuildCapabilities(ProjectInfo project, List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)>? projFiles)
    {
        bool PkgExact(string id) => project.PackageReferences.Any(p => p.Equals(id, StringComparison.OrdinalIgnoreCase));
        bool PkgPrefix(string pfx) => project.PackageReferences.Any(p => p.StartsWith(pfx, StringComparison.OrdinalIgnoreCase));
        bool PkgContains(string sub) => project.PackageReferences.Any(p => p.Contains(sub, StringComparison.OrdinalIgnoreCase));
        bool HasCode(string tok) => projFiles?.Any(f => f.Mask.ContainsCodeToken(tok)) == true;
        bool UsingPfx(string pfx) => projFiles?.Any(f => HasUsing(f.Scan, pfx)) == true;
        var provider = PkgPrefix("Npgsql") || PkgPrefix("Aspire.Npgsql") || HasCode("UseNpgsql") || HasCode("NpgsqlConnection") ? "PostgreSQL" :
            PkgContains("SqlServer") || PkgExact("Microsoft.Data.SqlClient") || PkgExact("System.Data.SqlClient") || HasCode("UseSqlServer") || HasCode("SqlConnection") ? "SQL Server" :
            PkgContains("Sqlite") || HasCode("UseSqlite") || HasCode("SqliteConnection") ? "SQLite" :
            PkgContains("MySql") || HasCode("UseMySql") || HasCode("MySqlConnection") ? "MySQL" :
            PkgContains("Oracle") || HasCode("OracleConnection") ? "Oracle" :
            PkgPrefix("MongoDB.") || UsingPfx("MongoDB") ? "MongoDB" : null;
        return new ProjectCapabilities {
            Project = project, IsEf6 = PkgExact("EntityFramework") || UsingPfx("System.Data.Entity"),
            UsesDapper = PkgPrefix("Dapper") || UsingPfx("Dapper"), UsesLinq2Db = PkgContains("linq2db") || UsingPfx("LinqToDB") || HasCode("LinqToDB."),
            UsesMongoDb = PkgPrefix("MongoDB.") || UsingPfx("MongoDB"), UsesNHibernate = PkgPrefix("NHibernate") || UsingPfx("NHibernate"),
            UsesRedis = PkgContains("Redis") || UsingPfx("StackExchange.Redis"),
            UsesCosmos = PkgPrefix("Microsoft.Azure.Cosmos") || UsingPfx("Microsoft.Azure.Cosmos"), UsesMarten = PkgPrefix("Marten") || UsingPfx("Marten"),
            UsesRaven = PkgPrefix("RavenDB.") || UsingPfx("Raven.Client"),
            UsesSqlClient = PkgExact("Microsoft.Data.SqlClient") || PkgExact("System.Data.SqlClient") || PkgPrefix("Npgsql") || PkgPrefix("Microsoft.Data.Sqlite") || PkgContains("MySql"),
            PrimaryDbProvider = provider,
        };
    }
    private static string? FindReachableHostProject(SystemEntrypointDiscovery.Context context, string? projectName, IReadOnlySet<string> candidateHosts) {
        if (string.IsNullOrWhiteSpace(projectName) || candidateHosts.Count == 0) return null;
        if (candidateHosts.Contains(projectName)) return projectName;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projectName };
        var queue = new Queue<string>();
        queue.Enqueue(projectName);
        var hits = new List<string>();
        while (queue.Count > 0) {
            if (!context.ProjectsByName.TryGetValue(queue.Dequeue(), out var p)) continue;
            foreach (var r in p.ReferenceNames) { if (!visited.Add(r)) continue; if (candidateHosts.Contains(r)) hits.Add(r); queue.Enqueue(r); }
        }
        return hits.OrderBy(h => h, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }
    private static HashSet<string> CollectReachableProjects(SystemEntrypointDiscovery.Context context, string startProject) {
        var reachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(startProject);
        while (queue.Count > 0)
            if (context.ProjectsByName.TryGetValue(queue.Dequeue(), out var p))
                foreach (var r in p.ReferenceNames) if (reachable.Add(r)) queue.Enqueue(r);
        return reachable;
    }
    private static bool HasUsing(CSharpScanner.FileScan scan, string prefix) => scan.Usings.Any(u => u.Target.StartsWith(prefix, StringComparison.Ordinal));
    private static bool HasSystemDataUsing(CSharpScanner.FileScan scan) => scan.Usings.Any(u => u.Target.StartsWith("System.Data", StringComparison.Ordinal) || u.Target.StartsWith("Microsoft.Data", StringComparison.Ordinal) || u.Target.StartsWith("Npgsql", StringComparison.Ordinal) || u.Target.StartsWith("MySql", StringComparison.Ordinal));
    private static bool ContainsAny(string text, params string[] tokens) => tokens.Any(t => text.Contains(t, StringComparison.Ordinal));
    private static string FormatStoreName(string technology, string projectName) => string.IsNullOrWhiteSpace(projectName) ? technology : $"{technology} ({projectName})";
    private static bool HasAdoSignals(string span, bool hasDataContextOrPkg)
        => ContainsAny(span, "SqlConnection", "NpgsqlConnection", "SqliteConnection", "MySqlConnection", "OracleConnection", "NpgsqlDataSource", "SqlCommand", "NpgsqlCommand", "SqliteCommand", "MySqlCommand") ||
           (hasDataContextOrPkg && ContainsAny(span, "ExecuteReader", "ExecuteNonQuery", "ExecuteScalar"));
    private static string? InferAdoProvider(string maskedSpan, string? projectProvider)
        => maskedSpan.Contains("Npgsql", StringComparison.Ordinal) ? "PostgreSQL" :
           maskedSpan.Contains("Sqlite", StringComparison.Ordinal) ? "SQLite" :
           maskedSpan.Contains("MySql", StringComparison.Ordinal) ? "MySQL" :
           maskedSpan.Contains("Oracle", StringComparison.Ordinal) ? "Oracle" :
           maskedSpan.Contains("SqlConnection", StringComparison.Ordinal) || maskedSpan.Contains("SqlCommand", StringComparison.Ordinal) ? projectProvider ?? "SQL Server" : projectProvider;
    private static void ExtractEntities(Regex regex, string maskedCode, SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? scopeDecl, List<string> target)
    {
        foreach (var m in DeepSliceSyntax.SafeMatches(regex, maskedCode)) {
            var entity = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
            if (IsValidEntityCandidate(entity, context, scopeDecl)) DeepSliceSyntax.AddUnique(target, entity);
        }
    }
    private static void ExtractGenericRepositoryEntities(string maskedCode, SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? scopeDecl, List<string> target)
    {
        foreach (var m in DeepSliceSyntax.SafeMatches(DeepSliceSyntax.GenericRepositoryRegex(), maskedCode)) {
            var entity = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
            if (IsValidEntityCandidate(entity, context, scopeDecl) && !context.DbSetsByEntity.ContainsKey(entity)) DeepSliceSyntax.AddUnique(target, entity);
        }
    }
    private static void ExtractMongoEntities(string maskedCode, string rawCode, SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? scopeDecl, List<string> target)
    {
        ExtractEntities(MongoCollectionRegex(), maskedCode, context, scopeDecl, target);
        if (string.IsNullOrEmpty(rawCode) || !rawCode.Contains("GetCollection", StringComparison.Ordinal)) return;
        foreach (var m in DeepSliceSyntax.SafeMatches(MongoCollectionRegex(), rawCode)) {
            var entity = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
            if (IsValidEntityCandidate(entity, context, scopeDecl)) DeepSliceSyntax.AddUnique(target, entity);
            else if (m.Groups["collection"].Success && !string.IsNullOrWhiteSpace(m.Groups["collection"].Value)) DeepSliceSyntax.AddUnique(target, m.Groups["collection"].Value.Trim());
        }
    }
    private static void ExtractSqlTableNames(string rawCode, List<string> target) {
        if (string.IsNullOrWhiteSpace(rawCode)) return;
        const int maxLit = 4096;
        for (var i = 0; i < rawCode.Length;) {
            var c = rawCode[i];
            if (c == '/' && i + 1 < rawCode.Length) {
                if (rawCode[i + 1] == '/') { var nl = rawCode.IndexOf('\n', i + 2); i = nl < 0 ? rawCode.Length : nl + 1; continue; }
                if (rawCode[i + 1] == '*') { var end = rawCode.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? rawCode.Length : end + 2; continue; }
            }
            if (c != '"') { i++; continue; }
            var isVerbatim = (i > 0 && rawCode[i - 1] == '@') || (i > 1 && rawCode[i - 1] == '$' && rawCode[i - 2] == '@');
            var quoteCount = 0;
            while (i + quoteCount < rawCode.Length && rawCode[i + quoteCount] == '"') quoteCount++;
            string? literal;
            if (quoteCount >= 3) {
                var contentStart = i + quoteCount;
                var endIdx = rawCode.IndexOf(new string('"', quoteCount), contentStart, StringComparison.Ordinal);
                if (endIdx < 0) break;
                literal = Math.Min(maxLit, endIdx - contentStart) is >= 10 and var len ? rawCode.Substring(contentStart, len) : null;
                i = endIdx + quoteCount;
            } else {
                int contentStart = i + 1, j = contentStart;
                if (isVerbatim) while (j < rawCode.Length) { if (rawCode[j] == '"') { if (j + 1 < rawCode.Length && rawCode[j + 1] == '"') { j += 2; continue; } break; } j++; }
                else while (j < rawCode.Length && rawCode[j] is not '\n' and not '\r') { if (rawCode[j] == '\\' && j + 1 < rawCode.Length) { j += 2; continue; } if (rawCode[j] == '"') break; j++; }
                literal = Math.Min(maxLit, j - contentStart) is >= 10 and var len ? rawCode.Substring(contentStart, len) : null;
                i = j < rawCode.Length ? j + 1 : rawCode.Length;
            }
            if (literal is null || !DeepSliceSyntax.SafeIsMatch(SqlVerbRegex(), literal)) continue;
            foreach (var tbl in DeepSliceSyntax.SafeMatches(SqlTableRegex(), literal)) {
                var table = tbl.Groups["table"].Value.Trim();
                if (table.Length >= 2 && !SqlStopWords.Contains(table) && !IgnoredEntities.Contains(table)) DeepSliceSyntax.AddUnique(target, table);
            }
        }
    }
    internal static bool IsValidEntityCandidate(string simpleName, SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl? scopeDecl) {
        if (string.IsNullOrWhiteSpace(simpleName) || simpleName.Length <= 1) return false;
        var trimmed = simpleName.TrimEnd('?', '[', ']');
        return trimmed.Length > 1 && !IgnoredEntities.Contains(trimmed) &&
               !(scopeDecl is not null && scopeDecl.TypeParameters.Contains(trimmed, StringComparer.Ordinal)) &&
               !(trimmed[0] == 'T' && char.IsUpper(trimmed[1]) && !context.ClassesBySimpleName.ContainsKey(trimmed)) &&
               !(trimmed[0] == 'I' && char.IsUpper(trimmed[1]) && !context.DbSetsByEntity.ContainsKey(trimmed)) &&
               !NonEntitySuffixes.Any(s => trimmed.EndsWith(s, StringComparison.Ordinal));
    }
}
