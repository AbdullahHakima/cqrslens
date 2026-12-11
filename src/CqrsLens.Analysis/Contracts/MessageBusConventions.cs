using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Models message-bus consumers (MassTransit, NServiceBus, Rebus, Brighter) as CQRS slices: a consumed message
/// declared in the scan becomes a request (command) or notification (event) with <c>ViaMarker</c> set to the
/// bus, and each consumer becomes its handler. See docs/design/message-bus-consumers.md.
/// Runs over the shared parsed workspace, so text and Roslyn modes produce the same model.
/// </summary>
internal static partial class MessageBusConventions {
    public const string MassTransit = "MassTransit"; public const string NServiceBus = "NServiceBus";
    public const string Rebus = "Rebus"; public const string Brighter = "Brighter";
    public static readonly IReadOnlySet<string> BusMarkers = new HashSet<string>(StringComparer.Ordinal) { MassTransit, NServiceBus, Rebus, Brighter };

    private enum MessageKind { Command, Event }
    private sealed record MessageDecl(string Name, string Namespace, IReadOnlyList<string> ContainingTypes, IReadOnlyList<string> BaseRawNames,
        SourceFile File, int Index, bool IsGeneric) {
        public string FullName => TypeFullName.Compose(Namespace, ContainingTypes, Name);
    }
    private sealed record Consumer(CSharpScanner.ClassDecl Decl, SourceFile File, string Bus, MessageDecl Message);

