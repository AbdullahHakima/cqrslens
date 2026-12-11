using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Text-mode type inference for receiver expressions that are not a single known name (P7.3, docs/design/failure-paths-2.md §3.1):
/// member-access chains (<c>order.Customer.Rename()</c>, <c>repo.Get(id).Ship()</c>, <c>(await repo.GetAsync(id)).Ship()</c>), LINQ
/// sequence operators and <c>Select(x =&gt; x.Member)</c> projections, calls to the owner's own methods, and locals declared by
/// <c>var x = expr</c>, <c>foreach</c>, patterns (<c>is T x</c>, <c>case T x</c>) and <c>out var</c>. Every step must know its type
/// for certain (one declaration, one type); anything else returns null, so the call is not followed.
/// </summary>
internal sealed partial class DomainCallResolver {
    private sealed record ExprContext(CSharpScanner.ClassDecl Owner, string Code, SourceMask Mask, int S0, int S1, Dictionary<string, string> Map,
        TypeScope Scope, int Depth);

    private const int MaxInferenceDepth = 6;

    private static readonly HashSet<string> SequencePreserving = new(StringComparer.Ordinal) {
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "ToList", "ToArray", "AsEnumerable", "AsQueryable", "Skip",
        "Take", "Distinct", "Reverse", "SkipWhile", "TakeWhile",
    };

    [GeneratedRegex(@"^(?<p>@?[A-Za-z_]\w*)\s*=>\s*\k<p>\s*\.\s*(?<m>[A-Za-z_]\w*)$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MemberProjectionRegex();

    [GeneratedRegex(@"^(?<name>@?[A-Za-z_]\w*)\s*(?<gen><.*>)?\s*(?:\((?<args>.*)\))?$", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SegmentRegex();

    private const string TypePattern = @"(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*(?:\s*<(?:[^<>;{}()]|<(?:[^<>;{}()]|<[^<>;{}()]*>)*>)*>)?(?:\s*\[\s*\])*\??)";

    /// <summary>The receiver type of the call whose dot is at <paramref name="dotIndex"/>, for a chained or computed receiver.</summary>
    private (string Type, TypeScope Scope)? ChainedReceiverType(ExprContext ctx, int dotIndex) {
        var start = ExpressionStart(ctx.Code, ctx.Mask, dotIndex);
        if (start < 0 || start >= dotIndex) return null;
        return EvaluateExpression(ctx, ctx.Code[start..dotIndex].Trim());
    }

    /// <summary>Walks back from a member-access dot over the receiver expression: names, dots, balanced (), [] and generic arguments.</summary>
    private static int ExpressionStart(string code, SourceMask mask, int dotIndex) {
        var i = dotIndex - 1;
        var start = -1;
        while (true) {
            while (i >= 0 && (char.IsWhiteSpace(code[i]) || code[i] is '!' or '?')) i--;
            if (i < 0) break;
            if (code[i] is ')' or ']') {
                var open = MatchBackward(code, mask, i);
                if (open < 0) return -1;
                i = open - 1;
                start = open;
                var j = i;
                while (j >= 0 && char.IsWhiteSpace(code[j])) j--;
                if (j >= 0 && code[j] == '>') {
                    var lt = MatchBackward(code, mask, j);
                    if (lt < 0) return -1;
                    j = lt - 1;
                    while (j >= 0 && char.IsWhiteSpace(code[j])) j--;
                }
                if (j >= 0 && (char.IsLetterOrDigit(code[j]) || code[j] == '_')) i = j; else break;
            }
            if (i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] is '_' or '@')) {
                while (i >= 0 && (char.IsLetterOrDigit(code[i]) || code[i] is '_' or '@')) i--;
                start = i + 1;
                var k = i;
                while (k >= 0 && char.IsWhiteSpace(code[k])) k--;
                if (k >= 2 && code.AsSpan(k - 2, 3) is "new" && (k < 3 || !(char.IsLetterOrDigit(code[k - 3]) || code[k - 3] == '_'))) return k - 2;
            } else if (start < 0) {
                return -1;
            }
            var d = i;
            while (d >= 0 && char.IsWhiteSpace(code[d])) d--;
            if (d >= 0 && code[d] == '.' && mask.IsCode(d)) { i = d - 1; continue; }
            if (d >= 1 && code[d] == '?' && code[d - 1] == '.') { i = d - 2; continue; }
            break;
        }
        return start;
    }

    private static int MatchBackward(string code, SourceMask mask, int close) {
        var (closeCh, openCh) = code[close] switch { ')' => (')', '('), ']' => (']', '['), _ => ('>', '<') };
        var depth = 0;
        for (var i = close; i >= 0; i--) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == closeCh) depth++;
            else if (code[i] == openCh && --depth == 0) return i;
            else if (code[i] is ';' or '{' or '}') return -1;
        }
        return -1;
    }

