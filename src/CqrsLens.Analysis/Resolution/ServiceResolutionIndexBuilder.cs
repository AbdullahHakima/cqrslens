namespace CqrsLens;

/// <summary>Builds the service-resolution index (interface -> implementation) from scanned concrete declarations and explicit MS-DI / Autofac registrations.</summary>
internal static class ServiceResolutionIndexBuilder {
    private static readonly string[] MsDiMethods = {
        "AddScoped", "AddTransient", "AddSingleton", "TryAddScoped", "TryAddTransient", "TryAddSingleton",
        "AddKeyedScoped", "AddKeyedTransient", "AddKeyedSingleton", "TryAddKeyedScoped", "TryAddKeyedTransient", "TryAddKeyedSingleton",
        "AddDbContext", "AddDbContextPool",
    };
    private static readonly string[] AutofacMethods = { "RegisterType", "RegisterGeneric" };

    private sealed record Registration(SourceFile File, int SourceIndex, string ServiceName, List<string> ServiceArguments, bool ServiceIsOpen, int ServiceArity, string ImplementationName);

    private sealed class Entry {
        public required string Interface { get; init; } public required string Identity { get; init; }
        public required string InterfaceName { get; init; } public int Arity { get; init; }
        public bool IsOpenGeneric { get; init; } public List<string> Arguments { get; } = new();
        public SourceLocation? InterfaceLocation { get; init; } public Dictionary<string, CandidateState> Candidates { get; } = new(StringComparer.Ordinal);
        public string? Implementation { get; set; } public ServiceResolutionSource Source { get; set; }
        public bool IsAmbiguous { get; set; }
        public void AddCandidate(string type, bool declared, bool reg, SourceLocation? loc) {
            if (!Candidates.TryGetValue(type, out var c)) Candidates[type] = c = new CandidateState();
            c.DeclaredInScan |= declared; c.FromRegistration |= reg; c.Location ??= loc;
        }
        public ServiceResolution ToResolution() {
            var r = new ServiceResolution {
                Interface = Interface, InterfaceName = InterfaceName, Identity = Identity, Arity = Arity,
                IsOpenGeneric = IsOpenGeneric, Implementation = Implementation, Source = Source, IsAmbiguous = IsAmbiguous, InterfaceLocation = InterfaceLocation,
            };
            r.Arguments.AddRange(Arguments);
            foreach (var p in Candidates.OrderBy(p => p.Key, StringComparer.Ordinal))
                r.Candidates.Add(new ServiceCandidate { Type = p.Key, DeclaredInScan = p.Value.DeclaredInScan, FromRegistration = p.Value.FromRegistration, Location = p.Value.Location });
            return r;
        }

