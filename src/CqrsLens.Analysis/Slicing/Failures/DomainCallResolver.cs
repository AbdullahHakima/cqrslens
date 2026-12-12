using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// P6.3: which class a member call <c>receiver.Name(...)</c> actually calls, so failure paths follow a domain method only when the
/// receiver's type is that domain class (or derives from it). Design: docs/design/failure-paths-2.md §3.
/// <para>
/// Roslyn mode asks the semantic model for the called method (or, when it does not bind, the receiver's type). Text mode infers the
/// receiver's type from what is declared in scope: locals with a type or <c>new T(...)</c>, parameters, fields, properties,
/// constructor-injected parameters, a type name (static call), and <c>var x = [await] recv.Method(...)</c> through the declared
/// return type of <c>Method</c> on <c>recv</c>'s type (<c>Task&lt;T&gt;</c> unwrapped). Anything else (a chained or computed
/// receiver, an unknown name, a name that resolves to two types, overloads with different return types) yields null: the call is
/// not followed. That is the refuse-to-guess rule; it replaces the old "exactly one domain class declares a method with this name".
/// </para>
/// </summary>
internal sealed partial class DomainCallResolver {
    internal sealed record TypeScope(string Namespace, IReadOnlyList<UsingDirective> Usings, IReadOnlyList<string> ContainingTypes) {
        internal static TypeScope Of(CSharpScanner.ClassDecl decl) => new(decl.Namespace, decl.Usings, decl.ContainingTypes);
        internal static TypeScope Of(CSharpScanner.InterfaceDecl decl) => new(decl.Namespace, decl.Usings, decl.ContainingTypes);
    }

    private sealed record TypeSite(TypeScope Scope, (int Start, int End) Body, SourceFile File, SourceMask Mask, CSharpScanner.ClassDecl? Class,
        IReadOnlyList<CSharpScanner.ClassDecl> FileClasses);

    private const int MaxBaseDepth = 8;
    private static readonly HashSet<string> NotTypes = new(StringComparer.Ordinal) {
        "return", "new", "await", "throw", "yield", "else", "case", "goto", "in", "is", "as", "out", "ref", "var", "using", "when", "and", "or", "not",
    };