    /// <summary>Splits <c>a.B(x.y).C</c> at top-level dots (<c>?.</c> counts as a dot; a <c>new T(...)</c> head stays whole).</summary>
    private static List<string>? Segments(string expr) {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;
        var head = Regex.Match(expr, @"^new\s+[\w.@]+\s*(?:<[^()]*>)?\s*\(");
        var i = 0;
        if (head.Success) {
            var close = MatchForward(expr, head.Length - 1);
            if (close < 0) return null;
            i = close + 1;
        }
        var angle = 0;
        for (; i < expr.Length; i++) {
            var c = expr[i];
            if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == '<' && depth == 0) angle++; // generic arguments of a call; inside parentheses `<`/`>` may be operators or `=>`
            else if (c == '>' && depth == 0) angle--;
            else if (c == '.' && depth == 0 && angle == 0) {
                parts.Add(expr[from..i].Trim().TrimEnd('?', '!').Trim());
                from = i + 1;
            }
            if (depth < 0 || angle < 0) return null;
        }
        parts.Add(expr[from..].Trim().TrimEnd('?', '!').Trim());
        return parts.Any(p => p.Length == 0) ? null : parts;
    }

    private static int MatchForward(string text, int open) {
        var depth = 0;
        for (var i = open; i < text.Length; i++) {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    private (string Type, TypeScope Scope)? EvaluateExpression(ExprContext ctx, string expr) {
        if (ctx.Depth > MaxInferenceDepth) return null;
        expr = expr.Trim();
        if (expr.StartsWith("await ", StringComparison.Ordinal)) expr = expr[6..].Trim();
        if (Segments(expr) is not { } segments) return null;
        (string Type, TypeScope Scope)? current = Head(ctx, segments[0]);
        for (var i = 1; i < segments.Count && current is not null; i++) current = Step(ctx, current.Value, segments[i]);
        return current;
    }

    private (string Type, TypeScope Scope)? Head(ExprContext ctx, string segment) {
        if (segment.StartsWith('(') && segment.EndsWith(')')) return EvaluateExpression(ctx with { Depth = ctx.Depth + 1 }, segment[1..^1]);
        if (segment.StartsWith("new ", StringComparison.Ordinal)) {
            var m = Regex.Match(segment, @"^new\s+(?<type>[\w.@]+\s*(?:<[^()]*>)?)\s*\(");
            return m.Success ? (Regex.Replace(m.Groups["type"].Value, @"\s+", ""), ctx.Scope) : null;
        }
        var parsed = DeepSliceSyntax.SafeMatch(SegmentRegex(), segment);
        if (!parsed.Success) return null;
        var name = parsed.Groups["name"].Value.TrimStart('@');
        if (parsed.Groups["args"].Success) return ReturnTypeInChain(OwnerTypeName(ctx.Owner), ctx.Scope, name); // the owner's own method
        if (name == "this") return (OwnerTypeName(ctx.Owner), ctx.Scope);
        if (name == "base") return null;
        return LocalType(ctx, name);
    }

    private (string Type, TypeScope Scope)? Step(ExprContext ctx, (string Type, TypeScope Scope) current, string segment) {
        var parsed = DeepSliceSyntax.SafeMatch(SegmentRegex(), segment);
        if (!parsed.Success) return null;
        var name = parsed.Groups["name"].Value.TrimStart('@');
        if (!parsed.Groups["args"].Success) return MemberTypeInChain(current.Type, current.Scope, name);
        if (name == "ConfigureAwait") return current;
        if (ElementType(current.Type) is { } element) {
            if (ElementMethods.Contains(name)) return (element, current.Scope);
            if (SequencePreserving.Contains(name)) return ($"List<{element}>", current.Scope);
            if (name == "Select") {
                var projection = DeepSliceSyntax.SafeMatch(MemberProjectionRegex(), parsed.Groups["args"].Value.Trim());
                if (!projection.Success) return null;
                // The projected type is written in the scope of the type that declares the member.
                return MemberTypeInChain(element, current.Scope, projection.Groups["m"].Value) is { } projected
                    ? ($"List<{projected.Type}>", projected.Scope) : null;
            }
            return null;
        }
        return ReturnTypeInChain(current.Type, current.Scope, name);
    }

    private static string OwnerTypeName(CSharpScanner.ClassDecl owner) =>
        owner.TypeParameters.Count == 0 ? owner.Name : $"{owner.Name}<{string.Join(",", owner.TypeParameters)}>";

    /// <summary>A local or member's type: the scope map, then <c>var x = expr</c>, <c>foreach</c>, patterns and <c>out var</c>; a capitalised unknown name is a type (static access).</summary>
    private (string Type, TypeScope Scope)? LocalType(ExprContext ctx, string name) {
        if (ctx.Map.TryGetValue(name, out var declared) && declared.Length > 0) return (declared, ctx.Scope);
        if (ctx.S1 <= ctx.S0) return null;
        var slice = ctx.Mask.CodeOnly(ctx.S0, ctx.S1 - ctx.S0);
        var escaped = Regex.Escape(name);
        var candidates = new List<(string Type, TypeScope Scope)?>();
        foreach (Match m in Regex.Matches(slice, @"\bvar\s+@?" + escaped + @"\s*=(?!=)\s*(?<init>[^;]*);", RegexOptions.None, TimeSpan.FromSeconds(2)))
            candidates.Add(EvaluateExpression(ctx with { Depth = ctx.Depth + 1 }, m.Groups["init"].Value));
        foreach (Match m in Regex.Matches(slice, @"\b(?:is|case)\s+" + TypePattern + @"\s+@?" + escaped + @"\b(?!\s*[(.])", RegexOptions.None, TimeSpan.FromSeconds(2)))
            candidates.Add((Regex.Replace(m.Groups["type"].Value, @"\s+", ""), ctx.Scope));
        foreach (Match m in Regex.Matches(slice, @"\bforeach\s*\(\s*(?:await\s+)?" + TypePattern + @"\s+@?" + escaped + @"\s+in\s+", RegexOptions.None, TimeSpan.FromSeconds(2))) {
            var type = Regex.Replace(m.Groups["type"].Value, @"\s+", "");
            if (type != "var") { candidates.Add((type, ctx.Scope)); continue; }
            var open = slice.LastIndexOf('(', m.Index + m.Length);
            var close = open < 0 ? -1 : MatchForward(slice, open);
            var source = close < 0 ? null : slice[(m.Index + m.Length)..close];
            var sourceType = source is null ? null : EvaluateExpression(ctx with { Depth = ctx.Depth + 1 }, source);
            candidates.Add(sourceType is { } st && ElementType(st.Type) is { } element ? (element, st.Scope) : null);
        }
        foreach (Match m in Regex.Matches(slice, @"\bout\s+var\s+@?" + escaped + @"\b", RegexOptions.None, TimeSpan.FromSeconds(2)))
            candidates.Add(OutVarType(ctx, slice, m.Index));
        if (candidates.Count == 0) return char.IsUpper(name[0]) ? (name, ctx.Scope) : null;
        if (candidates.Any(c => c is null)) return null;
        var distinct = candidates.Select(c => c!.Value).Distinct().ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }

    /// <summary>The type of <c>out var x</c>: the declared type of that out parameter of the one method the call can mean.</summary>
    private (string Type, TypeScope Scope)? OutVarType(ExprContext ctx, string slice, int outIndex) {
        var depth = 0;
        var commas = 0;
        var open = -1;
        for (var i = outIndex - 1; i >= 0; i--) {
            var c = slice[i];
            if (c is ')' or ']' or '>') depth++;
            else if (c is '(' or '[' or '<') { if (depth == 0) { open = c == '(' ? i : -1; break; } depth--; }
            else if (c == ',' && depth == 0) commas++;
            else if (c is ';' or '{' or '}') break;
        }
        if (open < 0) return null;
        var calleeEnd = open;
        var start = ExpressionStart(slice, SourceMask.Build(slice), calleeEnd);
        if (start < 0) return null;
        var callee = slice[start..calleeEnd].Trim();
        var dot = callee.LastIndexOf('.');
        var method = callee[(dot + 1)..].Trim();
        (string Type, TypeScope Scope)? target = dot < 0 ? (OwnerTypeName(ctx.Owner), ctx.Scope)
            : EvaluateExpression(ctx with { Depth = ctx.Depth + 1 }, callee[..dot]);
        if (target is null || !Regex.IsMatch(method, @"^[A-Za-z_]\w*$")) return null;
        return ParameterTypeInChain(target.Value.Type, target.Value.Scope, method, commas);
    }

    private (string Type, TypeScope Scope)? ReturnTypeInChain(string typeName, TypeScope scope, string method) =>
        SearchChain(typeName, scope, (t, s) => ReturnType(t, s, method));

    private (string Type, TypeScope Scope)? MemberTypeInChain(string typeName, TypeScope scope, string member) =>
        SearchChain(typeName, scope, (t, s) => MemberType(t, s, member));

    private (string Type, TypeScope Scope)? ParameterTypeInChain(string typeName, TypeScope scope, string method, int index) =>
        SearchChain(typeName, scope, (t, s) => OutParameterType(t, s, method, index));

    /// <summary>Looks a member up on the type, then on its source-declared base classes; the nearest declaring type decides.</summary>
    private (string Type, TypeScope Scope)? SearchChain(string typeName, TypeScope scope, Func<string, TypeScope, (string Type, TypeScope Scope)?> lookup) {
        if (lookup(typeName, scope) is { } own) return own;
        var (name, arity) = Parse(typeName);
        var current = ResolveClass(name, scope, arity);
        for (var depth = 0; current is not null && depth < MaxBaseDepth; depth++) {
            var first = CSharpScanner.SplitTopLevel(current.BaseList).FirstOrDefault();
            if (first is null) return null;
            var baseScope = TypeScope.Of(current);
            var (baseName, baseArity) = Parse(first);
            var next = _hierarchy.TryResolveClass(baseName, current.Namespace, current.Usings, current.ContainingTypes, baseArity, out _);
            if (next is null) return null;
            if (lookup(first, baseScope) is { } inherited) return inherited;
            current = next;
        }
        return null;
    }

    /// <summary>The declared type of a property or field (or primary-constructor parameter of a record) on the one site of a type.</summary>
    private (string Type, TypeScope Scope)? MemberType(string typeName, TypeScope scope, string member) {
        if (ResolveSite(typeName, scope) is not { } site) return null;
        var types = new HashSet<string>(StringComparer.Ordinal);
        var pattern = new Regex(@"(?<![\w.<>,?\]])" + TypePattern + @"\s+" + Regex.Escape(member) + @"\s*(?:\{|;|=(?!=)|=>)", RegexOptions.None, TimeSpan.FromSeconds(2));
        var (start, end) = (site.Body.Start, Math.Min(site.File.Code.Length, site.Body.End));
        foreach (var m in DeepSliceSyntax.SafeMatches(pattern, site.File.Code[start..end])) {
            var index = start + m.Index;
            if (!site.Mask.IsCode(index)) continue;
            if (site.Class is not null && !ReferenceEquals(DeepSliceSyntax.InnermostClass(site.FileClasses as List<CSharpScanner.ClassDecl> ?? site.FileClasses.ToList(), index), site.Class)) continue;
            var type = Regex.Replace(m.Groups["type"].Value, @"\s+", "");
            if (NotTypes.Contains(type) || type is "return" or "var") continue;
            types.Add(type);
        }
        if (site.Class is { IsRecord: true, PrimaryConstructorParameters: { } parameters })
            foreach (var p in CSharpScanner.SplitTopLevel(parameters)) {
                var m = Regex.Match(p.Trim(), @"^(?:\[[^\]]*\]\s*)*" + TypePattern + @"\s+@?" + Regex.Escape(member) + @"\s*(?:=.*)?$", RegexOptions.Singleline, TimeSpan.FromSeconds(2));
                if (m.Success) types.Add(Regex.Replace(m.Groups["type"].Value, @"\s+", ""));
            }
        return types.Count == 1 ? (types.First(), site.Scope) : null;
    }

    /// <summary>The type of the out parameter at <paramref name="index"/> of every declaration of a method on the one site of a type, if they agree.</summary>
    private (string Type, TypeScope Scope)? OutParameterType(string typeName, TypeScope scope, string method, int index) {
        if (ResolveSite(typeName, scope) is not { } site) return null;
        var types = new HashSet<string>(StringComparer.Ordinal);
        var pattern = new Regex(@"\s" + Regex.Escape(method) + @"\s*(?:<[^<>();]*>)?\s*\((?<params>[^()]*(?:\([^()]*\)[^()]*)*)\)\s*(?:\{|=>|;|where\b)", RegexOptions.None, TimeSpan.FromSeconds(2));
        var (start, end) = (site.Body.Start, Math.Min(site.File.Code.Length, site.Body.End));
        foreach (var m in DeepSliceSyntax.SafeMatches(pattern, site.File.Code[start..end])) {
            if (!site.Mask.IsCode(start + m.Index)) continue;
            var parameters = CSharpScanner.SplitTopLevel(m.Groups["params"].Value);
            if (index >= parameters.Count) continue;
            var p = Regex.Match(parameters[index].Trim(), @"^out\s+" + TypePattern + @"\s+@?[A-Za-z_]\w*$", RegexOptions.None, TimeSpan.FromSeconds(2));
            if (!p.Success) return null;
            types.Add(Regex.Replace(p.Groups["type"].Value, @"\s+", ""));
        }
        return types.Count == 1 ? (types.First(), site.Scope) : null;
    }
}
