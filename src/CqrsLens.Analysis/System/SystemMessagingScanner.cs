using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Discovers gRPC services, background workers, message consumers, and published events/topics.</summary>
internal static partial class SystemMessagingScanner {
    private static readonly string[] ConsumerInterfaces = ["IIntegrationEventHandler", "IConsumer", "IHandleMessages", "IEventHandler"];
    private static readonly HashSet<string> WorkerBaseTypes = new(StringComparer.Ordinal)
        { "BackgroundService", "IHostedService", "IHostedLifecycleService", "IJob" };
    private static readonly char[] DeclarationBoundaries = [';', '{', '}', ']'];

    [GeneratedRegex(@"(?:(?<ovr>override|virtual|new|sealed|public)\s+)*(?<ret>[^\(\{;=]+?)\s+(?<method>[A-Za-z_]\w*)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex GrpcMethodHeaderRegex();

    [GeneratedRegex(@"\bstatic\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex StaticKeywordRegex();

    [GeneratedRegex(@"\[CapSubscribe\s*\(\s*(?:@?""(?<topic>[^""]+)""|(?<sym>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*))\s*(?:,|\))", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CapSubscribeAttrRegex();

    [GeneratedRegex(
        @"(?<hasDot>\.\s*)?(?<method>PublishThroughEventBusAsync|SaveAndPublishEventAsync|AddAndSaveEventAsync|PublishEventAsync|PublishAsync|Publish|SendAsync|Send|EnqueueAsync|AddDomainEvent|RaiseDomainEvent|QueueDomainEvent|RegisterDomainEvent|PublishDomainEvent|EnqueueDomainEvent)\s*(?:<\s*(?<generic>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*(?:,|>))?\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PublishCallRegex();

    [GeneratedRegex(@"^new\s+(?:global::)?(?<type>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^(){};]*?>)?)\s*[\(\{]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingObjectCreationRegex();

    [GeneratedRegex(@"^@?[A-Za-z_]\w*(?:\s*\.\s*@?[A-Za-z_]\w*)*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SimpleIdentifierRegex();

    [GeneratedRegex(@"(?<![\w@.])(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()=]*?>)?(?:\s*\[\s*\])*\??)\s+(?<name>@?[A-Za-z_]\w*)\s*(?=[;=,)])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TypedDeclarationRegex();

    [GeneratedRegex(@"\bvar\s+(?<name>@?[A-Za-z_]\w*)\s*=\s*(?<init>[^;]*)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex VarDeclarationRegex();

    [GeneratedRegex(@"^(?:global::)?(?<type>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*?)\s*\.\s*(?<method>[A-Za-z_]\w*)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex FactoryCallRegex();

    [GeneratedRegex(@"\bvar\s+(?<name>@?[A-Za-z_]\w*)\s*=\s*(?:await\s+)?(?:global::)?(?<type>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*?)\s*\.\s*(?<method>[A-Za-z_]\w*)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex VarFactoryDeclarationRegex();

    [GeneratedRegex(@"\bstatic\s+(?:(?:new|public|internal|private|protected)\s+)*(?<ret>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*\??\s+(?<method>[A-Za-z_]\w*)\s*[<(]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StaticFactoryDeclarationRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WhitespaceRegex();
    private static readonly HashSet<string> IgnoredEventTypes = new(StringComparer.OrdinalIgnoreCase) {
        "object", "string", "bool", "byte", "short", "int", "long", "float", "double", "decimal",
        "char", "Guid", "DateTime", "DateTimeOffset", "TimeSpan", "CancellationToken", "Task",
        "ValueTask", "dynamic", "var", "Exception", "EventArgs", "IntegrationEvent", "DomainEvent",
        "INotification", "IEvent", "IIntegrationEvent", "IDomainEvent", "IMessage", "IRequest",
        "ICommand", "IQuery", "Type", "JsonElement", "JsonNode", "JsonDocument", "MemoryStream",
        "HttpRequestMessage", "HttpResponseMessage", "HttpContent", "StringContent", "JsonContent",
        "ByteArrayContent", "StreamContent", "FormUrlEncodedContent", "MultipartFormDataContent",
        "MailMessage", "MimeMessage", "ReadOnlyMemory", "Memory", "ArraySegment", "Span", "ReadOnlySpan", "CancellationTokenSource",
    };
    private static readonly HashSet<string> NonMessagingReceivers = new(StringComparer.OrdinalIgnoreCase) {
        "logger", "log", "http", "httpclient", "smtp", "smtpclient", "email", "emailsender",
        "mail", "mailclient", "sms", "smssender", "websocket", "socket", "tcpclient", "udpclient", "console", "telemetry", "telemetryclient", "process",
    };
    private static readonly HashSet<string> NonMessagingReceiverTypes = new(StringComparer.OrdinalIgnoreCase) {
        "HttpClient", "IHttpClientFactory", "SmtpClient", "WebSocket", "ClientWebSocket",
        "Socket", "UdpClient", "TcpClient", "NetworkStream", "ILogger", "TelemetryClient",
        "IEmailSender", "EmailSender", "MailClient", "ISmsSender", "SmsSender",
    };
    private static readonly HashSet<string> NonTypeWords = new(StringComparer.Ordinal) {
        "return", "await", "throw", "new", "else", "in", "out", "ref", "yield", "case", "goto", "using",
        "is", "as", "not", "and", "or", "when", "var", "typeof", "nameof", "default", "const", "static",
        "readonly", "public", "private", "protected", "internal", "async", "base", "this", "select", "from",
        "where", "let", "orderby", "group", "into", "join", "on", "equals", "by", "class", "record", "struct",
        "interface", "enum", "namespace", "params", "sealed", "virtual", "override", "abstract", "partial",
        "required", "volatile", "unsafe", "fixed", "lock", "checked", "unchecked",
    };
    internal static void Discover(SystemEntrypointDiscovery.Context context, List<SystemEntrypointInfo> target) {
        DiscoverGrpc(context, target);
        DiscoverWorkersAndConsumers(context, target);
    }
    private static void DiscoverGrpc(SystemEntrypointDiscovery.Context context, List<SystemEntrypointInfo> target) {
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || scan.Classes.Count == 0) continue;
            var hasCallCtx = ApiEndpointDiscovery.ContainsMaskedToken(file.Code, mask, 0, file.Code.Length, "ServerCallContext");
            var hasGrpc = scan.Usings.Any(u => u.Target.StartsWith("Grpc.", StringComparison.Ordinal)) || (!string.IsNullOrWhiteSpace(file.ProjectName) &&
                           context.ProjectsByName.TryGetValue(file.ProjectName, out var proj) &&
                           proj.PackageReferences.Any(p => p.StartsWith("Grpc.", StringComparison.OrdinalIgnoreCase)));
            if (!hasCallCtx && !hasGrpc) continue;
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
                var attrStart = ApiEndpointDiscovery.FindAttrPrefixStart(file.Code, mask, decl.DeclarationIndex, 300);
                var pre = mask.CodeOnly(attrStart, decl.DeclarationIndex - attrStart);
                var bnd = pre.LastIndexOfAny(DeclarationBoundaries);
                if (DeepSliceSyntax.SafeIsMatch(StaticKeywordRegex(), bnd >= 0 ? pre[(bnd + 1)..] : pre)) continue;
                var hasDottedBase = !string.IsNullOrWhiteSpace(decl.BaseList) && decl.BaseTypeNames.Any(b => {
                    var s = CSharpScanner.SimpleName(b);
                    return b.Contains('.', StringComparison.Ordinal) && s.EndsWith("Base", StringComparison.Ordinal) && s.Length > 4;
                });
                if (!hasCallCtx && !(hasGrpc && hasDottedBase)) continue;
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                foreach (var match in DeepSliceSyntax.SafeMatches(GrpcMethodHeaderRegex(), file.Code, decl.BodySpan.Start)) {
                    if (match.Index >= bodyEnd) break;
                    if (!mask.IsCode(match.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, match.Index), decl)) continue;
                    var methodName = match.Groups["method"].Value;
                    var retType = match.Groups["ret"].Value;
                    if (string.Equals(methodName, decl.Name, StringComparison.Ordinal) || DeepSliceSyntax.SafeIsMatch(StaticKeywordRegex(), retType)) continue;
                    var openParen = match.Index + match.Length - 1;
                    var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                    if (closeParen < 0 || closeParen >= bodyEnd) continue;
                    var paramsCode = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                    if (IsExtensionMethod(paramsCode)) continue;
                    var hasParamCtx = paramsCode.Contains("ServerCallContext", StringComparison.Ordinal);
                    var isOvr = match.Groups["ovr"].Success && string.Equals(match.Groups["ovr"].Value, "override", StringComparison.Ordinal);
                    var isAsync = !retType.Contains("void", StringComparison.Ordinal) &&
                        (retType.Contains("Task", StringComparison.Ordinal) || retType.Contains("ValueTask", StringComparison.Ordinal) ||
                         retType.Contains("IAsyncEnumerable", StringComparison.Ordinal));
                    if (!(hasParamCtx && (hasGrpc || hasDottedBase)) && !(hasDottedBase && isOvr && isAsync && !string.IsNullOrWhiteSpace(paramsCode)))
                        continue;
                    var mStart = closeParen + 1;
                    var mEnd = DeepSliceSyntax.FindMethodEnd(file.Code, mask, mStart, bodyEnd);
                    var bodyCode = mask.CodeOnly(mStart, Math.Max(0, mEnd - mStart));
                    var matched = MatchReq(context, file, scan, decl, paramsCode, bodyCode);
                    var trigger = $"{decl.Name}.{methodName}";
                    EmitEntrypoint(context, file, scan, mask, decl, trigger, SystemEntrypointKind.Grpc,
                        matched.Count > 0 ? SystemExecutionStyle.Cqrs : SystemExecutionStyle.Direct, "GRPC", trigger, paramsCode, bodyCode, mStart, mEnd,
                        SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index), matched, target, scopeToMethod: true);
                }
            }
        }
    }
    private static bool IsExtensionMethod(string paramsCode) {
        var i = 0;
        while (i < paramsCode.Length) {
            while (i < paramsCode.Length && char.IsWhiteSpace(paramsCode[i])) i++;
            if (i < paramsCode.Length && paramsCode[i] == '[') {
                var depth = 0;
                while (i < paramsCode.Length) {
                    if (paramsCode[i] == '[') depth++;
                    else if (paramsCode[i] == ']') { depth--; i++; if (depth == 0) break; continue; }
                    i++;
                }
                continue;
            }
            break;
        }
        return paramsCode.AsSpan(i).StartsWith("this", StringComparison.Ordinal) && i + 4 < paramsCode.Length && char.IsWhiteSpace(paramsCode[i + 4]);
    }
    private static void DiscoverWorkersAndConsumers(SystemEntrypointDiscovery.Context context, List<SystemEntrypointInfo> target) {
        var hasCustomConsumers = ConsumerInterfaces.Any(ci => context.Hierarchy.HasInterface(ci));
        var workerCache = new Dictionary<CSharpScanner.ClassDecl, bool>(ReferenceEqualityComparer.Instance);
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || scan.Classes.Count == 0) continue;
            var hasCap = file.Code.Contains("CapSubscribe", StringComparison.Ordinal);
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
                var hasBase = !string.IsNullOrWhiteSpace(decl.BaseList);
                var isWorker = hasBase && IsWorkerClass(context, decl, workerCache);
                var consumed = hasBase ? CollectConsumedMessageTypes(context, decl, hasCustomConsumers) : Array.Empty<string>();
                var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
                if (isWorker || consumed.Count > 0) {
                    var maskedBody = mask.CodeOnly(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start);
                    var paramsCode = decl.PrimaryConstructorParameters ?? "";
                    var loc = SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, decl.NameIndex);
                    var matched = MatchReq(context, file, scan, decl, paramsCode, maskedBody);
                    if (isWorker)
                        EmitEntrypoint(context, file, scan, mask, decl, decl.Name, SystemEntrypointKind.Worker,
                            SystemExecutionStyle.Worker, "WORKER", decl.Name, paramsCode, maskedBody, decl.BodySpan.Start, bodyEnd, loc, matched, target);
                    foreach (var msg in consumed)
                        EmitEntrypoint(context, file, scan, mask, decl, decl.Name, SystemEntrypointKind.MessageConsumer,
                            SystemExecutionStyle.EventConsumer, "CONSUME", msg, paramsCode, maskedBody, decl.BodySpan.Start, bodyEnd, loc, matched, target);
                }
                if (hasCap && file.Code.AsSpan(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start).Contains("CapSubscribe", StringComparison.Ordinal)) {
                    foreach (var cap in DeepSliceSyntax.SafeMatches(CapSubscribeAttrRegex(), file.Code, decl.BodySpan.Start)) {
                        if (cap.Index >= bodyEnd) break;
                        if (!mask.IsCode(cap.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(scan.Classes, cap.Index), decl)) continue;
                        var topic = cap.Groups["topic"].Success ? cap.Groups["topic"].Value : cap.Groups["sym"].Value;
                        if (string.IsNullOrWhiteSpace(topic) || !TryLocateAttributedMethod(file.Code, mask, cap.Index, bodyEnd, out var mName, out var openParen))
                            continue;
                        var closeParen = DeepSliceSyntax.FindMatchingParen(file.Code, mask, openParen);
                        if (closeParen < 0 || closeParen >= bodyEnd) continue;
                        var paramsCode = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                        var mStart = closeParen + 1;
                        var mEnd = DeepSliceSyntax.FindMethodEnd(file.Code, mask, mStart, bodyEnd);
                        var bodyCode = mask.CodeOnly(mStart, Math.Max(0, mEnd - mStart));
                        EmitEntrypoint(context, file, scan, mask, decl, $"{decl.Name}.{mName}",
                            SystemEntrypointKind.MessageConsumer, SystemExecutionStyle.EventConsumer, "CONSUME", topic, paramsCode, bodyCode, mStart, mEnd,
                            SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, cap.Index),
                            MatchReq(context, file, scan, decl, paramsCode, bodyCode), target, scopeToMethod: true);
                    }
                }
            }
        }
    }
    private static List<CqrsRequest> MatchReq(SystemEntrypointDiscovery.Context context, SourceFile file, CSharpScanner.FileScan scan,
        CSharpScanner.ClassDecl decl, string paramsCode, string bodyCode) => context.RequestsBySimple.Count > 0
            ? ApiEndpointDiscovery.FindReferencedRequests(paramsCode, bodyCode, context.RequestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes)
            : [];
    private static void EmitEntrypoint(SystemEntrypointDiscovery.Context context, SourceFile file, CSharpScanner.FileScan scan, SourceMask mask,
        CSharpScanner.ClassDecl decl, string name, SystemEntrypointKind kind, SystemExecutionStyle style,
        string method, string trigger, string paramsCode, string bodyCode, int spanStart, int spanEnd,
        SourceLocation? location, List<CqrsRequest> matchedRequests, List<SystemEntrypointInfo> target, bool scopeToMethod = false) {
        var ep = new SystemEntrypointInfo {
            Name = name, Kind = kind, ExecutionStyle = style, Method = method, RouteOrTrigger = trigger, ProjectName = file.ProjectName, Location = location,
        };
        SystemDependencyTracer.Trace(context, file, scan, mask, decl, paramsCode, bodyCode, spanStart, spanEnd, ep, matchedRequests, scopeToMethodBody: scopeToMethod);
        target.Add(ep);
    }
    private static bool TryLocateAttributedMethod(string code, SourceMask mask, int attrStart, int bodyEnd, out string methodName, out int openParen) {
        methodName = ""; openParen = -1;
        var i = SkipAttributeBracket(code, mask, attrStart, bodyEnd);
        while (i >= 0 && i < bodyEnd) {
            while (i < bodyEnd && (!mask.IsCode(i) || char.IsWhiteSpace(code[i]))) i++;
            if (i < bodyEnd && code[i] == '[' && mask.IsCode(i)) i = SkipAttributeBracket(code, mask, i, bodyEnd);
            else break;
        }
        if (i < 0) return false;
        int angleDepth = 0, wordCount = 0;
        string lastWord = "", wordBeforeGeneric = "";
        var sawGenericAfterWord = false;
        while (i < bodyEnd) {
            if (!mask.IsCode(i)) { i++; continue; }
            var ch = code[i];
            if (ch is ';' or '{' or '}' or '=' or ')' or ',') return false;
            if (ch == '<') { if (angleDepth == 0) { wordBeforeGeneric = lastWord; sawGenericAfterWord = false; } angleDepth++; i++; continue; }
            if (ch == '>') { if (angleDepth > 0 && --angleDepth == 0) sawGenericAfterWord = true; i++; continue; }
            if (ch == '(' && angleDepth == 0) {
                methodName = sawGenericAfterWord ? wordBeforeGeneric : lastWord;
                openParen = i;
                return wordCount >= 2 && methodName.Length > 0 && methodName is not ("class" or "record" or "struct" or "interface" or "enum" or "return");
            }
            if (angleDepth == 0 && (char.IsLetter(ch) || ch == '_' || ch == '@')) {
                var start = i++;
                while (i < bodyEnd && mask.IsCode(i) && (char.IsLetterOrDigit(code[i]) || code[i] == '_')) i++;
                var token = code[start..i].TrimStart('@');
                if (token is "class" or "record" or "struct" or "interface" or "enum") return false;
                lastWord = token; sawGenericAfterWord = false; wordCount++;
                continue;
            }
            i++;
        }
        return false;
    }
    private static int SkipAttributeBracket(string code, SourceMask mask, int start, int limit) {
        for (var (i, depth) = (start, 0); i < limit; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '[') depth++;
            else if (code[i] == ']' && --depth == 0) return i + 1;
        }
        return -1;
    }
    private static bool IsWorkerClass(SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl decl, Dictionary<CSharpScanner.ClassDecl, bool> cache)
    {
        if (cache.TryGetValue(decl, out var cached)) return cached;
        cache[decl] = false;
        if (decl.BaseRawNames.Any(WorkerBaseTypes.Contains)) return cache[decl] = true;
        foreach (var baseName in decl.BaseTypeNames) {
            if (context.ClassesBySimpleName.ContainsKey(CSharpScanner.SimpleName(baseName)) &&
                context.Hierarchy.TryResolveClass(baseName, decl.Namespace, decl.Usings, decl.ContainingTypes, 0, out _) is { } res &&
                IsWorkerClass(context, res, cache))
                return cache[decl] = true;
        }
        return false;
    }
    private static IReadOnlyList<string> CollectConsumedMessageTypes(SystemEntrypointDiscovery.Context context, CSharpScanner.ClassDecl decl, bool hasCustomConsumers)
    {
        var messages = new List<string>();
        var bindings = TypeHierarchy.EmptyBindings;
        var current = decl;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var depth = 0; depth < 8 && current is not null; depth++) {
            foreach (var root in ConsumerInterfaces) {
                if (!current.BaseRawNames.Contains(root, StringComparer.Ordinal)) continue;
                foreach (var args in CSharpScanner.ExtractAllGenericArguments(current.BaseList, root)) {
                    if (args.Count < 1) continue;
                    var rawTarget = bindings.Count == 0 ? args[0] : TypeHierarchy.Substitute(args[0], bindings);
                    var simple = CSharpScanner.UnqualifiedTypeName(rawTarget);
                    if (!string.IsNullOrEmpty(simple) && !decl.TypeParameters.Contains(simple, StringComparer.Ordinal) &&
                        !current.TypeParameters.Contains(simple, StringComparer.Ordinal))
                        DeepSliceSyntax.AddUnique(messages, simple);
                }
            }
            if (!visited.Add(current.FullName)) break;
            CSharpScanner.ClassDecl? next = null;
            IReadOnlyDictionary<string, string> nextBindings = TypeHierarchy.EmptyBindings;
            foreach (var part in CSharpScanner.SplitTopLevel(current.BaseList)) {
                var (baseName, rawArgs) = CSharpScanner.ParseTypeReference(part);
                if (!context.ClassesBySimpleName.ContainsKey(CSharpScanner.SimpleName(baseName))) continue;
                var subArgs = bindings.Count == 0 ? rawArgs : rawArgs.Select(a => TypeHierarchy.Substitute(a, bindings)).ToList();
                var resolved = context.Hierarchy.TryResolveClass(baseName, current.Namespace, current.Usings, current.ContainingTypes, subArgs.Count, out _);
                if (resolved is not null) { next = resolved; nextBindings = TypeHierarchy.Bind(resolved.TypeParameters, subArgs); break; }
            }
            (current, bindings) = (next, nextBindings);
        }
        if (hasCustomConsumers) {
            var implemented = new List<TypeHierarchy.ImplementedInterface>();
            context.Hierarchy.CollectImplementedInterfaces(decl, implemented);
            foreach (var impl in implemented) {
                if (impl.IsOpenGeneric || impl.Arguments.Count < 1 || !ConsumerInterfaces.Contains(CSharpScanner.SimpleNameFromIdentity(impl.Identity), StringComparer.Ordinal)) continue;
                var simple = CSharpScanner.UnqualifiedTypeName(impl.Arguments[0]);
                if (!string.IsNullOrEmpty(simple) && !decl.TypeParameters.Contains(simple, StringComparer.Ordinal)) DeepSliceSyntax.AddUnique(messages, simple);
            }
        }
        return messages;
    }
    internal static IReadOnlyList<SystemEntrypointDiscovery.PublishedEventHit> ScanAllPublishedEvents(SystemEntrypointDiscovery.Context context) {
        var hits = new List<SystemEntrypointDiscovery.PublishedEventHit>();
        var seen = new HashSet<(string Project, string File, int Offset, string Event)>();
        foreach (var (file, scan, mask) in context.ParsedFiles) {
            if (context.IsTestFile(file) || !MightContainPublishCall(file.Code)) continue;
            var projectName = file.ProjectName ?? "";
            foreach (var match in DeepSliceSyntax.SafeMatches(PublishCallRegex(), file.Code)) {
                if (!mask.IsCode(match.Index)) continue;
                var method = match.Groups["method"].Value;
                var isDomain = method is "AddDomainEvent" or "RaiseDomainEvent" or "QueueDomainEvent" or "RegisterDomainEvent" or "PublishDomainEvent" or "EnqueueDomainEvent";
                if ((!isDomain && !match.Groups["hasDot"].Success) || IsMethodDeclarationHeader(file.Code, mask, match.Index)) continue;
                var decl = DeepSliceSyntax.InnermostClass(scan.Classes, match.Index);
                if (decl is { BodySpan: var bs } && bs.End <= bs.Start) continue;
                var dotReceiver = match.Groups["hasDot"].Success ? ReceiverTypeMapBuilder.GetReceiverIdentifier(file.Code, match.Groups["hasDot"].Index) : null;
                if (!isDomain && dotReceiver is not null && NonMessagingReceivers.Contains(dotReceiver.TrimStart('_'))) continue;
                Dictionary<string, string>? localMap = null;
                Dictionary<string, string> GetLocalMap() {
                    if (localMap is not null) return localMap;
                    var (s0, s1) = FindLocalScopeBounds(file.Code, mask, decl, match.Index);
                    return localMap = BuildScopeVariableMap(file.Code, mask, s0, s1,
                        decl is not null ? SystemEntrypointDiscovery.Context.GetClassMemberMap(decl, file.Code, mask, scan.Classes) : null);
                }
                if (!isDomain && dotReceiver is not null && GetLocalMap().TryGetValue(dotReceiver, out var rType)) {
                    var rSimple = CSharpScanner.UnqualifiedTypeName(rType);
                    if (NonMessagingReceiverTypes.Contains(rSimple) || rSimple.StartsWith("ILogger", StringComparison.Ordinal)) continue;
                }
                var senderFull = decl?.FullName ?? Path.GetFileNameWithoutExtension(file.Path);
                var firstArg = ExtractFirstArgument(file.Code, mask, match.Index + match.Length);
                if (!isDomain && method is "Publish" or "PublishAsync" or "Send" or "SendAsync" &&
                    TryExtractStringLiteral(firstArg, out var topic) && !string.IsNullOrWhiteSpace(topic)) {
                    if (seen.Add((projectName, file.Path, match.Index, topic)))
                        hits.Add(new(projectName, file.Path, match.Index, senderFull, topic, topic, null, IsTopic: true,
                            SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index)));
                    continue;
                }
                var rawType = match.Groups["generic"].Success && match.Groups["generic"].Value.Length > 0
                    ? match.Groups["generic"].Value : ResolveArgumentType(firstArg, GetLocalMap());
                rawType ??= ResolveFactoryArgumentType(context, file.Code, mask, decl, scan, match.Index, firstArg);
                if (string.IsNullOrWhiteSpace(rawType)) continue;
                var (parsedName, parsedArgs) = CSharpScanner.ParseTypeReference(rawType);
                var simple = parsedName.Length > 0 ? CSharpScanner.UnqualifiedTypeName(parsedName) : "";
                if (simple.Length == 0 || IgnoredEventTypes.Contains(simple) || simple.EndsWith("EventArgs", StringComparison.Ordinal) ||
                    (decl is not null && decl.TypeParameters.Contains(simple, StringComparer.Ordinal)))
                    continue;
                var resolvedClass = context.Hierarchy.TryResolveClass(parsedName, decl?.Namespace ?? scan.Namespace, scan.Usings,
                    decl?.ContainingTypes ?? (IReadOnlyList<string>)Array.Empty<string>(), parsedArgs.Count, out _);
                if (resolvedClass is { IsAbstract: true }) continue;
                var resolvedFull = resolvedClass?.FullName;
                if (method is "Send" or "SendAsync" && ((resolvedFull is not null && context.RequestsByFullName.ContainsKey(resolvedFull)) ||
                     (resolvedFull is null && context.RequestsBySimple.ContainsKey(simple))))
                    continue;
                var eventName = resolvedFull ?? simple;
                if (seen.Add((projectName, file.Path, match.Index, eventName)))
                    hits.Add(new(projectName, file.Path, match.Index, senderFull, eventName, simple, resolvedFull, IsTopic: false,
                        SourceLocation.Create(file.Path, context.Result.RootPath, file.Code, match.Index),
                        Math.Max(parsedArgs.Count, resolvedClass?.TypeParameters.Count ?? 0)));
            }
        }
        return hits;
    }
    /// <summary>
    /// The type of a published argument created by a static factory: <c>Publish(T.Create(...))</c>, or a local initialised with
    /// one (<c>var e = T.Create(...); Publish(e)</c>). Only when T resolves to a scanned class that declares a static member of that
    /// name returning T, so an arbitrary <c>Foo.Bar(...)</c> call is never read as creating a <c>Foo</c>.
    /// </summary>
    private static string? ResolveFactoryArgumentType(SystemEntrypointDiscovery.Context context, string code, SourceMask mask,
        CSharpScanner.ClassDecl? decl, CSharpScanner.FileScan scan, int callIndex, string firstArg) {
        var arg = firstArg.Trim();
        if (arg.StartsWith("await ", StringComparison.Ordinal)) arg = arg[6..].TrimStart();
        var factory = DeepSliceSyntax.SafeMatch(FactoryCallRegex(), arg);
        if (factory.Success && !IsWholeCall(arg, factory.Index + factory.Length - 1, terminator: null)) return null;
        if (!factory.Success && DeepSliceSyntax.SafeIsMatch(SimpleIdentifierRegex(), arg) && !arg.Contains('.', StringComparison.Ordinal)) {
            var (s0, _) = FindLocalScopeBounds(code, mask, decl, callIndex);
            if (callIndex <= s0) return null;
            var name = arg.TrimStart('@');
            var slice = mask.CodeOnly(s0, callIndex - s0);
            Match? last = null;
            foreach (var m in DeepSliceSyntax.SafeMatches(VarFactoryDeclarationRegex(), slice))
                if (string.Equals(m.Groups["name"].Value.TrimStart('@'), name, StringComparison.Ordinal)) last = m;
            if (last is null || !IsWholeCall(slice, last.Index + last.Length - 1, terminator: ';')) return null;
            factory = last;
        }
        if (!factory.Success) return null;
        var typeText = WhitespaceRegex().Replace(factory.Groups["type"].Value, "");
        var method = factory.Groups["method"].Value;
        if (typeText.Length == 0 || !char.IsUpper(CSharpScanner.SimpleName(typeText)[0])) return null;
        var target = context.Hierarchy.TryResolveClass(typeText, decl?.Namespace ?? scan.Namespace, scan.Usings,
            decl?.ContainingTypes ?? (IReadOnlyList<string>)Array.Empty<string>(), 0, out _);
        if (target is null || !context.FileByClass.TryGetValue(target, out var entry)) return null;
        var (bodyStart, bodyEnd) = target.BodySpan;
        if (bodyEnd <= bodyStart || bodyEnd > entry.File.Code.Length) return null;
        var body = entry.Mask.CodeOnly(bodyStart, bodyEnd - bodyStart);
        foreach (var m in DeepSliceSyntax.SafeMatches(StaticFactoryDeclarationRegex(), body))
            if (string.Equals(m.Groups["method"].Value, method, StringComparison.Ordinal) &&
                string.Equals(CSharpScanner.SimpleName(WhitespaceRegex().Replace(m.Groups["ret"].Value, "")), target.Name, StringComparison.Ordinal))
                return typeText;
        return null;
    }
    /// <summary>True when the call whose '(' is at <paramref name="openParen"/> is the whole expression: nothing but whitespace follows
    /// its closing ')' up to the end of the text, or up to <paramref name="terminator"/>. Rejects <c>T.Create(...).With(...)</c>.</summary>
    private static bool IsWholeCall(string text, int openParen, char? terminator) {
        var depth = 0;
        for (var i = openParen; i < text.Length; i++) {
            var c = text[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') {
                if (--depth != 0) continue;
                for (var j = i + 1; j < text.Length; j++) {
                    if (char.IsWhiteSpace(text[j])) continue;
                    return terminator is { } t && text[j] == t;
                }
                return terminator is null;
            }
        }
        return false;
    }
    internal static Dictionary<string, string> BuildClassMemberMap(
        CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes) {
        var members = new List<(string Type, string Name)>();
        ReceiverTypeMapBuilder.ExtractParameters(decl, code, mask, classes, members);
        ReceiverTypeMapBuilder.CollectClassLevelDeclarations(decl, code, mask, classes, members);
        foreach (var prop in decl.Properties)
            if (prop.Name.Length > 0 && prop.Type.Length > 0) members.Add((prop.Type, prop.Name));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, name) in members)
            if (name.TrimStart('@') is { Length: > 0 } n && type.Length > 0) map.TryAdd(n, type);
        return map;
    }
    internal static Dictionary<string, string> BuildScopeVariableMap(string code, SourceMask mask, int scopeStart, int scopeEnd,
        IReadOnlyDictionary<string, string>? baseMembers, bool alreadyMasked = false) {
        var map = baseMembers is not null ? new Dictionary<string, string>(baseMembers, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (scopeEnd <= scopeStart || scopeStart < 0 || scopeEnd > code.Length) return map;
        var slice = alreadyMasked && scopeStart == 0 && scopeEnd == code.Length ? code : mask.CodeOnly(scopeStart, scopeEnd - scopeStart);
        foreach (var (name, type) in ScopeDeclarationMemo.Get(slice, FindScopeDeclarations)) map[name] = type;
        return map;
    }

    private static readonly ContentMemo<(string Name, string Type)[]> ScopeDeclarationMemo = new();

    /// <summary>The typed and <c>var x = new T(...)</c> declarations in a masked slice, in the order they are applied (later wins).</summary>
    private static (string Name, string Type)[] FindScopeDeclarations(string slice) {
        var found = new List<(string, string)>();
        foreach (var m in DeepSliceSyntax.SafeMatches(TypedDeclarationRegex(), slice)) {
            var rawType = m.Groups["type"].Value.Trim();
            if (rawType.Length == 0 || NonTypeWords.Contains(rawType)) continue;
            var name = m.Groups["name"].Value.TrimStart('@');
            if (name.Length > 0) found.Add((name, CompactTypeSpacing(rawType)));
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(VarDeclarationRegex(), slice)) {
            var name = m.Groups["name"].Value.TrimStart('@');
            if (name.Length == 0) continue;
            var init = m.Groups["init"].Value.Trim();
            if (init.StartsWith("await ", StringComparison.Ordinal)) init = init[6..].TrimStart();
            if (DeepSliceSyntax.SafeMatch(LeadingObjectCreationRegex(), init) is { Success: true } created &&
                CompactTypeSpacing(created.Groups["type"].Value) is { Length: > 0 } createdType)
                found.Add((name, createdType));
        }
        return found.ToArray();
    }
    internal static (int Start, int End) FindLocalScopeBounds(string code, SourceMask mask, CSharpScanner.ClassDecl? decl, int index) {
        if (decl is null) return (0, code.Length);
        var bodyEnd = Math.Min(code.Length, decl.BodySpan.End);
        var openBrace = code.IndexOf('{', decl.BodySpan.Start);
        if (openBrace < 0 || openBrace >= bodyEnd) return (decl.BodySpan.Start, bodyEnd);
        var closeBrace = mask.FindMatchingBrace(openBrace);
        var limit = closeBrace > openBrace ? Math.Min(bodyEnd, closeBrace) : bodyEnd;
        var memberStart = openBrace + 1;
        for (var i = openBrace + 1; i < limit; i++) {
            if (!mask.IsCode(i)) continue;
            var c = code[i];
            if (c == '(') { var cp = DeepSliceSyntax.FindMatchingParen(code, mask, i); if (cp > i) i = cp; }
            else if (c == '{') {
                var bc = mask.FindMatchingBrace(i);
                if (bc <= i) break;
                if (index >= memberStart && index <= bc) return (memberStart, Math.Min(limit, bc + 1));
                i = bc; memberStart = bc + 1;
            } else if (c == ';') {
                if (index >= memberStart && index <= i) return (memberStart, Math.Min(limit, i + 1));
                memberStart = i + 1;
            }
        }
        return (decl.BodySpan.Start, bodyEnd);
    }
    private static string? ResolveArgumentType(string argument, Dictionary<string, string> localMap) {
        var arg = argument.Trim();
        if (arg.Length == 0) return null;
        if (DeepSliceSyntax.SafeMatch(LeadingObjectCreationRegex(), arg) is { Success: true } created) return CompactTypeSpacing(created.Groups["type"].Value);
        return DeepSliceSyntax.SafeIsMatch(SimpleIdentifierRegex(), arg) && localMap.TryGetValue(arg.TrimStart('@'), out var declared) && declared.Length > 0
            ? declared : null;
    }
    private static bool TryExtractStringLiteral(string rawArg, out string value) {
        value = "";
        var t = rawArg.Trim();
        if (t.StartsWith("@\"", StringComparison.Ordinal) && t.EndsWith('"') && t.Length >= 3)
            return (value = t[2..^1].Replace("\"\"", "\"", StringComparison.Ordinal)).Length <= 200;
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"' && t.IndexOf('"', 1) == t.Length - 1) return (value = t[1..^1]).Length <= 200;
        return false;
    }
    private static string ExtractFirstArgument(string code, SourceMask mask, int start) {
        int depth = 0, i = start;
        for (; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            var c = code[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') { if (c == ')' && depth == 0) break; if (depth > 0) depth--; }
            else if (depth == 0 && c is ',' or ';') break;
        }
        return i > start ? code[start..i] : "";
    }
    private static bool IsMethodDeclarationHeader(string code, SourceMask mask, int methodIndex) {
        var start = ApiEndpointDiscovery.FindAttrPrefixStart(code, mask, methodIndex, 120);
        // The header is the text since the previous statement boundary: a 120-character window can otherwise reach back past the
        // enclosing method's '{' and read its signature ("public async Task Handle(...) { await bus.Publish(") as this call's.
        for (var i = methodIndex - 1; i >= start; i--)
            if (mask.IsCode(i) && code[i] is '=' or ';' or '{' or '}') { start = i + 1; break; }
        var p = mask.CodeOnly(start, methodIndex - start).Trim();
        return p.Length > 0 && !p.EndsWith('.') && (p.Contains("void ", StringComparison.Ordinal) || p.Contains("Task ", StringComparison.Ordinal) ||
                p.Contains("Task<", StringComparison.Ordinal) || p.Contains("ValueTask", StringComparison.Ordinal) ||
                p.StartsWith("public ", StringComparison.Ordinal) || p.StartsWith("private ", StringComparison.Ordinal) ||
                p.StartsWith("protected ", StringComparison.Ordinal) || p.StartsWith("internal ", StringComparison.Ordinal));
    }
    private static bool MightContainPublishCall(string code)
        => code.Contains("Publish", StringComparison.Ordinal) || code.Contains(".Send", StringComparison.Ordinal) ||
           code.Contains("AddAndSaveEventAsync", StringComparison.Ordinal) || code.Contains("EnqueueAsync", StringComparison.Ordinal) ||
           code.Contains("DomainEvent", StringComparison.Ordinal);
    private static string CompactTypeSpacing(string type) {
        try { return WhitespaceRegex().Replace(type.Trim(), ""); }
        catch (RegexMatchTimeoutException) { return type.Trim(); }
    }
}
