using System.Security;
using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Unified HTTP/UI endpoint discovery and request linker for deep slices, plus shared routing, Minimal API group/lambda, attribute, and Razor helpers reused by System discovery.</summary>
internal static partial class ApiEndpointDiscovery {
    private const string BlazorMethod = "BLAZOR";

    private sealed record EndpointKey(string HttpMethod, string Route, string TargetRequestName, string? TargetRequestNamespace, string Name) {
        internal static readonly IEqualityComparer<EndpointKey> Comparer = new KeyComparer();
        private sealed class KeyComparer : IEqualityComparer<EndpointKey> {
            public bool Equals(EndpointKey? x, EndpointKey? y) => x is not null && y is not null &&
                   string.Equals(x.HttpMethod, y.HttpMethod, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(x.Route, y.Route, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(x.TargetRequestName, y.TargetRequestName, StringComparison.Ordinal) &&
                   string.Equals(x.TargetRequestNamespace, y.TargetRequestNamespace, StringComparison.Ordinal) &&
                   string.Equals(x.Name, y.Name, StringComparison.Ordinal);
            public int GetHashCode(EndpointKey o) => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(o.HttpMethod), StringComparer.OrdinalIgnoreCase.GetHashCode(o.Route),
                o.TargetRequestName.GetHashCode(StringComparison.Ordinal), (o.TargetRequestNamespace ?? "").GetHashCode(StringComparison.Ordinal), o.Name.GetHashCode(StringComparison.Ordinal));
        }
    }

    internal sealed record GroupBinding(string Variable, string Prefix, int Index, int ScopeStart, int ScopeEnd);
    internal sealed record LocalMethodInfo(string Name, SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask, CSharpScanner.ClassDecl? OwnerClass, int Index, string Params, string Body, int BodyStart, int BodyEnd);
    internal sealed class LocalMethodMap {
        private readonly Dictionary<(CSharpScanner.ClassDecl? Owner, string Method), LocalMethodInfo> _scoped = new();
        private readonly Dictionary<string, List<LocalMethodInfo>> _byName = new(StringComparer.Ordinal);
        public int Count => _scoped.Count;
        public IEnumerable<LocalMethodInfo> All => _byName.Values.SelectMany(l => l);
        public void Add(LocalMethodInfo info) {
            _scoped.TryAdd((info.OwnerClass, info.Name), info);
            if (!_byName.TryGetValue(info.Name, out var list)) _byName[info.Name] = list = new();
            list.Add(info);
        }
        public bool TryGet(CSharpScanner.ClassDecl? owner, string name, out LocalMethodInfo info) {
            if (_scoped.TryGetValue((owner, name), out info!)) return true;
            if (_byName.TryGetValue(name, out var list) && list.Count > 0) { info = (owner is not null ? list.FirstOrDefault(m => ReferenceEquals(m.OwnerClass, owner)) : null) ?? list[0]; return true; }
            info = null!; return false;
        }
    }