    [GeneratedRegex(@"\bvar\s+@?(?<name>[A-Za-z_]\w*)\s*=\s*(?:await\s+)?(?<recv>(?:this\s*\.\s*)?@?[A-Za-z_]\w*)\s*\.\s*(?<method>[A-Za-z_]\w*)\s*(?:<[^<>();]*>)?\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex VarFromCallRegex();

    private readonly TypeHierarchy _hierarchy;
    private readonly Dictionary<string, List<TypeSite>> _classSites = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TypeSite>> _interfaceSites = new(StringComparer.Ordinal);
    private readonly Compilation? _compilation;
    private readonly Dictionary<string, SyntaxTree> _trees = new(PathComparer.Ordinal);
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = new();

    internal DomainCallResolver(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, TypeHierarchy hierarchy,
        Compilation? compilation) {
        _hierarchy = hierarchy;
        _compilation = compilation;
        foreach (var (file, scan, mask) in parsedFiles) {
            foreach (var decl in scan.Classes)
                Add(_classSites, decl.FullName, new TypeSite(TypeScope.Of(decl), decl.BodySpan, file, mask, decl, scan.Classes));
            foreach (var decl in scan.InterfaceDecls)
                Add(_interfaceSites, decl.FullName, new TypeSite(TypeScope.Of(decl), decl.BodySpan, file, mask, null, scan.Classes));
        }
        if (compilation is not null)
            foreach (var tree in compilation.SyntaxTrees) _trees.TryAdd(tree.FilePath, tree);
        static void Add(Dictionary<string, List<TypeSite>> index, string key, TypeSite site) =>
            (index.TryGetValue(key, out var list) ? list : index[key] = new List<TypeSite>()).Add(site);
    }

    /// <summary>
    /// Full names of the receiver's type and its source-declared base classes, nearest first, for the call whose method name starts at
    /// <paramref name="nameIndex"/> after the dot at <paramref name="dotIndex"/>; null when the type cannot be known for certain.
    /// </summary>
    internal IReadOnlyList<string>? ReceiverTypeChain(CSharpScanner.ClassDecl owner, IReadOnlyList<CSharpScanner.ClassDecl> fileClasses, SourceFile file,
        SourceMask mask, int dotIndex, int nameIndex) =>
        _compilation is not null ? SemanticChain(file, nameIndex) : TextChain(owner, fileClasses, file, mask, dotIndex);

    private IReadOnlyList<string>? SemanticChain(SourceFile file, int nameIndex) {
        if (!_trees.TryGetValue(file.Path, out var tree)) return null;
        var text = tree.GetText();
        // The tree is the file plus an injected using preamble (and without a BOM then), so positions shift by a constant.
        var position = nameIndex + (text.Length - file.Code.Length);
        if (position < 0 || position >= text.Length) return null;
        var token = tree.GetRoot().FindToken(position);
        if (token.Parent is not SimpleNameSyntax name || name.Parent is not MemberAccessExpressionSyntax access || access.Name != name) return null;
        if (!_models.TryGetValue(tree, out var model)) _models[tree] = model = _compilation!.GetSemanticModel(tree, ignoreAccessibility: true);
        var info = model.GetSymbolInfo(access);
        var methods = (info.Symbol is IMethodSymbol bound ? [bound] : info.CandidateSymbols.OfType<IMethodSymbol>()).ToList();
        INamedTypeSymbol? type = null;
        if (methods.Count > 0) {
            if (methods.Any(m => m.ReducedFrom is not null || m.MethodKind == MethodKind.ReducedExtension)) return null;
            var containing = methods.Select(m => m.ContainingType?.OriginalDefinition).Distinct(SymbolEqualityComparer.Default).ToList();
            if (containing.Count != 1) return null;
            type = containing[0] as INamedTypeSymbol;
        } else {
            type = model.GetTypeInfo(access.Expression).Type as INamedTypeSymbol ?? model.GetSymbolInfo(access.Expression).Symbol as INamedTypeSymbol;
        }
        if (type is null || type.TypeKind is TypeKind.Error or TypeKind.Interface) return null;
        var chain = new List<string>();
        for (var cur = type.OriginalDefinition; cur is not null && chain.Count < MaxBaseDepth; cur = cur.BaseType?.OriginalDefinition)
            if (cur.TypeKind != TypeKind.Error) chain.Add(RoslynArchitectureScanner.FullName(cur));
        return chain;
    }

    private IReadOnlyList<string>? TextChain(CSharpScanner.ClassDecl owner, IReadOnlyList<CSharpScanner.ClassDecl> fileClasses, SourceFile file,
        SourceMask mask, int dotIndex) {
        var code = file.Code;
        if (CreatedType(code, mask, dotIndex) is { } created) return ClassChain(created, TypeScope.Of(owner));
        var receiver = ReceiverTypeMapBuilder.GetReceiverIdentifier(code, dotIndex);
        var scope = TypeScope.Of(owner);
        var (s0, s1) = SystemMessagingScanner.FindLocalScopeBounds(code, mask, owner, dotIndex);
        var members = SystemEntrypointDiscovery.Context.GetClassMemberMap(owner, code, mask, fileClasses as List<CSharpScanner.ClassDecl> ?? fileClasses.ToList());
        var map = SystemMessagingScanner.BuildScopeVariableMap(code, mask, s0, s1, members);
        var ctx = new ExprContext(owner, code, mask, s0, s1, map, scope, 0);
        string? typeName;
        if (receiver is null) {
            // `M(...).Name(...)`, `(await x.M()).Name(...)`: a computed receiver.
            if (ChainedReceiverType(ctx, dotIndex) is not { } computed) return null;
            (typeName, scope) = computed;
            return ClassChain(typeName, scope);
        }
        var start = ReceiverStart(code, dotIndex);
        // `a.b.Name(...)`: the chain is typed step by step (P7.3); `this.field` is the plain field.
        var before = start - 1;
        while (before >= 0 && char.IsWhiteSpace(code[before])) before--;
        if (before >= 0 && code[before] == '.' && !PrecededByThis(code, before)) {
            if (ChainedReceiverType(ctx, dotIndex) is not { } chained) return null;
            (typeName, scope) = chained;
            return ClassChain(typeName, scope);
        }
        if (receiver == "this") {
            typeName = OwnerTypeName(owner); // `this.CheckRule(...)`: the owner and its base classes (P7.5, modmono)
        } else if (map.TryGetValue(receiver, out var declared) && declared.Length > 0) {
            typeName = declared;
        } else if (VarFromCall(code, mask, s0, s1, receiver, map, scope) is { } inferred) {
            (typeName, scope) = inferred;
        } else if (LocalType(ctx, receiver) is { } local) {
            (typeName, scope) = local; // var x = expr, foreach, patterns, out var; a capitalised name is a static call on a type
        } else {
            return null;
        }
        return ClassChain(typeName, scope);
    }

    [GeneratedRegex(@"\bnew\s+(?<type>[A-Za-z_][\w.]*(?:\s*<[^<>();]*>)?)\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TrailingNewRegex();

    /// <summary>The type of a <c>new T(...).Name(...)</c> receiver, or null when the receiver is not an object creation.</summary>
    private static string? CreatedType(string code, SourceMask mask, int dotIndex) {
        var close = dotIndex - 1;
        while (close >= 0 && char.IsWhiteSpace(code[close])) close--;
        if (close < 0 || code[close] != ')' || !mask.IsCode(close)) return null;
        var depth = 0;
        var open = close;
        for (; open >= 0; open--) {
            if (!mask.IsCode(open)) continue;
            if (code[open] == ')') depth++;
            else if (code[open] == '(' && --depth == 0) break;
        }
        if (open <= 0) return null;
        var from = Math.Max(0, open - 300);
        var match = DeepSliceSyntax.SafeMatch(TrailingNewRegex(), code[from..open]);
        return match.Success && mask.IsCode(from + match.Index) ? Regex.Replace(match.Groups["type"].Value, @"\s+", "") : null;
    }

    private static int ReceiverStart(string code, int dotIndex) {
        var i = dotIndex - 1;
        while (i >= 0 && (char.IsWhiteSpace(code[i]) || code[i] is '!' or '?')) i--;
        while (i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] is '_' or '@')) i--;
        return i + 1;
    }

    private static bool PrecededByThis(string code, int dot) {
        var i = dot - 1;
        while (i >= 0 && char.IsWhiteSpace(code[i])) i--;
        var end = i + 1;
        while (i >= 0 && char.IsLetterOrDigit(code[i])) i--;
        if (code.AsSpan(i + 1, end - i - 1) is not "this") return false;
        while (i >= 0 && char.IsWhiteSpace(code[i])) i--;
        return i < 0 || code[i] != '.';
    }

    /// <summary><c>var name = [await] recv.Method(...)</c> in scope: the declared return type of Method on recv's type, if exactly one.</summary>
    private (string Type, TypeScope Scope)? VarFromCall(string code, SourceMask mask, int s0, int s1, string name, Dictionary<string, string> map,
        TypeScope scope) {
        if (s1 <= s0) return null;
        var slice = mask.CodeOnly(s0, s1 - s0);
        var found = DeepSliceSyntax.SafeMatches(VarFromCallRegex(), slice).Where(m => m.Groups["name"].Value == name).ToList();
        if (found.Count != 1) return null;
        var recv = found[0].Groups["recv"].Value;
        recv = recv[(recv.LastIndexOf('.') + 1)..].Trim().TrimStart('@');
        var recvType = map.TryGetValue(recv, out var t) && t.Length > 0 ? t : char.IsUpper(recv[0]) ? recv : null;
        if (recvType is null) return null;
        var method = found[0].Groups["method"].Value;
        return ElementMethods.Contains(method) && ElementType(recvType) is { } element ? (element, scope) : ReturnType(recvType, scope, method);
    }

    /// <summary>LINQ and collection methods that return one element of the sequence they are called on.</summary>
    private static readonly HashSet<string> ElementMethods = new(StringComparer.Ordinal) {
        "First", "FirstOrDefault", "Single", "SingleOrDefault", "Last", "LastOrDefault", "ElementAt", "ElementAtOrDefault", "Find",
    };
    private static readonly HashSet<string> SequenceTypes = new(StringComparer.Ordinal) {
        "List", "IList", "IReadOnlyList", "ICollection", "IReadOnlyCollection", "IEnumerable", "HashSet", "ISet", "IReadOnlySet", "Collection",
        "ReadOnlyCollection",
    };

    /// <summary>The element type of a BCL sequence type as written (<c>List&lt;OrderItem&gt;</c>, <c>OrderItem[]</c>), or null.</summary>
    private static string? ElementType(string type) {
        var t = Regex.Replace(type, @"\s+", "").TrimEnd('?');
        if (t.EndsWith("[]", StringComparison.Ordinal)) return t[..^2];
        var (name, args) = CSharpScanner.ParseTypeReference(t);
        var simple = name[(name.LastIndexOf('.') + 1)..];
        return args.Count == 1 && SequenceTypes.Contains(simple) ? args[0].Trim() : null;
    }

    private (string Type, TypeScope Scope)? ReturnType(string typeName, TypeScope scope, string method) {
        if (ResolveSite(typeName, scope) is not { } site) return null;
        var pattern = new Regex(
            @"(?<![\w.<>,?\]])(?<type>[A-Za-z_][\w.]*(?:\s*<(?:[^<>;{}]|<(?:[^<>;{}]|<[^<>;{}]*>)*>)*>)?(?:\s*\[\s*\])*\??)\s+" + Regex.Escape(method) +
            @"\s*(?:<[^<>();]*>)?\s*\(", RegexOptions.None, TimeSpan.FromSeconds(2));
        var (start, end) = (site.Body.Start, Math.Min(site.File.Code.Length, site.Body.End));
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in DeepSliceSyntax.SafeMatches(pattern, site.File.Code[start..end])) {
            var index = start + m.Index;
            if (!site.Mask.IsCode(index)) continue;
            if (site.Class is not null && !ReferenceEquals(DeepSliceSyntax.InnermostClass(site.FileClasses as List<CSharpScanner.ClassDecl> ?? site.FileClasses.ToList(), index), site.Class)) continue;
            var type = m.Groups["type"].Value.Trim();
            if (NotTypes.Contains(type)) continue;
            types.Add(UnwrapTask(System.Text.RegularExpressions.Regex.Replace(type, @"\s+", "")));
        }
        return types.Count == 1 ? (types.First(), site.Scope) : null;
    }

    private static string UnwrapTask(string type) {
        foreach (var wrapper in new[] { "System.Threading.Tasks.ValueTask<", "System.Threading.Tasks.Task<", "ValueTask<", "Task<" })
            if (type.StartsWith(wrapper, StringComparison.Ordinal) && type.EndsWith('>')) return type[wrapper.Length..^1];
        return type;
    }

    /// <summary>The class a type name resolves to from <paramref name="scope"/>, with its source-declared base classes; null if not exactly one class.</summary>
    private List<string>? ClassChain(string typeName, TypeScope scope) {
        var chain = new List<string>();
        var (name, arity) = Parse(typeName);
        var current = ResolveClass(name, scope, arity);
        if (current is null) return null;
        while (current is not null && chain.Count < MaxBaseDepth && !chain.Contains(current.FullName)) {
            chain.Add(current.FullName);
            var first = CSharpScanner.SplitTopLevel(current.BaseList).FirstOrDefault();
            if (first is null) break;
            var (baseName, baseArity) = Parse(first);
            current = _hierarchy.TryResolveClass(baseName, current.Namespace, current.Usings, current.ContainingTypes, baseArity, out _);
        }
        return chain;
    }

    /// <summary>
    /// The one class a name means from <paramref name="scope"/>. When the scanner's lookup finds two, C#'s own rule still decides when
    /// only one comes through a using directive written inside the namespace declaration: those are searched before the file's
    /// top-level and global usings. Otherwise null.
    /// </summary>
    private CSharpScanner.ClassDecl? ResolveClass(string name, TypeScope scope, int arity) {
        var cls = _hierarchy.TryResolveClass(name, scope.Namespace, scope.Usings, scope.ContainingTypes, arity, out var ambiguous);
        if (cls is not null && ambiguous.Count < 2) return cls;
        if (ambiguous.Count < 2) return null;
        var inner = scope.Usings.Where(u => !string.IsNullOrEmpty(u.ContainerNamespace)).ToList();
        if (inner.Count == 0 || inner.Count == scope.Usings.Count) return null;
        var narrowed = _hierarchy.TryResolveClass(name, scope.Namespace, inner, scope.ContainingTypes, arity, out var innerAmbiguous);
        return narrowed is not null && innerAmbiguous.Count < 2 ? narrowed : null;
    }

    private TypeSite? ResolveSite(string typeName, TypeScope scope) {
        var (name, arity) = Parse(typeName);
        string? fullName = null;
        if (ResolveClass(name, scope, arity) is { } cls) fullName = cls.FullName;
        var sites = fullName is not null && _classSites.TryGetValue(fullName, out var cs) ? cs : null;
        if (sites is null &&
            _hierarchy.TryResolveInterface(name, scope.Namespace, scope.Usings, scope.ContainingTypes, arity, out var ifAmbiguous) is { } iface && ifAmbiguous.Count < 2)
            sites = _interfaceSites.TryGetValue(iface.FullName, out var isites) ? isites : null;
        return sites is { Count: 1 } ? sites[0] : null;
    }

    private static (string Name, int Arity) Parse(string typeName) {
        var trimmed = typeName.Trim().TrimEnd('?');
        var (name, args) = CSharpScanner.ParseTypeReference(trimmed);
        return (name, args.Count);
    }
}
