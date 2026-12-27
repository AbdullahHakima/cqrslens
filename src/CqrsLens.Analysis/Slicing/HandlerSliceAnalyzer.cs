using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Builds DbSet &amp; domain-event/repository indexes and traces handler/notification effects onto owning requests.</summary>
internal static partial class HandlerSliceAnalyzer {
    [GeneratedRegex(
        @"\b(?:global::)?(?:Microsoft\s*\.\s*EntityFrameworkCore\s*\.\s*)?DbSet\s*<\s*(?<entity>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>\s+(?<prop>[A-Za-z_]\w*)\b",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DbSetMemberRegex();

    private sealed record SliceIndex(Dictionary<string, string> DbSetsByProperty, Dictionary<string, string> DbSetsByEntity, HashSet<string> DbContextTypeNames,
        Dictionary<string, List<string>> RepoEntitiesByType, Dictionary<string, List<CqrsNotification>> NotificationsBySimple,
        Dictionary<string, List<CqrsNotification>> WrapperNotificationsByInnerSimple,
        Dictionary<(string TypeName, string MemberName), List<string>> MemberEvents, Dictionary<string, List<CqrsRequest>> RequestsBySimple);

    private sealed class Collector(HashSet<string> ambiguousTypeNames) {
        internal Dictionary<string, List<string>> RepoEntitiesByType { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, List<CqrsNotification>> WrapperNotificationsByInnerSimple { get; } = new(StringComparer.Ordinal);
        internal Dictionary<(string TypeName, string MemberName), List<string>> MemberEvents { get; } = new();
        internal void AddRepoEntity(string typeName, string label) {
            if (!string.IsNullOrEmpty(typeName) && !string.IsNullOrEmpty(label) && !ambiguousTypeNames.Contains(typeName))
                DeepSliceSyntax.AddUnique(GetOrAdd(RepoEntitiesByType, typeName), label);
        }
        internal void AddMemberEvent(string typeName, string memberName, string eventSimpleName) {
            if (!string.IsNullOrEmpty(typeName) && !string.IsNullOrEmpty(memberName) &&
                !string.IsNullOrEmpty(eventSimpleName) && !ambiguousTypeNames.Contains(typeName))
                DeepSliceSyntax.AddUnique(GetOrAdd(MemberEvents, (typeName, memberName)), eventSimpleName);
        }
        internal void AddWrapper(string innerSimple, CqrsNotification notification) {
            var list = GetOrAdd(WrapperNotificationsByInnerSimple, innerSimple);
            if (!list.Contains(notification)) list.Add(notification);
        }
        private static List<TVal> GetOrAdd<TKey, TVal>(Dictionary<TKey, List<TVal>> map, TKey key) where TKey : notnull
            => map.TryGetValue(key, out var list) ? list : (map[key] = new List<TVal>());
    }
    internal sealed record DbSetMappings(Dictionary<string, string> DbSetsByProperty, Dictionary<string, string> DbSetsByEntity,
        HashSet<string> DbContextTypeNames);

    internal static DbSetMappings BuildDbSetMappings(AnalysisResult result,
        IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles) {
        var byProp = new Dictionary<string, string>(StringComparer.Ordinal);
        var byEntity = new Dictionary<string, string>(StringComparer.Ordinal);
        var strongEntities = new HashSet<string>(StringComparer.Ordinal);
        var contextNames = new HashSet<string>(StringComparer.Ordinal);
        void RecordStrong(string entity, string prop) {
            var label = string.IsNullOrEmpty(prop) ? entity : $"{prop} ({entity})";
            if (!string.IsNullOrEmpty(prop)) byProp.TryAdd(prop, label);
            if (string.IsNullOrEmpty(entity)) return;
            if (!string.IsNullOrEmpty(prop)) { if (strongEntities.Add(entity)) byEntity[entity] = label; }
            else byEntity.TryAdd(entity, label);
        }
        foreach (var ctx in result.DbContexts) {
            contextNames.Add(ctx.Name);
            foreach (var set in ctx.DbSets) RecordStrong(CSharpScanner.SimpleName(set.Entity), set.Property);
        }
        foreach (var (file, scan, mask) in parsedFiles) {
            if (!file.Code.Contains("DbSet<", StringComparison.Ordinal)) continue;
            foreach (var m in DeepSliceSyntax.SafeMatches(DbSetMemberRegex(), file.Code)) {
                if (!mask.IsCode(m.Index)) continue;
                var entity = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                var prop = m.Groups["prop"].Value.Trim();
                if (entity.Length == 0 || prop.Length == 0) continue;
                var iface = scan.InterfaceDecls.FirstOrDefault(i => m.Index >= i.BodySpan.Start && m.Index < i.BodySpan.End);
                if (iface is not null) contextNames.Add(iface.Name);
                else if (DeepSliceSyntax.InnermostClass(scan.Classes, m.Index) is { } cls) contextNames.Add(cls.Name);
                RecordStrong(entity, prop);
            }
        }
        foreach (var ctx in result.DbContexts)
            foreach (var ent in ctx.Entities)
                if (!string.IsNullOrEmpty(ent.Name)) byEntity.TryAdd(ent.Name, ent.Name);
        return new DbSetMappings(byProp, byEntity, contextNames);
    }
    internal static void RollupEffects(AnalysisResult result, Dictionary<string, List<HandlerInfo>>? handlersByFull = null) {
        handlersByFull ??= result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var request in result.Requests) {
            foreach (var handlerFull in request.Handlers) {
                if (!handlersByFull.TryGetValue(handlerFull, out var hs)) continue;
                foreach (var h in hs) {
                    foreach (var x in h.TouchedEntities) DeepSliceSyntax.AddUnique(request.TouchedEntities, x);
                    foreach (var x in h.PublishedNotifications) DeepSliceSyntax.AddUnique(request.PublishedNotifications, x);
                    foreach (var x in h.DispatchedRequests) DeepSliceSyntax.AddUnique(request.DispatchedRequests, x);
                }
            }
        }
    }
    internal static void Run(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        DbSetMappings mappings, AnalysisResult result) {
        var (dbSetsByProperty, dbSetsByEntity, dbContextTypeNames) = mappings;
        var notificationsBySimple = result.Notifications.GroupBy(n => n.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var requestsBySimple = result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var handlersByFull = result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var notifHandlersByFull = result.NotificationHandlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var seenTypes = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        static void TrackType(Dictionary<string, HashSet<string>> dict, string name, string fullName)
            => (dict.TryGetValue(name, out var s) ? s : (dict[name] = new HashSet<string>(StringComparer.Ordinal))).Add(fullName);
        foreach (var (_, scan, _) in parsedFiles) {
            foreach (var c in scan.Classes) TrackType(seenTypes, c.Name, c.FullName);
            foreach (var i in scan.InterfaceDecls) TrackType(seenTypes, i.Name, i.FullName);
        }
        var collector = new Collector(seenTypes.Where(kv => kv.Value.Count > 1).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal));
        IndexWrappers(parsedFiles, notificationsBySimple, collector);
        IndexRepositories(parsedFiles, mappings, handlersByFull, notifHandlersByFull, collector);
        IndexMemberEvents(parsedFiles, notificationsBySimple, handlersByFull, notifHandlersByFull, collector);
        var index = new SliceIndex(dbSetsByProperty, dbSetsByEntity, dbContextTypeNames, collector.RepoEntitiesByType,
            notificationsBySimple, collector.WrapperNotificationsByInnerSimple, collector.MemberEvents, requestsBySimple);
        foreach (var (file, scan, mask) in parsedFiles) {
            foreach (var decl in scan.Classes) {
                if (handlersByFull.TryGetValue(decl.FullName, out var reqHandlers)) {
                    foreach (var h in DeepSliceSyntax.PickHandlers(reqHandlers, file.ProjectName))
                        EnrichTarget(decl, file, scan, mask, index, h.Dependencies, h.TouchedEntities,
                            h.PublishedNotifications, h.DispatchedRequests, h.RequestName, h.RequestNamespace, h.RequestFullNameHint);
                }
                if (notifHandlersByFull.TryGetValue(decl.FullName, out var nhs)) {
                    foreach (var nh in DeepSliceSyntax.PickNotificationHandlers(nhs, file.ProjectName))
                        EnrichTarget(decl, file, scan, mask, index, nh.Dependencies, nh.TouchedEntities,
                            nh.PublishedNotifications, nh.DispatchedRequests, null, null, null);
                }
            }
        }
        RollupEffects(result, handlersByFull);
    }
    private static void IndexWrappers(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        Dictionary<string, List<CqrsNotification>> notificationsBySimple, Collector collector) {
        if (notificationsBySimple.Count == 0) return;
        foreach (var (_, scan, _) in parsedFiles) {
            foreach (var decl in scan.Classes) {
                if (!notificationsBySimple.TryGetValue(decl.Name, out var selfNotifs)) continue;
                var self = selfNotifs.FirstOrDefault(n => string.Equals(n.FullName, decl.FullName, StringComparison.Ordinal));
                if (self is null) continue;
                foreach (var baseType in CSharpScanner.SplitTopLevel(decl.BaseList)) {
                    var open = baseType.IndexOf('<');
                    var close = baseType.LastIndexOf('>');
                    if (open <= 0 || close <= open + 1) continue;
                    var innerSimple = CSharpScanner.SimpleName(baseType[(open + 1)..close].Trim());
                    if (notificationsBySimple.ContainsKey(innerSimple)) collector.AddWrapper(innerSimple, self);
                }
            }
        }
    }
    private static void IndexRepositories(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        DbSetMappings mappings, Dictionary<string, List<HandlerInfo>> handlersByFull,
        Dictionary<string, List<NotificationHandlerInfo>> notifHandlersByFull, Collector collector) {
        var dbSetsByEntity = mappings.DbSetsByEntity;
        foreach (var (file, scan, mask) in parsedFiles) {
            foreach (var decl in scan.Classes) {
                if (handlersByFull.ContainsKey(decl.FullName) || notifHandlersByFull.ContainsKey(decl.FullName) || decl.BodySpan.End <= decl.BodySpan.Start)
                    continue;
                var classDeps = new List<string>();
                ReceiverTypeMapBuilder.Extract(decl, file.Code, mask, scan.Classes, classDeps);
                var touched = new List<string>();
                foreach (var typeRef in classDeps.Concat(CSharpScanner.SplitTopLevel(decl.BaseList))) {
                    foreach (var match in DeepSliceSyntax.SafeMatches(GenericRepositoryRegex(), typeRef)) {
                        var entitySimple = CSharpScanner.SimpleName(match.Groups["entity"].Value.Trim());
                        if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, dbSetsByEntity))
                            DeepSliceSyntax.AddUnique(touched, dbSetsByEntity.TryGetValue(entitySimple, out var label) ? label : entitySimple);
                    }
                }
                if (DeepSliceSyntax.SafeMatch(NamedRepositoryRegex(), decl.Name) is { Success: true } namedRepo &&
                    dbSetsByEntity.TryGetValue(namedRepo.Groups["entity"].Value, out var stemLabel))
                    DeepSliceSyntax.AddUnique(touched, stemLabel);
                ScanRepositoryTouches(file, scan, mask, decl, mappings, collector.RepoEntitiesByType, touched);
                if (touched.Count == 0) continue;
                var nonGeneric = ReceiverTypeMapBuilder.NonGenericInterfaceNames(decl);
                foreach (var label in touched) {
                    collector.AddRepoEntity(decl.Name, label);
                    foreach (var iface in nonGeneric) collector.AddRepoEntity(iface, label);
                }
            }
        }
    }
    internal static void ScanRepositoryTouches(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        CSharpScanner.ClassDecl decl, DbSetMappings mappings, Dictionary<string, List<string>> repositories, List<string> touched, bool mappedOnly = false) {
        var (properties, entities, contexts) = mappings;
        var (start, end) = decl.BodySpan;
        end = Math.Min(file.Code.Length, end);
        if (end <= start || (properties.Count == 0 && entities.Count == 0)) return;
        var body = file.Code.AsSpan(start, end - start);
        if (!body.Contains('.')) return;
        // Ordinary member access already checks the property dictionary. Preserve the narrower
        // Set<T> gate for spaced calls that used to qualify only alongside a known property.
        if (body.Contains("Set<", StringComparison.Ordinal) && !(entities.Count > 0 && body.Contains(".Set<", StringComparison.Ordinal))) {
            var found = false;
            foreach (var prop in properties.Keys)
                if (body.Contains(prop, StringComparison.Ordinal)) { found = true; break; }
            if (!found) return;
        }
        Dictionary<string, string>? receivers = null;
        ScanDbSetTouchesInBody(file.Code, mask.CodeOnly(start, end - start), start, end, scan.Classes, decl, properties, entities, contexts,
            () => receivers ??= ReceiverTypeMapBuilder.Build(decl, file.Code, mask, scan.Classes, properties, contexts, repositories), touched, mappedOnly: mappedOnly);
    }

