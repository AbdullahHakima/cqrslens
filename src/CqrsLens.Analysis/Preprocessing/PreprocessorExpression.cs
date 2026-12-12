namespace CqrsLens;

/// <summary>
/// Evaluates a C# <c>#if</c>/<c>#elif</c> condition with three-valued logic: a symbol is defined (true),
/// undefined (false) or unknown (null). Unknown propagates unless the other operand decides the result
/// (<c>false &amp;&amp; x</c>, <c>true || x</c>). A malformed expression evaluates to unknown.
/// </summary>
internal static class PreprocessorExpression {
    public static bool? Evaluate(string condition, Func<string, bool?> symbol) {
        var parser = new Parser(condition, symbol);
        try {
            var value = parser.ParseOr();
            return parser.AtEnd ? value : null;
        } catch (FormatException) { return null; }
    }

    private sealed class Parser(string text, Func<string, bool?> symbol) {
        private int _pos;
        public bool AtEnd { get { SkipSpace(); return _pos >= text.Length; } }

        public bool? ParseOr() {
            var left = ParseAnd();
            while (Accept("||")) {
                var right = ParseAnd();
                left = left == true || right == true ? true : left == false && right == false ? false : null;
            }
            return left;
        }
        private bool? ParseAnd() {
            var left = ParseEquality();
            while (Accept("&&")) {
                var right = ParseEquality();
                left = left == false || right == false ? false : left == true && right == true ? true : null;
            }
            return left;
        }
        private bool? ParseEquality() {
            var left = ParseUnary();
            while (true) {
                bool equals;
                if (Accept("==")) equals = true;
                else if (Accept("!=")) equals = false;
                else return left;
                var right = ParseUnary();
                left = left is null || right is null ? null : (left == right) == equals;
            }
        }
        private bool? ParseUnary() {
            if (Accept("!")) { var operand = ParseUnary(); return operand is null ? null : !operand; }
            if (Accept("(")) {
                var inner = ParseOr();
                if (!Accept(")")) throw new FormatException();
                return inner;
            }
            SkipSpace();
            var start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] == '_')) _pos++;
            if (_pos == start) throw new FormatException();
            var name = text[start.._pos];
            if (name == "true") return true;
            if (name == "false") return false;
            return symbol(name);
        }
        private bool Accept(string token) {
            SkipSpace();
            if (string.CompareOrdinal(text, _pos, token, 0, token.Length) != 0) return false;
            // A lone '!' must not swallow the first character of '!='.
            if (token == "!" && _pos + 1 < text.Length && text[_pos + 1] == '=') return false;
            _pos += token.Length;
            return true;
        }
        private void SkipSpace() { while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) _pos++; }
    }
}
