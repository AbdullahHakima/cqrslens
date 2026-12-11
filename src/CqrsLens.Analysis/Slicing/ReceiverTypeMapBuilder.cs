using System.Text.RegularExpressions;
using static CqrsLens.DeepSliceSyntax;

namespace CqrsLens;

/// <summary>Resolves class/method receiver variable types and constructor dependencies without guessing across ambiguous sibling scopes.</summary>
internal static partial class ReceiverTypeMapBuilder {
    [GeneratedRegex(
        @"(?<![\w@.])(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()=]*?>)?(?:\s*\[\s*\])*\??)\s+(?<name>@?[A-Za-z_]\w*)\s*(?=[;=,)])",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TypedDeclarationRegex();

    [GeneratedRegex(@"\bvar\s+(?<name>@?[A-Za-z_]\w*)\s*=\s*(?<init>[^;]*)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex VarDeclarationRegex();

    [GeneratedRegex(@"^new\s+(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[\(\{<]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingObjectCreationRegex();

    [GeneratedRegex(@"^(?<receiver>@?[A-Za-z_]\w*)\s*[!?]?\s*\.\s*[A-Za-z_]\w*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LeadingMemberCallRegex();

    [GeneratedRegex(@"^T(?:[A-Z]\w*)?$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex TypeParameterNameRegex();

    [GeneratedRegex(@"\b(?:public|internal|protected|private)\s+(?<name>[A-Za-z_]\w*)\s*\(", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ConstructorRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WhitespaceRegex();
    private static readonly HashSet<string> NonTypeWords = new(StringComparer.Ordinal) {
        "return", "await", "throw", "new", "else", "in", "out", "ref", "yield", "case", "goto", "using",
        "is", "as", "not", "and", "or", "when", "var", "typeof", "nameof", "default", "const", "static",
        "readonly", "public", "private", "protected", "internal", "async", "base", "this", "select", "from",
        "where", "let", "orderby", "group", "into", "join", "on", "equals", "by", "class", "record", "struct",
        "interface", "enum", "namespace", "params", "sealed", "virtual", "override", "abstract", "partial",
        "required", "volatile", "unsafe", "fixed", "lock", "checked", "unchecked", "operator", "implicit",
        "explicit", "event", "delegate", "get", "set", "init", "add", "remove", "value", "global",
    };
    internal static Dictionary<string, string> Build(CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes,
        Dictionary<string, string> dbSetsByProperty, HashSet<string> dbContextTypeNames, Dictionary<string, List<string>> repoEntitiesByType) {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        void AddDeclared(string type, string name) {
            type = CompactWhitespace(type);
            name = name.TrimStart('@');
            if (type.Length == 0 || name.Length == 0 || NonTypeWords.Contains(type) || conflicts.Contains(name)) return;
            if (map.TryGetValue(name, out var existing)) {
                if (!string.Equals(existing, type, StringComparison.Ordinal)) { map.Remove(name); conflicts.Add(name); }
                return;
            }
            map[name] = type;
        }
        if (!string.IsNullOrWhiteSpace(decl.PrimaryConstructorParameters)) {
            foreach (var raw in CSharpScanner.SplitTopLevel(decl.PrimaryConstructorParameters)) {
                if (DeepSliceSyntax.ExtractParameterType(raw) is { } pt && DeepSliceSyntax.ExtractParameterName(raw) is { } pn) AddDeclared(pt, pn);
            }
        }
        if (decl.BodySpan.End <= decl.BodySpan.Start) return map;
        var bodyStart = decl.BodySpan.Start;
        var bodyEnd = Math.Min(code.Length, decl.BodySpan.End);
        if (bodyEnd <= bodyStart) return map;
        var bodyText = mask.CodeOnly(bodyStart, bodyEnd - bodyStart);
        foreach (var m in DeepSliceSyntax.SafeMatches(TypedDeclarationRegex(), bodyText)) {
            if (!NonTypeWords.Contains(m.Groups["type"].Value.Trim()) && ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, bodyStart + m.Index), decl))
                AddDeclared(m.Groups["type"].Value, m.Groups["name"].Value);
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(VarDeclarationRegex(), bodyText)) {
            if (!ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, bodyStart + m.Index), decl)) continue;
            var inferred = InferInitializerType(m.Groups["init"].Value, map, dbSetsByProperty, dbContextTypeNames, repoEntitiesByType);
            if (inferred is not null) AddDeclared(inferred, m.Groups["name"].Value);
        }
        return map;
    }
    /// <summary>Class-level declarations per class, in match order with duplicates: file-local, so kept across scans (docs/design/incremental-rescans.md).</summary>
    private static readonly FileMemo<CSharpScanner.ClassDecl, (string Type, string Name)[]> ClassLevelDeclarations = new();

    /// <summary>Constructor parameters (primary and explicit) per class, in emission order: file-local, so kept across scans.</summary>
    private static readonly FileMemo<CSharpScanner.ClassDecl, (string Type, string? Name)[]> ConstructorParameters = new();

    /// <summary>Adds the class's field and property declarations (type, name) to <paramref name="target"/>, skipping pairs already in it.
    /// <paramref name="code"/>, <paramref name="mask"/> and <paramref name="classes"/> must be the class's own file.</summary>
    internal static void CollectClassLevelDeclarations(CSharpScanner.ClassDecl decl, string code, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, List<(string Type, string Name)> target) {
        foreach (var pair in ClassLevelDeclarations.Get(decl, d => {
                     var found = new List<(string Type, string Name)>();
                     FindClassLevelDeclarations(d, code, mask, classes, found);
                     return found.ToArray();
                 }))
            if (!target.Contains(pair)) target.Add(pair);
    }

    private static void FindClassLevelDeclarations(CSharpScanner.ClassDecl decl, string code, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, List<(string Type, string Name)> target) {
        if (decl.BodySpan.End <= decl.BodySpan.Start) return;
        var limit = Math.Min(code.Length, decl.BodySpan.End);
        var bodyOpen = -1;
        for (var i = decl.BodySpan.Start; i < limit; i++) {
            if (mask.IsCode(i) && code[i] == '{') { bodyOpen = i; break; }
        }
        if (bodyOpen < 0 || limit <= bodyOpen + 1) return;
        var scanStart = bodyOpen + 1;
        var bodyText = mask.CodeOnly(scanStart, limit - scanStart);
        int cursor = bodyOpen, braceDepth = 0, parenDepth = 0;
        foreach (var m in DeepSliceSyntax.SafeMatches(TypedDeclarationRegex(), bodyText)) {
            var abs = scanStart + m.Index;
            while (cursor < abs) {
                if (mask.IsCode(cursor)) {
                    switch (code[cursor]) {
                        case '{': braceDepth++; break;
                        case '}' when braceDepth > 0: braceDepth--; break;
                        case '(': parenDepth++; break;
                        case ')' when parenDepth > 0: parenDepth--; break;
                    }
                }
                cursor++;
            }
            if (braceDepth != 1 || parenDepth != 0) continue;
            var rawType = m.Groups["type"].Value.Trim();
            if (NonTypeWords.Contains(rawType) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, abs), decl)) continue;
            var name = m.Groups["name"].Value.TrimStart('@');
            var normalized = CompactWhitespace(rawType);
            if (normalized.Length > 0 && name.Length > 0) target.Add((normalized, name));
        }
    }
    private static string? InferInitializerType(string initializer, Dictionary<string, string> receiverTypes, Dictionary<string, string> dbSetsByProperty,
        HashSet<string> dbContextTypeNames, Dictionary<string, List<string>> repoEntitiesByType) {
        var s = initializer.Trim();
        if (s.StartsWith("await ", StringComparison.Ordinal)) s = s[6..].TrimStart();
        var created = DeepSliceSyntax.SafeMatch(LeadingObjectCreationRegex(), s);
        if (created.Success) return CSharpScanner.UnqualifiedTypeName(created.Groups["type"].Value);
        var set = DeepSliceSyntax.SafeMatch(DbContextSetMethodRegex(), s);
        if (set.Success) {
            if (!IsDbContextReceiver(GetReceiverIdentifier(s, set.Index), receiverTypes, dbContextTypeNames)) return null;
            var setEntity = CSharpScanner.SimpleName(set.Groups["entity"].Value.Trim());
            return DeepSliceSyntax.SafeIsMatch(TypeParameterNameRegex(), setEntity) ? null : setEntity;
        }
        foreach (var m in DeepSliceSyntax.SafeMatches(MemberAccessRegex(), s)) {
            if (dbSetsByProperty.TryGetValue(m.Groups["prop"].Value, out var label) &&
                IsDbContextReceiver(GetReceiverIdentifier(s, m.Index), receiverTypes, dbContextTypeNames))
                return EntityFromLabel(label);
        }
        var call = DeepSliceSyntax.SafeMatch(LeadingMemberCallRegex(), s);
        if (!call.Success) return null;
        var receiver = call.Groups["receiver"].Value.TrimStart('@');
        if (receiverTypes.TryGetValue(receiver, out var receiverType)) return RepositoryEntity(receiverType, repoEntitiesByType);
        return char.IsUpper(receiver[0]) ? receiver : null;
    }
    internal static string? RepositoryEntity(string repositoryType, Dictionary<string, List<string>> repoEntitiesByType) {
        if (DeepSliceSyntax.SafeMatch(GenericRepositoryRegex(), repositoryType) is { Success: true } generic)
            return CSharpScanner.SimpleName(generic.Groups["entity"].Value.Trim());
        var simple = CSharpScanner.UnqualifiedTypeName(repositoryType);
        if (DeepSliceSyntax.SafeMatch(NamedRepositoryRegex(), simple) is { Success: true } named) return named.Groups["entity"].Value;
        return repoEntitiesByType.TryGetValue(simple, out var labels) && labels.Count == 1 ? EntityFromLabel(labels[0]) : null;
    }
    internal static IEnumerable<string> ResolveReceiverTypes(string? receiver, Dictionary<string, string> receiverTypes) {
        if (receiver is not (null or "this" or "base") && receiverTypes.TryGetValue(receiver, out var declared))
            yield return CSharpScanner.UnqualifiedTypeName(declared);
    }
    internal static bool IsDbContextReceiver(string? receiver, Dictionary<string, string> receiverTypes, HashSet<string> dbContextTypeNames) {
        if (receiver is null or "this" or "base") return false;
        if (receiverTypes.TryGetValue(receiver, out var declared)) {
            var simple = CSharpScanner.UnqualifiedTypeName(declared);
            return dbContextTypeNames.Contains(simple) || simple.EndsWith("Context", StringComparison.Ordinal) ||
                   simple.EndsWith("Db", StringComparison.Ordinal);
        }
        var bare = receiver.TrimStart('_').ToLowerInvariant();
        return bare is "db" or "context" || bare.EndsWith("context", StringComparison.Ordinal) || bare.EndsWith("db", StringComparison.Ordinal);
    }
    internal static string? GetReceiverIdentifier(string code, int dotIndex) {
        var i = dotIndex - 1;
        while (i >= 0 && (char.IsWhiteSpace(code[i]) || code[i] is '!' or '?')) i--;
        var end = i + 1;
        while (i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] is '_' or '@')) i--;
        var ident = code[(i + 1)..end].TrimStart('@');
        return ident.Length == 0 || char.IsDigit(ident[0]) ? null : ident;
    }
    internal static bool IsEntityCandidate(string entitySimple, CSharpScanner.ClassDecl decl, Dictionary<string, string> dbSetsByEntity)
        => !string.IsNullOrEmpty(entitySimple) && !decl.TypeParameters.Contains(entitySimple, StringComparer.Ordinal) &&
           (dbSetsByEntity.ContainsKey(entitySimple) || !DeepSliceSyntax.SafeIsMatch(TypeParameterNameRegex(), entitySimple));
    internal static List<string> NonGenericInterfaceNames(CSharpScanner.ClassDecl decl) => CSharpScanner.SplitTopLevel(decl.BaseList)
            .Where(bt => !bt.Contains('<')).Select(CSharpScanner.UnqualifiedTypeName)
            .Where(name => name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1])).ToList();
    internal static string EntityFromLabel(string label) {
        var open = label.IndexOf('(');
        var close = label.LastIndexOf(')');
        return open >= 0 && close > open + 1 ? label[(open + 1)..close].Trim() : label.Trim();
    }
    internal static void Extract(CSharpScanner.ClassDecl decl, string code, SourceMask mask, List<CSharpScanner.ClassDecl> classes, List<string> dependencies)
        => ExtractCore(decl, code, mask, classes, (type, _) => DeepSliceSyntax.AddUnique(dependencies, type));
    internal static void ExtractParameters(CSharpScanner.ClassDecl decl, string code, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, List<(string Type, string Name)> target) => ExtractCore(decl, code, mask, classes, (type, name) => {
            if (!string.IsNullOrEmpty(name) && !target.Contains((type, name))) target.Add((type, name));
        });
    private static void ExtractCore(CSharpScanner.ClassDecl decl, string code, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, Action<string, string?> onParam) {
        foreach (var (type, name) in ConstructorParameters.Get(decl, d => {
                     var found = new List<(string Type, string? Name)>();
                     FindConstructorParameters(d, code, mask, classes, (type, name) => found.Add((type, name)));
                     return found.ToArray();
                 }))
            onParam(type, name);
    }

    private static void FindConstructorParameters(CSharpScanner.ClassDecl decl, string code, SourceMask mask,
        List<CSharpScanner.ClassDecl> classes, Action<string, string?> onParam) {
        if (!string.IsNullOrWhiteSpace(decl.PrimaryConstructorParameters)) {
            foreach (var raw in CSharpScanner.SplitTopLevel(decl.PrimaryConstructorParameters)) {
                if (DeepSliceSyntax.ExtractParameterType(raw) is { Length: > 0 } pt) onParam(pt, DeepSliceSyntax.ExtractParameterName(raw));
            }
        }
        if (decl.BodySpan.End <= decl.BodySpan.Start) return;
        var bodyEnd = Math.Min(code.Length, decl.BodySpan.End);
        var bodyLen = bodyEnd - decl.BodySpan.Start;
        if (bodyLen <= 0 || code.IndexOf(decl.Name, decl.BodySpan.Start, bodyLen, StringComparison.Ordinal) < 0) return;
        foreach (var m in DeepSliceSyntax.SafeMatches(ConstructorRegex(), code, decl.BodySpan.Start)) {
            if (m.Index >= bodyEnd) break;
            if (!string.Equals(m.Groups["name"].Value, decl.Name, StringComparison.Ordinal) ||
                !mask.IsCode(m.Index) || !ReferenceEquals(DeepSliceSyntax.InnermostClass(classes, m.Index), decl))
                continue;
            var openParen = m.Index + m.Length - 1;
            var closeParen = DeepSliceSyntax.FindMatchingParen(code, mask, openParen);
            if (closeParen < 0 || closeParen >= bodyEnd) continue;
            foreach (var raw in CSharpScanner.SplitTopLevel(mask.CodeOnly(openParen + 1, Math.Max(0, closeParen - openParen - 1)))) {
                if (DeepSliceSyntax.ExtractParameterType(raw) is { Length: > 0 } pt) onParam(pt, DeepSliceSyntax.ExtractParameterName(raw));
            }
        }
    }
    private static string CompactWhitespace(string raw) {
        try { return WhitespaceRegex().Replace(raw.Trim(), ""); }
        catch (RegexMatchTimeoutException) { return raw.Trim(); }
    }
}
