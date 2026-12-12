using System.Runtime.CompilerServices;
using System.Security;
using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Discovers test projects, test frameworks/mocking/assertion packages, and static test method references to scanned requests, handlers, and validators.</summary>
public static partial class TestProjectDiscovery {
    private sealed class CachedTestDiscovery {
        public IReadOnlyList<TestProjectInfo>? TestProjects;
        public IReadOnlyList<ParsedTestFile>? TestFiles;
        public Dictionary<string, string?>? TestIdentities;
    }
    private static readonly ConditionalWeakTable<AnalysisResult, CachedTestDiscovery> DiscoveryCache = new();
    private const string KindRequest = "request", KindHandler = "handler", KindValidator = "validator", KindEntrypoint = "entrypoint", KindService = "service";
    private const string RefDispatch = "dispatch", RefInstantiation = "instantiation", RefTypeReference = "type-reference";
    private static readonly HashSet<string> TrivialGenericTargetNames = new(StringComparer.OrdinalIgnoreCase) {
        "Get", "Post", "Put", "Delete", "Patch", "Head", "Options", "Index", "List", "Show", "Edit", "New", "Create", "Update", "Remove", "Save", "Read", "Write", "Find", "Search", "Details",
        "Handle", "HandleAsync", "Execute", "ExecuteAsync", "Run", "RunAsync", "Start", "StartAsync", "Stop", "StopAsync", "Invoke", "InvokeAsync", "Consume", "ConsumeAsync",
        "Process", "ProcessAsync", "Publish", "PublishAsync", "Send", "SendAsync", "Build", "Init", "Dispose", "DisposeAsync", "ToString", "Equals", "GetHashCode", "Configure", "Map", "Register",
        "Test", "Tests", "Api", "Service", "Services", "Controller", "Endpoint", "Endpoints", "Worker", "Consumer", "Handler", "Request", "Command", "Query", "Program", "Startup", "Default", "Base", "Helper",
        "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch",
    };
    private static readonly HashSet<string> TestMethodAttributes = new(StringComparer.Ordinal)
    { "Fact", "Theory", "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod", "SkippableFact", "SkippableTheory" };
    private static readonly (string Pattern, bool Prefix, string Label)[] FrameworkRules = [
        ("xunit", false, "xUnit"), ("xunit.v3", false, "xUnit"), ("xunit.core", false, "xUnit"), ("xunit.v3.core", false, "xUnit"), ("Xunit.SkippableFact", false, "xUnit"),
        ("NUnit", false, "NUnit"), ("NUnit.Framework", false, "NUnit"), ("MSTest.TestFramework", false, "MSTest"), ("MSTest", false, "MSTest"),
        ("TUnit", false, "TUnit"), ("TUnit.Core", false, "TUnit"), ("TUnit.Engine", false, "TUnit"), ("Fixie", false, "Fixie"), ("Fixie.", true, "Fixie"),];
    private static readonly string[] MockingPrefixes = ["Moq", "NSubstitute", "FakeItEasy"];
    private static readonly string[] AssertionPrefixes = ["FluentAssertions", "Shouldly", "AwesomeAssertions"];

