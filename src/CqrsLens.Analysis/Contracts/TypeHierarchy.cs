using System.Runtime.CompilerServices;
using System.Text;

namespace CqrsLens;

/// <summary>Source type index, memoised type-name resolution, generic substitution and transitive interface/shape traversal for text mode.</summary>
internal sealed class TypeHierarchy {
    private const int MaxDepth = 32; private const int MaxSubstitutedLength = 1024;
    private static readonly IReadOnlySet<string> EmptyOpenParameters = new HashSet<string>(StringComparer.Ordinal);
    public static readonly IReadOnlyDictionary<string, string> EmptyBindings = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, CSharpScanner.ClassDecl> _classesByFull = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CSharpScanner.ClassDecl>> _classesBySimple = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CSharpScanner.InterfaceDecl> _interfacesByFull = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CSharpScanner.InterfaceDecl>> _interfacesBySimple = new(StringComparer.Ordinal);
    private readonly HashSet<string> _interfaceSimpleNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _classSimpleNames = new(StringComparer.Ordinal);
    // Concurrent: Roslyn mode binds files in parallel (P7.2) and resolves through this hierarchy.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ResolveKey, (CSharpScanner.InterfaceDecl? Value, IReadOnlyList<string> Ambiguous)> _interfaceCache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ResolveKey, (CSharpScanner.ClassDecl? Value, IReadOnlyList<string> Ambiguous)> _classCache = new();
    private readonly ConditionalWeakTable<object, string[][]> _usingNamespaces = new();
    private readonly ConditionalWeakTable<object, StrongBox<int>> _usingHashes = new();
    private IReadOnlyList<UsingDirective>? _lastUsings;
    private int _lastUsingsHash;
    private IReadOnlyList<string>? _lastContaining;
    private int _lastContainingHash;
    public TypeHierarchy(IEnumerable<CSharpScanner.ClassDecl> classes, IEnumerable<CSharpScanner.InterfaceDecl> interfaces) {
        foreach (var decl in classes) {
            var identity = CSharpScanner.TypeIdentity(decl.FullName, decl.TypeParameters.Count);
            _classesByFull[identity] = _classesByFull.TryGetValue(identity, out var existing) ? MergeClasses(existing, decl) : decl;
            _classSimpleNames.Add(CSharpScanner.SimpleName(decl.Name));
        }
        foreach (var decl in _classesByFull.Values)
            AddBySimple(_classesBySimple, CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(decl.Name), decl.TypeParameters.Count), decl, static d => d.FullName);
        foreach (var decl in interfaces) {
            var identity = CSharpScanner.TypeIdentity(decl.FullName, decl.TypeParameters.Count);
            _interfacesByFull[identity] = _interfacesByFull.TryGetValue(identity, out var existing) ? MergeInterfaces(existing, decl) : decl;
            _interfaceSimpleNames.Add(CSharpScanner.SimpleName(decl.Name));
        }
        foreach (var decl in _interfacesByFull.Values)
            AddBySimple(_interfacesBySimple, CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(decl.Name), decl.TypeParameters.Count), decl, static d => d.FullName);
    }
    public bool HasInterface(string name) => _interfaceSimpleNames.Contains(CSharpScanner.SimpleNameFromIdentity(name));
    /// <summary>True when a class, record or struct with this simple name is declared in source.</summary>
    public bool HasClass(string name) => _classSimpleNames.Contains(CSharpScanner.SimpleNameFromIdentity(name));
    public string? ResolveInterfaceReference(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, out IReadOnlyList<string> ambiguousCandidates) {
        var decl = ResolveInterfaceDecl(name, currentNamespace, usings, containingTypes, arity, out ambiguousCandidates);
        if (decl is not null) return CSharpScanner.TypeIdentity(decl.FullName, decl.TypeParameters.Count);
        return ambiguousCandidates.Count > 0 ? null : CSharpScanner.SimpleName(name);
    }
    /// <summary>The interface declaration a reference resolves to from the given scope, or null (ambiguous candidates in <paramref name="ambiguousCandidates"/>).</summary>
    public CSharpScanner.InterfaceDecl? TryResolveInterface(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, out IReadOnlyList<string> ambiguousCandidates)
        => ResolveInterfaceDecl(name, currentNamespace, usings, containingTypes, arity, out ambiguousCandidates);
    public CSharpScanner.ClassDecl? TryResolveClass(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, out IReadOnlyList<string> ambiguousCandidates)
        => ResolveClassDecl(name, currentNamespace, usings, containingTypes, arity, out ambiguousCandidates);
    public RequestShapeResolution ResolveRequestShape(CSharpScanner.ClassDecl declaration, IReadOnlySet<string> markerRoots) {
        var shape = new RequestShapeResolution();
        VisitRequestClass(declaration, EmptyBindings, markerRoots, new Dictionary<string, bool>(StringComparer.Ordinal), 0, shape, trackDirectBases: true);
        return shape;
    }
    public bool TryResolveShapeTarget(string currentNamespace, string basePart, IReadOnlySet<string> rootNames,
        IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containingTypes, out string target, out IReadOnlyList<string> ambiguousCandidates) {
        var ok = TryResolveShapeTargets(currentNamespace, basePart, rootNames, usings, containingTypes, out var targets, out ambiguousCandidates);
        target = ok && targets.Count > 0 ? targets[0] : "";
        return ok;
    }
    public bool TryResolveShapeTargets(string currentNamespace, string basePart, IReadOnlySet<string> rootNames,
        IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containingTypes,
        out IReadOnlyList<string> targets, out IReadOnlyList<string> ambiguousCandidates) {
        targets = Array.Empty<string>();
        ambiguousCandidates = Array.Empty<string>();
        var (name, args) = CSharpScanner.ParseTypeReference(basePart);
        if (string.IsNullOrWhiteSpace(name)) return false;
        var ambiguities = new List<string>();
        var targetList = new List<string>();
        var seenTargets = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var interfaceDecl = ResolveInterfaceDecl(name, currentNamespace, usings, containingTypes, args.Count, out var ifAmb);
        AddUnique(ambiguities, ifAmb);
        if (interfaceDecl is not null)
            ResolveShapeInType(interfaceDecl.FullName, interfaceDecl.TypeParameters, interfaceDecl.BaseList, interfaceDecl.Namespace, interfaceDecl.Usings, interfaceDecl.ContainingTypes,
                Bind(interfaceDecl.TypeParameters, args), rootNames, visited, 0, ambiguities, targetList, seenTargets, isClass: false);
        var classDecl = ResolveClassDecl(name, currentNamespace, usings, containingTypes, args.Count, out var clsAmb);
        AddUnique(ambiguities, clsAmb);
        if (classDecl is not null)
            ResolveShapeInType(classDecl.FullName, classDecl.TypeParameters, classDecl.BaseList, classDecl.Namespace, classDecl.Usings, classDecl.ContainingTypes,
                Bind(classDecl.TypeParameters, args), rootNames, visited, 0, ambiguities, targetList, seenTargets, isClass: true);
        if (targetList.Count == 0 && ambiguities.Count == 0 && rootNames.Contains(CSharpScanner.SimpleName(name)) && args.Count > 0)
            if (seenTargets.Add(args[0])) targetList.Add(args[0]);
        if (targetList.Count > 0) { targets = targetList; return true; }
        ambiguousCandidates = ambiguities.Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();
        return false;
    }
    public void CollectImplementedInterfaces(CSharpScanner.ClassDecl declaration, List<ImplementedInterface> results) {
        if (string.IsNullOrWhiteSpace(declaration.BaseList)) return;
        var openParameters = declaration.TypeParameters.Count == 0 ? EmptyOpenParameters
            : new HashSet<string>(declaration.TypeParameters, StringComparer.Ordinal);
        VisitImplementedInterfaces(declaration.FullName, declaration.TypeParameters.Count, declaration.BaseList,
            declaration.Namespace, declaration.Usings, declaration.ContainingTypes,
            EmptyBindings, openParameters, new HashSet<string>(StringComparer.Ordinal), 0, results, isClass: true);
    }
    private void ResolveShapeInType(string fullName, IReadOnlyList<string> typeParams, string baseList, string ns,
        IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containingTypes,
        IReadOnlyDictionary<string, string> bindings, IReadOnlySet<string> rootNames,
        HashSet<string> visited, int depth, List<string> ambiguities, List<string> targets, HashSet<string> seenTargets, bool isClass) {
        if (depth > MaxDepth || !visited.Add(VisitKey(fullName, typeParams.Count, bindings))) return;
        foreach (var part in CSharpScanner.SplitTopLevel(baseList)) {
            var (name, rawArgs) = CSharpScanner.ParseTypeReference(part);
            var args = rawArgs.Select(a => Substitute(a, bindings)).ToList();
            if (rootNames.Contains(CSharpScanner.SimpleName(name)) && args.Count > 0 && seenTargets.Add(args[0])) targets.Add(args[0]);
            var baseIf = ResolveInterfaceDecl(name, ns, usings, containingTypes, args.Count, out var ifAmb);
            AddUnique(ambiguities, ifAmb);
            if (baseIf is not null)
                ResolveShapeInType(baseIf.FullName, baseIf.TypeParameters, baseIf.BaseList, baseIf.Namespace, baseIf.Usings, baseIf.ContainingTypes,
                    Bind(baseIf.TypeParameters, args), rootNames, visited, depth + 1, ambiguities, targets, seenTargets, isClass: false);
            if (!isClass) continue;
            var baseCls = ResolveClassDecl(name, ns, usings, containingTypes, args.Count, out var clsAmb);
            AddUnique(ambiguities, clsAmb);
            if (baseCls is not null)
                ResolveShapeInType(baseCls.FullName, baseCls.TypeParameters, baseCls.BaseList, baseCls.Namespace, baseCls.Usings, baseCls.ContainingTypes,
                    Bind(baseCls.TypeParameters, args), rootNames, visited, depth + 1, ambiguities, targets, seenTargets, isClass: true);
        }
    }
    private bool VisitRequestClass(CSharpScanner.ClassDecl decl, IReadOnlyDictionary<string, string> bindings,
        IReadOnlySet<string> markerRoots, Dictionary<string, bool> visited, int depth, RequestShapeResolution shape, bool trackDirectBases = false)
        => VisitRequestBaseList(decl.FullName, decl.TypeParameters.Count, decl.BaseList,
            decl.Namespace, decl.Usings, decl.ContainingTypes, bindings, markerRoots, visited, depth, shape, trackDirectBases);
    private bool VisitRequestBaseList(string fullName, int arity, string baseList, string ns, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, IReadOnlyDictionary<string, string> bindings,
        IReadOnlySet<string> markerRoots, Dictionary<string, bool> visited, int depth, RequestShapeResolution shape, bool trackDirectBases) {
        if (depth > MaxDepth) return false;
        var visitKey = VisitKey(fullName, arity, bindings);
        if (visited.TryGetValue(visitKey, out var cachedReached)) return cachedReached;
        visited[visitKey] = false;
        var anyReached = false;
        foreach (var part in CSharpScanner.SplitTopLevel(baseList)) {
            var (name, rawArgs) = CSharpScanner.ParseTypeReference(part);
            var args = rawArgs.Select(a => Substitute(a, bindings)).ToList();
            if (VisitRequestBase(name, args, ns, usings, containingTypes, markerRoots, visited, depth + 1, shape)) {
                anyReached = true;
                if (trackDirectBases) shape.ReachableDirectBases.Add((CSharpScanner.SimpleName(name), args.Count > 0 ? args[0] : null));
            }
        }
        visited[visitKey] = anyReached;
        return anyReached;
    }
    private bool VisitRequestBase(string name, IReadOnlyList<string> args, string ns, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, IReadOnlySet<string> markerRoots, Dictionary<string, bool> visited, int depth, RequestShapeResolution shape) {
        var simple = CSharpScanner.SimpleName(name);
        var isRoot = simple is "IRequest" or "IAsyncRequest" || markerRoots.Contains(simple);
        var iface = ResolveInterfaceDecl(name, ns, usings, containingTypes, args.Count, out var ifAmb);
        AddUnique(shape.AmbiguousCandidates, ifAmb);
        if (iface is not null) {
            if (isRoot) AddRequestRoot(shape, simple, args);
            return VisitRequestBaseList(iface.FullName, iface.TypeParameters.Count, iface.BaseList,
                       iface.Namespace, iface.Usings, iface.ContainingTypes, Bind(iface.TypeParameters, args),
                       markerRoots, visited, depth + 1, shape, trackDirectBases: false) || isRoot;
        }
        var cls = ResolveClassDecl(name, ns, usings, containingTypes, args.Count, out var clsAmb);
        AddUnique(shape.AmbiguousCandidates, clsAmb);
        if (cls is not null) {
            if (isRoot) AddRequestRoot(shape, simple, args);
            return VisitRequestClass(cls, Bind(cls.TypeParameters, args), markerRoots, visited, depth + 1, shape) || isRoot;
        }
        if (isRoot && ifAmb.Count == 0 && clsAmb.Count == 0) { AddRequestRoot(shape, simple, args); return true; }
        if (!isRoot && ifAmb.Count == 0 && clsAmb.Count == 0 && !shape.UnresolvedBases.Contains(simple, StringComparer.Ordinal))
            shape.UnresolvedBases.Add(simple);
        return false;
    }
    private void VisitImplementedInterfaces(string fullName, int arity, string baseList, string ns, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, IReadOnlyDictionary<string, string> bindings,
        IReadOnlySet<string> openParameters, HashSet<string> visited, int depth, List<ImplementedInterface> results, bool isClass) {
        if (depth > MaxDepth || !visited.Add(VisitKey(fullName, arity, bindings))) return;
        foreach (var part in CSharpScanner.SplitTopLevel(baseList)) {
            var (name, rawArgs) = CSharpScanner.ParseTypeReference(part);
            var args = bindings.Count == 0 ? rawArgs : rawArgs.Select(a => Substitute(a, bindings)).ToList();
            var iface = ResolveInterfaceDecl(name, ns, usings, containingTypes, args.Count, out _);
            if (iface is not null) {
                var ifArity = iface.TypeParameters.Count;
                var isOpen = ifArity > 0 && (args.Count != ifArity || args.Any(a => ContainsOpenParameter(a, openParameters)));
                results.Add(new ImplementedInterface(CSharpScanner.TypeIdentity(iface.FullName, ifArity), ifArity, args, isOpen));
                VisitImplementedInterfaces(iface.FullName, ifArity, iface.BaseList, iface.Namespace, iface.Usings, iface.ContainingTypes,
                    Bind(iface.TypeParameters, args), openParameters, visited, depth + 1, results, isClass: false);
                continue;
            }
            if (!isClass) continue;
            var cls = ResolveClassDecl(name, ns, usings, containingTypes, args.Count, out _);
            if (cls is not null) {
                VisitImplementedInterfaces(cls.FullName, cls.TypeParameters.Count, cls.BaseList, cls.Namespace, cls.Usings, cls.ContainingTypes,
                    Bind(cls.TypeParameters, args), openParameters, visited, depth + 1, results, isClass: true);
            }
        }
    }
    private CSharpScanner.InterfaceDecl? ResolveInterfaceDecl(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, out IReadOnlyList<string> ambiguousCandidates) {
        var key = CreateKey(name, currentNamespace, usings, containingTypes, arity);
        if (_interfaceCache.TryGetValue(key, out var cached)) { ambiguousCandidates = cached.Ambiguous; return cached.Value; }
        var value = ResolveDecl(name, currentNamespace, usings, containingTypes, arity, id => _interfacesByFull.TryGetValue(id, out var d) ? d : null,
            id => _interfacesBySimple.TryGetValue(id, out var l) ? l : Array.Empty<CSharpScanner.InterfaceDecl>(), static d => d.FullName, out var ambiguous);
        _interfaceCache[key] = (value, ambiguous);
        ambiguousCandidates = ambiguous;
        return value;
    }
    private CSharpScanner.ClassDecl? ResolveClassDecl(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, out IReadOnlyList<string> ambiguousCandidates) {
        var key = CreateKey(name, currentNamespace, usings, containingTypes, arity);
        if (_classCache.TryGetValue(key, out var cached)) { ambiguousCandidates = cached.Ambiguous; return cached.Value; }
        var value = ResolveDecl(name, currentNamespace, usings, containingTypes, arity, id => _classesByFull.TryGetValue(id, out var d) ? d : null,
            id => _classesBySimple.TryGetValue(id, out var l) ? l : Array.Empty<CSharpScanner.ClassDecl>(), static d => d.FullName, out var ambiguous);
        _classCache[key] = (value, ambiguous);
        ambiguousCandidates = ambiguous;
        return value;
    }
    private T? ResolveDecl<T>(string name, string currentNamespace, IReadOnlyList<UsingDirective> usings,
        IReadOnlyList<string> containingTypes, int arity, Func<string, T?> findFull, Func<string, IReadOnlyList<T>> findSimple,
        Func<T, string> fullNameOf, out IReadOnlyList<string> ambiguousCandidates) where T : class {
        ambiguousCandidates = Array.Empty<string>();
        var explicitGlobal = name.StartsWith("global::", StringComparison.Ordinal);
        if (explicitGlobal) name = name[8..];
        name = name.Trim();
        if (name.Length == 0) return null;
        var candidates = new List<string>();
        foreach (var d in usings) {
            if (d.Alias is null) continue;
            var target = CSharpScanner.ParseTypeReference(d.Target).Name;
            if (string.Equals(name, d.Alias, StringComparison.Ordinal)) candidates.Add(target);
            else if (name.StartsWith(d.Alias + ".", StringComparison.Ordinal)) candidates.Add(target + name[d.Alias.Length..]);
        }
        if (explicitGlobal) return findFull(CSharpScanner.TypeIdentity(name, arity));
        if (containingTypes.Count > 0) {
            var joinedTypes = string.Join(".", containingTypes);
            var path = currentNamespace.Length == 0 ? joinedTypes : string.Concat(currentNamespace, ".", joinedTypes);
            var end = path.Length;
            for (var count = containingTypes.Count; count >= 1; count--) {
                candidates.Add(string.Concat(path.AsSpan(0, end), ".", name));
                var dot = path.LastIndexOf('.', end - 1);
                if (dot < 0) break;
                end = dot;
            }
        }
        for (var nsEnd = currentNamespace.Length; nsEnd > 0;) {
            candidates.Add(string.Concat(currentNamespace.AsSpan(0, nsEnd), ".", name));
            var dot = currentNamespace.LastIndexOf('.', nsEnd - 1);
            if (dot < 0) break;
            nsEnd = dot;
        }
        candidates.Add(name);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in candidates)
            if (seen.Add(c) && findFull(CSharpScanner.TypeIdentity(c, arity)) is { } hit) return hit;
        var usingMatches = new List<string>();
        // Each directive contributes at most its first hit: C# binds a relative directive to the innermost
        // enclosing namespace that resolves, so outer fallbacks of the same directive are not ambiguities.
        foreach (var directiveNamespaces in GetUsingNamespaces(usings)) {
            foreach (var ns in directiveNamespaces) {
                var candidate = $"{ns}.{name}";
                if (findFull(CSharpScanner.TypeIdentity(candidate, arity)) is null) continue;
                if (!usingMatches.Contains(candidate, StringComparer.Ordinal)) usingMatches.Add(candidate);
                break;
            }
        }
        if (usingMatches.Count == 1) return findFull(CSharpScanner.TypeIdentity(usingMatches[0], arity));
        if (usingMatches.Count > 1) { ambiguousCandidates = usingMatches.OrderBy(c => c, StringComparer.Ordinal).ToList(); return null; }
        var simpleCandidates = findSimple(CSharpScanner.TypeIdentity(CSharpScanner.SimpleName(name), arity));
        if (simpleCandidates.Count == 0) return null;
        if (simpleCandidates.Count == 1) return simpleCandidates[0];
        ambiguousCandidates = simpleCandidates.Select(fullNameOf).Distinct(StringComparer.Ordinal).OrderBy(c => c, StringComparer.Ordinal).ToList();
        return null;
    }
    private string[][] GetUsingNamespaces(IReadOnlyList<UsingDirective> usings) {
        if (_usingNamespaces.TryGetValue(usings, out var cached)) return cached;
        var result = usings.Select(d => d.NamespaceCandidates().ToArray()).Where(c => c.Length > 0).ToArray();
        _usingNamespaces.AddOrUpdate(usings, result);
        return result;
    }
    private ResolveKey CreateKey(string name, string ns, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containingTypes, int arity) {
        if (!ReferenceEquals(_lastUsings, usings)) {
            if (!_usingHashes.TryGetValue(usings, out var cached)) {
                var h = new HashCode();
                foreach (var d in usings) h.Add(d);
                cached = new StrongBox<int>(h.ToHashCode());
                _usingHashes.AddOrUpdate(usings, cached);
            }
            _lastUsings = usings;
            _lastUsingsHash = cached.Value;
        }
        if (!ReferenceEquals(_lastContaining, containingTypes)) {
            var h = new HashCode();
            foreach (var c in containingTypes) h.Add(c, StringComparer.Ordinal);
            _lastContaining = containingTypes;
            _lastContainingHash = h.ToHashCode();
        }
        return new ResolveKey(name, ns, usings, containingTypes, arity, _lastUsingsHash, _lastContainingHash);
    }
    public static IReadOnlyDictionary<string, string> Bind(
        IReadOnlyList<string> parameters, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? outer = null) {
        if (parameters.Count == 0 || parameters.Count != arguments.Count) return EmptyBindings;
        outer ??= EmptyBindings;
        var bindings = new Dictionary<string, string>(parameters.Count, StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count; i++) bindings[parameters[i]] = Substitute(arguments[i], outer);
        return bindings;
    }
    public static string Substitute(string value, IReadOnlyDictionary<string, string> bindings) {
        if (bindings.Count == 0 || value.Length > MaxSubstitutedLength) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length;) {
            var c = value[i];
            if (!char.IsLetter(c) && c != '_') {
                if (sb.Length + 1 > MaxSubstitutedLength) return value;
                sb.Append(c);
                i++;
                continue;
            }
            var start = i++;
            while (i < value.Length && (char.IsLetterOrDigit(value[i]) || value[i] == '_')) i++;
            var token = value[start..i];
            var piece = bindings.TryGetValue(token, out var rep) ? rep : token;
            if (sb.Length + piece.Length > MaxSubstitutedLength) return value;
            sb.Append(piece);
        }
        return sb.ToString();
    }
    private static string VisitKey(string fullName, int arity, IReadOnlyDictionary<string, string> bindings) {
        var id = CSharpScanner.TypeIdentity(fullName, arity);
        return bindings.Count == 0 ? id : id + "|" + string.Join(",", bindings.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
    }
    private static bool ContainsOpenParameter(string argument, IReadOnlySet<string> openParameters) {
        if (openParameters.Count == 0) return false;
        for (var i = 0; i < argument.Length;) {
            var c = argument[i];
            if (!char.IsLetter(c) && c != '_') { i++; continue; }
            var start = i++;
            while (i < argument.Length && (char.IsLetterOrDigit(argument[i]) || argument[i] == '_')) i++;
            if (openParameters.Contains(argument[start..i])) return true;
        }
        return false;
    }
    private static void AddRequestRoot(RequestShapeResolution shape, string root, IReadOnlyList<string> args) {
        if (!shape.Roots.Contains(root, StringComparer.Ordinal)) shape.Roots.Add(root);
        if (shape.ResponseType is null && args.Count > 0) shape.ResponseType = args[0];
    }
    private static void AddUnique(List<string> target, IReadOnlyList<string> candidates) {
        foreach (var c in candidates)
            if (!target.Contains(c, StringComparer.Ordinal)) target.Add(c);
    }
    private static void AddBySimple<T>(Dictionary<string, List<T>> map, string key, T value, Func<T, string> fullNameOf) {
        if (!map.TryGetValue(key, out var list)) { map[key] = [value]; return; }
        var fullName = fullNameOf(value);
        if (!list.Any(e => string.Equals(fullNameOf(e), fullName, StringComparison.Ordinal))) list.Add(value);
    }
    internal static CSharpScanner.ClassDecl MergeClasses(CSharpScanner.ClassDecl a, CSharpScanner.ClassDecl b) {
        var merged = new CSharpScanner.ClassDecl {
            Name = a.Name, Namespace = a.Namespace,
            BaseList = MergeBaseLists(a.BaseList, b.BaseList), BaseTypeNames = MergeUnique(a.BaseTypeNames, b.BaseTypeNames, StringComparer.Ordinal),
            BaseRawNames = MergeUnique(a.BaseRawNames, b.BaseRawNames, StringComparer.Ordinal), TypeParameters = a.TypeParameters,
            Usings = MergeUnique(a.Usings, b.Usings, EqualityComparer<UsingDirective>.Default), IsAbstract = a.IsAbstract || b.IsAbstract,
            IsRecord = a.IsRecord || b.IsRecord, BodySpan = a.BodySpan, BodyOpenIndex = a.BodyOpenIndex, DeclarationIndex = a.DeclarationIndex,
            NameIndex = a.NameIndex, PrimaryConstructorParameters = a.PrimaryConstructorParameters ?? b.PrimaryConstructorParameters,
        };
        merged.ContainingTypes.AddRange(a.ContainingTypes);
        merged.Properties.AddRange(a.Properties);
        foreach (var p in b.Properties) {
            if (!merged.Properties.Any(e => e.SourceIndex == p.SourceIndex && string.Equals(e.Name, p.Name, StringComparison.Ordinal) &&
                                             string.Equals(e.Type, p.Type, StringComparison.Ordinal)))
                merged.Properties.Add(p);
        }
        merged.Attributes.AddRange(a.Attributes);
        foreach (var attribute in b.Attributes) if (!merged.Attributes.Contains(attribute, StringComparer.Ordinal)) merged.Attributes.Add(attribute);
        merged.GetterOnlyProperties.AddRange(a.GetterOnlyProperties);
        foreach (var p in b.GetterOnlyProperties) {
            if (!merged.GetterOnlyProperties.Any(e => e.SourceIndex == p.SourceIndex && string.Equals(e.Name, p.Name, StringComparison.Ordinal) &&
                                                      string.Equals(e.Type, p.Type, StringComparison.Ordinal)))
                merged.GetterOnlyProperties.Add(p);
        }
        return merged;
    }
    private static CSharpScanner.InterfaceDecl MergeInterfaces(CSharpScanner.InterfaceDecl a, CSharpScanner.InterfaceDecl b) {
        var merged = new CSharpScanner.InterfaceDecl {
            Name = a.Name, Namespace = a.Namespace, BaseList = MergeBaseLists(a.BaseList, b.BaseList), TypeParameters = a.TypeParameters,
            Usings = MergeUnique(a.Usings, b.Usings, EqualityComparer<UsingDirective>.Default), BodySpan = a.BodySpan,
        };
        merged.ContainingTypes.AddRange(a.ContainingTypes);
        return merged;
    }
    private static string MergeBaseLists(string first, string second) {
        if (string.IsNullOrWhiteSpace(first)) return second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<string>();
        foreach (var raw in CSharpScanner.SplitTopLevel(first).Concat(CSharpScanner.SplitTopLevel(second))) {
            var trimmed = raw.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed)) parts.Add(trimmed);
        }
        return string.Join(", ", parts);
    }
    private static List<T> MergeUnique<T>(IReadOnlyList<T> first, IReadOnlyList<T> second, IEqualityComparer<T> cmp) {
        var seen = new HashSet<T>(first, cmp);
        var merged = new List<T>(first.Count + second.Count);
        merged.AddRange(first);
        foreach (var item in second) if (seen.Add(item)) merged.Add(item);
        return merged;
    }

    internal sealed record ImplementedInterface(string Identity, int Arity, IReadOnlyList<string> Arguments, bool IsOpenGeneric);

    internal sealed class RequestShapeResolution {
        public List<string> Roots { get; } = new(); public string? ResponseType { get; set; }
        public List<string> AmbiguousCandidates { get; } = new(); public List<string> UnresolvedBases { get; } = new();
        public List<(string Name, string? FirstTypeArg)> ReachableDirectBases { get; } = new();
    }

    private readonly struct ResolveKey : IEquatable<ResolveKey> {
        private readonly string _name, _ns; private readonly IReadOnlyList<UsingDirective> _usings;
        private readonly IReadOnlyList<string> _containing; private readonly int _arity, _usingsHash, _containingHash;
        public ResolveKey(string name, string ns, IReadOnlyList<UsingDirective> usings, IReadOnlyList<string> containing, int arity, int uh, int ch)
            => (_name, _ns, _usings, _containing, _arity, _usingsHash, _containingHash) = (name, ns, usings, containing, arity, uh, ch);
        public bool Equals(ResolveKey other) {
            if (_arity != other._arity || !string.Equals(_name, other._name, StringComparison.Ordinal) ||
                !string.Equals(_ns, other._ns, StringComparison.Ordinal) || _usingsHash != other._usingsHash || _containingHash != other._containingHash)
                return false;
            if (!ReferenceEquals(_usings, other._usings)) {
                if (_usings.Count != other._usings.Count) return false;
                for (var i = 0; i < _usings.Count; i++) if (!_usings[i].Equals(other._usings[i])) return false;
            }
            if (!ReferenceEquals(_containing, other._containing)) {
                if (_containing.Count != other._containing.Count) return false;
                for (var i = 0; i < _containing.Count; i++) if (!string.Equals(_containing[i], other._containing[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }
        public override bool Equals(object? obj) => obj is ResolveKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(_name), StringComparer.Ordinal.GetHashCode(_ns), _arity, _usingsHash, _containingHash);
    }
}