    [GeneratedRegex(@"\[Route\s*\(\s*(?:template\s*:\s*)?@?""(?<route>[^""]*)""(?:\s*,[^\[\]]*)?\s*\)\]", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex RouteAttribute();

    [GeneratedRegex(@"\[Http(?<verb>Get|Post|Put|Delete|Patch)(?:\s*\(\s*(?:(?:template\s*:\s*)?@?""(?<route>[^""]*)""[^\[\]]*|[^\[\]]*)\))?\s*\]", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex HttpVerbAttribute();

    [GeneratedRegex(@"(?<attrs>(?:\[[^\[\]]*\]\s*)+)(?:(?:public|protected|internal|virtual|override|async|sealed|new)\s+)+[^\(\{;=]+?\s+(?<method>[A-Za-z_]\w*)\s*\(", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ControllerAction();

    [GeneratedRegex(@"(?:(?<target>[A-Za-z_]\w*)\s*)?\.\s*Map(?<verb>Get|Post|Put|Delete|Patch)\s*\(\s*@?""(?<route>[^""]*)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex MinimalApiMap();

    [GeneratedRegex(@"(?:(?<target>[A-Za-z_]\w*)\s*)?\.\s*Map(?<verb>Get|Post|Put|Delete|Patch)\s*\(\s*(?<handler>[A-Za-z_]\w*)\s*(?:,\s*@?""(?<route>[^""]*)"")?\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MethodGroupMinimalApi();

    [GeneratedRegex(@"(?:(?:public|private|protected|internal|static|async)\s+)+(?<ret>[^\(\{;=]+?)\s+(?<method>[A-Za-z_]\w*)\s*\(", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LocalMethodDeclaration();

    [GeneratedRegex(@"\b(?<verb>Get|Post|Put|Delete|Patch)\s*\(\s*(?:@?""(?<route>[^""]*)""|(?<constRef>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)+))\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex FastEndpointVerb();

    [GeneratedRegex(@"\bconst\s+string\s+(?<name>[A-Za-z_]\w*)\s*=\s*@?""(?<value>[^""]*)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ConstString();

    [GeneratedRegex(@"\[controller\]", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)] private static partial Regex ControllerTokenRegex();
    [GeneratedRegex(@"\[action\]", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)] private static partial Regex ActionTokenRegex();
    [GeneratedRegex(@"\[area\]", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)] private static partial Regex AreaTokenRegex();
    [GeneratedRegex(@"\.\s*MapGroup\b\s*\(\s*@?""(?<prefix>[^""]*)""\s*\)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex InlineMapGroupRegex();
    [GeneratedRegex(@"^\s*@page(?:\s+""(?<route>[^""]*)"")?", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PageDirectiveRegex();
    [GeneratedRegex(@"^\s*@using\s+(?<target>[^\r\n;]+)", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RazorUsingDirectiveRegex();
    [GeneratedRegex(@"@inject\s+(?<type>[^\r\n\s]+(?:\s*<[^>\r\n]+>)?)\s+[A-Za-z_]\w*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RazorInjectRegex();
    [GeneratedRegex(@"@(?:code|functions)\b[^{]*\{", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CodeBlockHeaderRegex();
    [GeneratedRegex(@"\.\s*(?:Send|SendAsync|InvokeAsync)\s*\(\s*@?(?<arg>[A-Za-z_]\w*)\s*(?:,|\))", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MemberDispatchArgRegex();
    [GeneratedRegex(@"\b(?:public|private|protected|internal|async|virtual|override|sealed|new)\s+[^\(\{;=]+?\s+(?<method>On(?<verb>Get|Post|Put|Delete|Patch)[A-Za-z0-9_]*)\s*\(", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex RazorHandlerMethodRegex();
    internal static Match FindPageDirective(string markup) => SafeMatch(PageDirectiveRegex(), markup);
    internal static List<string> FindPageRoutes(string markup)
        => SafeMatches(PageDirectiveRegex(), markup).Where(m => m.Groups["route"].Success && !string.IsNullOrWhiteSpace(m.Groups["route"].Value))
            .Select(m => NormalizeRoute(m.Groups["route"].Value)).Distinct(StringComparer.Ordinal).ToList();
    internal static List<string> ExtractRazorInjects(string markup) {
        var types = new List<string>();
        foreach (var m in SafeMatches(RazorInjectRegex(), markup)) AddUnique(types, m.Groups["type"].Value.Trim());
        return types;
    }
    internal static string ResolveRazorPageRoute(string codeBehindPath, CSharpScanner.ClassDecl decl, List<string>? cshtmlInjects, out string? resolvedCshtmlPath, out bool inferred)
    {
        resolvedCshtmlPath = null;
        if (codeBehindPath.EndsWith(".cshtml.cs", StringComparison.OrdinalIgnoreCase)) {
            var cshtmlPath = codeBehindPath[..^3];
            if (TryReadMarkupFile(cshtmlPath) is { } cshtml) {
                resolvedCshtmlPath = cshtmlPath;
                if (cshtmlInjects is not null) cshtmlInjects.AddRange(ExtractRazorInjects(cshtml));
                var m = FindPageDirective(cshtml);
                if (m.Success && m.Groups["route"].Success && !string.IsNullOrWhiteSpace(m.Groups["route"].Value)) { inferred = false; return NormalizeRoute(m.Groups["route"].Value); }
            }
        }
        inferred = true;
        var stem = decl.Name.EndsWith("Model", StringComparison.Ordinal) && decl.Name.Length > 5 ? decl.Name[..^5] : decl.Name;
        return DerivePagesConventionRoute(codeBehindPath, stem);
    }
    internal static void Discover(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, SourcePathFilter? pathFilter = null)
    {
        var requestsBySimple = result.Requests.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (requestsBySimple.Count == 0) { SortEndpoints(result.Endpoints); return; }
        var recordedKeys = new HashSet<EndpointKey>(EndpointKey.Comparer);
        foreach (var e in result.Endpoints) recordedKeys.Add(new EndpointKey(e.HttpMethod, e.Route, e.TargetRequestName, e.TargetRequestNamespace, e.Name));
        Dictionary<string, string>? constStrings = null;
        Dictionary<string, string> GetConstStrings() => constStrings ??= BuildConstStringLookup(parsedFiles);
        foreach (var (file, scan, mask) in parsedFiles) {
            DiscoverControllers(file, scan, mask, requestsBySimple, recordedKeys, result);
            DiscoverMinimalApis(file, scan, mask, requestsBySimple, recordedKeys, result);
            DiscoverFastEndpoints(file, scan, mask, requestsBySimple, GetConstStrings, recordedKeys, result);
            DiscoverRazorPages(file, scan, mask, requestsBySimple, recordedKeys, result);
        }
        DiscoverBlazorComponents(parsedFiles, requestsBySimple, recordedKeys, result, pathFilter);
        SortEndpoints(result.Endpoints);
    }
    private static void SortEndpoints(List<EndpointInfo> endpoints) => endpoints.Sort((a, b) => {
        var c = string.Compare(a.Route, b.Route, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : (c = string.Compare(a.HttpMethod, b.HttpMethod, StringComparison.OrdinalIgnoreCase)) != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
    });
    private static void RecordEndpoint(AnalysisResult result, HashSet<EndpointKey> recordedKeys, CqrsRequest request, EndpointInfo endpoint) {
        endpoint.TargetRequestFullName ??= request.FullName;
        if (recordedKeys.Add(new EndpointKey(endpoint.HttpMethod, endpoint.Route, endpoint.TargetRequestName, endpoint.TargetRequestNamespace, endpoint.Name)))
            result.Endpoints.Add(endpoint);
        AddUnique(request.Entrypoints, endpoint.IsInferred ? $"{endpoint.DisplayLabel} _(inferred)_" : endpoint.DisplayLabel);
    }
    internal static string ForControllerRoute(string classRoute, string methodRoute, string controllerStem, string actionName)
        => FormatControllerRoute(classRoute, methodRoute, controllerStem, actionName, null, false, useActionFallback: false);
    internal static string ForSystemController(string classRoute, string methodRoute, string controllerStem, string actionName, string? areaName = null, bool isApiController = false)
        => FormatControllerRoute(classRoute, methodRoute, controllerStem, actionName, areaName, isApiController, useActionFallback: true);
    private static string FormatControllerRoute(string classRoute, string methodRoute, string controllerStem, string actionName, string? areaName, bool isApiController, bool useActionFallback)
    {
        var effectiveAction = useActionFallback && actionName.Length > 5 && actionName.EndsWith("Async", StringComparison.OrdinalIgnoreCase) ? actionName[..^5].ToLowerInvariant() : actionName.ToLowerInvariant();
        var areaSegment = (areaName ?? string.Empty).Trim().Trim('/').ToLowerInvariant();
        string ReplaceTokens(string t) => ActionTokenRegex().Replace(ControllerTokenRegex().Replace(AreaTokenRegex().Replace(t, areaSegment), controllerStem), effectiveAction);
        string prefix = ReplaceTokens(classRoute.Trim()), sub = ReplaceTokens(methodRoute.Trim());
        if (sub.StartsWith('/') || sub.StartsWith("~/")) return NormalizeRoute(sub.TrimStart('~'));
        if (string.IsNullOrEmpty(prefix) && string.IsNullOrEmpty(sub))
            return (!useActionFallback || isApiController || string.IsNullOrEmpty(effectiveAction)) ? $"/{controllerStem}" : (!string.IsNullOrEmpty(areaSegment) ? $"/{areaSegment}/{controllerStem}/{effectiveAction}" : $"/{controllerStem}/{effectiveAction}");
        return CombineRoutes(prefix, sub);
    }
    internal static string CombineRoutes(string? prefix, string? route) {
        string l = (prefix ?? "").Trim().Trim('/'), r = (route ?? "").Trim().Trim('/');
        return l.Length == 0 && r.Length == 0 ? "/" : l.Length == 0 ? "/" + r : r.Length == 0 ? "/" + l : $"/{l}/{r}";
    }
    internal static string NormalizeRoute(string route) => route.Trim() is { Length: > 0 } t ? (t[0] == '/' ? t : "/" + t) : "/";
    internal static string ControllerStem(string className)
        => (className.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && className.Length > 10 ? className[..^10] : className).ToLowerInvariant();
    internal static Dictionary<string, string> BuildConstStringLookup(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (file, scan, mask) in parsedFiles) {
            if (!file.Code.Contains("const", StringComparison.Ordinal)) continue;
            foreach (var declaration in scan.Classes) {
                if (declaration.BodySpan.End <= declaration.BodySpan.Start) continue;
                var bodyEnd = Math.Min(file.Code.Length, declaration.BodySpan.End);
                foreach (var match in SafeMatches(ConstString(), file.Code, declaration.BodySpan.Start)) {
                    if (match.Index >= bodyEnd) break;
                    if (!mask.IsCode(match.Index)) continue;
                    string name = match.Groups["name"].Value, value = match.Groups["value"].Value;
                    map.TryAdd($"{declaration.Name}.{name}", value);
                    map.TryAdd($"{declaration.FullName}.{name}", value);
                }
            }
        }
        return map;
    }
    internal static List<CqrsRequest> FindReferencedRequests(string paramsCode, string bodyCode, Dictionary<string, List<CqrsRequest>> requestsBySimple,
        string? projectName, IReadOnlyList<UsingDirective> usings, string? callerNamespace = null, IReadOnlyList<string>? containingTypes = null) {
        var matched = new List<CqrsRequest>();
        void TryAdd(string rawType) { if (ResolveRequest(rawType, requestsBySimple, projectName, usings, callerNamespace, containingTypes) is { } picked && !matched.Contains(picked)) matched.Add(picked); }
        if (!string.IsNullOrWhiteSpace(paramsCode))
            foreach (var p in CSharpScanner.SplitTopLevel(paramsCode))
                if (ExtractParameterType(p) is { Length: > 0 } pType) TryAdd(pType);
        if (!string.IsNullOrWhiteSpace(bodyCode)) {
            foreach (var m in SafeMatches(ObjectCreationRegex(), bodyCode)) TryAdd(m.Groups["type"].Value);
            foreach (var m in SafeMatches(GenericDispatchRegex(), bodyCode)) TryAdd(m.Groups["type"].Value);
        }
        return matched;
    }
    internal static CqrsRequest? ResolveRequest(string typeRef, Dictionary<string, List<CqrsRequest>> requestsBySimple, string? projectName,
        IReadOnlyList<UsingDirective> usings, string? callerNamespace = null, IReadOnlyList<string>? containingTypes = null) {
        var type = typeRef.Any(char.IsWhiteSpace) ? string.Concat(typeRef.Where(c => !char.IsWhiteSpace(c))) : typeRef;
        var simple = CSharpScanner.UnqualifiedTypeName(type);
        var qualifier = CSharpSyntax.NamespaceOfType(type);
        var fullName = qualifier.Length == 0 ? simple : $"{qualifier}.{simple}";
        if (type.StartsWith("global::", StringComparison.Ordinal)) return UniqueMatch(requestsBySimple.GetValueOrDefault(simple), fullName);
        var sep = fullName.IndexOf('.');
        var first = sep < 0 ? fullName : fullName[..sep];
        var aliases = usings?.Where(d => d.Alias == first && IsInScope(callerNamespace, d.ContainerNamespace)).ToArray();
        if (aliases is { Length: > 0 }) {
            var suffix = sep < 0 ? "" : fullName[sep..];
            var matches = aliases.SelectMany(d => requestsBySimple.GetValueOrDefault(CSharpSyntax.SimpleName(d.Target + suffix)) ?? []).Where(c => aliases.Any(d => c.FullName == d.Target + suffix));
            return UniqueMatch(matches.Distinct(), null);
        }
        if (!requestsBySimple.TryGetValue(simple, out var candidates)) return null;
        if (containingTypes is { Count: > 0 })
            for (var depth = containingTypes.Count; depth >= 1; depth--) {
                var scopePrefix = string.Join(".", containingTypes.Take(depth));
                var candidateFull = string.IsNullOrEmpty(callerNamespace) ? $"{scopePrefix}.{fullName}" : $"{callerNamespace}.{scopePrefix}.{fullName}";
                if (candidates.Any(c => c.FullName == candidateFull)) return UniqueMatch(candidates, candidateFull);
            }
        if (qualifier.Length == 0) {
            for (var scope = callerNamespace; !string.IsNullOrEmpty(scope); scope = CSharpSyntax.NamespaceOf(scope))
                if (candidates.Any(c => c.FullName == $"{scope}.{simple}")) return UniqueMatch(candidates, $"{scope}.{simple}");
            return PickRequest(candidates, projectName, usings);
        }
        for (var scope = callerNamespace; !string.IsNullOrEmpty(scope); scope = CSharpSyntax.NamespaceOf(scope))
            if (candidates.Any(c => c.FullName == $"{scope}.{fullName}")) return UniqueMatch(candidates, $"{scope}.{fullName}");
        if (candidates.Any(c => c.FullName == fullName)) return UniqueMatch(candidates, fullName);
        var importedNames = usings?.Where(d => IsInScope(callerNamespace, d.ContainerNamespace))
            .SelectMany(d => d.NamespaceCandidates()).Select(import => $"{import}.{fullName}").ToHashSet(StringComparer.Ordinal);
        return importedNames is null ? null : UniqueMatch(candidates.Where(c => importedNames.Contains(c.FullName)), null);
    }
    private static CqrsRequest? UniqueMatch(IEnumerable<CqrsRequest>? candidates, string? fullName) {
        var matching = candidates?.Where(c => fullName is null || c.FullName == fullName).Take(2).ToArray();
        return matching is { Length: 1 } ? matching[0] : null;
    }
    private static bool IsInScope(string? callerNamespace, string? directiveNamespace)
        => string.IsNullOrEmpty(directiveNamespace) || callerNamespace == directiveNamespace || callerNamespace?.StartsWith(directiveNamespace + ".", StringComparison.Ordinal) == true;
    internal static bool ContainsMaskedMinimalApiVerb(string code, SourceMask mask) => code.Contains("Map", StringComparison.Ordinal) &&
           (mask.ContainsCodeToken("MapGet") || mask.ContainsCodeToken("MapPost") || mask.ContainsCodeToken("MapPut") || mask.ContainsCodeToken("MapDelete") || mask.ContainsCodeToken("MapPatch"));
    internal static string ExtractDeclarationAttributes(string code, SourceMask mask, CSharpScanner.ClassDecl declaration, out int start)
    { start = FindAttrPrefixStart(code, mask, declaration.DeclarationIndex, 600); return code[start..declaration.DeclarationIndex]; }
    internal static int FindAttrPrefixStart(string code, SourceMask mask, int endIdx, int lookback) {
        var start = Math.Max(0, endIdx - lookback);
        for (var i = endIdx - 1; i >= start; i--) if (mask.IsCode(i) && code[i] is ';' or '}') return i + 1;
        return start;
    }
    internal static bool ContainsMaskedToken(string code, SourceMask mask, int start, int end, string token) {
        for (var pos = start; pos < end;) { var idx = code.IndexOf(token, pos, end - pos, StringComparison.Ordinal); if (idx < 0) return false; if (mask.IsCode(idx)) return true; pos = idx + token.Length; }
        return false;
    }
    internal static bool HasControllerAttribute(string code, SourceMask mask, int declarationIndex) {
        var start = FindAttrPrefixStart(code, mask, declarationIndex, 400);
        return ContainsMaskedToken(code, mask, start, declarationIndex, "ApiController") || ContainsMaskedToken(code, mask, start, declarationIndex, "[Controller");
    }
    internal static string ExtractRouteAttributeFromDeclaration(string code, SourceMask mask, CSharpScanner.ClassDecl declaration) {
        var prefix = ExtractDeclarationAttributes(code, mask, declaration, out var start);
        foreach (var match in SafeMatches(RouteAttribute(), prefix)) if (mask.IsCode(start + match.Index)) return match.Groups["route"].Value;
        return string.Empty;
    }
    internal static LocalMethodMap IndexLocalMethods(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask) {
        var map = new LocalMethodMap();
        foreach (var m in SafeMatches(LocalMethodDeclaration(), file.Code)) {
            if (!mask.IsCode(m.Index)) continue;
            var name = m.Groups["method"].Value;
            if (name is "Map" or "Configure" or "if" or "for" or "foreach" or "while" or "switch" or "using" or "catch") continue;
            var ret = m.Groups["ret"].Value;
            if (ret.Contains("class", StringComparison.Ordinal) || ret.Contains("record", StringComparison.Ordinal) || ret.Contains("struct", StringComparison.Ordinal) || ret.Contains("interface", StringComparison.Ordinal)) continue;
            var owner = InnermostClass(scan.Classes, m.Index);
            var limit = owner is { BodySpan.End: > 0 } ? Math.Min(file.Code.Length, owner.BodySpan.End) : file.Code.Length;
            var openParen = m.Index + m.Length - 1;
            var closeParen = FindMatchingParen(file.Code, mask, openParen);
            if (closeParen < 0 || closeParen >= limit) continue;
            var parameters = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
            int start = closeParen + 1, end = FindMethodEnd(file.Code, mask, start, limit);
            map.Add(new LocalMethodInfo(name, file, scan, mask, owner, m.Index, parameters, mask.CodeOnly(start, Math.Max(0, end - start)), start, end));
        }
        return map;
    }
    internal static List<GroupBinding> IndexMapGroupBindings(string code, List<CSharpScanner.ClassDecl> classes, SourceMask mask) {
        var bindings = new List<GroupBinding>();
        for (var search = 0; search < code.Length;) {
            var idx = code.IndexOf(".MapGroup", search, StringComparison.Ordinal);
            if (idx < 0) break;
            search = idx + 9;
            if (!mask.IsCode(idx) || (search < code.Length && (char.IsLetterOrDigit(code[search]) || code[search] == '_'))) continue;
            var eqIdx = -1;
            for (var i = idx - 1; i >= 0; i--) {
                if (!mask.IsCode(i)) continue;
                if (code[i] is ';' or '{' or '}') break;
                if (code[i] != '=') continue;
                char next = i + 1 < code.Length ? code[i + 1] : '\0', prev = i > 0 ? code[i - 1] : '\0';
                if (next is '=' or '>' || prev is '=' or '!' or '<' or '>') continue;
                eqIdx = i; break;
            }
            if (eqIdx < 0) continue;
            var end = eqIdx - 1;
            while (end >= 0 && char.IsWhiteSpace(code[end])) end--;
            if (end < 0) continue;
            var start = end;
            while (start >= 0 && (char.IsLetterOrDigit(code[start]) || code[start] == '_')) start--;
            start++;
            if (start > end || char.IsDigit(code[start])) continue;
            var varName = code[start..(end + 1)];
            int rhsStart = eqIdx + 1, stmtEnd = FindGroupStmtEnd(code, mask, rhsStart);
            if (stmtEnd <= rhsStart) continue;
            var owner = InnermostClass(classes, eqIdx);
            int scopeStart = owner?.BodySpan.Start ?? 0, scopeEnd = owner is not null ? Math.Min(code.Length, owner.BodySpan.End) : code.Length;
            string? combined = null;
            var pIdx = rhsStart;
            while (pIdx < stmtEnd && (!mask.IsCode(pIdx) || char.IsWhiteSpace(code[pIdx]))) pIdx++;
            if (pIdx < stmtEnd && (char.IsLetter(code[pIdx]) || code[pIdx] == '_')) {
                var pStart = pIdx;
                while (pIdx < stmtEnd && (char.IsLetterOrDigit(code[pIdx]) || code[pIdx] == '_')) pIdx++;
                if (TryResolveGroupPrefix(bindings, code[pStart..pIdx], eqIdx, out var parentPrefix)) combined = parentPrefix;
            }
            foreach (var gm in SafeMatches(InlineMapGroupRegex(), code[rhsStart..stmtEnd]))
                if (mask.IsCode(rhsStart + gm.Index)) combined = combined is null ? gm.Groups["prefix"].Value : CombineRoutes(combined, gm.Groups["prefix"].Value);
            if (combined is not null) bindings.Add(new GroupBinding(varName, combined, eqIdx, scopeStart, scopeEnd));
            search = stmtEnd + 1;
        }
        return bindings;
    }
    private static int FindGroupStmtEnd(string code, SourceMask mask, int start) {
        int paren = 0, brace = 0;
        for (var i = start; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(': paren++; break;
                case ')' when paren > 0: paren--; break;
                case '{': brace++; break;
                case '}' when brace > 0: brace--; break;
                case '}' when paren == 0 && brace == 0: return i;
                case ';' when paren == 0 && brace == 0: return i;
            }
        }
        return code.Length;
    }
    internal static bool TryResolveGroupPrefix(List<GroupBinding> bindings, string variableName, int atIndex, out string prefix) {
        for (var i = bindings.Count - 1; i >= 0; i--) {
            var b = bindings[i];
            if (b.Index < atIndex && atIndex >= b.ScopeStart && atIndex <= b.ScopeEnd && string.Equals(b.Variable, variableName, StringComparison.Ordinal))
            { prefix = b.Prefix; return true; }
        }
        prefix = string.Empty; return false;
    }
    internal static string? ResolveMinimalApiPrefix(string code, SourceMask mask, List<GroupBinding> groupBindings, string targetVar, int callIndex) {
        if (targetVar.Length > 0 && TryResolveGroupPrefix(groupBindings, targetVar, callIndex, out var prefix)) return prefix;
        var stmtStart = Math.Max(0, callIndex - 600);
        for (var i = callIndex - 1; i >= stmtStart; i--) if (mask.IsCode(i) && code[i] is ';' or '{' or '}') { stmtStart = i + 1; break; }
        var stmt = code[stmtStart..callIndex];
        string? combined = null;
        var trimmed = stmt.TrimStart();
        var dot = trimmed.IndexOf('.');
        if (dot > 0 && TryResolveGroupPrefix(groupBindings, trimmed[..dot].Trim(), callIndex, out var rootPrefix)) combined = rootPrefix;
        foreach (var gm in SafeMatches(InlineMapGroupRegex(), stmt))
            if (mask.IsCode(stmtStart + gm.Index)) combined = combined is null ? gm.Groups["prefix"].Value : CombineRoutes(combined, gm.Groups["prefix"].Value);
        return combined;
    }
    internal static (int Start, int End) ExtractSecondArgumentSpan(string code, SourceMask mask, int afterRouteStart, int closeParen) {
        int depth = 0, argStart = -1;
        for (var i = afterRouteStart; i < closeParen; i++) {
            if (!mask.IsCode(i)) continue;
            var c = code[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}' && depth > 0) depth--;
            else if (c == ',' && depth == 0) { if (argStart < 0) argStart = i + 1; else return (argStart, i); }
        }
        return argStart >= 0 ? (argStart, closeParen) : (0, 0);
    }
    internal static bool TryParseInlineLambda(string code, SourceMask mask, int start, int end, out string parameters, out string body, out int bodyStart, out int bodyEnd)
    {
        parameters = body = string.Empty; bodyStart = start; bodyEnd = end;
        int p = 0, b = 0, k = 0, arrowIndex = -1;
        for (var i = start; i + 1 < end; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(': p++; break;
                case ')' when p > 0: p--; break;
                case '{': b++; break;
                case '}' when b > 0: b--; break;
                case '[': k++; break;
                case ']' when k > 0: k--; break;
                case '=' when code[i + 1] == '>' && p == 0 && b == 0 && k == 0: arrowIndex = i; i = end; break;
            }
        }
        if (arrowIndex < 0) return false;
        for (var i = start; i < arrowIndex; i++) {
            if (!mask.IsCode(i) || code[i] != '(') continue;
            var close = FindMatchingParen(code, mask, i);
            if (close > i && close < arrowIndex) parameters = mask.CodeOnly(i + 1, close - i - 1);
            break;
        }
        bodyStart = arrowIndex + 2; bodyEnd = end;
        body = bodyEnd > bodyStart ? mask.CodeOnly(bodyStart, bodyEnd - bodyStart) : string.Empty;
        return true;
    }
    internal static List<UsingDirective> BuildCombinedUsings(string markup, IReadOnlyList<UsingDirective>? codeBehindUsings) {
        var usings = new List<UsingDirective>();
        if (codeBehindUsings is not null) usings.AddRange(codeBehindUsings);
        foreach (var m in SafeMatches(RazorUsingDirectiveRegex(), markup)) {
            var raw = m.Groups["target"].Value.Trim();
            if (raw.Length == 0 || raw.StartsWith("static ", StringComparison.Ordinal)) continue;
            var eq = raw.IndexOf('=');
            if (eq > 0) { string alias = raw[..eq].Trim(), target = raw[(eq + 1)..].Trim(); if (alias.Length > 0 && target.Length > 0) usings.Add(new UsingDirective(target, alias)); }
            else usings.Add(new UsingDirective(raw));
        }
        return usings;
    }
    internal static List<string> ExtractCodeBlocks(string markup) {
        var blocks = new List<string>();
        foreach (var m in SafeMatches(CodeBlockHeaderRegex(), markup)) {
            var openBrace = m.Index + m.Length - 1;
            if (openBrace < 0 || openBrace >= markup.Length) continue;
            var tail = markup[openBrace..];
            var closeBrace = SourceMask.Build(tail).FindMatchingBrace(0);
            if (closeBrace > 1) blocks.Add(tail[1..closeBrace]);
        }
        return blocks;
    }
    internal static string DerivePagesConventionRoute(string path, string fallbackName) {
        var norm = path.Replace('\\', '/');
        var idx = norm.LastIndexOf("/Pages/", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return NormalizeRoute(fallbackName);
        var rel = norm[(idx + "/Pages/".Length)..];
        foreach (var suffix in new[] { ".cshtml.cs", ".cshtml", ".cs" })
            if (rel.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { rel = rel[..^suffix.Length]; break; }
        if (string.Equals(rel, "Index", StringComparison.OrdinalIgnoreCase)) return "/";
        if (rel.EndsWith("/Index", StringComparison.OrdinalIgnoreCase)) rel = rel[..^6];
        return NormalizeRoute(rel);
    }
    internal static Dictionary<string, string> CollectClassMemberTypes(CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes)
    {
        var members = new List<(string Type, string Name)>();
        ReceiverTypeMapBuilder.CollectClassLevelDeclarations(decl, code, mask, classes, members);
        foreach (var prop in decl.Properties) if (prop.Name.Length > 0 && prop.Type.Length > 0) members.Add((prop.Type, prop.Name));
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (t, n) in members) map.TryAdd(n.TrimStart('@'), t);
        return map;
    }
    internal static void AddMemberDispatchedRequests(
        string bodyCode, IReadOnlyDictionary<string, string> memberTypes, Dictionary<string, List<CqrsRequest>> requestsBySimple,
        string? projectName, IReadOnlyList<UsingDirective> usings, string? callerNamespace, IReadOnlyList<string>? containingTypes, List<CqrsRequest> target) {
        if (memberTypes.Count == 0 || requestsBySimple.Count == 0) return;
        foreach (var d in SafeMatches(MemberDispatchArgRegex(), bodyCode))
            if (memberTypes.TryGetValue(d.Groups["arg"].Value, out var memberType) &&
                ResolveRequest(memberType, requestsBySimple, projectName, usings, callerNamespace, containingTypes) is { } req && !target.Contains(req))
                target.Add(req);
    }
    internal static void CollectDispatchedOrCreated(
        string maskedCode, IReadOnlyDictionary<string, string> memberTypes, Dictionary<string, List<CqrsRequest>> requestsBySimple,
        string? projectName, IReadOnlyList<UsingDirective> usings, string? callerNamespace, IReadOnlyList<string>? containingTypes, List<CqrsRequest> target) {
        void TryAdd(string typeRef) { if (ResolveRequest(typeRef, requestsBySimple, projectName, usings, callerNamespace, containingTypes) is { } picked && !target.Contains(picked)) target.Add(picked); }
        foreach (var m in SafeMatches(ObjectCreationRegex(), maskedCode)) TryAdd(m.Groups["type"].Value);
        foreach (var m in SafeMatches(GenericDispatchRegex(), maskedCode)) TryAdd(m.Groups["type"].Value);
        AddMemberDispatchedRequests(maskedCode, memberTypes, requestsBySimple, projectName, usings, callerNamespace, containingTypes, target);
    }
    internal static string? TryReadMarkupFile(string path) {
        try { return BoundedFileReader.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or SecurityException) { return null; }
    }
    internal static bool IsIncludedPath(SourcePathFilter? pathFilter, string root, string fullPath)
        => pathFilter is null || pathFilter.IsIncluded(Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/'));
    private static void DiscoverControllers(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, Dictionary<string, List<CqrsRequest>> requestsBySimple, HashSet<EndpointKey> recordedKeys, AnalysisResult result)
    {
        if (!file.Code.Contains("Controller", StringComparison.Ordinal) && !file.Code.Contains("[Http", StringComparison.Ordinal) && !file.Code.Contains("[Route", StringComparison.Ordinal)) return;
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start) continue;
            if (!decl.Name.EndsWith("Controller", StringComparison.Ordinal) &&
                !decl.BaseRawNames.Any(b => b.EndsWith("Controller", StringComparison.Ordinal) || b is "ControllerBase" or "Controller") &&
                !HasControllerAttribute(file.Code, mask, decl.DeclarationIndex)) continue;
            string classRoute = ExtractRouteAttributeFromDeclaration(file.Code, mask, decl), stem = ControllerStem(decl.Name);
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            foreach (var m in SafeMatches(ControllerAction(), file.Code, decl.BodySpan.Start)) {
                if (m.Index >= bodyEnd) break;
                if (!mask.IsCode(m.Index) || !ReferenceEquals(InnermostClass(scan.Classes, m.Index), decl)) continue;
                var attributes = m.Groups["attrs"].Value;
                Match verbMatch = SafeMatch(HttpVerbAttribute(), attributes), routeMatch = SafeMatch(RouteAttribute(), attributes);
                if (!verbMatch.Success && !routeMatch.Success) continue;
                var methodName = m.Groups["method"].Value;
                int openParen = m.Index + m.Length - 1, closeParen = FindMatchingParen(file.Code, mask, openParen);
                if (closeParen < 0 || closeParen >= bodyEnd) continue;
                string paramsCode = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                int actionStart = closeParen + 1, actionEnd = FindMethodEnd(file.Code, mask, actionStart, bodyEnd);
                var matched = FindReferencedRequests(paramsCode, mask.CodeOnly(actionStart, Math.Max(0, actionEnd - actionStart)), requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes);
                if (matched.Count == 0) continue;
                var verb = verbMatch.Success ? verbMatch.Groups["verb"].Value.ToUpperInvariant() : "GET";
                var subRoute = verbMatch.Success && verbMatch.Groups["route"].Success ? verbMatch.Groups["route"].Value : (routeMatch.Success ? routeMatch.Groups["route"].Value : "");
                var location = SourceLocation.Create(file.Path, result.RootPath, file.Code, m.Index);
                foreach (var req in matched)
                    RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = $"{decl.Name}.{methodName}", HttpMethod = verb, Route = ForControllerRoute(classRoute, subRoute, stem, methodName), TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = location, IsInferred = string.IsNullOrEmpty(classRoute) && string.IsNullOrEmpty(subRoute) });
            }
        }
    }
    private static void DiscoverMinimalApis(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, Dictionary<string, List<CqrsRequest>> requestsBySimple, HashSet<EndpointKey> recordedKeys, AnalysisResult result)
    {
        if (!ContainsMaskedMinimalApiVerb(file.Code, mask)) return;
        var groupBindings = mask.ContainsCodeToken(".MapGroup") ? IndexMapGroupBindings(file.Code, scan.Classes, mask) : new List<GroupBinding>();
        var localMethods = IndexLocalMethods(file, scan, mask);
        foreach (var m in SafeMatches(MinimalApiMap(), file.Code)) {
            if (!mask.IsCode(m.Index)) continue;
            var openParen = file.Code.IndexOf('(', m.Index);
            var closeParen = openParen >= 0 ? FindMatchingParen(file.Code, mask, openParen) : -1;
            if (closeParen <= openParen) continue;
            var owner = InnermostClass(scan.Classes, m.Index);
            var handlerArg = ExtractSecondArgumentSpan(file.Code, mask, m.Groups["route"].Index + m.Groups["route"].Length + 1, closeParen);
            var matched = new List<CqrsRequest>();
            string endpointName = $"Map{m.Groups["verb"].Value}";
            var locationIndex = m.Index;
            if (handlerArg.End > handlerArg.Start) {
                if (TryParseInlineLambda(file.Code, mask, handlerArg.Start, handlerArg.End, out var lParams, out var lBody, out _, out _))
                    matched = FindReferencedRequests(lParams, lBody, requestsBySimple, file.ProjectName, scan.Usings, owner?.Namespace, owner?.ContainingTypes);
                else {
                    var rawHandler = mask.CodeOnly(handlerArg.Start, handlerArg.End - handlerArg.Start).Trim();
                    var dot = rawHandler.LastIndexOf('.');
                    var handlerName = dot >= 0 ? rawHandler[(dot + 1)..].Trim() : rawHandler;
                    if (localMethods.Count > 0 && localMethods.TryGet(owner, handlerName, out var targetMethod)) {
                        var tOwner = targetMethod.OwnerClass ?? owner;
                        matched = FindReferencedRequests(targetMethod.Params, targetMethod.Body, requestsBySimple, file.ProjectName, scan.Usings, tOwner?.Namespace, tOwner?.ContainingTypes);
                        if (matched.Count > 0) { endpointName = tOwner is not null ? $"{tOwner.Name}.{handlerName}" : handlerName; locationIndex = targetMethod.Index; }
                    }
                    if (matched.Count == 0) {
                        var callContent = mask.CodeOnly(openParen + 1, closeParen - openParen - 1);
                        matched = FindReferencedRequests(callContent, callContent, requestsBySimple, file.ProjectName, scan.Usings, owner?.Namespace, owner?.ContainingTypes);
                    }
                }
            }
            if (matched.Count == 0) continue;
            var fullRoute = CombineRoutes(ResolveMinimalApiPrefix(file.Code, mask, groupBindings, m.Groups["target"].Value, m.Index), m.Groups["route"].Value);
            var location = SourceLocation.Create(file.Path, result.RootPath, file.Code, locationIndex);
            foreach (var req in matched)
                RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = endpointName, HttpMethod = m.Groups["verb"].Value.ToUpperInvariant(), Route = fullRoute, TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = location });
        }
        if (localMethods.Count == 0) return;
        foreach (var m in SafeMatches(MethodGroupMinimalApi(), file.Code)) {
            if (!mask.IsCode(m.Index)) continue;
            var owner = InnermostClass(scan.Classes, m.Index);
            var handlerName = m.Groups["handler"].Value;
            if (!localMethods.TryGet(owner, handlerName, out var targetMethod)) continue;
            var matched = FindReferencedRequests(targetMethod.Params, targetMethod.Body, requestsBySimple, file.ProjectName, scan.Usings, targetMethod.OwnerClass?.Namespace);
            if (matched.Count == 0) continue;
            var resolvedPrefix = ResolveMinimalApiPrefix(file.Code, mask, groupBindings, m.Groups["target"].Value, m.Index);
            var inferred = resolvedPrefix is null && owner is not null;
            var prefix = resolvedPrefix ?? (owner is not null ? $"/api/{owner.Name}" : "");
            var fullRoute = CombineRoutes(prefix, m.Groups["route"].Success ? m.Groups["route"].Value : "");
            var endpointName = owner is not null ? $"{owner.Name}.{handlerName}" : handlerName;
            var location = SourceLocation.Create(file.Path, result.RootPath, file.Code, targetMethod.Index);
            foreach (var req in matched)
                RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = endpointName, HttpMethod = m.Groups["verb"].Value.ToUpperInvariant(), Route = fullRoute, TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = location, IsInferred = inferred });
        }
    }
    private static void DiscoverFastEndpoints(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, Dictionary<string, List<CqrsRequest>> requestsBySimple, Func<Dictionary<string, string>> getConstStrings, HashSet<EndpointKey> recordedKeys, AnalysisResult result)
    {
        if (!file.Code.Contains("Endpoint", StringComparison.Ordinal)) return;
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start || !decl.BaseRawNames.Any(b => b.StartsWith("Endpoint", StringComparison.Ordinal))) continue;
            var epArgs = CSharpScanner.ExtractAllGenericArguments(decl.BaseList, "Endpoint").Concat(CSharpScanner.ExtractAllGenericArguments(decl.BaseList, "EndpointWithoutRequest")).FirstOrDefault();
            var bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            var matched = new List<CqrsRequest>();
            if (epArgs is { Count: >= 1 } && ResolveRequest(epArgs[0], requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace) is { } picked) matched.Add(picked);
            if (matched.Count == 0) matched.AddRange(FindReferencedRequests("", mask.CodeOnly(decl.BodySpan.Start, bodyEnd - decl.BodySpan.Start), requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace));
            if (matched.Count == 0) continue;
            var location = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.BodySpan.Start);
            var constStrings = getConstStrings();
            foreach (var vm in SafeMatches(FastEndpointVerb(), file.Code, decl.BodySpan.Start)) {
                if (vm.Index >= bodyEnd) break;
                if (!mask.IsCode(vm.Index) || !ReferenceEquals(InnermostClass(scan.Classes, vm.Index), decl)) continue;
                var rawRoute = vm.Groups["route"].Success ? vm.Groups["route"].Value : (constStrings.TryGetValue(vm.Groups["constRef"].Value, out var resolved) ? resolved : "");
                var inferred = !vm.Groups["route"].Success && rawRoute.Length == 0;
                foreach (var req in matched)
                    RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = decl.Name, HttpMethod = vm.Groups["verb"].Value.ToUpperInvariant(), Route = inferred ? "" : NormalizeRoute(rawRoute), TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = location, IsInferred = inferred });
            }
        }
    }
    private static void DiscoverRazorPages(SourceFile file, CSharpScanner.FileScan scan, SourceMask mask, Dictionary<string, List<CqrsRequest>> requestsBySimple, HashSet<EndpointKey> recordedKeys, AnalysisResult result)
    {
        if (!file.Code.Contains("PageModel", StringComparison.Ordinal)) return;
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start || !decl.BaseRawNames.Any(b => b == "PageModel" || b.EndsWith("PageModel", StringComparison.Ordinal))) continue;
            var route = ResolveRazorPageRoute(file.Path, decl, null, out _, out var inferred);
            int bodyStart = decl.BodySpan.Start, bodyEnd = Math.Min(file.Code.Length, decl.BodySpan.End);
            var maskedBody = mask.CodeOnly(bodyStart, bodyEnd - bodyStart);
            var memberTypes = CollectClassMemberTypes(decl, file.Code, mask, scan.Classes);
            foreach (var match in SafeMatches(RazorHandlerMethodRegex(), maskedBody)) {
                var matchIndex = bodyStart + match.Index;
                if (!ReferenceEquals(InnermostClass(scan.Classes, matchIndex), decl)) continue;
                var prevIdx = matchIndex - 1;
                while (prevIdx >= bodyStart && (!mask.IsCode(prevIdx) || char.IsWhiteSpace(file.Code[prevIdx]))) prevIdx--;
                if (prevIdx >= bodyStart && file.Code[prevIdx] is '=' or '(' or ',' or ':') continue;
                int openParen = matchIndex + match.Length - 1, closeParen = FindMatchingParen(file.Code, mask, openParen);
                if (closeParen < 0 || closeParen >= bodyEnd) continue;
                string paramsCode = mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1));
                int mStart = closeParen + 1, mEnd = FindMethodEnd(file.Code, mask, mStart, bodyEnd);
                var bodyCode = mask.CodeOnly(mStart, Math.Max(0, mEnd - mStart));
                var matched = FindReferencedRequests(paramsCode, bodyCode, requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes);
                AddMemberDispatchedRequests(bodyCode, memberTypes, requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes, matched);
                if (matched.Count == 0) continue;
                var location = SourceLocation.Create(file.Path, result.RootPath, file.Code, matchIndex);
                foreach (var req in matched)
                    RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = $"{decl.Name}.{match.Groups["method"].Value}", HttpMethod = match.Groups["verb"].Value.ToUpperInvariant(), Route = route, TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = location, IsInferred = inferred });
            }
        }
    }
    private static void DiscoverBlazorComponents(List<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, Dictionary<string, List<CqrsRequest>> requestsBySimple, HashSet<EndpointKey> recordedKeys, AnalysisResult result, SourcePathFilter? pathFilter)
    {
        var filesByPath = new Dictionary<string, (SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)>(PathComparer.Ordinal);
        foreach (var item in parsedFiles) filesByPath.TryAdd(item.File.Path, item);
        var handledCodeBehind = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(result.RootPath) && Directory.Exists(result.RootPath)) {
            var files = ScanFiles.For(result);
            foreach (var razorPath in files.RazorFiles()) {
                if (!IsIncludedPath(pathFilter, result.RootPath, razorPath) || files.ReadMarkup(razorPath) is not { } markup) continue;
                var routes = FindPageRoutes(markup).Where(r => r.Length > 1 || r == "/").ToList();
                if (routes.Count == 0) continue;
                var cbPath = razorPath + ".cs";
                var hasCb = filesByPath.TryGetValue(cbPath, out var cb);
                if (hasCb) handledCodeBehind.Add(cbPath);
                var usings = BuildCombinedUsings(markup, hasCb ? cb.Scan.Usings : null);
                var ownerProj = hasCb ? cb.File.ProjectName : ProjectLocator.FindOwningProject(result.Projects, razorPath)?.Name;
                var matched = new List<CqrsRequest>();
                foreach (var block in ExtractCodeBlocks(markup)) {
                    var wrapped = "class __RazorComponent {\n" + block + "\n}";
                    var bMask = SourceMask.Build(wrapped);
                    var bScan = CSharpScanner.ScanText(wrapped, bMask);
                    var compDecl = bScan.Classes.FirstOrDefault(c => c.Name == "__RazorComponent") ?? new CSharpScanner.ClassDecl { Name = "__RazorComponent", Namespace = "", BaseList = "", BaseTypeNames = new(), BaseRawNames = new(), BodySpan = (0, wrapped.Length) };
                    CollectDispatchedOrCreated(bMask.CodeOnly(0, wrapped.Length), CollectClassMemberTypes(compDecl, wrapped, bMask, bScan.Classes.Count > 0 ? bScan.Classes : [compDecl]), requestsBySimple, ownerProj, usings, hasCb ? cb.Scan.Classes.FirstOrDefault()?.Namespace : null, null, matched);
                }
                if (hasCb)
                    foreach (var d in cb.Scan.Classes)
                        if (!d.IsAbstract && d.BodySpan.End > d.BodySpan.Start)
                            CollectDispatchedOrCreated(cb.Mask.CodeOnly(d.BodySpan.Start, Math.Min(cb.File.Code.Length, d.BodySpan.End) - d.BodySpan.Start), CollectClassMemberTypes(d, cb.File.Code, cb.Mask, cb.Scan.Classes), requestsBySimple, cb.File.ProjectName, usings, d.Namespace, d.ContainingTypes, matched);
                if (matched.Count == 0) continue;
                var compName = Path.GetFileNameWithoutExtension(razorPath);
                var loc = SourceLocation.FromLine(razorPath, result.RootPath, 1, 1);
                foreach (var route in routes)
                    foreach (var req in matched)
                        RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = compName, HttpMethod = BlazorMethod, Route = route, TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = ownerProj, Location = loc });
            }
        }
        foreach (var (file, scan, mask) in parsedFiles) {
            if (handledCodeBehind.Contains(file.Path) || !file.Code.Contains("Route", StringComparison.Ordinal)) continue;
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BodySpan.End <= decl.BodySpan.Start || (!file.Path.EndsWith(".razor.cs", StringComparison.OrdinalIgnoreCase) && !decl.BaseRawNames.Any(b => b is "ComponentBase" or "OwningComponentBase"))) continue;
                var route = ExtractRouteAttributeFromDeclaration(file.Code, mask, decl);
                if (string.IsNullOrEmpty(route)) continue;
                var matched = new List<CqrsRequest>();
                CollectDispatchedOrCreated(mask.CodeOnly(decl.BodySpan.Start, Math.Min(file.Code.Length, decl.BodySpan.End) - decl.BodySpan.Start), CollectClassMemberTypes(decl, file.Code, mask, scan.Classes), requestsBySimple, file.ProjectName, scan.Usings, decl.Namespace, decl.ContainingTypes, matched);
                if (matched.Count == 0) continue;
                var loc = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex);
                foreach (var req in matched)
                    RecordEndpoint(result, recordedKeys, req, new EndpointInfo { Name = decl.Name, HttpMethod = BlazorMethod, Route = NormalizeRoute(route), TargetRequestName = req.Name, TargetRequestNamespace = req.Namespace, ProjectName = file.ProjectName, Location = loc });
            }
        }
    }
}