    private static void ScanDbSetTouchesInBody(string fullCode, string input, int bodyStart, int bodyEnd, List<CSharpScanner.ClassDecl> classes,
        CSharpScanner.ClassDecl decl, Dictionary<string, string> dbSetsByProperty,
        Dictionary<string, string> dbSetsByEntity, HashSet<string> dbContextTypeNames,
        Func<Dictionary<string, string>> getReceiverTypes, List<string> touched, SourceMask? mask = null, bool mappedOnly = false) {
        var start = mask is null ? 0 : bodyStart;
        var end = mask is null ? input.Length : bodyEnd;
        foreach (var match in DeepSliceSyntax.SafeMatches(MemberAccessRegex(), input, start)) {
            if (match.Index >= end) break;
            if (mask is not null && !mask.IsCode(match.Index)) continue;
            var abs = mask is null ? bodyStart + match.Index : match.Index;
            if (!ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, abs), decl)) continue;
            if (!dbSetsByProperty.TryGetValue(match.Groups["prop"].Value, out var label)) continue;
            if (ReceiverTypeMapBuilder.IsDbContextReceiver(ReceiverTypeMapBuilder.GetReceiverIdentifier(fullCode, abs), getReceiverTypes(), dbContextTypeNames))
                DeepSliceSyntax.AddUnique(touched, label);
        }
        if (fullCode.AsSpan(bodyStart, bodyEnd - bodyStart).Contains("Set<", StringComparison.Ordinal)) {
            foreach (var match in DeepSliceSyntax.SafeMatches(DbContextSetMethodRegex(), input, start)) {
                if (match.Index >= end) break;
                if (mask is not null && !mask.IsCode(match.Index)) continue;
                var abs = mask is null ? bodyStart + match.Index : match.Index;
                if (!ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, abs), decl)) continue;
                if (!ReceiverTypeMapBuilder.IsDbContextReceiver(ReceiverTypeMapBuilder.GetReceiverIdentifier(fullCode, abs), getReceiverTypes(), dbContextTypeNames)) continue;
                var entitySimple = CSharpScanner.SimpleName(match.Groups["entity"].Value.Trim());
                if (!ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, dbSetsByEntity)) continue;
                // Indirect calls only propagate mapped entities. Direct calls can name an external type.
                if (dbSetsByEntity.TryGetValue(entitySimple, out var label)) DeepSliceSyntax.AddUnique(touched, label);
                else if (!mappedOnly) DeepSliceSyntax.AddUnique(touched, entitySimple);
            }
        }
    }
    private static void IndexMemberEvents(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        Dictionary<string, List<CqrsNotification>> notificationsBySimple, Dictionary<string, List<HandlerInfo>> handlersByFull,
        Dictionary<string, List<NotificationHandlerInfo>> notifHandlersByFull, Collector collector) {
        if (notificationsBySimple.Count == 0) return;
        foreach (var (file, scan, mask) in parsedFiles) {
            // Each creation below already looks up its type. Searching the whole file for every event is quadratic.
            if (!file.Code.Contains("new", StringComparison.Ordinal)) continue;
            foreach (var decl in scan.Classes) {
                if (decl.BodySpan.End <= decl.BodySpan.Start || handlersByFull.ContainsKey(decl.FullName) || notifHandlersByFull.ContainsKey(decl.FullName))
                    continue;
                var bodyStart = decl.BodySpan.Start;
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                if (!ContainsObjectCreation(file.Code, bodyStart, bodyEnd - bodyStart)) continue;
                foreach (var m in DeepSliceSyntax.SafeMatches(ObjectCreationRegex(), file.Code, bodyStart)) {
                    if (m.Index >= bodyEnd) break;
                    if (!mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) continue;
                    var createdSimple = CSharpScanner.UnqualifiedTypeName(m.Groups["type"].Value);
                    if (!notificationsBySimple.ContainsKey(createdSimple)) continue;
                    if (DeepSliceSyntax.FindEnclosingMember(file.Code, mask, decl, m.Index) is { Length: > 0 } member)
                        collector.AddMemberEvent(decl.Name, member, createdSimple);
                }
            }
        }
        if (collector.MemberEvents.Count == 0) return;
        var raisingTypes = collector.MemberEvents.Keys.Select(k => k.TypeName).ToHashSet(StringComparer.Ordinal);
        foreach (var (file, scan, mask) in parsedFiles) {
            if (!raisingTypes.Any(t => file.Code.Contains(t, StringComparison.Ordinal))) continue;
            foreach (var decl in scan.Classes) {
                if (decl.BodySpan.End <= decl.BodySpan.Start || handlersByFull.ContainsKey(decl.FullName) || notifHandlersByFull.ContainsKey(decl.FullName))
                    continue;
                var bodyStart = decl.BodySpan.Start;
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                if (ContainsObjectCreation(file.Code, bodyStart, bodyEnd - bodyStart)) {
                    foreach (var m in DeepSliceSyntax.SafeMatches(ObjectCreationRegex(), file.Code, bodyStart)) {
                        if (m.Index >= bodyEnd) break;
                        if (!mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) continue;
                        var targetSimple = CSharpScanner.UnqualifiedTypeName(m.Groups["type"].Value);
                        if (!collector.MemberEvents.TryGetValue((targetSimple, targetSimple), out var ctorEvents)) continue;
                        if (DeepSliceSyntax.FindEnclosingMember(file.Code, mask, decl, m.Index) is { Length: > 0 } callerMember)
                            foreach (var ev in ctorEvents.ToList()) collector.AddMemberEvent(decl.Name, callerMember, ev);
                    }
                }
                foreach (var m in DeepSliceSyntax.SafeMatches(StaticMethodCallRegex(), file.Code, bodyStart)) {
                    if (m.Index >= bodyEnd) break;
                    if (!mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) continue;
                    if (!collector.MemberEvents.TryGetValue((m.Groups["type"].Value, m.Groups["method"].Value), out var staticEvents)) continue;
                    if (DeepSliceSyntax.FindEnclosingMember(file.Code, mask, decl, m.Index) is { Length: > 0 } callerMember)
                        foreach (var ev in staticEvents.ToList()) collector.AddMemberEvent(decl.Name, callerMember, ev);
                }
            }
        }
    }
    private static void EnrichTarget(CSharpScanner.ClassDecl decl, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, SliceIndex index,
        List<string> dependencies, List<string> touchedEntities, List<string> publishedNotifications,
        List<string> dispatchedRequests, string? selfRequestName, string? selfRequestNamespace, string? selfRequestFullNameHint) {
        var bodyStart = decl.BodySpan.Start;
        var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
        var selfRequestFull = selfRequestFullNameHint ?? (string.IsNullOrEmpty(selfRequestNamespace) || string.IsNullOrEmpty(selfRequestName)
            ? selfRequestName : $"{selfRequestNamespace}.{selfRequestName}");
        void Publish(string eventSimpleName) {
            if (!index.NotificationsBySimple.TryGetValue(eventSimpleName, out var hits)) return;
            var notif = DeepSliceSyntax.PickNotification(hits, decl.Namespace, file.ProjectName);
            if (notif is null) return;
            DeepSliceSyntax.AddUnique(publishedNotifications, notif.FullName);
            if (index.WrapperNotificationsByInnerSimple.TryGetValue(notif.Name, out var wrappers) &&
                DeepSliceSyntax.PickNotification(wrappers, decl.Namespace, file.ProjectName) is { } w)
                DeepSliceSyntax.AddUnique(publishedNotifications, w.FullName);
        }
        ReceiverTypeMapBuilder.Extract(decl, file.Code, mask, scan.Classes, dependencies);
        foreach (var dep in dependencies) {
            foreach (var m in DeepSliceSyntax.SafeMatches(GenericRepositoryRegex(), dep)) {
                var entitySimple = CSharpScanner.SimpleName(m.Groups["entity"].Value.Trim());
                if (ReceiverTypeMapBuilder.IsEntityCandidate(entitySimple, decl, index.DbSetsByEntity))
                    DeepSliceSyntax.AddUnique(touchedEntities, index.DbSetsByEntity.TryGetValue(entitySimple, out var l) ? l : entitySimple);
            }
            var depSimple = CSharpScanner.UnqualifiedTypeName(dep);
            if (string.IsNullOrEmpty(depSimple) || dep.Contains('<')) continue;
            if (index.RepoEntitiesByType.TryGetValue(depSimple, out var repoLabels))
                foreach (var l in repoLabels) DeepSliceSyntax.AddUnique(touchedEntities, l);
            else if (DeepSliceSyntax.SafeMatch(NamedRepositoryRegex(), depSimple) is { Success: true } nm &&
                     index.DbSetsByEntity.TryGetValue(nm.Groups["entity"].Value, out var stemLabel))
                DeepSliceSyntax.AddUnique(touchedEntities, stemLabel);
        }
        if (bodyEnd <= bodyStart) return;
        var receiverTypes = ReceiverTypeMapBuilder.Build(
            decl, file.Code, mask, scan.Classes, index.DbSetsByProperty, index.DbContextTypeNames, index.RepoEntitiesByType);
        if (index.DbSetsByProperty.Count > 0 || index.DbSetsByEntity.Count > 0)
            ScanDbSetTouchesInBody(file.Code, file.Code, bodyStart, bodyEnd, scan.Classes, decl,
                index.DbSetsByProperty, index.DbSetsByEntity, index.DbContextTypeNames, () => receiverTypes, touchedEntities, mask);
        void RecordTypeRef(string rawTypeRef) {
            var simple = CSharpScanner.UnqualifiedTypeName(rawTypeRef);
            if (string.IsNullOrEmpty(simple)) return;
            Publish(simple);
            if (index.RequestsBySimple.TryGetValue(simple, out var reqHits) && DeepSliceSyntax.PickRequest(reqHits, file.ProjectName, scan.Usings) is { } req &&
                !string.Equals(req.FullName, selfRequestFull, StringComparison.Ordinal))
                DeepSliceSyntax.AddUnique(dispatchedRequests, req.FullName);
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(ObjectCreationRegex(), file.Code, bodyStart)) {
            if (m.Index >= bodyEnd) break;
            if (mask.IsCode(m.Index) && ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) RecordTypeRef(m.Groups["type"].Value);
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(GenericDispatchRegex(), file.Code, bodyStart)) {
            if (m.Index >= bodyEnd) break;
            if (mask.IsCode(m.Index) && ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) RecordTypeRef(m.Groups["type"].Value);
        }
        if (index.MemberEvents.Count == 0) return;
        foreach (var m in DeepSliceSyntax.SafeMatches(StaticMethodCallRegex(), file.Code, bodyStart)) {
            if (m.Index >= bodyEnd) break;
            if (!mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) continue;
            if (index.MemberEvents.TryGetValue((m.Groups["type"].Value, m.Groups["method"].Value), out var evs))
                foreach (var ev in evs) Publish(ev);
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(MemberAccessRegex(), file.Code, bodyStart)) {
            if (m.Index >= bodyEnd) break;
            if (!mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, m.Index), decl)) continue;
            var member = m.Groups["prop"].Value;
            foreach (var receiverType in ReceiverTypeMapBuilder.ResolveReceiverTypes(ReceiverTypeMapBuilder.GetReceiverIdentifier(file.Code, m.Index), receiverTypes))
                if (index.MemberEvents.TryGetValue((receiverType, member), out var evs))
                    foreach (var ev in evs) Publish(ev);
        }
    }
    private static bool ContainsObjectCreation(string code, int start, int length) {
        if (length <= 0) return false;
        var span = code.AsSpan(start, length);
        for (var idx = 0; idx < span.Length;) {
            var rel = span[idx..].IndexOf("new", StringComparison.Ordinal);
            if (rel < 0) return false;
            var at = idx + rel;
            if ((at == 0 || (!char.IsLetterOrDigit(span[at - 1]) && span[at - 1] != '_')) && at + 3 < span.Length && char.IsWhiteSpace(span[at + 3]))
                return true;
            idx = at + 3;
        }
        return false;
    }
}
