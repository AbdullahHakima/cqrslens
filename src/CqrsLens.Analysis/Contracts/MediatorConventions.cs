using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Built-in mediator conventions (Mediator source generator + Wolverine handlers).</summary>
internal static partial class MediatorConventions {
    public const string MediatorName = "Mediator"; public const string WolverineName = "Wolverine";
    public static readonly IReadOnlyList<string> MediatorRequestMarkers = [
        "ICommand", "IQuery", "IBaseCommand", "IBaseQuery", "IStreamRequest", "IStreamCommand", "IStreamQuery",];
    public static readonly IReadOnlyList<string> MediatorHandlerMarkers = [
        "ICommandHandler", "IQueryHandler", "IStreamRequestHandler", "IStreamCommandHandler", "IStreamQueryHandler",];

    [GeneratedRegex(@"^\s*(?:global\s+)?using\s+Mediator\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MediatorUsingRegex();

    [GeneratedRegex(@"^\s*(?:global\s+)?using\s+Wolverine(?:\.[\w.]+)?\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex WolverineUsingRegex();

    [GeneratedRegex(
        @"\b(?<method>Handle|HandleAsync|Handles|HandlesAsync|Consume|ConsumeAsync)\s*\(\s*(?:\[[^\]]*\]\s*)?(?:(?:this|in|ref|scoped)\s+)?(?<type>[A-Za-z_][\w.]*(?:<[^()]*?>)?\??)\s+[A-Za-z_]\w*\s*[,)=]",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex WolverineMethodRegex();
    public static IReadOnlyList<string> Detect(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<SourceFile> files) {
        var detected = new List<string>();
        if (HasMediatorConfig(projects) || files.Any(f => SafeMaskedMatch(f.Code, MediatorUsingRegex()))) detected.Add(MediatorName);
        if (HasWolverineConfig(projects) || files.Any(f => SafeMaskedMatch(f.Code, WolverineUsingRegex()))) detected.Add(WolverineName);
        return detected;
    }
    internal static IReadOnlyList<string> Detect(IReadOnlyList<ProjectInfo> projects, SourceWorkspace workspace) {
        var detected = new List<string>();
        if (HasMediatorConfig(projects) || workspace.SuccessfullyParsed.Any(f => f.Scan!.Usings.Any(IsMediatorUsing))) detected.Add(MediatorName);
        if (HasWolverineConfig(projects) || workspace.SuccessfullyParsed.Any(f => f.Scan!.Usings.Any(IsWolverineUsing))) detected.Add(WolverineName);
        return detected;
    }
    public static IReadOnlySet<string> EffectiveMarkers(IReadOnlySet<string> configured, IReadOnlyList<string> conventions) {
        if (!conventions.Contains(MediatorName)) return configured;
        var set = new HashSet<string>(configured, StringComparer.Ordinal);
        set.UnionWith(MediatorRequestMarkers);
        return set;
    }
    public static IReadOnlySet<string> EffectiveHandlerMarkers(IReadOnlySet<string> configured, IReadOnlyList<string> conventions) {
        if (!conventions.Contains(MediatorName)) return configured;
        var set = new HashSet<string>(configured, StringComparer.Ordinal);
        set.UnionWith(MediatorHandlerMarkers);
        return set;
    }
    public static void ApplyWolverine(IReadOnlyList<SourceFile> files, AnalysisResult result) => ApplyWolverine(SourceWorkspace.FromFiles(files), result);
    internal static void ApplyWolverine(SourceWorkspace workspace, AnalysisResult result) {
        var scans = new List<(SourceFile File, CSharpScanner.FileScan Scan)>();
        var masks = new Dictionary<SourceFile, SourceMask>();
        var declarations = new Dictionary<string, List<(CSharpScanner.ClassDecl Decl, SourceFile File)>>(StringComparer.Ordinal);
        foreach (var parsed in workspace.SuccessfullyParsed) {
            scans.Add((parsed.File, parsed.Scan!));
            masks[parsed.File] = parsed.Mask!;
            foreach (var decl in parsed.Scan!.Classes) {
                if (!declarations.TryGetValue(decl.Name, out var list)) declarations[decl.Name] = list = [];
                list.Add((decl, parsed.File));
            }
        }
        var knownHandlers = result.Handlers.Select(h => h.FullName).Concat(result.NotificationHandlers.Select(n => n.FullName))
            .ToHashSet(StringComparer.Ordinal);
        var knownBehaviors = result.Behaviors.Select(b => (b.ProjectName, b.Name)).ToHashSet();
        var addedPairs = new HashSet<(string Handler, string Message)>();
        var requestsByFullName = result.Requests.GroupBy(r => r.FullName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var (file, scan) in scans) {
            masks.TryGetValue(file, out var mask);
            foreach (var decl in scan.Classes) {
                if (!IsWolverineHandlerName(decl.Name) || decl.IsAbstract) continue;
                if (knownHandlers.Contains(decl.FullName) || knownBehaviors.Contains((file.ProjectName, decl.Name))) continue;
                var body = BodyText(file.Code, decl, scan.Classes, mask);
                try {
                    foreach (Match match in WolverineMethodRegex().Matches(body.Text)) {
                        var rawType = match.Groups["type"].Value.TrimEnd('?');
                        var simple = CSharpScanner.SimpleName(CSharpScanner.UnqualifiedTypeName(rawType));
                        var message = ResolveWolverineMessage(simple, CSharpScanner.NamespaceOfType(rawType), decl, declarations);
                        if (message is null) continue;
                        var (msgDecl, msgFile) = message.Value;
                        if (IsWolverineHandlerName(msgDecl.Name)) continue;
                        if (msgDecl.TypeParameters.Count > 0) { result.NonConcreteRequestNames.Add(msgDecl.Name); continue; }
                        if (!addedPairs.Add((decl.FullName, msgDecl.FullName))) continue;
                        if (!requestsByFullName.TryGetValue(msgDecl.FullName, out var request)) {
                            request = new CqrsRequest {
                                Name = msgDecl.Name, Namespace = msgDecl.Namespace, ProjectName = msgFile.ProjectName, ViaMarker = WolverineName,
                                Location = SourceLocation.Create(msgFile.Path, result.RootPath, msgFile.Code, msgDecl.DeclarationIndex),
                            };
                            request.ContainingTypes.AddRange(msgDecl.ContainingTypes);
                            result.Requests.Add(request);
                            requestsByFullName[request.FullName] = request;
                        }
                        var handler = new HandlerInfo {
                            Name = decl.Name, Namespace = decl.Namespace, RequestName = msgDecl.Name, RequestNamespace = msgDecl.ContainingTypes.Count == 0
                                ? msgDecl.Namespace
                                : string.Join(".", new[] { msgDecl.Namespace }.Where(n => !string.IsNullOrEmpty(n)).Concat(msgDecl.ContainingTypes)),
                            ProjectName = file.ProjectName, Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, body.Start + match.Index),
                        };
                        handler.ContainingTypes.AddRange(decl.ContainingTypes);
                        result.Handlers.Add(handler);
                    }
                } catch (RegexMatchTimeoutException) { }
            }
        }
    }
    internal static bool IsWolverineHandlerName(string name) => name.Length > "Handler".Length &&
           (name.EndsWith("Handler", StringComparison.Ordinal) || name.EndsWith("Consumer", StringComparison.Ordinal) ||
            name.EndsWith("Handlers", StringComparison.Ordinal) || name.EndsWith("Consumers", StringComparison.Ordinal));
    private static bool HasMediatorConfig(IReadOnlyList<ProjectInfo> projects) => projects.Any(p =>
            p.PackageReferences.Any(r => r.Equals("Mediator.Abstractions", StringComparison.OrdinalIgnoreCase) ||
                                         r.Equals("Mediator.SourceGenerator", StringComparison.OrdinalIgnoreCase)) || p.ProjectUsings.Any(IsMediatorUsing));
    private static bool HasWolverineConfig(IReadOnlyList<ProjectInfo> projects) => projects.Any(p =>
            p.PackageReferences.Any(r => r.StartsWith("WolverineFx", StringComparison.OrdinalIgnoreCase)) || p.ProjectUsings.Any(IsWolverineUsing));
    private static bool IsMediatorUsing(UsingDirective d) => !d.IsStatic && d.Alias is null && d.Target == "Mediator";
    private static bool IsWolverineUsing(UsingDirective d)
        => !d.IsStatic && d.Alias is null && (d.Target == "Wolverine" || d.Target.StartsWith("Wolverine.", StringComparison.Ordinal));
    private static bool SafeMaskedMatch(string code, Regex regex) {
        try { return regex.IsMatch(SourceMask.Build(code).CodeOnly(0, code.Length)); }
        catch (RegexMatchTimeoutException) { return false; }
    }
    private static (int Start, string Text) BodyText(string code, CSharpScanner.ClassDecl decl, IReadOnlyList<CSharpScanner.ClassDecl> all, SourceMask? mask) {
        var start = Math.Clamp(decl.BodySpan.Start, 0, code.Length);
        var end = Math.Clamp(decl.BodySpan.End, start, code.Length);
        var chars = code.Substring(start, end - start).ToCharArray();
        if (mask is not null) {
            for (var i = start; i < end; i++)
                if (!mask.IsCode(i)) chars[i - start] = ' ';
        }
        foreach (var nested in all) {
            if (ReferenceEquals(nested, decl)) continue;
            var declStart = Math.Max(nested.DeclarationIndex, 0);
            if (declStart <= start || nested.BodySpan.End > end) continue;
            for (var i = declStart; i < nested.BodySpan.End && i < end; i++) chars[i - start] = ' ';
        }
        return (start, new string(chars));
    }
    private static (CSharpScanner.ClassDecl Decl, SourceFile File)? ResolveWolverineMessage(string simple, string writtenNs, CSharpScanner.ClassDecl handler,
        Dictionary<string, List<(CSharpScanner.ClassDecl Decl, SourceFile File)>> declarations) {
        if (!declarations.TryGetValue(simple, out var candidates) || candidates.Count == 0) return null;
        if (candidates.Count == 1) return candidates[0];
        bool Matches(CSharpScanner.ClassDecl d, string ns) => string.Equals(d.Namespace, ns, StringComparison.Ordinal) ||
               string.Equals(string.Join(".", new[] { d.Namespace }.Where(n => n.Length > 0).Concat(d.ContainingTypes)), ns, StringComparison.Ordinal);
        if (writtenNs.Length > 0) {
            var qualified = candidates.Where(c => Matches(c.Decl, writtenNs) || c.Decl.Namespace.EndsWith("." + writtenNs, StringComparison.Ordinal)).ToList();
            if (qualified.Count == 1) return qualified[0];
        }
        var sameNs = candidates.Where(c => Matches(c.Decl, handler.Namespace)).ToList();
        if (sameNs.Count == 1) return sameNs[0];
        var imported = candidates.Where(c => handler.Usings.Any(u => string.Equals(u.Target, c.Decl.Namespace, StringComparison.Ordinal))).ToList();
        return imported.Count == 1 ? imported[0] : null;
    }
}
