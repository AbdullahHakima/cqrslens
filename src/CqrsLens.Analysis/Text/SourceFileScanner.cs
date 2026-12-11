using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Text-only scanner that turns one C# file into a self-contained <see cref="CSharpScanner.FileScan"/>.
/// It detects declarations, base lists and property shapes without compiling or resolving symbols;
/// later stages merge and interpret the fragments.
/// </summary>
internal static partial class SourceFileScanner {
    // Matches: class|record|struct Name<...> (primary-ctor) [: base list] { or ;
    // The primary-constructor parameter list may not run past a ") :" sequence:
    // that colon opens the base list (DbContext(options) is the first base entry
    // of a primary-constructor class, not part of its parameter list).
    [GeneratedRegex(@"\b(?<kind>class|record(?:\s+class|\s+struct)?|struct)\s+(?<name>@?\w+)(?:<(?<typeparams>[^>]*)>)?\s*(?:\((?<params>(?:(?!\)\s*:)[^{};])*)\))?\s*(?:(?!where\b)\s*:\s*(?<base>[^{;]+?))?\s*(?:\s*where\s+\w+\s*:[^{;]+)?[{;]",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DeclarationRegex();
    // Best-effort property match. The accessor block keeps this from matching
    // methods and fields; attributes/modifiers are kept for EF annotations.
    // The leading (?<![A-Za-z0-9_]) is a performance guard, not a semantic one:
    // the <type> group starts with [A-Za-z_]\w*, so without it the engine restarts
    // this whole pattern at every offset of a long \w run.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?<attrs>(?:\[[^\[\]]*\]\s*)*)(?<mods>(?:(?:public|private|protected|internal|static|virtual|override|sealed|required|new|readonly|abstract|unsafe|partial|extern)\s+)*)(?!\b(?:class|record|struct|interface|enum|namespace|return)\b)(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()=]*>)?(?:\s*\[\s*\])*\??)\s+(?<name>[A-Za-z_]\w*)\s*(?<rest>\{\s*(?:(?:public|private|protected|internal)\s+)?(?:get|set|init)\b)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PropertyRegex();
    // Getter-only property heads: `Type Name => ...` or `Type Name { get ...` with no top-level set/init. EF Core maps these as
    // collection navigations by convention and as any member once Fluent configuration names it, so only the EF model reads them.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])(?<attrs>(?:\[[^\[\]]*\]\s*)*)(?<mods>(?:(?:public|private|protected|internal|static|virtual|override|sealed|required|new|readonly|abstract|unsafe|partial|extern)\s+)*)(?!\b(?:class|record|struct|interface|enum|namespace|return|case|is|as|out|in|ref|await|yield|throw|new|var|operator|implicit|explicit|event|delegate)\b)(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()=]*>)?(?:\s*\[\s*\])*\??)\s+(?<name>[A-Za-z_]\w*)\s*(?<rest>=>|\{\s*get\b)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex GetterOnlyPropertyRegex();
    // Matches: interface Name<...> [: base list] { or ;
    [GeneratedRegex(@"\binterface\s+(@?\w+)(?:<([^>]*)>)?\s*(?:(?!where\b)\s*:\s*([^{;]+?))?\s*(?:\s*where\s+\w+\s*:[^{;]+)?[{;]", RegexOptions.Singleline,
        matchTimeoutMilliseconds: 2000)]
    private static partial Regex InterfaceDeclarationRegex();

    [GeneratedRegex(@"\b(?:set|init)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex SetterOrInitRegex();

    [GeneratedRegex(@"\b(?:static|const)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex StaticOrConstRegex();

    [GeneratedRegex(@"\bpublic\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex PublicModifierRegex();

    [GeneratedRegex(@"\[[^\[\]]*\]", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex AttributeBracketRegex();

    [GeneratedRegex(@"^(?:(?:params|in|ref|out|this)\s+)+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ParameterPrefixModifiersRegex();

    [GeneratedRegex(@"^(?<type>.+?)\s+(?<name>@?[A-Za-z_]\w*)$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PrimaryParamTypeAndNameRegex();

    [GeneratedRegex(@"\s*([.<>\[\],?])\s*", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex TypeSpacingRegex();

    [GeneratedRegex(
        @"(?m)^[ \t]*(?<global>global[ \t]+)?using[ \t]+(?<static>static[ \t]+)?(?:(?<alias>[A-Za-z_]\w*)[ \t]*=[ \t]*)?(?<target>(?:global::)?[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*(?:[ \t]*<[^;{}]*>)?)[ \t]*;",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex UsingRegex();

    [GeneratedRegex(@"\bDbSet\s*<\s*([^<>]*(?:<[^<>]*>[^<>]*)*)\s*>\s+(\w+)", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DbSetRegex();

    /// <summary>Extracts the first namespace declared in a source file ("" when none).</summary>
    internal static string ExtractNamespace(string code) => NamespaceMap.Build(code).FirstNamespace;

    /// <summary>Scans one file's text into a fragment (pure; safe to run in parallel).</summary>
    internal static CSharpScanner.FileScan ScanText(string code) => ScanText(code, SourceMask.Build(code));
    internal static CSharpScanner.FileScan ScanText(string code, SourceMask mask) {
        var namespaces = NamespaceMap.Build(code, mask);
        var scan = new CSharpScanner.FileScan { Namespace = namespaces.FirstNamespace };
        scan.Usings.AddRange(ExtractUsings(code, mask, namespaces));
        // 1:1 character offsets with `code`, with comments and string literals replaced by spaces.
        var maskedCode = mask.CodeOnly(0, code.Length);
        if (maskedCode.Contains("interface", StringComparison.Ordinal)) {
            try {
                foreach (Match m in InterfaceDeclarationRegex().Matches(maskedCode)) {
                    if (!mask.IsCode(m.Index)) continue;
                    var name = m.Groups[1].Value.TrimStart('@');
                    var baseList = m.Groups[3].Value;
                    var openBrace = maskedCode[m.Index + m.Length - 1] == '{' ? m.Index + m.Length - 1 : -1;
                    scan.InterfaceDecls.Add(new CSharpScanner.InterfaceDecl {
                        Name = name, Namespace = namespaces.NamespaceAt(m.Index),
                        BaseList = baseList, TypeParameters = CSharpSyntax.ParseTypeParameters(m.Groups[2].Value),
                        Usings = scan.Usings, BodySpan = ComputeTypeSpan(code, mask, m.Index, openBrace),
                    });
                    if (!scan.Interfaces.ContainsKey(name)) scan.Interfaces[name] = new List<string>();
                    scan.Interfaces[name].AddRange(CSharpSyntax.ExtractBaseTypeNames(baseList));
                }
            } catch (RegexMatchTimeoutException) { }
        }
        if (maskedCode.Contains("class", StringComparison.Ordinal) || maskedCode.Contains("record", StringComparison.Ordinal) ||
            maskedCode.Contains("struct", StringComparison.Ordinal)) {
            try {
                foreach (Match m in DeclarationRegex().Matches(maskedCode)) {
                    if (!mask.IsCode(m.Index)) continue;
                    var typeName = m.Groups["name"].Value.TrimStart('@');
                    var baseList = m.Groups["base"].Value;
                    var openBrace = maskedCode[m.Index + m.Length - 1] == '{' ? m.Index + m.Length - 1 : -1;
                    var span = ComputeTypeSpan(code, mask, m.Index, openBrace);
                    var baseTypeNames = CSharpSyntax.ExtractBaseTypeNames(baseList);
                    var baseRawNames = baseTypeNames.Select(CSharpSyntax.SimpleName).ToList();
                    var isRecord = m.Groups["kind"].Value.StartsWith("record", StringComparison.Ordinal);
                    var classDecl = new CSharpScanner.ClassDecl {
                        Name = typeName, Namespace = namespaces.NamespaceAt(m.Index), BaseList = baseList, BaseTypeNames = baseTypeNames,
                        BaseRawNames = baseRawNames, TypeParameters = CSharpSyntax.ParseTypeParameters(m.Groups["typeparams"].Value),
                        Usings = scan.Usings, IsAbstract = CSharpSyntax.IsAbstractDeclaration(code, m.Index, mask), IsRecord = isRecord, BodySpan = span,
                        BodyOpenIndex = openBrace, DeclarationIndex = m.Index,
                        NameIndex = m.Groups["name"].Index, PrimaryConstructorParameters = m.Groups["params"].Success ? m.Groups["params"].Value : null,
                    };
                    AddLeadingAttributes(code, maskedCode, m.Index, classDecl.Attributes);
                    scan.Classes.Add(classDecl);
                }
            } catch (RegexMatchTimeoutException) { }
        }
        PopulateContainingTypes(scan);
        PopulateProperties(scan, code, maskedCode, mask);
        return scan;
    }
    private static void PopulateContainingTypes(CSharpScanner.FileScan scan) {
        var total = scan.Classes.Count + scan.InterfaceDecls.Count;
        if (total <= 1) return;
        var containers = new List<(string Name, (int Start, int End) BodySpan, List<string> ContainingTypes)>(total);
        foreach (var c in scan.Classes) containers.Add((c.Name, c.BodySpan, c.ContainingTypes));
        foreach (var i in scan.InterfaceDecls) containers.Add((i.Name, i.BodySpan, i.ContainingTypes));
        containers.Sort((a, b) => a.BodySpan.Start.CompareTo(b.BodySpan.Start));
        var stack = new Stack<(string Name, (int Start, int End) BodySpan, List<string> ContainingTypes)>();
        foreach (var container in containers) {
            while (stack.Count > 0 && container.BodySpan.Start >= stack.Peek().BodySpan.End) stack.Pop();
            if (stack.Count > 0) {
                var parent = stack.Peek();
                container.ContainingTypes.AddRange(parent.ContainingTypes);
                container.ContainingTypes.Add(parent.Name);
            }
            if (container.BodySpan.End > container.BodySpan.Start) stack.Push(container);
        }
    }
    private static void PopulateProperties(CSharpScanner.FileScan scan, string code, string maskedCode, SourceMask mask) {
        if (scan.Classes.Count == 0) return;
        if (maskedCode.Contains("set", StringComparison.Ordinal) || maskedCode.Contains("init", StringComparison.Ordinal)) {
            try {
                foreach (Match m in PropertyRegex().Matches(maskedCode)) {
                    if (!mask.IsCode(m.Index)) continue;
                    var owner = InnermostClass(scan.Classes, m.Index);
                    if (owner is null || owner.BodyOpenIndex < 0 || m.Index <= owner.BodyOpenIndex || m.Index >= owner.BodySpan.End) continue;
                    var modifiers = m.Groups["mods"].Value;
                    var name = m.Groups["name"].Value;
                    if (name == "this") continue;
                    var rawType = m.Groups["type"].Value.Trim();
                    // The accessor block may hold accessor bodies (`get { return _id; } protected set { _id = value; }`); only
                    // its top-level accessor keywords decide whether the property is settable.
                    var accessors = TopLevelAccessorText(maskedCode, m.Groups["rest"].Index);
                    if (accessors is null || !SetterOrInitRegex().IsMatch(accessors)) continue;
                    if (StaticOrConstRegex().IsMatch(modifiers)) continue;
                    var property = new CSharpScanner.PropertyDecl {
                        Name = name, Type = NormalizeTypeSpacing(rawType), IsNullable = EfAnnotations.IsNullable(rawType), HasSetter = true,
                        IsPublic = PublicModifierRegex().IsMatch(modifiers), IsStatic = false, SourceIndex = m.Index,
                    };
                    var attrsGroup = m.Groups["attrs"];
                    if (attrsGroup.Length > 0) {
                        foreach (Match attribute in AttributeBracketRegex().Matches(attrsGroup.Value)) {
                            // Slice from the original `code` so string arguments in e.g.
                            // `[ForeignKey("CustomerId")]` are preserved intact.
                            var rawAttr = code.Substring(attrsGroup.Index + attribute.Index, attribute.Length);
                            AddSplitAttributes(rawAttr, property.Attributes);
                        }
                    }
                    owner.Properties.Add(property);
                }
            } catch (RegexMatchTimeoutException) { }
        }
        foreach (var decl in scan.Classes) { if (decl.IsRecord) AddPrimaryConstructorProperties(decl); }
        PopulateGetterOnlyProperties(scan, code, maskedCode, mask);
    }
    private static void PopulateGetterOnlyProperties(CSharpScanner.FileScan scan, string code, string maskedCode, SourceMask mask) {
        if (!maskedCode.Contains("=>", StringComparison.Ordinal) && !maskedCode.Contains("get", StringComparison.Ordinal)) return;
        try {
            foreach (Match m in GetterOnlyPropertyRegex().Matches(maskedCode)) {
                if (!mask.IsCode(m.Index)) continue;
                var owner = InnermostClass(scan.Classes, m.Index);
                if (owner is null || owner.BodyOpenIndex < 0 || m.Index <= owner.BodyOpenIndex || m.Index >= owner.BodySpan.End) continue;
                var name = m.Groups["name"].Value;
                if (name is "this" or "get" or "set" or "init" || StaticOrConstRegex().IsMatch(m.Groups["mods"].Value)) continue;
                if (!StartsMemberDeclaration(maskedCode, m.Index) || !IsDirectMember(maskedCode, owner.BodyOpenIndex, m.Index)) continue;
                var rest = m.Groups["rest"];
                if (rest.Value != "=>") {
                    var accessors = TopLevelAccessorText(maskedCode, rest.Index);
                    if (accessors is null || SetterOrInitRegex().IsMatch(accessors)) continue;
                }
                var rawType = m.Groups["type"].Value.Trim();
                var property = new CSharpScanner.PropertyDecl {
                    Name = name, Type = NormalizeTypeSpacing(rawType), IsNullable = EfAnnotations.IsNullable(rawType), HasSetter = false,
                    IsPublic = PublicModifierRegex().IsMatch(m.Groups["mods"].Value), IsStatic = false, SourceIndex = m.Index,
                };
                var attrsGroup = m.Groups["attrs"];
                if (attrsGroup.Length > 0) {
                    foreach (Match attribute in AttributeBracketRegex().Matches(attrsGroup.Value))
                        AddSplitAttributes(code.Substring(attrsGroup.Index + attribute.Index, attribute.Length), property.Attributes);
                }
                owner.GetterOnlyProperties.Add(property);
            }
        } catch (RegexMatchTimeoutException) { }
    }

    /// <summary>The written type of the instance field <paramref name="member"/> declared directly in <paramref name="owner"/>'s body in this file, or <see langword="null"/>.</summary>
    internal static string? FindFieldType(string code, SourceMask mask, CSharpScanner.ClassDecl owner, string member) {
        if (owner.BodyOpenIndex < 0 || owner.BodySpan.End <= owner.BodyOpenIndex || !BareMemberNameRegex().IsMatch(member)) return null;
        var end = Math.Min(owner.BodySpan.End, code.Length);
        var body = mask.CodeOnly(0, end);
        try {
            var regex = new Regex(@"(?<![A-Za-z0-9_.])(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<[^;{}()=]*>)?(?:\s*\[\s*\])*\??)\s+" +
                                  Regex.Escape(member) + @"\s*[;=]", RegexOptions.None, TimeSpan.FromSeconds(2));
            for (var match = regex.Match(body, owner.BodyOpenIndex + 1); match.Success; match = match.NextMatch()) {
                if (!mask.IsCode(match.Index) || !IsDirectMember(body, owner.BodyOpenIndex, match.Index)) continue;
                var type = match.Groups["type"].Value;
                if (type is "return" or "var" or "new" or "await" or "const" or "static") continue;
                return NormalizeTypeSpacing(type);
            }
        } catch (RegexMatchTimeoutException) { }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z_]\w*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex BareMemberNameRegex();

    /// <summary>True when the text before <paramref name="index"/> ends a previous member or opens the body (so the match is not inside an expression).</summary>
    private static bool StartsMemberDeclaration(string maskedCode, int index) {
        var i = index - 1;
        while (i >= 0 && char.IsWhiteSpace(maskedCode[i])) i--;
        return i < 0 || maskedCode[i] is ';' or '{' or '}' or ']';
    }

    /// <summary>True when <paramref name="index"/> sits directly in the type body that opens at <paramref name="bodyOpen"/> (not in a nested block or parenthesis).</summary>
    private static bool IsDirectMember(string maskedCode, int bodyOpen, int index) {
        var braces = 0;
        var parens = 0;
        for (var i = bodyOpen + 1; i < index; i++) {
            switch (maskedCode[i]) {
                case '{': braces++; break;
                case '}': braces--; break;
                case '(': parens++; break;
                case ')': parens--; break;
            }
        }
        return braces == 0 && parens == 0;
    }
    private static readonly HashSet<string> TypeModifiers = new(StringComparer.Ordinal) {
        "public", "internal", "private", "protected", "sealed", "abstract", "static", "partial", "file", "readonly", "unsafe", "new", "ref",
    };

    /// <summary>Adds the attributes written before the type declaration at <paramref name="declarationIndex"/> (across modifiers), in source order.</summary>
    internal static void AddLeadingAttributes(string code, string maskedCode, int declarationIndex, List<string> target) {
        var found = new List<string>();
        var i = declarationIndex - 1;
        while (i >= 0) {
            while (i >= 0 && char.IsWhiteSpace(maskedCode[i])) i--;
            if (i < 0) break;
            if (maskedCode[i] == ']') {
                var depth = 0;
                var open = -1;
                for (var j = i; j >= 0; j--) {
                    if (maskedCode[j] == ']') depth++;
                    else if (maskedCode[j] == '[' && --depth == 0) { open = j; break; }
                }
                if (open < 0) break;
                var attribute = code.Substring(open, i - open + 1);
                var inner = attribute[1..].TrimStart();
                if (inner.StartsWith("assembly:", StringComparison.Ordinal) || inner.StartsWith("module:", StringComparison.Ordinal)) break;
                found.Add(attribute);
                i = open - 1;
                continue;
            }
            if (!char.IsLetter(maskedCode[i])) break;
            var end = i;
            while (i >= 0 && (char.IsLetterOrDigit(maskedCode[i]) || maskedCode[i] == '_')) i--;
            if (!TypeModifiers.Contains(maskedCode[(i + 1)..(end + 1)])) break;
        }
        for (var k = found.Count - 1; k >= 0; k--) AddSplitAttributes(found[k], target);
    }

    /// <summary>The text of the accessor block opening at <paramref name="open"/> with nested accessor bodies removed, or <see langword="null"/> when the block does not close.</summary>
    internal static string? TopLevelAccessorText(string maskedCode, int open) {
        if (open < 0 || open >= maskedCode.Length || maskedCode[open] != '{') return null;
        var depth = 0;
        var top = new System.Text.StringBuilder();
        for (var i = open; i < maskedCode.Length; i++) {
            var c = maskedCode[i];
            if (c == '{') { depth++; continue; }
            if (c == '}') { depth--; if (depth == 0) return top.ToString(); continue; }
            if (depth == 1) top.Append(c);
        }
        return null;
    }
    private static void AddSplitAttributes(string rawBracketedAttr, List<string> target) {
        if (rawBracketedAttr.Length < 2 || rawBracketedAttr[0] != '[' || rawBracketedAttr[^1] != ']') { target.Add(rawBracketedAttr); return; }
        var inner = rawBracketedAttr[1..^1];
        if (!inner.Contains(',', StringComparison.Ordinal)) { target.Add(rawBracketedAttr); return; }
        var parts = CSharpSyntax.SplitTopLevel(inner);
        if (parts.Count <= 1) { target.Add(rawBracketedAttr); return; }
        foreach (var part in parts) {
            var trimmed = part.Trim();
            if (trimmed.Length > 0)
                target.Add($"[{trimmed}]");
        }
    }
    private static CSharpScanner.ClassDecl? InnermostClass(IReadOnlyList<CSharpScanner.ClassDecl> classes, int index) {
        CSharpScanner.ClassDecl? owner = null;
        foreach (var candidate in classes) {
            if (index < candidate.BodySpan.Start || index >= candidate.BodySpan.End) continue;
            if (owner is null || candidate.BodySpan.Start > owner.BodySpan.Start) owner = candidate;
        }
        return owner;
    }
    private static void AddPrimaryConstructorProperties(CSharpScanner.ClassDecl decl) {
        if (string.IsNullOrWhiteSpace(decl.PrimaryConstructorParameters)) return;
        foreach (var rawParameter in CSharpSyntax.SplitTopLevel(decl.PrimaryConstructorParameters)) {
            var parameter = rawParameter.Trim();
            if (parameter.Length == 0) continue;
            var attributes = new List<string>();
            while (parameter.StartsWith('[')) {
                var close = FindMatchingBracket(parameter);
                if (close < 0) break;
                AddSplitAttributes(parameter[..(close + 1)], attributes);
                parameter = parameter[(close + 1)..].TrimStart();
            }
            // Default values are not part of the mapped property shape.
            var equals = TopLevelIndexOf(parameter, '=');
            if (equals >= 0) parameter = parameter[..equals].TrimEnd();
            try {
                parameter = ParameterPrefixModifiersRegex().Replace(parameter, "").Trim();
                var match = PrimaryParamTypeAndNameRegex().Match(parameter);
                if (!match.Success) continue;
                var name = match.Groups["name"].Value.TrimStart('@');
                if (decl.Properties.Any(p => p.Name == name)) continue;
                var property = new CSharpScanner.PropertyDecl {
                    Name = name, Type = NormalizeTypeSpacing(match.Groups["type"].Value.Trim()),
                    IsNullable = EfAnnotations.IsNullable(match.Groups["type"].Value), HasSetter = true, IsPublic = true, IsStatic = false,
                    IsPrimaryConstructorParameter = true, SourceIndex = decl.DeclarationIndex,
                };
                property.Attributes.AddRange(attributes);
                decl.Properties.Add(property);
            } catch (RegexMatchTimeoutException) { }
        }
    }
    private static int FindMatchingBracket(string text) {
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (inString) {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c == '[') depth++;
            else if (c == ']') {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
    private static int TopLevelIndexOf(string value, char target) {
        var angle = 0;
        var paren = 0;
        for (var i = 0; i < value.Length; i++) {
            switch (value[i]) {
                case '<': angle++; break;
                case '>': if (angle > 0) angle--; break;
                case '(': paren++; break;
                case ')': if (paren > 0) paren--; break;
                case var c when c == target && angle == 0 && paren == 0: return i;
            }
        }
        return -1;
    }
    private static string NormalizeTypeSpacing(string type) => TypeSpacingRegex().Replace(type, "$1").Trim();

    /// <summary>Finds the span covered by a type declaration: from its start to the matching close brace of its body. Falls back to just the declaration when no body exists.</summary>
    private static (int Start, int End) ComputeTypeSpan(string code, SourceMask mask, int declStart, int openBrace) {
        if (openBrace < 0) return (declStart, declStart);
        var close = mask.FindMatchingBrace(openBrace);
        return (declStart, close < 0 ? code.Length : close + 1);
    }
    private static List<UsingDirective> ExtractUsings(string code, SourceMask mask, NamespaceMap namespaces) {
        var result = new List<UsingDirective>();
        foreach (Match match in UsingRegex().Matches(code)) {
            if (!mask.IsCode(match.Index)) continue;
            var target = match.Groups["target"].Value.Trim();
            if (target.StartsWith("global::", StringComparison.Ordinal)) target = target[8..];
            result.Add(new UsingDirective(target, match.Groups["alias"].Success ? match.Groups["alias"].Value : null, IsStatic: match.Groups["static"].Success,
                IsGlobal: match.Groups["global"].Success, ContainerNamespace: namespaces.NamespaceAt(match.Index)));
        }
        return result;
    }
    internal static string StripGlobalUsingKeywords(string code) {
        if (!code.Contains("global", StringComparison.Ordinal)) return code;
        var mask = SourceMask.Build(code);
        char[]? chars = null;
        foreach (Match match in UsingRegex().Matches(code)) {
            if (!mask.IsCode(match.Index)) continue;
            var globalGroup = match.Groups["global"];
            if (!globalGroup.Success) continue;
            chars ??= code.ToCharArray();
            Array.Fill(chars, ' ', globalGroup.Index, globalGroup.Length);
        }
        return chars is null ? code : new string(chars);
    }
    internal static void AddImportedNamespaces(IEnumerable<UsingDirective> usings, List<string> target) {
        foreach (var directive in usings) {
            foreach (var ns in directive.NamespaceCandidates()) { if (!target.Contains(ns, StringComparer.Ordinal)) target.Add(ns); }
        }
    }
    internal static void ApplyShapes(CSharpScanner.FileScan scan, string code, string? projectName,
        AnalysisResult result, string? filePath = null, SourceMask? mask = null, ScanIdentityIndex? identities = null) {
        var contextClasses = new List<(CSharpScanner.ClassDecl Decl, DbContextInfo Info)>();
        identities ??= new ScanIdentityIndex(result);
        foreach (var decl in scan.Classes) {
            SourceLocation? location = null;
            SourceLocation? Loc() => location ??= SourceLocation.Create(filePath, result.RootPath, code, decl.NameIndex);
            bool IsConcreteTarget(string? target) => !decl.IsAbstract && target is not null && !decl.TypeParameters.Contains(target, StringComparer.Ordinal);
            if (!decl.IsAbstract && (decl.BaseRawNames.Contains("IRequest") || decl.BaseRawNames.Contains("IAsyncRequest"))) {
                var response = CSharpSyntax.ExtractGenericArguments(decl.BaseList, "IRequest")?.FirstOrDefault()
                               ?? CSharpSyntax.ExtractGenericArguments(decl.BaseList, "IAsyncRequest")?.FirstOrDefault();
                if (decl.TypeParameters.Count > 0) {
                    result.NonConcreteRequestNames.Add(decl.Name);
                } else if (identities.TryAddRequest(decl, projectName)) {
                    var request = new CqrsRequest {
                        Name = decl.Name, Namespace = decl.Namespace, ResponseType = response, ProjectName = projectName, Location = Loc(),
                    };
                    request.ContainingTypes.AddRange(decl.ContainingTypes);
                    result.Requests.Add(request);
                }
            }
            if (!decl.IsAbstract && (decl.BaseRawNames.Contains("INotification") ||
                 decl.BaseRawNames.Contains("IAsyncNotification") || decl.BaseRawNames.Contains("IDomainEvent")) &&
                identities.TryAddNotification(decl, projectName)) {
                var viaMarker = decl.BaseRawNames.Contains("INotification") || decl.BaseRawNames.Contains("IAsyncNotification") ? null : "IDomainEvent";
                var notification = new CqrsNotification {
                    Name = decl.Name, Namespace = decl.Namespace, ProjectName = projectName, ViaMarker = viaMarker, Location = Loc(),
                };
                notification.ContainingTypes.AddRange(decl.ContainingTypes);
                result.Notifications.Add(notification);
            }
            foreach (var requestType in CollectFirstGenericArgs(decl.BaseList, decl.BaseRawNames,
                         "IRequestHandler", "IAsyncRequestHandler", "RequestHandler", "AsyncRequestHandler")) {
                var unqual = CSharpSyntax.UnqualifiedTypeName(requestType);
                if (!IsConcreteTarget(unqual) || !identities.TryAddHandler(decl, projectName, unqual)) continue;
                var handler = new HandlerInfo {
                    Name = decl.Name, Namespace = decl.Namespace,
                    RequestName = unqual, RequestNamespace = CSharpSyntax.NamespaceOfType(requestType) is { Length: > 0 } ns ? ns : null,
                    ProjectName = projectName, Location = Loc(),
                };
                handler.ContainingTypes.AddRange(decl.ContainingTypes);
                AddImportedNamespaces(decl.Usings, handler.ImportedNamespaces);
                result.Handlers.Add(handler);
            }
            foreach (var notificationType in CollectFirstGenericArgs(decl.BaseList, decl.BaseRawNames,
                         "INotificationHandler", "IAsyncNotificationHandler", "IDomainEventHandler")) {
                var unqual = CSharpSyntax.UnqualifiedTypeName(notificationType);
                if (!IsConcreteTarget(unqual) || !identities.TryAddNotificationHandler(decl, projectName, unqual)) continue;
                var notificationHandler = new NotificationHandlerInfo {
                    Name = decl.Name, Namespace = decl.Namespace,
                    NotificationName = unqual, NotificationNamespace = CSharpSyntax.NamespaceOfType(notificationType) is { Length: > 0 } ns ? ns : null,
                    ProjectName = projectName, Location = Loc(),
                };
                notificationHandler.ContainingTypes.AddRange(decl.ContainingTypes);
                AddImportedNamespaces(decl.Usings, notificationHandler.ImportedNamespaces);
                result.NotificationHandlers.Add(notificationHandler);
            }
            foreach (var validatorTarget in CollectFirstGenericArgs(decl.BaseList, decl.BaseRawNames, "AbstractValidator", "IValidator")) {
                var unqual = CSharpSyntax.UnqualifiedTypeName(validatorTarget);
                if (!IsConcreteTarget(unqual) || !identities.TryAddValidator(decl, projectName, unqual)) continue;
                var validator = new ValidatorInfo {
                    Name = decl.Name, Namespace = decl.Namespace,
                    TargetType = unqual, TargetNamespace = CSharpSyntax.NamespaceOfType(validatorTarget) is { Length: > 0 } ns ? ns : null,
                    ProjectName = projectName, Location = Loc(),
                };
                validator.ContainingTypes.AddRange(decl.ContainingTypes);
                AddImportedNamespaces(decl.Usings, validator.ImportedNamespaces);
                result.Validators.Add(validator);
            }
            if (!decl.IsAbstract && decl.BaseRawNames.Contains("IPipelineBehavior") && identities.TryAddBehavior(decl, projectName)) {
                result.Behaviors.Add(new BehaviorInfo {
                    Name = decl.Name, ProjectName = projectName, Location = Loc(),
                });
            }
            if (!decl.IsAbstract && CSharpSyntax.IsDbContextBase(decl.BaseList) && identities.TryAddDbContext(decl, projectName)) {
                var ctx = new DbContextInfo { Name = decl.Name, Namespace = decl.Namespace, ProjectName = projectName, Location = Loc(), };
                ctx.ContainingTypes.AddRange(decl.ContainingTypes);
                contextClasses.Add((decl, ctx));
                result.DbContexts.Add(ctx);
            }
        }
        if (contextClasses.Count > 0) PopulateDbSets(code, mask, contextClasses);
    }
    private static IEnumerable<string> CollectFirstGenericArgs(string baseList, List<string> baseRawNames, params string[] roots) {
        var found = new List<string>();
        foreach (var root in roots) {
            if (!baseRawNames.Contains(root)) continue;
            foreach (var args in CSharpSyntax.ExtractAllGenericArguments(baseList, root))
                if (args.Count >= 1) found.Add(args[0]);
        }
        return found.Distinct(StringComparer.Ordinal);
    }
    internal static void PopulateDbSets(string code, SourceMask? mask, IReadOnlyList<(CSharpScanner.ClassDecl Decl, DbContextInfo Info)> contextClasses) {
        if (contextClasses.Count == 0) return;
        mask ??= SourceMask.Build(code);
        try {
            foreach (Match m in DbSetRegex().Matches(code)) {
                if (!mask.IsCode(m.Index)) continue;
                var owner = contextClasses.Where(c => m.Index >= c.Decl.BodySpan.Start && m.Index < c.Decl.BodySpan.End)
                    .OrderByDescending(c => c.Decl.BodySpan.Start).FirstOrDefault();
                if (owner.Info is null) continue;
                var set = new DbSetInfo(m.Groups[1].Value.Trim(), m.Groups[2].Value);
                if (!owner.Info.DbSets.Contains(set)) owner.Info.DbSets.Add(set);
            }
        } catch (RegexMatchTimeoutException) { }
    }

    internal sealed class NamespaceMap {
        // A file-scoped namespace starts a line or follows a using directive / assembly attribute on the same line
        // (`using MediatR; namespace App;`), as minified or generated files write it.
        private static readonly Regex FileScopedRegex = new(
            @"(?:^|(?<=[;\]]))[ \t]*namespace\s+(@?\w+(?:\.@?\w+)*)\s*;", RegexOptions.Multiline | RegexOptions.Compiled, TimeSpan.FromSeconds(2));
        private static readonly Regex BlockRegex = new(@"\bnamespace\s+(@?\w+(?:\.@?\w+)*)\s*\{", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
        private readonly string _fileScoped; private readonly int _fileScopedIndex;
        private readonly List<(string Name, int Start, int End)> _blocks;
        private NamespaceMap(string fileScoped, int fileScopedIndex, List<(string Name, int Start, int End)> blocks) {
            _fileScoped = fileScoped;
            _fileScopedIndex = fileScopedIndex;
            _blocks = blocks;
        }
        public string FirstNamespace => _fileScoped.Length > 0 ? _fileScoped : _blocks.Count > 0 ? _blocks[0].Name : "";
        public static NamespaceMap Build(string code) => Build(code, SourceMask.Build(code));
        public static NamespaceMap Build(string code, SourceMask mask) {
            var fileScoped = "";
            var fileScopedIndex = -1;
            var blocks = new List<(string Name, int Start, int End)>();
            if (code.Contains("namespace", StringComparison.Ordinal)) {
                try {
                    foreach (Match m in FileScopedRegex.Matches(code)) {
                        if (!mask.IsCode(m.Index)) continue;
                        fileScoped = m.Groups[1].Value.Replace("@", "", StringComparison.Ordinal);
                        fileScopedIndex = m.Index;
                        break;
                    }
                    foreach (Match m in BlockRegex.Matches(code)) {
                        if (!mask.IsCode(m.Index)) continue;
                        var openBrace = m.Index + m.Length - 1;
                        var closeBrace = mask.FindMatchingBrace(openBrace);
                        blocks.Add((m.Groups[1].Value.Replace("@", "", StringComparison.Ordinal), m.Index, closeBrace < 0 ? code.Length : closeBrace + 1));
                    }
                } catch (RegexMatchTimeoutException) { }
            }
            return new NamespaceMap(fileScoped, fileScopedIndex, blocks);
        }
        public string NamespaceAt(int sourceIndex) {
            if (_blocks.Count == 0) return _fileScoped.Length > 0 && sourceIndex > _fileScopedIndex ? _fileScoped : "";
            var parts = new List<string>();
            if (_fileScoped.Length > 0 && sourceIndex > _fileScopedIndex) parts.Add(_fileScoped);
            parts.AddRange(_blocks.Where(b => sourceIndex >= b.Start && sourceIndex < b.End).OrderBy(b => b.Start).Select(b => b.Name));
            return string.Join(".", parts);
        }
    }

    internal sealed class ScanIdentityIndex {
        private readonly HashSet<string> _requests; private readonly HashSet<string> _notifications;
        private readonly HashSet<string> _handlers; private readonly HashSet<string> _notificationHandlers;
        private readonly HashSet<string> _validators; private readonly HashSet<string> _behaviors = new(StringComparer.Ordinal);
        private readonly HashSet<string> _preexistingBehaviors; private readonly HashSet<string> _dbContexts;
        public ScanIdentityIndex(AnalysisResult result) {
            _requests = new HashSet<string>(result.Requests.Select(r => TypeKey(r.Namespace, r.ContainingTypes, r.Name, r.ProjectName)),
                StringComparer.Ordinal);
            _notifications = new HashSet<string>(result.Notifications.Select(n => TypeKey(n.Namespace, n.ContainingTypes, n.Name, n.ProjectName)),
                StringComparer.Ordinal);
            _handlers = new HashSet<string>(
                result.Handlers.Select(h => TypeKey(h.Namespace, h.ContainingTypes, h.Name, h.ProjectName) + "\u001f" + h.RequestName), StringComparer.Ordinal);
            _notificationHandlers = new HashSet<string>(
                result.NotificationHandlers.Select(h => TypeKey(h.Namespace, h.ContainingTypes, h.Name, h.ProjectName) + "\u001f" + h.NotificationName),
                StringComparer.Ordinal);
            _validators = new HashSet<string>(
                result.Validators.Select(v => TypeKey(v.Namespace, v.ContainingTypes, v.Name, v.ProjectName) + "\u001f" + v.TargetType),
                StringComparer.Ordinal);
            _preexistingBehaviors = new HashSet<string>(result.Behaviors.Select(b => $"{b.ProjectName ?? ""}\u001f{b.Name}"), StringComparer.Ordinal);
            _dbContexts = new HashSet<string>(result.DbContexts.Select(c => TypeKey(c.Namespace, c.ContainingTypes, c.Name, c.ProjectName)),
                StringComparer.Ordinal);
        }
        public bool TryAddRequest(CSharpScanner.ClassDecl decl, string? projectName)
            => _requests.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName));
        public bool TryAddNotification(CSharpScanner.ClassDecl decl, string? projectName)
            => _notifications.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName));
        public bool TryAddHandler(CSharpScanner.ClassDecl decl, string? projectName, string requestName)
            => _handlers.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName) + "\u001f" + requestName);
        public bool TryAddNotificationHandler(CSharpScanner.ClassDecl decl, string? projectName, string notificationName)
            => _notificationHandlers.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName) + "\u001f" + notificationName);
        public bool TryAddValidator(CSharpScanner.ClassDecl decl, string? projectName, string targetType)
            => _validators.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName) + "\u001f" + targetType);
        public bool TryAddBehavior(CSharpScanner.ClassDecl decl, string? projectName)
            => !_preexistingBehaviors.Contains($"{projectName ?? ""}\u001f{decl.Name}") &&
               _behaviors.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName));
        public bool ContainsDbContext(CSharpScanner.ClassDecl decl, string? projectName)
            => _dbContexts.Contains(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName));
        public bool TryAddDbContext(CSharpScanner.ClassDecl decl, string? projectName)
            => _dbContexts.Add(TypeKey(decl.Namespace, decl.ContainingTypes, decl.Name, projectName));
        private static string TypeKey(string ns, IReadOnlyList<string> containingTypes, string name, string? projectName)
            => $"{projectName ?? ""}\u001f{ns}\u001f{string.Join(".", containingTypes)}\u001f{name}";
    }
}
