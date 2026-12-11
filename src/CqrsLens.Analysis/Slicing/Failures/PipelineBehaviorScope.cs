using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// P5.3: which requests a pipeline behavior applies to, as far as its source shows. An attribute the behavior reads from the request
/// (<c>GetCustomAttributes&lt;AuthorizeAttribute&gt;()</c>) limits it to requests declared with that attribute; a
/// <c>where TRequest : X</c> constraint limits it to requests of type X. Design: docs/design/failure-paths-2.md §1.
/// </summary>
internal static partial class PipelineBehaviorScope {
    /// <summary>Constraints every MediatR-style request satisfies, so they do not narrow the behavior.</summary>
    private static readonly HashSet<string> UniversalConstraints = new(StringComparer.Ordinal) {
        "notnull", "class", "struct", "unmanaged", "new()", "default", "IRequest", "IBaseRequest", "IMessage", "IStreamRequest",
    };

    private static readonly HashSet<string> Modifiers = new(StringComparer.Ordinal) {
        "public", "internal", "private", "protected", "sealed", "abstract", "static", "partial", "readonly", "file", "new", "unsafe", "ref",
    };

    [GeneratedRegex(@"\bGetCustomAttributes?\s*<\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<attr>[A-Za-z_]\w*)\s*>" +
                    @"|\bGetCustomAttributes?\s*\(\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<attr>[A-Za-z_]\w*)\s*\)",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex AttributeReadRegex();

    [GeneratedRegex(@"\bwhere\s+(?<param>[A-Za-z_]\w*)\s*:\s*(?<constraints>.*?)(?=\bwhere\b|$)", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ConstraintClauseRegex();

    /// <summary>The attribute (normalised, without the <c>Attribute</c> suffix) the behavior reads from the request, if any.</summary>
    internal static string? GatingAttribute(string code, SourceMask mask, int start, int end) {
        try {
            for (var m = AttributeReadRegex().Match(code, start, Math.Max(0, end - start)); m.Success; m = m.NextMatch())
                if (mask.IsCode(m.Index)) return Normalize(m.Groups["attr"].Value);
        } catch (RegexMatchTimeoutException) { }
        return null;
    }

    /// <summary>The narrowing <c>where</c> constraints (simple names) on the behavior's request type parameter.</summary>
    internal static List<string> RequestConstraints(string code, SourceMask mask, CSharpScanner.ClassDecl decl) {
        var result = new List<string>();
        var parameter = decl.TypeParameters.FirstOrDefault();
        if (parameter is null || decl.BodyOpenIndex <= decl.NameIndex) return result;
        var header = mask.CodeOnly(decl.NameIndex, decl.BodyOpenIndex - decl.NameIndex);
        try {
            foreach (Match m in ConstraintClauseRegex().Matches(header)) {
                if (!string.Equals(m.Groups["param"].Value, parameter, StringComparison.Ordinal)) continue;
                foreach (var raw in CSharpScanner.SplitTopLevel(m.Groups["constraints"].Value)) {
                    var text = raw.Trim().TrimEnd('?');
                    if (text.Length == 0) continue;
                    var (name, _) = CSharpScanner.ParseTypeReference(text);
                    var simple = text.StartsWith("new", StringComparison.Ordinal) ? "new()" : CSharpScanner.SimpleName(name);
                    if (!UniversalConstraints.Contains(simple)) result.Add(simple);
                }
            }
        } catch (RegexMatchTimeoutException) { }
        return result;
    }

    /// <summary>Attributes (normalised) written on the type declaration, read backwards from its keyword.</summary>
    internal static HashSet<string> DeclaredAttributes(string code, SourceMask mask, CSharpScanner.ClassDecl decl) {
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var pos = decl.DeclarationIndex;
        while (pos > 0) {
            var i = pos - 1;
            while (i >= 0 && (char.IsWhiteSpace(code[i]) || !mask.IsCode(i))) i--;
            if (i < 0) break;
            if (code[i] == ']') {
                var open = MatchingOpenBracket(code, mask, i);
                if (open < 0) break;
                foreach (var part in CSharpScanner.SplitTopLevel(mask.CodeOnly(open + 1, i - open - 1))) {
                    var text = part.Trim();
                    var colon = text.IndexOf(':');
                    if (colon >= 0 && colon < (text.IndexOf('(') is var p && p >= 0 ? p : int.MaxValue)) text = text[(colon + 1)..].Trim();
                    var paren = text.IndexOf('(');
                    var name = (paren >= 0 ? text[..paren] : text).Trim();
                    if (name.Length > 0) attributes.Add(Normalize(CSharpScanner.SimpleName(name)));
                }
                pos = open;
                continue;
            }
            var wordEnd = i + 1;
            while (i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] == '_')) i--;
            if (!Modifiers.Contains(code[(i + 1)..wordEnd])) break;
            pos = i + 1;
        }
        return attributes;
    }

    /// <summary>Simple names of the declaration, its scanned base classes and every interface it implements.</summary>
    internal static HashSet<string> TypeNames(CSharpScanner.ClassDecl decl, TypeHierarchy hierarchy) {
        var names = new HashSet<string>(StringComparer.Ordinal) { decl.Name };
        var interfaces = new List<TypeHierarchy.ImplementedInterface>();
        hierarchy.CollectImplementedInterfaces(decl, interfaces);
        foreach (var implemented in interfaces) names.Add(CSharpScanner.SimpleNameFromIdentity(implemented.Identity));
        var current = decl;
        for (var depth = 0; current is not null && depth < 16; depth++) {
            foreach (var raw in current.BaseRawNames) names.Add(raw);
            var baseName = CSharpScanner.SplitTopLevel(current.BaseList).FirstOrDefault();
            if (baseName is null) break;
            var (name, args) = CSharpScanner.ParseTypeReference(baseName);
            current = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
        }
        return names;
    }

    private static string Normalize(string attribute) =>
        attribute.Length > "Attribute".Length && attribute.EndsWith("Attribute", StringComparison.Ordinal) ? attribute[..^"Attribute".Length] : attribute;

    private static int MatchingOpenBracket(string code, SourceMask mask, int close) {
        var depth = 0;
        for (var i = close; i >= 0; i--) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == ']') depth++;
            else if (code[i] == '[' && --depth == 0) return i;
        }
        return -1;
    }
}