    [GeneratedRegex(@"\bnew\s+(?:global\s*::\s*)?(?<type>@?[A-Za-z_]\w*(?:\s*\.\s*@?[A-Za-z_]\w*)*)\s*(?:<|[\(\{\[])", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NewObjectRegex();
    [GeneratedRegex(@"(?<![\w@])(?:global\s*::\s*)?(?<name>@?[A-Za-z_]\w*(?:\s*\.\s*@?[A-Za-z_]\w*)*)(?!\w)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex IdentifierRegex();
    [GeneratedRegex(@"\b(?<lhs>@?[A-Za-z_]\w*)\s*=\s*new\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TargetTypedAssignmentRegex();
    [GeneratedRegex(@"\b(?<name>@?[A-Za-z_]\w*)\s*(?:<[^;{}()]*>)?\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CallIdentifierRegex();
    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WhitespaceRegex();
    public static IReadOnlyList<TestProjectInfo> DiscoverTestProjects(AnalysisResult result) {
        ArgumentNullException.ThrowIfNull(result);
        var cache = DiscoveryCache.GetOrCreateValue(result);
        if (cache.TestProjects is { } cached) return cached;
        var projectsByName = BuildProjectsByName(result.Projects);
        var discovered = new List<TestProjectInfo>();
        foreach (var p in result.Projects) {
            if (!IsTestProject(p)) continue;
            HashSet<string> fws = new(StringComparer.OrdinalIgnoreCase), mocks = new(StringComparer.OrdinalIgnoreCase), asserts = new(StringComparer.OrdinalIgnoreCase), prodRefs = new(StringComparer.OrdinalIgnoreCase);
            foreach (var pkg in p.PackageReferences) {
                if (TryClassifyFramework(pkg, out var fw)) fws.Add(fw);
                foreach (var m in MockingPrefixes) if (HasPackagePrefix(pkg, m)) mocks.Add(m);
                foreach (var a in AssertionPrefixes) if (HasPackagePrefix(pkg, a)) asserts.Add(a);
            }
            foreach (var r in p.ReferenceNames)
                if (!projectsByName.TryGetValue(r, out var t) || t.Any(x => !IsTestProject(x))) prodRefs.Add(r);
            discovered.Add(new(p.Name, NormalizeRelativePath(p.FilePath, result.RootPath), OrderDistinct(fws), OrderDistinct(mocks), OrderDistinct(asserts), OrderDistinct(prodRefs)));
        }
        return cache.TestProjects = discovered.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.FilePath, StringComparer.Ordinal).ToArray();
    }
    public static IReadOnlyList<TestMethodReference> FindTestReferencesForSlice(AnalysisResult result, CqrsRequest request) {
        ArgumentNullException.ThrowIfNull(result); ArgumentNullException.ThrowIfNull(request);
        var targets = new HashSet<(string Kind, string FullName)> { (KindRequest, request.FullName) };
        foreach (var h in request.Handlers) targets.Add((KindHandler, h));
        foreach (var v in request.Validators) targets.Add((KindValidator, v));
        return FindAllInternal(result, TargetIndex.Create(result, request)).Where(r => targets.Contains((r.TargetKind, r.TargetFullName))).ToArray();
    }
    public static IReadOnlyList<TestMethodReference> FindAllTestReferences(AnalysisResult result)
    { ArgumentNullException.ThrowIfNull(result); return FindAllInternal(result, TargetIndex.Create(result, null)); }
    public static IReadOnlyList<TestMethodReference> FindTestReferencesForTarget(AnalysisResult result, string targetName, string? projectName = null) {
        ArgumentNullException.ThrowIfNull(result); ArgumentException.ThrowIfNullOrWhiteSpace(targetName);
        var query = targetName.Trim();
        var scoped = ResolveProjectName(result, projectName);
        var matchingReqs = result.Requests.Where(r => (string.Equals(r.FullName, query, StringComparison.Ordinal) || (!query.Contains('.', StringComparison.Ordinal) && string.Equals(r.Name, query, StringComparison.Ordinal))) && (scoped is null || string.Equals(r.ProjectName, scoped, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (matchingReqs.Length == 1) return FindTestReferencesForSlice(result, matchingReqs[0]);
        string canonical = query, targetKind = KindService;
        TargetIndex index = new();
        HashSet<(string Kind, string FullName)> seen = new();
        HashSet<string> routeLits = new(StringComparer.Ordinal), matchReqs = new(StringComparer.Ordinal);
        var matchedEp = FindMatchingEntrypointForTarget(result, query, scoped);
        if (matchedEp is not null) {
            targetKind = KindEntrypoint;
            RegisterEntrypointTokens(index, seen, matchedEp, canonical, matchedEp.ProjectName ?? scoped, routeLits);
            foreach (var rf in matchedEp.TargetRequests)
                if (result.Requests.FirstOrDefault(r => string.Equals(r.FullName, rf, StringComparison.Ordinal)) is { } req) {
                    matchReqs.Add(req.FullName); index.AddEntry(seen, KindRequest, req.FullName, req.Name, req.ProjectName);
                    foreach (var h in req.Handlers) index.AddEntry(seen, KindHandler, h, CSharpScanner.SimpleName(h), req.ProjectName);
                    foreach (var v in req.Validators) index.AddEntry(seen, KindValidator, v, CSharpScanner.SimpleName(v), req.ProjectName);
                }
        } else if (matchingReqs.Length > 1)
            foreach (var req in matchingReqs) { matchReqs.Add(req.FullName); index.AddEntry(seen, KindRequest, req.FullName, req.Name, req.ProjectName); }
        else if (query.StartsWith('/')) { targetKind = KindEntrypoint; if (query.Length > 1) routeLits.Add(query); }
        else if (TrySplitMethodTarget(query, result, scoped, out var clsPart, out var mPart)) {
            targetKind = KindEntrypoint;
            index.AddEntry(seen, KindEntrypoint, query, query, scoped);
            if (!IsTrivialTargetToken(clsPart) && clsPart.Length >= 3) index.AddEntry(seen, KindEntrypoint, clsPart, clsPart, scoped);
            if (!IsTrivialTargetToken(mPart) && mPart.Length >= 4) index.AddEntry(seen, KindEntrypoint, mPart, mPart, scoped);
        } else {
            targetKind = IsKnownTypeInModel(result, query) ? KindService : KindEntrypoint;
            var simple = CSharpScanner.SimpleName(query);
            index.AddEntry(seen, targetKind, query, IsTrivialTargetToken(simple) ? query : simple, scoped);
        }
        var refs = FindAllInternal(result, index, scoped, routeLits.Count > 0 ? (canonical, targetKind, routeLits) : null, matchReqs.Count > 0);
        var deduped = new Dictionary<RefKey, TestMethodReference>();
        foreach (var rawRef in refs) {
            var n = rawRef.TargetKind is KindEntrypoint or KindService ? rawRef with { TargetFullName = canonical } : rawRef;
            var key = new RefKey(n.ProjectName, n.File, n.ClassName, n.MethodName, n.TargetFullName, n.TargetKind);
            if (!deduped.TryGetValue(key, out var ex) || ReferencePriority(n.ReferenceKind) > ReferencePriority(ex.ReferenceKind) || (ReferencePriority(n.ReferenceKind) == ReferencePriority(ex.ReferenceKind) && n.Line < ex.Line))
                deduped[key] = n;
        }
        return OrderRefs(deduped.Values);
    }
    private static TestMethodReference[] OrderRefs(IEnumerable<TestMethodReference> refs)
        => refs.OrderBy(r => r.ProjectName, StringComparer.Ordinal).ThenBy(r => r.File, StringComparer.Ordinal).ThenBy(r => r.Line)
               .ThenBy(r => r.ClassName, StringComparer.Ordinal).ThenBy(r => r.MethodName, StringComparer.Ordinal)
               .ThenBy(r => r.TargetKind, StringComparer.Ordinal).ThenBy(r => r.TargetFullName, StringComparer.Ordinal).ThenBy(r => r.ReferenceKind, StringComparer.Ordinal).ToArray();
    private static int ReferencePriority(string k) => k switch { RefDispatch => 3, RefInstantiation => 2, _ => 1 };
    internal static bool IsTrivialTargetToken(string token) => string.IsNullOrWhiteSpace(token) || TrivialGenericTargetNames.Contains(token.Trim());
    private static IReadOnlyList<TestMethodReference> FindAllInternal(AnalysisResult result, TargetIndex index, string? scopedProject = null,
        (string CanonicalTarget, string TargetKind, HashSet<string> RouteLiterals)? routeContext = null, bool includeDispatchFallback = true) {
        var testProjects = DiscoverTestProjects(result);
        Dictionary<string, TestProjectInfo> byPath = new(PathComparer.Ordinal), byName = new(StringComparer.OrdinalIgnoreCase);
        foreach (var tp in testProjects) { if (!string.IsNullOrWhiteSpace(tp.FilePath)) byPath.TryAdd(tp.FilePath.Replace('\\', '/'), tp); byName.TryAdd(tp.Name, tp); }
        var transRefsByProj = scopedProject is not null ? BuildTransitiveProductionRefs(result, testProjects) : null;
        var collected = new Dictionary<RefKey, (int Priority, int Line, string RefKind)>();
        var matchedDispatches = new HashSet<DispatchCallSite>();
        var dispatchesByFile = BuildTestDispatchMap(result);
        var testFiles = LoadTestSourceFiles(result, new(result.Projects.Where(IsTestProject)));
        foreach (var parsed in testFiles) {
            string rel = NormalizeRelativePath(parsed.Source.Path, result.RootPath), projName = parsed.Source.ProjectName ?? "";
            var owner = ProjectLocator.FindOwningProject(result.Projects, parsed.Source.Path);
            var ownerRel = owner is not null && !string.IsNullOrWhiteSpace(owner.FilePath) ? NormalizeRelativePath(owner.FilePath, result.RootPath) : "";
            var tp = (!string.IsNullOrEmpty(ownerRel) && byPath.TryGetValue(ownerRel, out var bp)) ? bp : byName.GetValueOrDefault(projName);
            var prodRefs = tp is not null ? new HashSet<string>(tp.ReferencedProductionProjects, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
            var tKey = !string.IsNullOrEmpty(ownerRel) ? ownerRel : projName;
            if (scopedProject is not null && transRefsByProj is not null && (transRefsByProj.TryGetValue(tKey, out var tr) || transRefsByProj.TryGetValue(projName, out tr)) && tr.Count > 0 && !tr.Contains(scopedProject))
                continue;
            dispatchesByFile.TryGetValue(rel, out var fileDisps);
            ScanFile(parsed, rel, projName, prodRefs, index, fileDisps, matchedDispatches, collected, routeContext);
        }
        if (includeDispatchFallback)
            foreach (var s in result.DispatchCallSites) {
                if (!s.IsTestProject || s.TargetKind != DispatchTargetKind.Request || matchedDispatches.Contains(s)) continue;
                string rel = NormalizeRelativePath(s.Location?.File, result.RootPath), cls = s.SenderFullName ?? "", proj = s.ProjectName ?? "";
                if (collected.Any(kv => kv.Value.Priority >= 3 && string.Equals(kv.Key.ProjectName, proj, StringComparison.OrdinalIgnoreCase) && string.Equals(kv.Key.File, rel, StringComparison.Ordinal) && string.Equals(kv.Key.ClassName, cls, StringComparison.Ordinal) && string.Equals(kv.Key.TargetFullName, s.TargetFullName, StringComparison.Ordinal)))
                    continue;
                AddOrUpgrade(collected, new(proj, rel, cls, "<dispatch>", s.TargetFullName, KindRequest), 3, s.Location?.Line ?? 1, RefDispatch);
            }
        return OrderRefs(collected.Select(kv => new TestMethodReference(kv.Key.ProjectName, kv.Key.File, kv.Value.Line, kv.Key.ClassName, kv.Key.MethodName, kv.Key.TargetFullName, kv.Key.TargetKind, kv.Value.RefKind)));
    }
    private static void ScanFile(ParsedTestFile parsed, string relPath, string projectName, HashSet<string> prodRefs, TargetIndex index,
        List<DispatchCallSite>? fileDispatches, HashSet<DispatchCallSite> matchedDispatches,
        Dictionary<RefKey, (int Priority, int Line, string RefKind)> collected,
        (string CanonicalTarget, string TargetKind, HashSet<string> RouteLiterals)? routeContext) {
        var code = parsed.Source.Code;
        var mask = parsed.Mask;
        var masked = mask.CodeOnly(0, code.Length);
        var lineStarts = ComputeLineStarts(code);
        foreach (var decl in parsed.Scan.Classes) {
            if (decl.BodySpan.End <= decl.BodySpan.Start) continue;
            var pc = ParseClassMembers(decl, parsed.Scan, code, masked, mask, lineStarts);
            if (pc.TestMethods.Count == 0) continue;
            var memberTargets = CollectClassMemberTargets(decl, pc, code, masked, mask, prodRefs, index);
            var helperList = AnalyzeMethods(decl, pc.HelperMethods, code, masked, lineStarts, prodRefs, index, fileDispatches, matchedDispatches, routeContext);
            var helpersByName = new Dictionary<string, List<MethodAnalysis>>(StringComparer.Ordinal);
            for (var i = 0; i < pc.HelperMethods.Count; i++) { if (!helpersByName.TryGetValue(pc.HelperMethods[i].Name, out var b)) helpersByName[pc.HelperMethods[i].Name] = b = new(); b.Add(helperList[i]); }
            var testRefs = AnalyzeMethods(decl, pc.TestMethods, code, masked, lineStarts, prodRefs, index, fileDispatches, matchedDispatches, routeContext);
            for (var i = 0; i < pc.TestMethods.Count; i++) {
                var tm = pc.TestMethods[i]; var refs = testRefs[i];
                HashSet<string> visitedH = new(StringComparer.Ordinal), usedTok = new(refs.IdentifierTokens, StringComparer.Ordinal);
                var q = new Queue<string>(refs.CalledMethods);
                while (q.TryDequeue(out var hn)) {
                    if (!visitedH.Add(hn) || !helpersByName.TryGetValue(hn, out var hms)) continue;
                    foreach (var hm in hms) {
                        foreach (var t in hm.Targets) refs.AddTarget(t.Kind, t.FullName, t.Priority, tm.DeclarationLine, t.RefKind);
                        foreach (var tok in hm.IdentifierTokens) usedTok.Add(tok);
                        foreach (var nc in hm.CalledMethods) if (!visitedH.Contains(nc)) q.Enqueue(nc);
                    }
                }
                foreach (var tok in usedTok) if (memberTargets.TryGetValue(tok, out var mrs)) foreach (var mr in mrs) refs.AddTarget(mr.Kind, mr.FullName, mr.Priority, tm.DeclarationLine, mr.RefKind);
                foreach (var t in refs.Targets) AddOrUpgrade(collected, new(projectName, relPath, decl.FullName, tm.Name, t.FullName, t.Kind), t.Priority, t.Line, t.RefKind);
            }
        }
    }
    private static List<MethodAnalysis> AnalyzeMethods(
        CSharpScanner.ClassDecl decl, List<ParsedMethod> methods, string rawCode, string maskedCode, int[] lineStarts,
        HashSet<string> prodRefs, TargetIndex index, List<DispatchCallSite>? fileDispatches, HashSet<DispatchCallSite> matchedDispatches,
        (string CanonicalTarget, string TargetKind, HashSet<string> RouteLiterals)? routeContext) {
        var results = new List<MethodAnalysis>(methods.Count);
        foreach (var method in methods) {
            var analysis = new MethodAnalysis();
            int start = method.ScanSpan.Start, end = Math.Min(maskedCode.Length, method.ScanSpan.End);
            if (end <= start) { results.Add(analysis); continue; }
            if (fileDispatches is not null)
                foreach (var s in fileDispatches)
                    if ((string.IsNullOrEmpty(s.SenderFullName) || string.Equals(s.SenderFullName, decl.FullName, StringComparison.Ordinal)) &&
                        (s.Location?.Line ?? 0) is var sl && sl >= method.StartLine && sl <= method.EndLine)
                    { matchedDispatches.Add(s); analysis.AddTarget(KindRequest, s.TargetFullName, 3, sl, RefDispatch); }
            CollectMatchesInSpan(maskedCode[start..end], start, lineStarts, decl, prodRefs, index, analysis, collectTokens: true);
            if (routeContext is { } rc && end <= rawCode.Length) {
                var rawSpan = rawCode[start..end];
                foreach (var route in rc.RouteLiterals) {
                    var hitIdx = rawSpan.IndexOf($"\"{route}\"", StringComparison.Ordinal);
                    if (hitIdx < 0) hitIdx = rawSpan.IndexOf($"\"{route}?", StringComparison.Ordinal);
                    if (hitIdx >= 0) analysis.AddTarget(rc.TargetKind, rc.CanonicalTarget, 2, LineAt(lineStarts, start + hitIdx), RefTypeReference);
                }
            }
            results.Add(analysis);
        }
        return results;
    }
    private static void CollectMatchesInSpan(string spanText, int baseOffset, int[] lineStarts, CSharpScanner.ClassDecl decl, HashSet<string> prodRefs, TargetIndex index, MethodAnalysis analysis, bool collectTokens)
    {
        foreach (var m in DeepSliceSyntax.SafeMatches(NewObjectRegex(), spanText)) {
            var raw = NormalizeDotted(m.Groups["type"].Value);
            if (raw.Length == 0) continue;
            var line = LineAt(lineStarts, baseOffset + m.Index);
            foreach (var t in index.ResolveAllKinds(raw, decl, prodRefs)) analysis.AddTarget(t.Kind, t.FullName, 2, line, RefInstantiation);
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(IdentifierRegex(), spanText)) {
            var raw = NormalizeDotted(m.Groups["name"].Value);
            if (raw.Length == 0) continue;
            if (collectTokens) { var dot = raw.IndexOf('.'); analysis.IdentifierTokens.Add(dot >= 0 ? raw[..dot] : raw); }
            var line = LineAt(lineStarts, baseOffset + m.Index);
            foreach (var t in index.ResolveAllKinds(raw, decl, prodRefs)) analysis.AddTarget(t.Kind, t.FullName, 1, line, RefTypeReference);
        }
        if (collectTokens)
            foreach (var m in DeepSliceSyntax.SafeMatches(CallIdentifierRegex(), spanText))
                if (m.Groups["name"].Value.TrimStart('@') is { Length: > 0 } name) analysis.CalledMethods.Add(name);
    }
    private static Dictionary<string, List<TargetMatch>> CollectClassMemberTargets(
        CSharpScanner.ClassDecl decl, ParsedClassMembers parsedClass, string code, string maskedCode, SourceMask mask, HashSet<string> prodRefs, TargetIndex index)
    {
        var members = new List<(string Type, string Name)>();
        ReceiverTypeMapBuilder.ExtractParameters(decl, code, mask, [decl], members);
        ReceiverTypeMapBuilder.CollectClassLevelDeclarations(decl, code, mask, [decl], members);
        foreach (var p in decl.Properties) if (p.Name.Length > 0 && p.Type.Length > 0) members.Add((p.Type, p.Name));
        var byMember = new Dictionary<string, List<TargetMatch>>(StringComparer.Ordinal);
        foreach (var (type, name) in members) {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(type)) continue;
            var tmp = new MethodAnalysis();
            CollectMatchesInSpan(type, 0, [0], decl, prodRefs, index, tmp, false);
            if (tmp.Targets.Count > 0) { if (!byMember.TryGetValue(name, out var l)) byMember[name] = l = new(); l.AddRange(tmp.Targets); }
        }
        var instMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in parsedClass.FieldSegments) CheckTargetTypedNew(f, instMembers, byMember, decl, prodRefs, index);
        foreach (var c in parsedClass.Constructors) if (c.ScanSpan.End > c.ScanSpan.Start) CheckTargetTypedNew(maskedCode[c.ScanSpan.Start..Math.Min(maskedCode.Length, c.ScanSpan.End)], instMembers, byMember, decl, prodRefs, index);
        foreach (var mn in instMembers) if (byMember.TryGetValue(mn, out var list)) for (var i = 0; i < list.Count; i++) if (list[i].Priority < 2) list[i] = list[i] with { Priority = 2, RefKind = RefInstantiation };
        return byMember;
    }
    private static void CheckTargetTypedNew(string seg, HashSet<string> inst, Dictionary<string, List<TargetMatch>> byMember, CSharpScanner.ClassDecl decl, HashSet<string> prodRefs, TargetIndex index)
    {
        foreach (var m in DeepSliceSyntax.SafeMatches(TargetTypedAssignmentRegex(), seg)) {
            var lhs = m.Groups["lhs"].Value.TrimStart('@');
            if (lhs.Length == 0) continue;
            inst.Add(lhs);
            var tailStart = m.Index + m.Length;
            var tailLen = Math.Min(200, seg.Length - tailStart);
            if (tailLen <= 0) continue;
            var tail = seg[tailStart..(tailStart + tailLen)].TrimStart();
            if (tail.StartsWith('(') || tail.StartsWith('{')) continue;
            var idMatch = DeepSliceSyntax.SafeMatch(IdentifierRegex(), tail);
            if (!idMatch.Success || idMatch.Index != 0) continue;
            var raw = NormalizeDotted(idMatch.Groups["name"].Value);
            if (raw.Length == 0) continue;
            foreach (var t in index.ResolveAllKinds(raw, decl, prodRefs))
            { if (!byMember.TryGetValue(lhs, out var list)) byMember[lhs] = list = new(); list.Add(new(t.Kind, t.FullName, 2, 1, RefInstantiation)); }
        }
    }
    private static ParsedClassMembers ParseClassMembers(CSharpScanner.ClassDecl decl, CSharpScanner.FileScan scan, string code, string masked, SourceMask mask, int[] lineStarts)
    {
        var result = new ParsedClassMembers();
        var end = Math.Min(code.Length, decl.BodySpan.End);
        var openBrace = FindBodyOpenBrace(code, mask, decl.BodySpan.Start, end);
        if (openBrace < 0) return result;
        var limit = mask.FindMatchingBrace(openBrace) is var bc && bc > openBrace ? Math.Min(end, bc) : end;
        var nestedSpans = scan.Classes.Where(c => !ReferenceEquals(c, decl) && c.BodySpan.Start > openBrace && c.BodySpan.Start < limit).Select(c => c.BodySpan)
            .Concat(scan.InterfaceDecls.Where(i => i.BodySpan.Start > openBrace && i.BodySpan.Start < limit).Select(i => i.BodySpan)).OrderBy(s => s.Start).ToList();
        int memberStart = openBrace + 1, paren = 0, bracket = 0; bool seenEq = false, seenArrow = false;
        for (var i = openBrace + 1; i < limit; i++) {
            var nested = nestedSpans.FirstOrDefault(s => s.Start == i);
            if (nested != default) { i = Math.Max(i, Math.Min(limit, nested.End) - 1); memberStart = Math.Min(limit, nested.End); paren = bracket = 0; seenEq = seenArrow = false; continue; }
            if (!mask.IsCode(i)) continue;
            var ch = code[i];
            if (ch == '(') paren++; else if (ch == ')' && paren > 0) paren--;
            else if (ch == '[') bracket++; else if (ch == ']' && bracket > 0) bracket--;
            else if (paren != 0 || bracket != 0) continue;
            else if (ch == '=') { if (i + 1 < limit && code[i + 1] == '>') { seenArrow = true; i++; } else if (!(i > 0 && code[i - 1] is '=' or '!' or '<' or '>') && !(i + 1 < limit && code[i + 1] == '=')) seenEq = true; }
            else if (ch == '{') {
                var close = mask.FindMatchingBrace(i);
                if (close <= i) break;
                if (seenEq || seenArrow) { i = close; continue; }
                TryRecordMember(decl, masked, lineStarts, memberStart, i, close + 1, false, result);
                i = close; memberStart = close + 1; seenEq = seenArrow = false;
            } else if (ch == ';') {
                if (seenArrow) TryRecordMember(decl, masked, lineStarts, memberStart, i, i + 1, true, result);
                else if (i + 1 > memberStart) result.FieldSegments.Add(masked[memberStart..(i + 1)]);
                memberStart = i + 1; seenEq = seenArrow = false;
            }
        }
        return result;
    }
    private static void TryRecordMember(CSharpScanner.ClassDecl decl, string masked, int[] lineStarts, int headerStart, int bodyStart, int memberEnd, bool isArrow, ParsedClassMembers target)
    {
        if (bodyStart <= headerStart || !TryParseMethodHeader(masked[headerStart..bodyStart], headerStart, decl.Name, isArrow, out var attrs, out var mName, out var nameOff, out var paramsOff, out var isCtor)) return;
        var pm = new ParsedMethod(mName, LineAt(lineStarts, nameOff), LineAt(lineStarts, headerStart), LineAt(lineStarts, Math.Max(headerStart, memberEnd - 1)), (paramsOff, memberEnd));
        if (isCtor) target.Constructors.Add(pm); else if (attrs.Any(a => TestMethodAttributes.Contains(a))) target.TestMethods.Add(pm); else target.HelperMethods.Add(pm);
    }
    private static bool TryParseMethodHeader(string hdr, int baseOff, string className, bool isArrow, out List<string> attrs, out string methodName, out int nameOff, out int paramsOff, out bool isCtor)
    {
        attrs = new(); methodName = ""; nameOff = paramsOff = baseOff; isCtor = false;
        var pos = 0;
        while (pos < hdr.Length) {
            while (pos < hdr.Length && char.IsWhiteSpace(hdr[pos])) pos++;
            if (pos >= hdr.Length || hdr[pos] != '[') break;
            var close = FindMatchingBracket(hdr, pos); if (close < 0) return false;
            ExtractAttributeNames(hdr[(pos + 1)..close], attrs); pos = close + 1;
        }
        var sigEnd = hdr.Length;
        if (isArrow) { sigEnd = FindTopLevelArrow(hdr, pos); if (sigEnd < 0) return false; }
        if (sigEnd <= pos) return false;
        var sig = hdr[pos..sigEnd]; var sigOff = baseOff + pos;
        var paramOpen = FindMethodParameterListOpen(sig, FindSignatureCutoff(sig));
        if (paramOpen < 0) return false;
        var before = sig[..paramOpen].TrimEnd();
        if (before.Length == 0) return false;
        if (before.EndsWith('>')) { var ao = FindMatchingOpenAngle(before, before.Length - 1); if (ao < 0) return false; before = before[..ao].TrimEnd(); }
        int idEnd = before.Length, idStart = idEnd;
        while (idStart > 0 && (char.IsLetterOrDigit(before[idStart - 1]) || before[idStart - 1] is '_' or '@')) idStart--;
        if (idStart == idEnd) return false;
        var rawIdent = before[idStart..idEnd].TrimStart('@');
        if (rawIdent.Length == 0 || char.IsDigit(rawIdent[0]) || rawIdent is "this" or "base" or "operator" or "get" or "set" or "init" or "add" or "remove") return false;
        methodName = rawIdent; nameOff = sigOff + idStart; paramsOff = sigOff + paramOpen; isCtor = string.Equals(methodName, className, StringComparison.Ordinal);
        return true;
    }
    private static int FindSignatureCutoff(string sig) {
        int paren = 0, angle = 0;
        for (var i = 0; i < sig.Length; i++) {
            var c = sig[i];
            if (c == '(') paren++; else if (c == ')' && paren > 0) paren--;
            else if (c == '<') angle++; else if (c == '>' && angle > 0) angle--;
            else if (paren == 0 && angle == 0 && ((c == ':' && !(i + 1 < sig.Length && sig[i + 1] == ':')) ||
                     (c == 'w' && i + 5 <= sig.Length && string.CompareOrdinal(sig, i, "where", 0, 5) == 0 && (i == 0 || !IsIdentChar(sig[i - 1])) && (i + 5 == sig.Length || !IsIdentChar(sig[i + 5])))))
                return i;
        }
        return sig.Length;
    }
    private static int FindMethodParameterListOpen(string sig, int limit) {
        int paren = 0, last = -1;
        for (var i = 0; i < limit; i++) { if (sig[i] == '(') { if (paren == 0) last = i; paren++; } else if (sig[i] == ')' && paren > 0) paren--; }
        return last;
    }
    private static int FindTopLevelArrow(string text, int start) {
        int paren = 0, bracket = 0;
        for (var i = start; i + 1 < text.Length; i++)
            if (text[i] == '(') paren++; else if (text[i] == ')' && paren > 0) paren--;
            else if (text[i] == '[') bracket++; else if (text[i] == ']' && bracket > 0) bracket--;
            else if (paren == 0 && bracket == 0 && text[i] == '=' && text[i + 1] == '>') return i;
        return -1;
    }
    private static int FindMatchingBracket(string text, int openIndex) {
        int bracket = 0, paren = 0;
        for (var i = openIndex; i < text.Length; i++)
            if (text[i] == '[') bracket++; else if (text[i] == ']' && --bracket == 0 && paren == 0) return i;
            else if (text[i] == '(') paren++; else if (text[i] == ')' && paren > 0) paren--;
        return -1;
    }
    private static int FindMatchingOpenAngle(string text, int closeIndex) {
        for (int angle = 0, i = closeIndex; i >= 0; i--)
            if (text[i] == '>') angle++; else if (text[i] == '<' && --angle == 0) return i;
        return -1;
    }
    private static void ExtractAttributeNames(string inner, List<string> target) {
        foreach (var part in CSharpScanner.SplitTopLevel(inner)) {
            var spec = part.Trim();
            var colon = spec.IndexOf(':');
            if (colon >= 0 && !(colon + 1 < spec.Length && spec[colon + 1] == ':')) spec = spec[(colon + 1)..].TrimStart();
            if (spec.IndexOf('(') is >= 0 and var p) spec = spec[..p].TrimEnd();
            if (spec.IndexOf('<') is >= 0 and var a) spec = spec[..a].TrimEnd();
            var simple = CSharpScanner.SimpleName(spec).TrimStart('@');
            if (simple.EndsWith("Attribute", StringComparison.Ordinal) && simple.Length > 9) simple = simple[..^9];
            if (simple.Length > 0) target.Add(simple);
        }
    }
    private static int FindBodyOpenBrace(string code, SourceMask mask, int declarationStart, int end) {
        for (var i = declarationStart; i < end; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '(') { var c = DeepSliceSyntax.FindMatchingParen(code, mask, i); if (c < i) return -1; i = c; }
            else if (code[i] == '{') return i;
            else if (code[i] == ';') return -1;
        }
        return -1;
    }
    // Include unrelated tests when checking uniqueness. Filtering to the current slice first
    // would incorrectly turn a shared method name into a unique one.
    internal static IReadOnlyDictionary<string, string?> TestIdentities(AnalysisResult result) {
        var cache = DiscoveryCache.GetOrCreateValue(result);
        if (cache.TestIdentities is { } existing) return existing;
        var names = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var file in LoadTestSourceFiles(result, new(result.Projects.Where(IsTestProject)))) {
            var code = file.Source.Code;
            var masked = file.Mask.CodeOnly(0, code.Length);
            var lines = ComputeLineStarts(code);
            foreach (var decl in file.Scan.Classes) {
                if (decl.BodySpan.End <= decl.BodySpan.Start) continue;
                var members = ParseClassMembers(decl, file.Scan, code, masked, file.Mask, lines);
                foreach (var method in members.TestMethods) {
                    var full = $"{decl.FullName}.{method.Name}";
                    var shortName = $"{decl.Name}.{method.Name}";
                    Add(full);
                    if (shortName != full) Add(shortName);
                    Add(method.Name);
                    void Add(string key) {
                        if (!names.TryAdd(key, full)) names[key] = null;
                    }
                }
            }
        }
        return cache.TestIdentities = names;
    }

    private static IReadOnlyList<ParsedTestFile> LoadTestSourceFiles(AnalysisResult result, HashSet<ProjectInfo> testProjects) {
        var cache = DiscoveryCache.GetOrCreateValue(result);
        if (cache.TestFiles is { } cached) return cached;
        var parsedFiles = new List<ParsedTestFile>();
        if (testProjects.Count == 0 || string.IsNullOrWhiteSpace(result.RootPath) || !Directory.Exists(result.RootPath)) return cache.TestFiles = parsedFiles;
        foreach (var file in ProjectFileDiscovery.FindSourceFiles(result.RootPath)) {
            var owner = ProjectLocator.FindOwningProject(result.Projects, file);
            if (owner is null || !testProjects.Contains(owner)) continue;
            string code;
            try { code = BoundedFileReader.ReadAllText(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or InvalidDataException) { continue; }
            var mask = SourceMask.Build(code);
            parsedFiles.Add(new(new(file, code, owner.Name), CSharpScanner.ScanText(code, mask), mask));
        }
        if (parsedFiles.Count > 0) TextArchitectureScanner.ApplyGlobalUsings(parsedFiles.Select(f => (f.Source, f.Scan)).ToList(), result.Projects);
        return cache.TestFiles = parsedFiles;
    }
    private static Dictionary<string, List<DispatchCallSite>> BuildTestDispatchMap(AnalysisResult result) {
        var map = new Dictionary<string, List<DispatchCallSite>>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in result.DispatchCallSites) {
            if (!s.IsTestProject || s.TargetKind != DispatchTargetKind.Request || string.IsNullOrEmpty(s.Location?.File)) continue;
            var rel = NormalizeRelativePath(s.Location.File, result.RootPath);
            if (!map.TryGetValue(rel, out var list)) map[rel] = list = new();
            list.Add(s);
        }
        return map;
    }
    private static void AddOrUpgrade(Dictionary<RefKey, (int Priority, int Line, string RefKind)> collected, RefKey key, int priority, int line, string refKind)
    {
        if (!collected.TryGetValue(key, out var ex) || priority > ex.Priority || (priority == ex.Priority && line < ex.Line))
            collected[key] = (priority, line, refKind);
    }
    internal static bool IsTestProject(ProjectInfo project)
        => string.Equals(project.Layer, "Tests", StringComparison.OrdinalIgnoreCase) || project.PackageReferences.Any(p => TryClassifyFramework(p, out _));
    private static bool TryClassifyFramework(string packageId, out string framework) {
        foreach (var (pat, isPfx, lbl) in FrameworkRules)
            if (isPfx ? packageId.StartsWith(pat, StringComparison.OrdinalIgnoreCase) : packageId.Equals(pat, StringComparison.OrdinalIgnoreCase))
            { framework = lbl; return true; }
        framework = ""; return false;
    }
    private static bool HasPackagePrefix(string pkg, string name) => pkg.Equals(name, StringComparison.OrdinalIgnoreCase) || pkg.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase);
    private static Dictionary<string, List<ProjectInfo>> BuildProjectsByName(IReadOnlyList<ProjectInfo> projects)
        => projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    private static string[] OrderDistinct(IEnumerable<string> vals)
        => vals.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ThenBy(v => v, StringComparer.Ordinal).ToArray();
    internal static string NormalizeRelativePath(string? filePath, string rootPath)
        => string.IsNullOrWhiteSpace(filePath) ? "" : !Path.IsPathRooted(filePath) ? filePath.Replace('\\', '/')
           : !string.IsNullOrWhiteSpace(rootPath) ? SourceLocation.FromLine(filePath, rootPath, 1, 1)?.File ?? filePath.Replace('\\', '/') : filePath.Replace('\\', '/');
    private static string NormalizeDotted(string raw)
        => string.Join('.', WhitespaceRegex().Replace(raw.Trim(), "").Split('.', StringSplitOptions.RemoveEmptyEntries).Select(p => p.TrimStart('@')));
    private static int[] ComputeLineStarts(string code) {
        var starts = new List<int> { 0 };
        for (var i = 0; i < code.Length; i++) if (code[i] == '\n') starts.Add(i + 1);
        return starts.ToArray();
    }
    private static int LineAt(int[] lineStarts, int offset) => Array.BinarySearch(lineStarts, Math.Max(0, offset)) is var i && i >= 0 ? i + 1 : Math.Max(1, ~i);
    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private sealed record ParsedTestFile(SourceFile Source, CSharpScanner.FileScan Scan, SourceMask Mask);
    private sealed record ParsedMethod(string Name, int DeclarationLine, int StartLine, int EndLine, (int Start, int End) ScanSpan);
    private sealed class ParsedClassMembers { public List<ParsedMethod> TestMethods = new(), HelperMethods = new(), Constructors = new(); public List<string> FieldSegments = new(); }
    private sealed record TargetMatch(string Kind, string FullName, int Priority, int Line, string RefKind);
    private readonly record struct RefKey(string ProjectName, string File, string ClassName, string MethodName, string TargetFullName, string TargetKind);
    private sealed record TargetEntry(string Kind, string FullName, string SimpleName, string? ProjectName);

    private sealed class MethodAnalysis {
        public List<TargetMatch> Targets { get; } = new(); public HashSet<string> IdentifierTokens { get; } = new(StringComparer.Ordinal);
        public HashSet<string> CalledMethods { get; } = new(StringComparer.Ordinal);
        public void AddTarget(string kind, string fullName, int priority, int line, string refKind) {
            for (var i = 0; i < Targets.Count; i++)
                if (Targets[i].Kind == kind && string.Equals(Targets[i].FullName, fullName, StringComparison.Ordinal))
                { if (priority > Targets[i].Priority || (priority == Targets[i].Priority && line < Targets[i].Line)) Targets[i] = new(kind, fullName, priority, line, refKind); return; }
            Targets.Add(new(kind, fullName, priority, line, refKind));
        }
    }

    private sealed class TargetIndex {
        private readonly Dictionary<string, List<TargetEntry>> _byFull = new(StringComparer.Ordinal), _bySimple = new(StringComparer.Ordinal);
        public static TargetIndex Create(AnalysisResult result, CqrsRequest? extra) {
            var idx = new TargetIndex(); var seen = new HashSet<(string, string)>();
            foreach (var r in result.Requests) idx.AddEntry(seen, KindRequest, r.FullName, r.Name, r.ProjectName);
            if (extra is not null) idx.AddEntry(seen, KindRequest, extra.FullName, extra.Name, extra.ProjectName);
            foreach (var h in result.Handlers) idx.AddEntry(seen, KindHandler, h.FullName, h.Name, h.ProjectName);
            foreach (var v in result.Validators) idx.AddEntry(seen, KindValidator, v.FullName, v.Name, v.ProjectName);
            return idx;
        }
        public void AddEntry(HashSet<(string, string)> seen, string kind, string fullName, string simpleName, string? projectName) {
            if (string.IsNullOrEmpty(fullName) || !seen.Add((kind, fullName))) return;
            var e = new TargetEntry(kind, fullName, simpleName, projectName);
            AddToMap(_byFull, fullName, e); AddToMap(_bySimple, simpleName, e);
        }
        public IReadOnlyList<TargetEntry> ResolveAllKinds(string dottedName, CSharpScanner.ClassDecl cls, IReadOnlySet<string> refs) {
            if (_byFull.Count == 0) return Array.Empty<TargetEntry>();
            var parts = dottedName.Split('.', StringSplitOptions.RemoveEmptyEntries);
            for (var len = parts.Length; len >= 1; len--) {
                var r = ResolveCandidate(len == parts.Length ? dottedName : string.Join('.', parts, 0, len), cls, refs);
                if (r.Count > 0) return r;
            }
            return Array.Empty<TargetEntry>();
        }
        private IReadOnlyList<TargetEntry> ResolveCandidate(string cand, CSharpScanner.ClassDecl cls, IReadOnlySet<string> refs) {
            foreach (var d in cls.Usings)
                if (d.Alias is not null) {
                    var tgt = CSharpScanner.ParseTypeReference(d.Target).Name;
                    var exp = string.Equals(cand, d.Alias, StringComparison.Ordinal) ? tgt : cand.StartsWith(d.Alias + ".", StringComparison.Ordinal) ? tgt + cand[d.Alias.Length..] : null;
                    if (exp is not null && _byFull.TryGetValue(exp, out var ah)) return PickUnambiguousByKind(ah, refs);
                }
            var scopeCands = new List<string>();
            if (cls.ContainingTypes.Count > 0) {
                var prefix = string.IsNullOrEmpty(cls.Namespace) ? string.Join('.', cls.ContainingTypes) : $"{cls.Namespace}.{string.Join('.', cls.ContainingTypes)}";
                for (int c = cls.ContainingTypes.Count, end = prefix.Length; c >= 1 && end > 0; c--) {
                    scopeCands.Add(string.Concat(prefix.AsSpan(0, end), ".", cand));
                    end = prefix.LastIndexOf('.', end - 1);
                }
            }
            for (var nsEnd = cls.Namespace.Length; nsEnd > 0;) {
                scopeCands.Add(string.Concat(cls.Namespace.AsSpan(0, nsEnd), ".", cand));
                var dot = cls.Namespace.LastIndexOf('.', nsEnd - 1); if (dot < 0) break; nsEnd = dot;
            }
            scopeCands.Add(cand);
            foreach (var sc in scopeCands) if (_byFull.TryGetValue(sc, out var hits)) return PickUnambiguousByKind(hits, refs);
            List<TargetEntry> usingHits = new(); HashSet<string> seenNs = new(StringComparer.Ordinal);
            foreach (var d in cls.Usings) {
                if (d.IsStatic && !string.IsNullOrEmpty(d.Target))
                { if (seenNs.Add(d.Target) && _byFull.TryGetValue($"{d.Target}.{cand}", out var sh)) usingHits.AddRange(PickUnambiguousByKind(sh, refs)); continue; }
                foreach (var ns in d.NamespaceCandidates())
                    if (seenNs.Add(ns) && _byFull.TryGetValue($"{ns}.{cand}", out var nh)) usingHits.AddRange(PickUnambiguousByKind(nh, refs));
            }
            if (usingHits.Count > 0) return PickUnambiguousByKind(usingHits, refs);
            return !cand.Contains('.') && _bySimple.TryGetValue(cand, out var sHits) ? PickUnambiguousByKind(sHits, refs) : Array.Empty<TargetEntry>();
        }
        private static IReadOnlyList<TargetEntry> PickUnambiguousByKind(List<TargetEntry> candidates, IReadOnlySet<string> refs) {
            if (candidates.Count == 1) return candidates;
            var results = new List<TargetEntry>();
            foreach (var g in candidates.GroupBy(c => c.Kind, StringComparer.Ordinal)) {
                var df = g.GroupBy(c => c.FullName, StringComparer.Ordinal).Select(x => x.First()).ToList();
                if (df.Count == 1) results.Add(df[0]);
                else if (refs.Count > 0 && df.Where(c => c.ProjectName is not null && refs.Contains(c.ProjectName)).ToList() is { Count: 1 } scoped) results.Add(scoped[0]);
            }
            return results;
        }
        private static void AddToMap(Dictionary<string, List<TargetEntry>> m, string k, TargetEntry e) { if (!m.TryGetValue(k, out var l)) m[k] = l = new(); l.Add(e); }
    }
    private static string? ResolveProjectName(AnalysisResult result, string? projectName) {
        if (string.IsNullOrWhiteSpace(projectName)) return null;
        string trimmed = projectName.Trim(), norm = trimmed.Replace('\\', '/');
        if (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm[2..];
        return result.Projects.FirstOrDefault(p => p.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase) || string.Equals(NormalizeRelativePath(p.FilePath, result.RootPath), norm, StringComparison.OrdinalIgnoreCase))?.Name
            ?? (trimmed.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? null : trimmed);
    }
    private static SystemEntrypointInfo? FindMatchingEntrypointForTarget(AnalysisResult result, string query, string? scopedProject) {
        var cands = result.SystemEntrypoints.Where(e => scopedProject is null || string.Equals(e.ProjectName, scopedProject, StringComparison.OrdinalIgnoreCase)).ToArray();
        return cands.FirstOrDefault(e => string.Equals(e.Name, query, StringComparison.Ordinal) || string.Equals(e.RouteOrTrigger, query, StringComparison.Ordinal) || string.Equals(e.DisplayLabel, query, StringComparison.Ordinal) || string.Equals($"{e.Name} ({e.RouteOrTrigger})", query, StringComparison.Ordinal))
            ?? cands.FirstOrDefault(e => string.Equals(e.Name, query, StringComparison.OrdinalIgnoreCase) || string.Equals(e.RouteOrTrigger, query, StringComparison.OrdinalIgnoreCase) || string.Equals(e.DisplayLabel, query, StringComparison.OrdinalIgnoreCase));
    }
    private static void RegisterEntrypointTokens(TargetIndex idx, HashSet<(string, string)> seen, SystemEntrypointInfo ep, string canonical, string? proj, HashSet<string> routeLits)
    {
        if (!string.IsNullOrWhiteSpace(ep.Name) && !ep.Name.Contains(' ', StringComparison.Ordinal) && ep.Name is not ("MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch"))
        {
            idx.AddEntry(seen, KindEntrypoint, ep.Name, ep.Name, proj);
            var dot = ep.Name.LastIndexOf('.');
            if (dot > 0 && dot < ep.Name.Length - 1) {
                string cp = CSharpScanner.SimpleName(ep.Name[..dot]), mp = ep.Name[(dot + 1)..];
                if (!IsTrivialTargetToken(cp) && cp.Length >= 3) idx.AddEntry(seen, KindEntrypoint, cp, cp, proj);
                if (!IsTrivialTargetToken(mp) && mp.Length >= 4) idx.AddEntry(seen, KindEntrypoint, mp, mp, proj);
            }
        }
        if (ep.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Blazor or SystemEntrypointKind.RazorPage)
        { if (!string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && ep.RouteOrTrigger.StartsWith('/') && ep.RouteOrTrigger.Length > 1) routeLits.Add(ep.RouteOrTrigger); }
        else if (ep.Kind == SystemEntrypointKind.MessageConsumer && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && !ep.RouteOrTrigger.Contains(' ') && !ep.RouteOrTrigger.Contains('/'))
        { var sm = CSharpScanner.SimpleName(ep.RouteOrTrigger); idx.AddEntry(seen, KindEntrypoint, ep.RouteOrTrigger, IsTrivialTargetToken(sm) ? ep.RouteOrTrigger : sm, proj); }
        if (!canonical.Contains(' ') && !canonical.StartsWith('/') && !string.Equals(canonical, ep.Name, StringComparison.Ordinal))
            idx.AddEntry(seen, KindEntrypoint, canonical, canonical, proj);
    }
    private static bool TrySplitMethodTarget(string query, AnalysisResult result, string? scopedProject, out string classPart, out string methodPart) {
        classPart = methodPart = "";
        var dot = query.LastIndexOf('.');
        if (query.Contains(' ') || query.StartsWith('/') || dot <= 0 || dot >= query.Length - 1 || IsKnownTypeInModel(result, query)) return false;
        var left = query[..dot];
        if (left.Contains('.') || (!string.IsNullOrWhiteSpace(scopedProject) && scopedProject.Split(['.', '-', '_'], StringSplitOptions.RemoveEmptyEntries).Any(s => string.Equals(s, left, StringComparison.OrdinalIgnoreCase))))
            return false;
        (classPart, methodPart) = (left, query[(dot + 1)..]); return true;
    }
    private static bool IsKnownTypeInModel(AnalysisResult result, string full)
        => result.ServiceResolutions.Any(sr => string.Equals(sr.Implementation, full, StringComparison.Ordinal) || string.Equals(sr.InterfaceName, full, StringComparison.Ordinal)) ||
           result.ServiceCallEdges.Any(e => string.Equals(e.From, full, StringComparison.Ordinal) || string.Equals(e.To, full, StringComparison.Ordinal)) ||
           result.ResolvedEdges.Any(e => string.Equals(e.From, full, StringComparison.Ordinal) || string.Equals(e.To, full, StringComparison.Ordinal));
    private static Dictionary<string, HashSet<string>> BuildTransitiveProductionRefs(AnalysisResult result, IReadOnlyList<TestProjectInfo> tps) {
        var byName = BuildProjectsByName(result.Projects);
        var map = new Dictionary<string, HashSet<string>>(PathComparer.Ordinal);
        foreach (var tp in tps) {
            var reach = new HashSet<string>(tp.ReferencedProductionProjects, StringComparer.OrdinalIgnoreCase);
            var q = new Queue<string>(reach);
            while (q.TryDequeue(out var cur))
                if (byName.TryGetValue(cur, out var list))
                    foreach (var next in list.SelectMany(p => p.ReferenceNames)) if (reach.Add(next)) q.Enqueue(next);
            if (!string.IsNullOrWhiteSpace(tp.FilePath)) map.TryAdd(tp.FilePath.Replace('\\', '/'), reach);
            map.TryAdd(tp.Name, reach);
        }
        return map;
    }
}
