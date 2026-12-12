namespace CqrsLens;

/// <summary>
/// Applies <c>#if</c>/<c>#elif</c>/<c>#else</c>/<c>#endif</c> to source text before any scanner sees it, so the text
/// and Roslyn scanners both analyse the code the project's default build compiles. Inactive branches and the
/// directive lines of decided groups are replaced by spaces (newlines are kept, so offsets and line numbers do
/// not move). A group whose deciding condition is unknown is left exactly as written, and unbalanced directives
/// leave the whole file untouched.
/// </summary>
internal static class ConditionalCompilation {
    private enum Kind { If, Elif, Else, Endif, Define, Undef }
    private sealed record Directive(Kind Kind, string Condition, int Start, int End);
    private sealed class Group {
        public List<(Directive Head, List<Group> Children, int BodyStart, int BodyEnd)> Branches { get; } = new();
        public Directive? EndIf { get; set; }
    }

    public static string Apply(string code, Func<string, bool?> symbol) {
        if (code.IndexOf('#') < 0) return code;
        var directives = ReadDirectives(code);
        if (!directives.Any(d => d.Kind is Kind.If)) return code;
        if (!TryBuildGroups(directives, out var groups)) return code;
        var lookup = WithFileDefines(directives, symbol);
        var buffer = code.ToCharArray();
        var changed = false;
        foreach (var group in groups) changed |= Process(group, buffer, lookup);
        return changed ? new string(buffer) : code;
    }

    private static bool Process(Group group, char[] buffer, Func<string, bool?> symbol) {
        var selected = -1;
        for (var i = 0; i < group.Branches.Count && selected < 0; i++) {
            var head = group.Branches[i].Head;
            var value = head.Kind == Kind.Else ? true : PreprocessorExpression.Evaluate(head.Condition, symbol);
            if (value is null) {
                // Undecidable: keep the group as written and resolve nested groups independently.
                var changedNested = false;
                foreach (var branch in group.Branches)
                    foreach (var child in branch.Children) changedNested |= Process(child, buffer, symbol);
                return changedNested;
            }
            if (value == true) selected = i;
        }
        for (var i = 0; i < group.Branches.Count; i++) {
            var (head, children, bodyStart, bodyEnd) = group.Branches[i];
            Blank(buffer, head.Start, head.End);
            if (i == selected) { foreach (var child in children) Process(child, buffer, symbol); }
            else Blank(buffer, bodyStart, bodyEnd);
        }
        Blank(buffer, group.EndIf!.Start, group.EndIf.End);
        return true;
    }

    private static Func<string, bool?> WithFileDefines(List<Directive> directives, Func<string, bool?> symbol) {
        var local = new Dictionary<string, bool?>(StringComparer.Ordinal);
        var depth = 0;
        foreach (var d in directives) {
            if (d.Kind == Kind.If) depth++;
            else if (d.Kind == Kind.Endif) depth--;
            else if (d.Kind is Kind.Define or Kind.Undef) {
                var value = d.Kind == Kind.Define;
                // A #define/#undef inside a conditional, or one that flips, cannot be applied file-wide.
                local[d.Condition] = depth > 0 || (local.TryGetValue(d.Condition, out var prior) && prior != value) ? null : value;
            }
        }
        if (local.Count == 0) return symbol;
        return name => local.TryGetValue(name, out var v) ? v : symbol(name);
    }

    private static bool TryBuildGroups(List<Directive> directives, out List<Group> roots) {
        roots = new List<Group>();
        var stack = new Stack<Group>();
        foreach (var d in directives) {
            switch (d.Kind) {
                case Kind.If: {
                    var group = new Group();
                    group.Branches.Add((d, new List<Group>(), d.End, d.End));
                    if (stack.Count == 0) roots.Add(group); else AddChild(stack.Peek(), group);
                    stack.Push(group);
                    break;
                }
                case Kind.Elif or Kind.Else: {
                    if (stack.Count == 0) return false;
                    var group = stack.Peek();
                    if (group.Branches[^1].Head.Kind == Kind.Else) return false;
                    CloseBranch(group, d.Start);
                    group.Branches.Add((d, new List<Group>(), d.End, d.End));
                    break;
                }
                case Kind.Endif: {
                    if (stack.Count == 0) return false;
                    var group = stack.Pop();
                    CloseBranch(group, d.Start);
                    group.EndIf = d;
                    break;
                }
            }
        }
        return stack.Count == 0;
    }

    private static void AddChild(Group parent, Group child) => parent.Branches[^1].Children.Add(child);
    private static void CloseBranch(Group group, int bodyEnd) {
        var last = group.Branches[^1];
        group.Branches[^1] = (last.Head, last.Children, last.BodyStart, bodyEnd);
    }

    private static List<Directive> ReadDirectives(string code) {
        var directives = new List<Directive>();
        var lineStart = 0;
        while (lineStart < code.Length) {
            var lineEnd = code.IndexOf('\n', lineStart);
            if (lineEnd < 0) lineEnd = code.Length;
            var i = lineStart;
            while (i < lineEnd && code[i] is ' ' or '\t' or '\uFEFF') i++;
            if (i < lineEnd && code[i] == '#' && TryParse(code, i, lineEnd, out var directive)) directives.Add(directive);
            lineStart = lineEnd + 1;
        }
        return directives;
    }

    private static bool TryParse(string code, int hash, int lineEnd, out Directive directive) {
        directive = null!;
        var i = hash + 1;
        while (i < lineEnd && code[i] is ' ' or '\t') i++;
        var kwStart = i;
        while (i < lineEnd && char.IsLetter(code[i])) i++;
        Kind kind;
        switch (code[kwStart..i]) {
            case "if": kind = Kind.If; break;
            case "elif": kind = Kind.Elif; break;
            case "else": kind = Kind.Else; break;
            case "endif": kind = Kind.Endif; break;
            case "define": kind = Kind.Define; break;
            case "undef": kind = Kind.Undef; break;
            default: return false;
        }
        var rest = code[i..lineEnd];
        var comment = rest.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0) rest = rest[..comment];
        // The blanked range stops before '\r' so CRLF files keep their line endings.
        var end = lineEnd > hash && code[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
        directive = new Directive(kind, rest.Trim(), hash, end);
        return true;
    }

    private static void Blank(char[] buffer, int start, int end) {
        for (var i = start; i < end && i < buffer.Length; i++)
            if (buffer[i] is not ('\n' or '\r')) buffer[i] = ' ';
    }
}