        public sealed class CandidateState { public bool DeclaredInScan { get; set; } public bool FromRegistration { get; set; } public SourceLocation? Location { get; set; } }
    }
    public static void Build(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result, TypeHierarchy? hierarchy = null)
    {
        if (parsedFiles.Count == 0) return;
        List<CSharpScanner.ClassDecl> classes = new();
        List<CSharpScanner.InterfaceDecl> interfaces = new();
        Dictionary<CSharpScanner.ClassDecl, SourceFile> classFiles = new();
        Dictionary<string, SourceLocation?> interfaceLocations = new(StringComparer.Ordinal);
        foreach (var (file, scan, _) in parsedFiles) {
            foreach (var c in scan.Classes) { classes.Add(c); classFiles[c] = file; }
            foreach (var iface in scan.InterfaceDecls)
                interfaceLocations.TryAdd(CSharpScanner.TypeIdentity(iface.FullName, iface.TypeParameters.Count),
                    SourceLocation.Create(file.Path, result.RootPath, file.Code, iface.BodySpan.Start));
            interfaces.AddRange(scan.InterfaceDecls);
        }
        if (classes.Count == 0 && interfaces.Count == 0) return;
        hierarchy ??= new TypeHierarchy(classes, interfaces);
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var implementations = new List<TypeHierarchy.ImplementedInterface>();
        foreach (var decl in classes) {
            if (decl.IsAbstract) continue;
            implementations.Clear();
            hierarchy.CollectImplementedInterfaces(decl, implementations);
            if (implementations.Count == 0) continue;
            var file = classFiles[decl];
            var loc = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex);
            foreach (var impl in implementations)
                GetOrAdd(entries, Signature(impl.Identity, impl.Arity, impl.Arguments, impl.IsOpenGeneric), impl.Identity, impl.Arity, impl.IsOpenGeneric, impl.Arguments, interfaceLocations)
                    .AddCandidate(decl.FullName, declared: true, reg: false, loc);
        }
        AddRegistrationCandidates(parsedFiles, hierarchy, interfaceLocations, result, entries);
        foreach (var entry in entries.Values) Finalize(entry);
        result.ServiceResolutions.AddRange(entries.Values.OrderBy(e => e.Interface, StringComparer.Ordinal).Select(e => e.ToResolution()));
    }
    private static void AddRegistrationCandidates(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles,
        TypeHierarchy hierarchy, IReadOnlyDictionary<string, SourceLocation?> interfaceLocations, AnalysisResult result, Dictionary<string, Entry> entries) {
        var registrations = ParseRegistrations(parsedFiles);
        if (registrations.Count == 0) return;
        Dictionary<string, SourceMask> masks = new(PathComparer.Ordinal);
        Dictionary<string, CSharpScanner.FileScan> scans = new(PathComparer.Ordinal);
        Dictionary<string, SourceFileScanner.NamespaceMap> nsMaps = new(PathComparer.Ordinal);
        foreach (var item in parsedFiles) { masks.TryAdd(item.File.Path, item.Mask); scans.TryAdd(item.File.Path, item.Scan); }
        foreach (var reg in registrations) {
            var file = reg.File;
            if (!masks.TryGetValue(file.Path, out var mask) || !scans.TryGetValue(file.Path, out var scan)) continue;
            if (!nsMaps.TryGetValue(file.Path, out var nsMap)) nsMaps[file.Path] = nsMap = SourceFileScanner.NamespaceMap.Build(file.Code, mask);
            var currentNs = nsMap.NamespaceAt(reg.SourceIndex);
            var serviceName = reg.ServiceName.TrimEnd('?', ' ');
            var implName = reg.ImplementationName.TrimEnd('?', ' ');
            var serviceId = hierarchy.ResolveInterfaceReference(serviceName, currentNs, scan.Usings, Array.Empty<string>(), reg.ServiceArity, out _)
                            ?? CSharpScanner.SimpleName(serviceName);
            if (reg.ServiceArity > 0 && !serviceId.EndsWith("`" + reg.ServiceArity, StringComparison.Ordinal))
                serviceId = CSharpScanner.TypeIdentity(serviceId, reg.ServiceArity);
            var entry = GetOrAdd(entries, Signature(serviceId, reg.ServiceArity, reg.ServiceArguments, reg.ServiceIsOpen), serviceId, reg.ServiceArity, reg.ServiceIsOpen, reg.ServiceArguments, interfaceLocations);
            var (implParsed, _, _, implArity) = ParseWrittenType(implName);
            var implementation = hierarchy.TryResolveClass(implParsed, currentNs, scan.Usings, Array.Empty<string>(), implArity, out _);
            entry.AddCandidate(implementation?.FullName ?? implParsed, declared: implementation is not null, reg: true,
                SourceLocation.Create(file.Path, result.RootPath, file.Code, reg.SourceIndex));
        }
    }
    private static void Finalize(Entry entry) {
        var declared = entry.Candidates.Where(p => p.Value.DeclaredInScan).Select(p => p.Key).ToList();
        var registered = entry.Candidates.Where(p => p.Value.FromRegistration).Select(p => p.Key).ToList();
        if (registered.Count == 1) {
            entry.Implementation = registered[0];
            entry.Source = declared.Count == 1 && declared[0] == registered[0] ? ServiceResolutionSource.Both : ServiceResolutionSource.Registration;
        } else if (registered.Count > 1 || declared.Count > 1) entry.IsAmbiguous = true;
        else if (declared.Count == 1) { entry.Implementation = declared[0]; entry.Source = ServiceResolutionSource.Declaration; }
    }
    private static Entry GetOrAdd(Dictionary<string, Entry> entries, string signature, string identity, int arity, bool isOpen,
        IReadOnlyList<string> arguments, IReadOnlyDictionary<string, SourceLocation?> interfaceLocations) {
        if (entries.TryGetValue(signature, out var existing)) return existing;
        var tick = identity.LastIndexOf('`');
        var entry = new Entry {
            Interface = signature, Identity = identity, InterfaceName = tick > 0 ? identity[..tick] : identity,
            Arity = arity, IsOpenGeneric = isOpen, InterfaceLocation = interfaceLocations.TryGetValue(identity, out var loc) ? loc : null,
        };
        if (!isOpen) entry.Arguments.AddRange(arguments.Where(a => a.Length > 0));
        return entries[signature] = entry;
    }
    internal static string Signature(string identity, int arity, IReadOnlyList<string> arguments, bool isOpen)
        => arity == 0 || isOpen || arguments.Count == 0 ? identity : identity + "<" + string.Join(", ", arguments) + ">";
    private static List<Registration> ParseRegistrations(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles) {
        var results = new List<Registration>();
        foreach (var (file, _, mask) in parsedFiles) {
            var code = file.Code;
            if (code.Contains("AddScoped", StringComparison.Ordinal) || code.Contains("AddTransient", StringComparison.Ordinal) ||
                code.Contains("AddSingleton", StringComparison.Ordinal) || code.Contains("AddKeyed", StringComparison.Ordinal) ||
                code.Contains("AddDbContext", StringComparison.Ordinal))
                ParseMsDi(file, mask, results);
            if (code.Contains("RegisterType", StringComparison.Ordinal) || code.Contains("RegisterGeneric", StringComparison.Ordinal))
                ParseAutofac(file, mask, results);
        }
        return results;
    }
    private static IEnumerable<(int CallIdx, int AfterIdx)> FindMethodCalls(string code, SourceMask mask, string[] methods) {
        foreach (var method in methods) {
            if (code.IndexOf(method, StringComparison.Ordinal) < 0) continue;
            for (var search = 0; search < code.Length;) {
                var idx = code.IndexOf(method, search, StringComparison.Ordinal);
                if (idx < 0) break;
                search = idx + method.Length;
                if (mask.IsCode(idx) && IsIdentBoundary(code, idx - 1) && IsIdentBoundary(code, idx + method.Length))
                    yield return (idx, SkipWhitespace(code, idx + method.Length));
            }
        }
    }
    private static void ParseMsDi(SourceFile file, SourceMask mask, List<Registration> results) {
        var code = file.Code;
        foreach (var (idx, after) in FindMethodCalls(code, mask, MsDiMethods)) {
            var cursor = after;
            List<string>? genericArgs = null;
            if (cursor < code.Length && code[cursor] == '<') {
                var closeAngle = FindMatchingAngle(code, mask, cursor);
                if (closeAngle < 0) continue;
                genericArgs = CSharpScanner.SplitTopLevel(code[(cursor + 1)..closeAngle]);
                cursor = SkipWhitespace(code, closeAngle + 1);
            }
            if (cursor >= code.Length || code[cursor] != '(') continue;
            var closeParen = DeepSliceSyntax.FindMatchingParen(code, mask, cursor);
            if (closeParen < 0) continue;
            var bodyStart = cursor + 1;
            if (genericArgs is { Count: 2 }) AddReg(file, idx, genericArgs[0], genericArgs[1], results);
            else if (genericArgs is { Count: 1 } && FindFactoryImpl(code, mask, bodyStart, closeParen) is { } fg) AddReg(file, idx, genericArgs[0], fg, results);
            else {
                var typeofs = FindTypeofArguments(code, mask, bodyStart, closeParen);
                if (typeofs.Count >= 2) AddReg(file, idx, typeofs[0], typeofs[1], results);
                else if (typeofs.Count == 1 && FindFactoryImpl(code, mask, bodyStart, closeParen) is { } ft) AddReg(file, idx, typeofs[0], ft, results);
            }
        }
    }
    private static void ParseAutofac(SourceFile file, SourceMask mask, List<Registration> results) {
        var code = file.Code;
        foreach (var (idx, after) in FindMethodCalls(code, mask, AutofacMethods)) {
            var (impl, cursor) = ReadAngleOrTypeofArg(code, mask, after);
            if (impl is null) continue;
            var chainEnd = FindStatementEnd(code, mask, cursor);
            for (var asSearch = cursor; asSearch < chainEnd;) {
                var asIdx = code.IndexOf(".As", asSearch, StringComparison.Ordinal);
                if (asIdx < 0 || asIdx >= chainEnd) break;
                asSearch = asIdx + 3;
                if (!mask.IsCode(asIdx) || !IsIdentBoundary(code, asIdx - 1) ||
                    (asIdx + 3 < code.Length && (char.IsLetter(code[asIdx + 3]) || code[asIdx + 3] == '_'))) continue;
                var (service, next) = ReadAngleOrTypeofArg(code, mask, SkipWhitespace(code, asIdx + 3));
                if (service is not null) { AddReg(file, idx, service, impl, results); asSearch = next; }
            }
        }
    }
    private static (string? Value, int NextCursor) ReadAngleOrTypeofArg(string code, SourceMask mask, int cursor) {
        if (cursor < code.Length && code[cursor] == '<') {
            var close = FindMatchingAngle(code, mask, cursor);
            if (close < 0) return (null, cursor);
            var inner = CSharpScanner.SplitTopLevel(code[(cursor + 1)..close]);
            return inner.Count > 0 ? (inner[0], SkipWhitespace(code, close + 1)) : (null, cursor);
        }
        if (cursor < code.Length && code[cursor] == '(') {
            var close = DeepSliceSyntax.FindMatchingParen(code, mask, cursor);
            if (close < 0) return (null, cursor);
            var typeofs = FindTypeofArguments(code, mask, cursor + 1, close);
            return typeofs.Count > 0 ? (typeofs[0], SkipWhitespace(code, close + 1)) : (null, cursor);
        }
        return (null, cursor);
    }
    private static void AddReg(SourceFile file, int idx, string serviceWritten, string implWritten, List<Registration> results) {
        var (svcName, svcArgs, svcOpen, svcArity) = ParseWrittenType(serviceWritten);
        if (svcName.Length > 0 && !string.IsNullOrWhiteSpace(implWritten))
            results.Add(new Registration(file, idx, svcName, svcArgs, svcOpen, svcArity, implWritten.Trim()));
    }
    private static (string Name, List<string> Arguments, bool IsOpen, int Arity) ParseWrittenType(string written) {
        var text = written.Trim().TrimEnd('?', ' ');
        if (text.StartsWith("global::", StringComparison.Ordinal)) text = text[8..];
        var angle = text.IndexOf('<');
        if (angle < 0) return (text.Trim(), new(), false, 0);
        var name = text[..angle].Trim();
        var close = FindMatchingAngle(text, angle);
        if (close < 0) return (name, new(), false, 0);
        var args = SplitPreservingEmpty(text.Substring(angle + 1, close - angle - 1));
        return (name, args, args.Any(a => a.Length == 0), args.Count);
    }
    private static string? FindFactoryImpl(string code, SourceMask mask, int start, int end) {
        var ret = FindCodeKeyword(code, mask, "return", start, end);
        if (ret >= 0 && (FindNewTypeImpl(code, mask, ret + 6, end) ?? FindServiceCallImpl(code, mask, ret + 6, end)) is { } r) return r;
        return FindNewTypeImpl(code, mask, start, end) ?? FindServiceCallImpl(code, mask, start, end);
    }
    private static string? FindServiceCallImpl(string code, SourceMask mask, int start, int end) {
        foreach (var method in new[] { "GetService", "GetRequiredService" })
            for (var search = start; search < end;) {
                var idx = code.IndexOf(method, search, StringComparison.Ordinal);
                if (idx < 0 || idx >= end) break;
                search = idx + method.Length;
                if (!mask.IsCode(idx) || !IsIdentBoundary(code, idx - 1) || !IsIdentBoundary(code, idx + method.Length)) continue;
                var cur = SkipWhitespace(code, idx + method.Length);
                if (cur < end && code[cur] == '<' && FindMatchingAngle(code, mask, cur) is var close && close >= 0 && close <= end)
                    return code[(cur + 1)..close];
            }
        return null;
    }
    private static string? FindNewTypeImpl(string code, SourceMask mask, int start, int end) {
        for (var search = start; search < end;) {
            var idx = FindCodeKeyword(code, mask, "new", search, end);
            if (idx < 0) return null;
            search = idx + 3;
            var cur = SkipWhitespace(code, idx + 3, mask);
            if (cur >= end || code[cur] is '(' or '[' or '{') continue;
            int i = cur, depth = 0;
            while (i < end) {
                if (!mask.IsCode(i)) { i++; continue; }
                var c = code[i];
                if (c == '<') { depth++; i++; continue; }
                if (c == '>') { if (depth == 0) break; depth--; i++; if (depth == 0) break; continue; }
                if (depth > 0) { if (c is ';' or '{' or '}' or '(' or ')') { i = cur; break; } i++; continue; }
                if (IsIdentPart(c) || c is '.' or ':') { i++; continue; }
                if (c == ' ' && SkipWhitespace(code, i, mask) is var next && next < end && code[next] is '<' or '.' or ':') { i = next; continue; }
                break;
            }
            if (depth != 0 || i <= cur) continue;
            var chars = new char[i - cur];
            for (var k = cur; k < i; k++) chars[k - cur] = mask.IsCode(k) ? code[k] : ' ';
            var candidate = new string(chars).Trim();
            if (candidate.Length > 0 && candidate is not ("object" or "dynamic")) return candidate;
        }
        return null;
    }
    private static int FindCodeKeyword(string code, SourceMask mask, string kw, int start, int end) {
        for (var search = start; search < end;) {
            var idx = code.IndexOf(kw, search, StringComparison.Ordinal);
            if (idx < 0 || idx >= end) return -1;
            search = idx + kw.Length;
            if (mask.IsCode(idx) && IsIdentBoundary(code, idx - 1) && IsIdentBoundary(code, idx + kw.Length)) return idx;
        }
        return -1;
    }
    private static List<string> FindTypeofArguments(string code, SourceMask mask, int start, int end) {
        var results = new List<string>();
        int p = 0, b = 0, k = 0, a = 0, argStart = start;
        void TryCollect(int s, int e) {
            var cur = SkipWhitespace(code, s, mask);
            if (cur + 6 > e || !code.AsSpan(cur, 6).SequenceEqual("typeof") || !IsIdentBoundary(code, cur - 1) || !IsIdentBoundary(code, cur + 6)) return;
            cur = SkipWhitespace(code, cur + 6, mask);
            if (cur < e && code[cur] == '(' && DeepSliceSyntax.FindMatchingParen(code, mask, cur) is var close && close >= 0 && close < e)
                results.Add(code[(cur + 1)..close]);
        }
        for (var i = start; i < end; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(': p++; break;
                case ')' when p > 0: p--; break;
                case '{': b++; break;
                case '}' when b > 0: b--; break;
                case '[': k++; break;
                case ']' when k > 0: k--; break;
                case '<': a++; break;
                case '>': if (!(i > start && code[i - 1] == '=') && a > 0) a--; break;
                case ',' when p == 0 && b == 0 && k == 0 && a == 0: TryCollect(argStart, i); argStart = i + 1; break;
            }
        }
        if (argStart < end) TryCollect(argStart, end);
        return results;
    }
    private static int FindStatementEnd(string code, SourceMask mask, int start) {
        int parens = 0, braces = 0;
        for (var i = start; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(': parens++; break;
                case ')' when parens > 0: parens--; break;
                case '{': if (parens == 0 && braces == 0) return i; braces++; break;
                case '}': if (parens == 0 && braces == 0) return i; if (braces > 0) braces--; break;
                case ';' when parens == 0 && braces == 0: return i;
            }
        }
        return code.Length;
    }
    private static int FindMatchingAngle(string text, int openIndex) {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++)
            if (text[i] == '<') depth++;
            else if (text[i] == '>' && !(i > openIndex && text[i - 1] == '=') && --depth == 0) return i;
        return -1;
    }
    private static int FindMatchingAngle(string code, SourceMask mask, int openIndex) {
        var depth = 0;
        for (var i = openIndex; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            var c = code[i];
            if (c == '<') depth++;
            else if (c == '>') { if (!(i > openIndex && code[i - 1] == '=') && --depth == 0) return i; }
            else if (c is ';' or '{' or '}') return -1;
        }
        return -1;
    }
    private static List<string> SplitPreservingEmpty(string inner) {
        var parts = new List<string>();
        int depth = 0, start = 0;
        for (var i = 0; i < inner.Length; i++) {
            var c = inner[i];
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']') depth--;
            else if (c == ',' && depth == 0) { parts.Add(inner[start..i].Trim()); start = i + 1; }
        }
        parts.Add(inner[start..].Trim());
        return parts;
    }
    private static int SkipWhitespace(string code, int index, SourceMask? mask = null) {
        while (index < code.Length && (char.IsWhiteSpace(code[index]) || (mask is not null && !mask.IsCode(index)))) index++;
        return index;
    }
    private static bool IsIdentBoundary(string code, int index) => index < 0 || index >= code.Length || !IsIdentPart(code[index]);
    private static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c == '_';
}
