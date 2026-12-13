using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Builds the solution-wide flow graph: resolved dispatch call sites, structural edges and handler-to-handler/notification dispatch edges.</summary>
internal static partial class FlowAnalyzer {
    [GeneratedRegex(@"\.\s*(?<method>Send|SendAsync|SendLocal|Publish|PublishAsync|InvokeAsync|Post|PostAsync|DepositPost|DepositPostAsync|GetResponse)\s*(?<open>[<(])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DispatchCallRegex();

    [GeneratedRegex(@"(?:(?<dot>\.)\s*|(?<![\w@.]))(?<method>AddDomainEvent|RaiseDomainEvent|QueueDomainEvent|RegisterDomainEvent|PublishDomainEvent|EnqueueDomainEvent)\s*(?<open>[<(])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DomainEventCallRegex();

    /// <summary>Aggregate roots that buffer events directly: <c>_domainEvents.Add(new OrderPlaced(..))</c>, <c>DomainEvents.Enqueue(e)</c>.</summary>
    [GeneratedRegex(@"(?<![\w@.])(?:this\s*\.\s*)?(?<recv>@?[A-Za-z_]\w*[Ee]vents)\s*(?<dot>\.)\s*(?<method>Add|Enqueue|Push)\s*(?<open>[(])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DomainEventCollectionAddRegex();

    [GeneratedRegex(@"^new\s+(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[\(\{<]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingObjectCreationRegex();

    [GeneratedRegex(@"^@?[A-Za-z_]\w*(?:\s*\.\s*@?[A-Za-z_]\w*)*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SimpleIdentifierRegex();
    private static readonly Dictionary<string, string> EmptyStrings = new(StringComparer.Ordinal);
    private static readonly HashSet<string> EmptySet = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<string>> EmptyLists = new(StringComparer.Ordinal);
    public static void Analyze(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, TypeHierarchy hierarchy) {
        if (result.Requests.Count == 0 && result.Notifications.Count == 0) return;
        result.FlowAnalyzed = true;
        var testProjects = result.Projects.Where(p => string.Equals(p.Layer, "Tests", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declaredClasses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, scan, _) in parsedFiles)
            foreach (var decl in scan.Classes) declaredClasses.Add(decl.Name);
        var ctx = new ScanContext(result, new ShapeLinker.LinkIndex<CqrsRequest>(result.Requests, r => r.FullName, r => r.Name, r => r.ProjectName),
            new ShapeLinker.LinkIndex<CqrsNotification>(result.Notifications, n => n.FullName, n => n.Name, n => n.ProjectName), declaredClasses,
            result.Handlers.Select(h => h.FullName).ToHashSet(StringComparer.Ordinal),
            result.NotificationHandlers.Select(h => h.FullName).ToHashSet(StringComparer.Ordinal), testProjects);
        foreach (var (file, scan, mask) in parsedFiles) { if (ContainsDispatchName(file.Code, mask)) ScanFile(ctx, file, scan, mask); }
        JobDispatchResolver.AddSites(parsedFiles, result, hierarchy, testProjects);
        AddEndpointToRequestEdges(result);
        AddRequestToHandlerEdges(result);
        AddHandlerToDbContextEdges(result, parsedFiles);
        SortAndDedupe(result);
    }
    private static bool ContainsDispatchName(string code, SourceMask mask) => ContainsMaskedToken(code, mask, ".Send") ||
           ContainsMaskedToken(code, mask, ".Publish") || ContainsMaskedToken(code, mask, ".InvokeAsync") ||
           ContainsMaskedToken(code, mask, "DomainEvent") || ContainsMaskedToken(code, mask, "vents.Add") ||
           ContainsMaskedToken(code, mask, "vents.Enqueue") || ContainsMaskedToken(code, mask, "vents.Push") ||
           ContainsMaskedToken(code, mask, ".Post") || ContainsMaskedToken(code, mask, ".DepositPost") || ContainsMaskedToken(code, mask, ".GetResponse");
    private static bool ContainsMaskedToken(string code, SourceMask mask, string token) {
        var index = 0;
        while (index < code.Length) {
            index = code.IndexOf(token, index, StringComparison.Ordinal);
            if (index < 0) return false;
            if (mask.IsCode(index)) return true;
            index += token.Length;
        }
        return false;
    }
    private static void AddEndpointToRequestEdges(AnalysisResult result) {
        foreach (var ep in result.Endpoints) {
            if (string.IsNullOrEmpty(ep.TargetRequestFullName)) continue;
            result.FlowEdges.Add(new FlowEdge {
                Kind = FlowEdgeKind.EndpointToRequest, From = ep.Name, To = ep.TargetRequestFullName, ProjectName = ep.ProjectName, Location = ep.Location,
            });
        }
    }
    private static void AddRequestToHandlerEdges(AnalysisResult result) {
        foreach (var req in result.Requests) {
            foreach (var h in req.Handlers) {
                result.FlowEdges.Add(new FlowEdge {
                    Kind = FlowEdgeKind.RequestToHandler, From = req.FullName, To = h, ProjectName = req.ProjectName, Location = req.Location,
                });
            }
        }
    }
    private static void AddHandlerToDbContextEdges(AnalysisResult result, List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles) {
        if (result.DbContexts.Count == 0 || (result.Handlers.Count == 0 && result.NotificationHandlers.Count == 0)) return;
        var contextsBySimple = result.DbContexts.GroupBy(c => c.Name, StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        if (contextsBySimple.Count == 0) return;
        var dependencyOwners = new List<(string Owner, IEnumerable<string> Dependencies)>();
        foreach (var h in result.Handlers) dependencyOwners.Add((h.FullName, h.Dependencies));
        foreach (var h in result.NotificationHandlers) dependencyOwners.Add((h.FullName, h.Dependencies));
        var byOwner = dependencyOwners.GroupBy(o => o.Owner, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Dependencies, StringComparer.Ordinal);
        var bodyByOwner = new Dictionary<string, (string Code, SourceMask Mask, int Start, int End)>(StringComparer.Ordinal);
        foreach (var (file, scan, mask) in parsedFiles) {
            foreach (var decl in scan.Classes) {
                if (byOwner.ContainsKey(decl.FullName) && decl.BodySpan.End > decl.BodySpan.Start)
                    bodyByOwner[decl.FullName] = (file.Code, mask, decl.BodySpan.Start, Math.Min(file.Code.Length, decl.BodySpan.End));
            }
        }
        foreach (var owner in byOwner.Keys.OrderBy(k => k, StringComparer.Ordinal)) {
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dep in byOwner[owner]) {
                var simple = CSharpScanner.UnqualifiedTypeName(dep);
                if (contextsBySimple.ContainsKey(simple)) matched.Add(simple);
            }
            if (bodyByOwner.TryGetValue(owner, out var body)) {
                foreach (var simple in contextsBySimple.Keys) {
                    if (!matched.Contains(simple) && BodyReferencesType(body.Code, body.Mask, body.Start, body.End, simple)) matched.Add(simple);
                }
            }
            foreach (var simple in matched.OrderBy(s => s, StringComparer.Ordinal)) {
                var db = contextsBySimple[simple];
                result.FlowEdges.Add(new FlowEdge {
                    Kind = FlowEdgeKind.HandlerToDbContext, From = owner, To = db.FullName, ProjectName = db.ProjectName, Location = db.Location,
                });
            }
        }
    }
    private static bool BodyReferencesType(string code, SourceMask mask, int start, int end, string name) {
        if (name.Length == 0) return false;
        var index = start;
        while (index < end) {
            index = code.IndexOf(name, index, StringComparison.Ordinal);
            if (index < 0 || index >= end) return false;
            var before = index == 0 ? '\0' : code[index - 1];
            var afterIndex = index + name.Length;
            var after = afterIndex >= code.Length ? '\0' : code[afterIndex];
            if (!IsIdentifierChar(before) && !IsIdentifierChar(after) && mask.IsCode(index)) return true;
            index += name.Length;
        }
        return false;
    }
    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    private static void SortAndDedupe(AnalysisResult result) {
        var edges = result.FlowEdges.GroupBy(e => (e.Kind, e.From, e.To)).Select(g => g.First())
            .OrderBy(e => e.Kind).ThenBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ToList();
        result.FlowEdges.Clear();
        result.FlowEdges.AddRange(edges);
        var sites = result.DispatchCallSites
            .GroupBy(s => (s.TargetFullName, s.TargetKind, s.SenderFullName, s.Location?.File, s.Location?.Line)).Select(g => g.First())
            .OrderBy(s => s.TargetKind).ThenBy(s => s.TargetFullName, StringComparer.Ordinal).ThenBy(s => s.SenderFullName, StringComparer.Ordinal).ToList();
        result.DispatchCallSites.Clear();
        result.DispatchCallSites.AddRange(sites);
        var unresolved = result.UnresolvedDispatches.OrderBy(u => u.ProjectName, StringComparer.Ordinal)
            .ThenBy(u => u.Location?.File, StringComparer.Ordinal).ThenBy(u => u.Location?.Line).ThenBy(u => u.Method, StringComparer.Ordinal).ToList();
        result.UnresolvedDispatches.Clear();
        result.UnresolvedDispatches.AddRange(unresolved);
    }
    private static void ScanFile(ScanContext ctx, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask) {
        foreach (var decl in scan.Classes) {
            if (decl.BodySpan.End <= decl.BodySpan.Start) continue;
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            Dictionary<string, string>? receiverTypes = null;
            List<string>? imports = null;
            ScanRegexMatches(ctx, DispatchCallRegex(), file, scan, mask, decl, bodyEnd, isDomainEventCall: false, ref receiverTypes, ref imports);
            ScanRegexMatches(ctx, DomainEventCallRegex(), file, scan, mask, decl, bodyEnd, isDomainEventCall: true, ref receiverTypes, ref imports);
            ScanRegexMatches(ctx, DomainEventCollectionAddRegex(), file, scan, mask, decl, bodyEnd, isDomainEventCall: true, ref receiverTypes, ref imports);
        }
    }
    private static void ScanRegexMatches(ScanContext ctx, Regex regex, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        CSharpScanner.ClassDecl decl, int bodyEnd, bool isDomainEventCall, ref Dictionary<string, string>? receiverTypes, ref List<string>? imports) {
        try {
            foreach (Match match in regex.Matches(file.Code, decl.BodySpan.Start)) {
                if (match.Index >= bodyEnd) break;
                var codeIndex = isDomainEventCall ? match.Groups["method"].Index : match.Index;
                if (!mask.IsCode(codeIndex)) continue;
                if (isDomainEventCall && match.Groups["dot"].Success && !mask.IsCode(match.Groups["dot"].Index)) continue;
                if (!ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, codeIndex), decl)) continue;
                receiverTypes ??= ReceiverTypeMapBuilder.Build(decl, file.Code, mask, scan.Classes, EmptyStrings, EmptySet, EmptyLists);
                if (imports is null) { imports = new List<string>(); CSharpScanner.AddImportedNamespaces(decl.Usings, imports); }
                ProcessMatch(ctx, match, decl, file, mask, bodyEnd, receiverTypes, imports, isDomainEventCall);
            }
        } catch (RegexMatchTimeoutException) { }
    }
    private static void ProcessMatch(ScanContext ctx, Match match, CSharpScanner.ClassDecl decl, SourceFile file, SourceMask mask,
        int bodyEnd, Dictionary<string, string> receiverTypes, List<string> imports, bool isDomainEventCall) {
        if (!TryParseCallHeader(file.Code, mask, match, bodyEnd, out var genericType, out var openParen)) return;
        if (isDomainEventCall && IsMethodDeclarationAtParen(file.Code, mask, match, openParen, decl.BodySpan.Start, bodyEnd)) return;
        var method = match.Groups["method"].Value;
        var publishLike = isDomainEventCall || method is "Publish" or "PublishAsync";
        var receiver = !isDomainEventCall ? ReceiverTypeMapBuilder.GetReceiverIdentifier(file.Code, match.Index)
            : match.Groups["dot"].Success ? ReceiverTypeMapBuilder.GetReceiverIdentifier(file.Code, match.Groups["dot"].Index) : null;
        var isTest = file.ProjectName is not null && ctx.TestProjects.Contains(file.ProjectName);
        var locationIndex = isDomainEventCall ? match.Groups["method"].Index : match.Index;
        var location = SourceLocation.Create(file.Path, ctx.Result.RootPath, file.Code, locationIndex);
        // Locals and parameters shadow fields, and sibling members often reuse a name with different
        // types (`command` in every controller action), so resolve against the enclosing member first.
        Dictionary<string, string>? memberScope = null;
        Dictionary<string, string> MemberScope() {
            if (memberScope is not null) return memberScope;
            var (start, end) = SystemMessagingScanner.FindLocalScopeBounds(file.Code, mask, decl, locationIndex);
            return memberScope = SystemMessagingScanner.BuildScopeVariableMap(file.Code, mask, start, Math.Min(end, bodyEnd), baseMembers: null);
        }
        if (method == "GetResponse") {
            // MassTransit request/response: the message is IRequestClient<T>'s T; GetResponse<TResponse> names the reply.
            if (RequestClientMessageType(receiver, receiverTypes, MemberScope) is { } requestType)
                TryResolveAndRecord(ctx, requestType, decl, imports, file, isTest, location, publishLike: false);
            return;
        }
        var argType = TypeFromArgument(ExtractFirstArgument(file.Code, mask, openParen + 1), receiverTypes, MemberScope);
        if (TryResolveAndRecord(ctx, genericType, decl, imports, file, isTest, location, publishLike)) return;
        if (TryResolveAndRecord(ctx, argType, decl, imports, file, isTest, location, publishLike)) return;
        if (isDomainEventCall) return;
        if (argType is not null && ctx.DeclaredClasses.Contains(CSharpScanner.UnqualifiedTypeName(argType))) return;
        if (argType is null && genericType is not null && ctx.DeclaredClasses.Contains(CSharpScanner.UnqualifiedTypeName(genericType))) return;
        if (IsDispatchReceiver(receiver)) {
            ctx.Result.UnresolvedDispatches.Add(new UnresolvedDispatch {
                Method = method, ReceiverName = receiver, ProjectName = file.ProjectName, IsTestProject = isTest, Location = location,
            });
        }
    }
    private static bool TryResolveAndRecord(ScanContext ctx, string? typeName, CSharpScanner.ClassDecl decl, List<string> imports,
        SourceFile file, bool isTest, SourceLocation? location, bool publishLike) {
        if (typeName is null) return false;
        var simple = CSharpScanner.UnqualifiedTypeName(typeName);
        var writtenNs = CSharpScanner.NamespaceOfType(typeName);
        string? target = null;
        var kind = DispatchTargetKind.Request;
        if (!publishLike && ctx.Requests.Resolve(simple, writtenNs, decl.Namespace, imports, file.ProjectName) is { } req) {
            target = req.FullName;
        } else if (ctx.Notifications.Resolve(simple, writtenNs, decl.Namespace, imports, file.ProjectName) is { } notif) {
            target = notif.FullName;
            kind = DispatchTargetKind.Notification;
        }
        if (target is null) return false;
        ctx.Result.DispatchCallSites.Add(new DispatchCallSite {
            TargetFullName = target, TargetKind = kind, SenderFullName = decl.FullName, ProjectName = file.ProjectName,
            IsTestProject = isTest, Location = location,
        });
        if (ctx.HandlerNames.Contains(decl.FullName) || ctx.NotificationHandlerNames.Contains(decl.FullName)) {
            ctx.Result.FlowEdges.Add(new FlowEdge {
                Kind = kind == DispatchTargetKind.Request ? FlowEdgeKind.HandlerToRequest : FlowEdgeKind.HandlerToNotification, From = decl.FullName,
                To = target, ProjectName = file.ProjectName, Location = location,
            });
        }
        return true;
    }
    private static string? RequestClientMessageType(string? receiver, Dictionary<string, string> receiverTypes, Func<Dictionary<string, string>> memberScope) {
        if (receiver is null) return null;
        var name = receiver.TrimStart('@');
        if (!memberScope().TryGetValue(name, out var declared) && !receiverTypes.TryGetValue(name, out declared)) return null;
        var (typeName, args) = CSharpSyntax.ParseTypeReference(declared);
        return CSharpScanner.SimpleName(typeName) == "IRequestClient" && args.Count == 1 ? args[0] : null;
    }
    private static string? TypeFromArgument(string argument, Dictionary<string, string> receiverTypes, Func<Dictionary<string, string>> memberScope) {
        var arg = argument.Trim();
        if (arg.Length == 0) return null;
        try {
            var created = LeadingObjectCreationRegex().Match(arg);
            if (created.Success) return created.Groups["type"].Value;
            if (SimpleIdentifierRegex().IsMatch(arg) && !arg.Contains('.')) {
                var name = arg.TrimStart('@');
                if (memberScope().TryGetValue(name, out var local) && local.Length > 0) return local;
                return receiverTypes.TryGetValue(name, out var declared) && declared.Length > 0 ? declared : null;
            }
            if (SimpleIdentifierRegex().IsMatch(arg)) {
                var name = arg.TrimStart('@');
                return receiverTypes.TryGetValue(name, out var declared) && declared.Length > 0 ? declared : null;
            }
        } catch (RegexMatchTimeoutException) { }
        return null;
    }
    private static bool TryParseCallHeader(string code, SourceMask mask, Match match, int bodyEnd, out string? firstGenericType, out int openParenIndex) {
        firstGenericType = null;
        openParenIndex = -1;
        var openGroup = match.Groups["open"];
        if (!openGroup.Success) return false;
        if (code[openGroup.Index] == '(') { openParenIndex = openGroup.Index; return true; }
        var depth = 0;
        var closeAngle = -1;
        for (var i = openGroup.Index; i < bodyEnd; i++) {
            if (!mask.IsCode(i)) continue;
            var c = code[i];
            if (c == '<') depth++;
            else if (c == '>') { if (--depth == 0) { closeAngle = i; break; } }
            else if (c is ';' or '{' or '}') break;
        }
        if (closeAngle < 0) return false;
        var cursor = closeAngle + 1;
        while (cursor < bodyEnd && (!mask.IsCode(cursor) || char.IsWhiteSpace(code[cursor]))) cursor++;
        if (cursor >= bodyEnd || code[cursor] != '(') return false;
        var args = CSharpScanner.SplitTopLevel(code[(openGroup.Index + 1)..closeAngle]);
        if (args.Count > 0 && args[0].Length > 0) firstGenericType = args[0];
        openParenIndex = cursor;
        return true;
    }
    private static bool IsMethodDeclarationAtParen(string code, SourceMask mask, Match match, int openParen, int bodyStart, int bodyEnd) {
        if (openParen < 0 || openParen >= code.Length || code[openParen] != '(') return false;
        var closeParen = DeepSliceSyntax.FindMatchingParen(code, mask, openParen);
        if (closeParen > openParen) {
            var after = closeParen + 1;
            while (after < bodyEnd && (!mask.IsCode(after) || char.IsWhiteSpace(code[after]))) after++;
            if (after < bodyEnd && (code[after] == '{' || (code[after] == '=' && after + 1 < bodyEnd && code[after + 1] == '>') ||
                (after + 5 <= bodyEnd && string.CompareOrdinal(code, after, "where", 0, 5) == 0 &&
                 (after + 5 == bodyEnd || !IsIdentifierChar(code[after + 5]))))) { return true; }
        }
        if (match.Groups["dot"].Success) return false;
        var prev = match.Index - 1;
        while (prev >= bodyStart && (!mask.IsCode(prev) || char.IsWhiteSpace(code[prev]))) prev--;
        if (prev < bodyStart) return false;
        if (code[prev] == '>') return !(prev > bodyStart && code[prev - 1] == '=');
        if (IsIdentifierChar(code[prev])) {
            var identEnd = prev + 1;
            while (prev >= bodyStart && (IsIdentifierChar(code[prev]) || code[prev] == '@')) prev--;
            var token = code[(prev + 1)..identEnd].TrimStart('@');
            return token is not ("await" or "return" or "else" or "do");
        }
        return false;
    }
    private static string ExtractFirstArgument(string code, SourceMask mask, int start) {
        var depth = 0;
        var index = start;
        for (; index < code.Length; index++) {
            if (!mask.IsCode(index)) continue;
            var c = code[index];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (c == ')' && depth == 0) break; depth--; }
            else if (depth == 0 && (c is ',' or ';')) break;
        }
        return index > start ? code[start..index] : "";
    }
    private static bool IsDispatchReceiver(string? receiver) {
        if (receiver is null or "this" or "base") return false;
        var value = receiver.TrimStart('_').ToLowerInvariant();
        return value.Contains("mediator", StringComparison.Ordinal) || value.Contains("sender", StringComparison.Ordinal) ||
               value.Contains("publisher", StringComparison.Ordinal) || value.Contains("bus", StringComparison.Ordinal) ||
               value.Contains("dispatch", StringComparison.Ordinal) || value.Contains("broker", StringComparison.Ordinal);
    }

    private sealed record ScanContext(AnalysisResult Result, ShapeLinker.LinkIndex<CqrsRequest> Requests, ShapeLinker.LinkIndex<CqrsNotification> Notifications,
        HashSet<string> DeclaredClasses, HashSet<string> HandlerNames, HashSet<string> NotificationHandlerNames, HashSet<string> TestProjects);
}