    [GeneratedRegex(@"\bEvent\s*<\s*(?<type>[A-Za-z_][\w.]*)\s*>\s+[A-Za-z_]\w*\s*\{", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StateMachineEventRegex();

    [GeneratedRegex(@"\b(?<verb>Send|SendLocal|SendAsync|Post|PostAsync|DepositPost|DepositPostAsync|Publish|PublishAsync)\s*(?:<\s*(?<generic>[A-Za-z_][\w.]*)\s*>\s*\(|\(\s*new\s+(?<created>[A-Za-z_][\w.]*)\s*[({])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex VerbRegex();

    [GeneratedRegex(@"\bIRequestClient\s*<\s*(?<type>[A-Za-z_][\w.]*)\s*>", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RequestClientRegex();

    internal static void Apply(SourceWorkspace workspace, AnalysisResult result) {
        var packagesByProject = result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.SelectMany(p => p.PackageReferences).ToList(), StringComparer.OrdinalIgnoreCase);
        var parsed = workspace.SuccessfullyParsed.ToList();
        var declarations = IndexDeclarations(parsed);
        var consumers = new List<Consumer>();
        foreach (var file in parsed) {
            foreach (var decl in file.Scan!.Classes) {
                if (decl.IsAbstract || decl.TypeParameters.Count > 0) continue;
                foreach (var (bus, messageRef) in ConsumedMessages(decl, file, packagesByProject)) {
                    if (ResolveMessage(messageRef, decl, declarations) is { IsGeneric: false } message) consumers.Add(new Consumer(decl, file.File, bus, message));
                }
            }
        }
        if (consumers.Count == 0) return;
        var verbs = CollectProductionVerbs(parsed, result);
        var requests = result.Requests.GroupBy(r => r.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var notifications = result.Notifications.GroupBy(n => n.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var added = new HashSet<(string Handler, string Message)>();
        foreach (var h in result.Handlers) added.Add((h.FullName, ComposeName(h.RequestNamespace, h.RequestName)));
        foreach (var h in result.NotificationHandlers) added.Add((h.FullName, ComposeName(h.NotificationNamespace, h.NotificationName)));
        // The mediator scanner's namespace for the message is not always the bus's: text mode keeps `RequestHandler<GreetingRequest>` as
        // written (no namespace), and Roslyn mode leaves a nested message's containing type out of it. The same class, project and
        // message name is the same handler (P7.5: brighter listed 61 handlers twice in text mode and 6 nested ones twice in Roslyn mode).
        var unqualified = new HashSet<(string Handler, string? Project, string Message)>();
        foreach (var h in result.Handlers) unqualified.Add((h.FullName, h.ProjectName, h.RequestName));
        foreach (var h in result.NotificationHandlers) unqualified.Add((h.FullName, h.ProjectName, h.NotificationName));
        foreach (var consumer in consumers.OrderBy(c => c.Decl.FullName, StringComparer.Ordinal).ThenBy(c => c.Message.FullName, StringComparer.Ordinal)) {
            var message = consumer.Message;
            // A mediator scanner may already have recorded this consumer (MediatR's RequestHandler<T> base shares Brighter's
            // name) without a message shape; the shape is still created, the handler is not duplicated.
            var handlerIsNew = added.Add((consumer.Decl.FullName, message.FullName)) &&
                !unqualified.Contains((consumer.Decl.FullName, consumer.File.ProjectName, message.Name));
            var asRequest = requests.ContainsKey(message.FullName) ||
                            (!notifications.ContainsKey(message.FullName) && DecideKind(message, verbs) == MessageKind.Command);
            var location = SourceLocation.Create(consumer.File.Path, result.RootPath, consumer.File.Code, Math.Max(0, consumer.Decl.NameIndex));
            var messageNamespace = string.Join(".", new[] { message.Namespace }.Where(n => n.Length > 0).Concat(message.ContainingTypes));
            if (asRequest) {
                if (!requests.ContainsKey(message.FullName)) {
                    var request = new CqrsRequest {
                        Name = message.Name, Namespace = message.Namespace, ProjectName = message.File.ProjectName, ViaMarker = consumer.Bus,
                        Location = SourceLocation.Create(message.File.Path, result.RootPath, message.File.Code, message.Index), Kind = "Command",
                    };
                    request.ContainingTypes.AddRange(message.ContainingTypes);
                    result.Requests.Add(request);
                    requests[request.FullName] = request;
                }
                if (!handlerIsNew) continue;
                var handler = new HandlerInfo {
                    Name = consumer.Decl.Name, Namespace = consumer.Decl.Namespace, RequestName = message.Name, RequestNamespace = messageNamespace,
                    ProjectName = consumer.File.ProjectName, Location = location, RequestFullNameHint = message.FullName,
                };
                handler.ContainingTypes.AddRange(consumer.Decl.ContainingTypes);
                result.Handlers.Add(handler);
            } else {
                if (!notifications.ContainsKey(message.FullName)) {
                    var notification = new CqrsNotification {
                        Name = message.Name, Namespace = message.Namespace, ProjectName = message.File.ProjectName, ViaMarker = consumer.Bus,
                        Location = SourceLocation.Create(message.File.Path, result.RootPath, message.File.Code, message.Index),
                    };
                    notification.ContainingTypes.AddRange(message.ContainingTypes);
                    result.Notifications.Add(notification);
                    notifications[notification.FullName] = notification;
                }
                if (!handlerIsNew) continue;
                var handler = new NotificationHandlerInfo {
                    Name = consumer.Decl.Name, Namespace = consumer.Decl.Namespace, NotificationName = message.Name, NotificationNamespace = messageNamespace,
                    ProjectName = consumer.File.ProjectName, Location = location, NotificationFullNameHint = message.FullName,
                };
                handler.ContainingTypes.AddRange(consumer.Decl.ContainingTypes);
                result.NotificationHandlers.Add(handler);
            }
        }
    }

    /// <summary>Messages a class consumes, with the bus that owns the consumer interface or base class.</summary>
    private static IEnumerable<(string Bus, string MessageRef)> ConsumedMessages(CSharpScanner.ClassDecl decl, SourceWorkspace.ParsedSourceFile file,
        Dictionary<string, List<string>> packagesByProject) {
        var evidence = BusEvidence(decl, file, packagesByProject);
        if (evidence.Count == 0) yield break;
        foreach (var part in CSharpScanner.SplitTopLevel(decl.BaseList)) {
            var (rawName, args) = CSharpSyntax.ParseTypeReference(part);
            var qualifier = CSharpScanner.NamespaceOfType(rawName);
            var name = CSharpScanner.SimpleName(rawName);
            bool Has(string bus) => evidence.Contains(bus) || qualifier.StartsWith(bus, StringComparison.Ordinal) ||
                                    (bus == Brighter && qualifier.StartsWith("Paramore.Brighter", StringComparison.Ordinal));
            switch (name) {
                case "IConsumer" or "IJobConsumer" when args.Count == 1 && Has(MassTransit): {
                    var (wrapper, inner) = CSharpSyntax.ParseTypeReference(args[0]);
                    var wrapperName = CSharpScanner.SimpleName(wrapper);
                    if (wrapperName == "Fault" && inner.Count == 1) break; // fault observers do not handle the message itself
                    yield return (MassTransit, wrapperName == "Batch" && inner.Count == 1 ? inner[0] : args[0]);
                    break;
                }
                case "InitiatedBy" or "Orchestrates" or "InitiatedByOrOrchestrates" or "Observes" when args.Count >= 1 && Has(MassTransit):
                    yield return (MassTransit, args[0]);
                    break;
                case "IHandleMessages" or "IAmStartedByMessages" when args.Count == 1: {
                    var bus = Has(Rebus) && !Has(NServiceBus) ? Rebus : Has(NServiceBus) ? NServiceBus : null;
                    if (bus is not null) yield return (bus, args[0]);
                    break;
                }
                case "RequestHandler" or "RequestHandlerAsync" when args.Count == 1 && Has(Brighter):
                    yield return (Brighter, args[0]);
                    break;
                case "MassTransitStateMachine" when Has(MassTransit): {
                    var start = Math.Clamp(decl.BodySpan.Start, 0, file.File.Code.Length);
                    var end = Math.Clamp(decl.BodySpan.End, start, file.File.Code.Length);
                    var body = file.Mask!.CodeOnly(start, end - start);
                    MatchCollection matches;
                    try { matches = StateMachineEventRegex().Matches(body); } catch (RegexMatchTimeoutException) { break; }
                    foreach (Match match in matches) yield return (MassTransit, match.Groups["type"].Value);
                    break;
                }
            }
        }
    }

    private static HashSet<string> BusEvidence(CSharpScanner.ClassDecl decl, SourceWorkspace.ParsedSourceFile file, Dictionary<string, List<string>> packagesByProject) {
        var evidence = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in decl.Usings.Concat(file.Scan!.Usings)) {
            if (u.IsStatic || u.Alias is not null) continue;
            if (IsNamespaceOf(u.Target, "MassTransit")) evidence.Add(MassTransit);
            else if (IsNamespaceOf(u.Target, "NServiceBus")) evidence.Add(NServiceBus);
            else if (IsNamespaceOf(u.Target, "Rebus")) evidence.Add(Rebus);
            else if (IsNamespaceOf(u.Target, "Paramore.Brighter")) evidence.Add(Brighter);
        }
        if (file.File.ProjectName is { } project && packagesByProject.TryGetValue(project, out var packages)) {
            foreach (var p in packages) {
                if (IsNamespaceOf(p, "MassTransit")) evidence.Add(MassTransit);
                else if (IsNamespaceOf(p, "NServiceBus")) evidence.Add(NServiceBus);
                else if (IsNamespaceOf(p, "Rebus")) evidence.Add(Rebus);
                else if (IsNamespaceOf(p, "Paramore.Brighter")) evidence.Add(Brighter);
            }
        }
        return evidence;
    }

    private static bool IsNamespaceOf(string value, string root) => value.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith(root + ".", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, List<MessageDecl>> IndexDeclarations(List<SourceWorkspace.ParsedSourceFile> parsed) {
        var index = new Dictionary<string, List<MessageDecl>>(StringComparer.Ordinal);
        void Add(MessageDecl d) { if (!index.TryGetValue(d.Name, out var list)) index[d.Name] = list = []; list.Add(d); }
        foreach (var file in parsed) {
            foreach (var c in file.Scan!.Classes)
                Add(new MessageDecl(c.Name, c.Namespace, c.ContainingTypes, c.BaseRawNames, file.File, Math.Max(0, c.NameIndex), c.TypeParameters.Count > 0));
            foreach (var i in file.Scan.InterfaceDecls)
                Add(new MessageDecl(i.Name, i.Namespace, i.ContainingTypes, CSharpSyntax.ExtractBaseRawNames(i.BaseList), file.File,
                    Math.Max(0, i.BodySpan.Start), i.TypeParameters.Count > 0));
        }
        return index;
    }

    private static MessageDecl? ResolveMessage(string messageRef, CSharpScanner.ClassDecl consumer, Dictionary<string, List<MessageDecl>> declarations) {
        var simple = CSharpScanner.UnqualifiedTypeName(messageRef);
        if (!declarations.TryGetValue(simple, out var candidates)) return null;
        if (candidates.Count == 1) return candidates[0];
        static string Container(MessageDecl d) => string.Join(".", new[] { d.Namespace }.Where(n => n.Length > 0).Concat(d.ContainingTypes));
        var written = CSharpScanner.NamespaceOfType(messageRef);
        if (written.Length > 0) {
            var qualified = candidates.Where(c => Container(c) == written || Container(c).EndsWith("." + written, StringComparison.Ordinal)).ToList();
            if (qualified.Count == 1) return qualified[0];
        }
        // The C# lookup order: the consumer's namespace and its ancestors, then imported namespaces.
        for (var ns = consumer.Namespace; ; ns = ns.Contains('.') ? ns[..ns.LastIndexOf('.')] : "") {
            var inScope = candidates.Where(c => Container(c) == ns).ToList();
            if (inScope.Count == 1) return inScope[0];
            if (ns.Length == 0) break;
        }
        var imported = candidates.Where(c => consumer.Usings.Any(u => u.Alias is null && !u.IsStatic && u.Target == Container(c))).ToList();
        if (imported.Count == 1) return imported[0];
        var sameProject = candidates.Where(c => c.File.ProjectName is not null).GroupBy(c => c.FullName, StringComparer.Ordinal).ToList();
        return sameProject.Count == 1 ? sameProject[0].First() : null;
    }

    private static Dictionary<string, HashSet<MessageKind>> CollectProductionVerbs(List<SourceWorkspace.ParsedSourceFile> parsed, AnalysisResult result) {
        var testProjects = result.Projects.Where(p => string.Equals(p.Layer, "Tests", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var verbs = new Dictionary<string, HashSet<MessageKind>>(StringComparer.Ordinal);
        void Note(string type, MessageKind kind) {
            var simple = CSharpScanner.UnqualifiedTypeName(type);
            if (!verbs.TryGetValue(simple, out var set)) verbs[simple] = set = [];
            set.Add(kind);
        }
        foreach (var file in parsed) {
            if (file.File.ProjectName is { } p && testProjects.Contains(p)) continue;
            var code = file.File.Code;
            if (!code.Contains("Send", StringComparison.Ordinal) && !code.Contains("Publish", StringComparison.Ordinal) &&
                !code.Contains("Post", StringComparison.Ordinal) && !code.Contains("IRequestClient", StringComparison.Ordinal)) continue;
            var masked = file.Mask!.CodeOnly(0, code.Length);
            try {
                foreach (Match m in VerbRegex().Matches(masked)) {
                    var type = m.Groups["generic"].Success ? m.Groups["generic"].Value : m.Groups["created"].Value;
                    Note(type, m.Groups["verb"].Value.StartsWith("Publish", StringComparison.Ordinal) ? MessageKind.Event : MessageKind.Command);
                }
                foreach (Match m in RequestClientRegex().Matches(masked)) Note(m.Groups["type"].Value, MessageKind.Command);
            } catch (RegexMatchTimeoutException) { }
        }
        return verbs;
    }

    private static MessageKind DecideKind(MessageDecl message, Dictionary<string, HashSet<MessageKind>> verbs) {
        if (message.BaseRawNames.Any(b => b is "ICommand" or "Command")) return MessageKind.Command;
        if (message.BaseRawNames.Any(b => b is "IEvent" or "Event")) return MessageKind.Event;
        if (verbs.TryGetValue(message.Name, out var seen)) return seen.Contains(MessageKind.Event) ? MessageKind.Event : MessageKind.Command;
        var lastSegment = message.Namespace[(message.Namespace.LastIndexOf('.') + 1)..];
        if (message.Name.EndsWith("Command", StringComparison.Ordinal) || lastSegment == "Commands") return MessageKind.Command;
        return MessageKind.Event;
    }

    private static string ComposeName(string? ns, string name) => string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
}
