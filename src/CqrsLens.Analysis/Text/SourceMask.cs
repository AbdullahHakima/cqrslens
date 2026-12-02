using System.Buffers;

namespace CqrsLens;

/// <summary>A compact bitset code/string/comment mask for a C# source file. Brace matching and shape discovery never treat braces or keywords inside literals/comments as code.</summary>
internal sealed class SourceMask {
    private const int MaxInterpolationDepth = 64;
    private static readonly SearchValues<char> SpecialChars = SearchValues.Create(['/', '"', '\'', '@', '$', '#']);
    private readonly string _code; private readonly ulong[] _bits;
    private SourceMask(string code, ulong[] bits) { _code = code; _bits = bits; }
    public bool IsCode(int index) => (uint)index < (uint)_code.Length && IsBitSet(_bits, index);
    internal bool ContainsCodeToken(string token) {
        if (string.IsNullOrEmpty(token) || _code.Length < token.Length) return false;
        var checkStart = IsIdentifierChar(token[0]);
        var checkEnd = IsIdentifierChar(token[^1]);
        var start = 0;
        while (start < _code.Length) {
            var idx = _code.IndexOf(token, start, StringComparison.Ordinal);
            if (idx < 0) return false;
            var end = idx + token.Length;
            var startOk = !checkStart || idx == 0 || !IsIdentifierChar(_code[idx - 1]);
            var endOk = !checkEnd || end >= _code.Length || !IsIdentifierChar(_code[end]);
            if (startOk && endOk && AllCode(idx, end)) return true;
            start = idx + 1;
        }
        return false;
    }
    public string CodeOnly(int start, int length) {
        if (length <= 0) return "";
        if (AllCode(start, start + length)) return _code.Substring(start, length);
        return string.Create(length, (Mask: this, Start: start), static (text, state) => {
            var bits = state.Mask._bits;
            var code = state.Mask._code;
            var s = state.Start;
            for (var index = 0; index < text.Length; index++) {
                var sourceIndex = s + index;
                text[index] = IsBitSet(bits, sourceIndex) ? code[sourceIndex] : ' ';
            }
        });
    }
    public int FindMatchingBrace(int openBraceIndex) {
        if (!IsCode(openBraceIndex) || _code[openBraceIndex] != '{') return -1;
        var depth = 0;
        for (var i = openBraceIndex; i < _code.Length; i++) {
            if (!IsBitSet(_bits, i)) continue;
            var c = _code[i];
            if (c == '{') depth++;
            else if (c == '}') {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
    public static SourceMask Build(string code) {
        var bits = new ulong[(code.Length + 63) >> 6];
        Array.Fill(bits, ulong.MaxValue);
        var span = code.AsSpan();
        Stack<(bool OuterActive, bool PriorKnownTrue)>? directiveStack = null;
        for (var i = 0; i < code.Length;) {
            var offset = span[i..].IndexOfAny(SpecialChars);
            if (offset < 0) break;
            i += offset;
            var ch = code[i];
            if (ch == '/') {
                if (i + 1 < code.Length && code[i + 1] == '/') {
                    var end = code.IndexOf('\n', i);
                    if (end < 0) end = code.Length;
                    ClearRange(bits, code.Length, i, end);
                    i = end;
                    continue;
                }
                if (i + 1 < code.Length && code[i + 1] == '*') {
                    var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? code.Length : end + 2;
                    ClearRange(bits, code.Length, i, end);
                    i = end;
                    continue;
                }
                i++;
                continue;
            }
            if (ch == '#') {
                if (IsPreprocessorLineStart(code, i, bits)) {
                    var end = code.IndexOf('\n', i);
                    if (end < 0) end = code.Length;
                    ClearRange(bits, code.Length, i, end);
                    if (TryHandlePreprocessorBlock(code, span, i, end, bits, ref directiveStack, out var resumeAt)) { i = resumeAt; continue; }
                    i = end;
                    continue;
                }
                i++;
                continue;
            }
            if (TrySkipLiteral(code, i, out var literalEnd, depth: 0)) { ClearRange(bits, code.Length, i, literalEnd); i = literalEnd; continue; }
            i++;
        }
        return new SourceMask(code, bits);
    }
    private bool AllCode(int start, int end) {
        if (start >= end) return true;
        var firstWord = start >> 6;
        var lastWord = (end - 1) >> 6;
        var firstMask = ulong.MaxValue << (start & 63);
        var lastShift = end & 63;
        var lastMask = lastShift == 0 ? ulong.MaxValue : (1UL << lastShift) - 1;
        if (firstWord == lastWord) { var mask = firstMask & lastMask; return (_bits[firstWord] & mask) == mask; }
        if ((_bits[firstWord] & firstMask) != firstMask) return false;
        for (var w = firstWord + 1; w < lastWord; w++) { if (_bits[w] != ulong.MaxValue) return false; }
        return (_bits[lastWord] & lastMask) == lastMask;
    }
    private static bool IsBitSet(ulong[] bits, int index) => (bits[index >> 6] & (1UL << (index & 63))) != 0;
    private static void ClearRange(ulong[] bits, int length, int start, int end) {
        var from = Math.Max(0, start);
        var to = Math.Min(length, end);
        if (from >= to) return;
        var firstWord = from >> 6;
        var lastWord = (to - 1) >> 6;
        var firstMask = ulong.MaxValue << (from & 63);
        var lastShift = to & 63;
        var lastMask = lastShift == 0 ? ulong.MaxValue : (1UL << lastShift) - 1;
        if (firstWord == lastWord) { bits[firstWord] &= ~(firstMask & lastMask); return; }
        bits[firstWord] &= ~firstMask;
        for (var w = firstWord + 1; w < lastWord; w++) bits[w] = 0UL;
        bits[lastWord] &= ~lastMask;
    }
    private static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch == '_';
    private static bool TryHandlePreprocessorBlock(string code, ReadOnlySpan<char> span, int directiveStart,
        int lineEnd, ulong[] bits, ref Stack<(bool OuterActive, bool PriorKnownTrue)>? stack, out int resumeAt) {
        resumeAt = lineEnd;
        ParseDirective(code.AsSpan(directiveStart, lineEnd - directiveStart), out var keyword, out var condition);
        bool enterDisabled = false;
        if (keyword.Equals("if", StringComparison.Ordinal)) {
            var isFalse = IsFalseCondition(condition);
            var isTrue = IsTrueCondition(condition);
            stack ??= new Stack<(bool, bool)>();
            stack.Push((true, isTrue));
            enterDisabled = isFalse;
        } else if (keyword.Equals("elif", StringComparison.Ordinal) && stack is { Count: > 0 }) {
            var (outerActive, priorKnownTrue) = stack.Pop();
            var disable = !outerActive || priorKnownTrue || IsFalseCondition(condition);
            stack.Push((outerActive, priorKnownTrue || IsTrueCondition(condition)));
            enterDisabled = disable;
        } else if (keyword.Equals("else", StringComparison.Ordinal) && stack is { Count: > 0 }) {
            var (outerActive, priorKnownTrue) = stack.Pop();
            stack.Push((outerActive, true));
            enterDisabled = !outerActive || priorKnownTrue;
        } else if (keyword.Equals("endif", StringComparison.Ordinal) && stack is { Count: > 0 }) {
            stack.Pop();
            return false;
        } else { return false; }
        if (!enterDisabled) return false;
        var disabledStart = lineEnd;
        var baseDepth = stack.Count - 1;
        var pos = lineEnd;
        while (pos < code.Length) {
            var hashRel = span[pos..].IndexOf('#');
            if (hashRel < 0) { pos = code.Length; break; }
            var hashIdx = pos + hashRel;
            var nextEnd = code.IndexOf('\n', hashIdx);
            if (nextEnd < 0) nextEnd = code.Length;
            if (!IsWhitespaceLinePrefix(code, hashIdx)) { pos = hashIdx + 1; continue; }
            ParseDirective(code.AsSpan(hashIdx, nextEnd - hashIdx), out var innerKw, out var innerCond);
            if (innerKw.Equals("if", StringComparison.Ordinal)) {
                stack.Push((false, true));
            } else if (innerKw.Equals("elif", StringComparison.Ordinal) && stack.Count > baseDepth) {
                if (stack.Count == baseDepth + 1) {
                    var (outerActive, priorKnownTrue) = stack.Pop();
                    var stillDisabled = !outerActive || priorKnownTrue || IsFalseCondition(innerCond);
                    stack.Push((outerActive, priorKnownTrue || IsTrueCondition(innerCond)));
                    if (!stillDisabled) { ClearRange(bits, code.Length, disabledStart, nextEnd); resumeAt = nextEnd; return true; }
                }
            } else if (innerKw.Equals("else", StringComparison.Ordinal) && stack.Count > baseDepth) {
                if (stack.Count == baseDepth + 1) {
                    var (outerActive, priorKnownTrue) = stack.Pop();
                    stack.Push((outerActive, true));
                    if (outerActive && !priorKnownTrue) { ClearRange(bits, code.Length, disabledStart, nextEnd); resumeAt = nextEnd; return true; }
                }
            } else if (innerKw.Equals("endif", StringComparison.Ordinal) && stack.Count > baseDepth) {
                stack.Pop();
                if (stack.Count == baseDepth) { ClearRange(bits, code.Length, disabledStart, nextEnd); resumeAt = nextEnd; return true; }
            }
            pos = nextEnd;
        }
        ClearRange(bits, code.Length, disabledStart, pos);
        resumeAt = pos;
        return true;
    }
    private static void ParseDirective(ReadOnlySpan<char> line, out ReadOnlySpan<char> keyword, out ReadOnlySpan<char> condition) {
        var i = 0;
        if (i < line.Length && line[i] == '#') i++;
        while (i < line.Length && line[i] is ' ' or '\t') i++;
        var kwStart = i;
        while (i < line.Length && char.IsLetter(line[i])) i++;
        keyword = line[kwStart..i];
        var rest = line[i..];
        var lineComment = rest.IndexOf("//", StringComparison.Ordinal);
        if (lineComment >= 0) rest = rest[..lineComment];
        var blockComment = rest.IndexOf("/*", StringComparison.Ordinal);
        if (blockComment >= 0) rest = rest[..blockComment];
        condition = rest.Trim();
    }
    private static bool IsWhitespaceLinePrefix(string code, int index) {
        for (var j = index - 1; j >= 0; j--) {
            var c = code[j];
            if (c is '\n' or '\r') return true;
            if (c is not (' ' or '\t')) return false;
        }
        return true;
    }
    private static bool IsFalseCondition(ReadOnlySpan<char> condition) => condition.Equals("false", StringComparison.OrdinalIgnoreCase) ||
           condition.Equals("0", StringComparison.Ordinal) || condition.Equals("!true", StringComparison.OrdinalIgnoreCase);
    private static bool IsTrueCondition(ReadOnlySpan<char> condition) => condition.Equals("true", StringComparison.OrdinalIgnoreCase) ||
           condition.Equals("1", StringComparison.Ordinal) || condition.Equals("!false", StringComparison.OrdinalIgnoreCase);
    private static bool IsPreprocessorLineStart(string code, int hashIndex, ulong[] bits) {
        for (var j = hashIndex - 1; j >= 0; j--) {
            var c = code[j];
            if (c is '\n' or '\r') return true;
            if (IsBitSet(bits, j) && c is not (' ' or '\t')) return false;
        }
        return true;
    }
    private static bool StartsWith(string text, int index, string value) => index >= 0 && index + value.Length <= text.Length &&
           string.CompareOrdinal(text, index, value, 0, value.Length) == 0;
    private static int CountQuotes(string code, int index) {
        var count = 0;
        while (index + count < code.Length && code[index + count] == '"') count++;
        return count;
    }
    private static bool TrySkipLiteral(string code, int index, out int end, int depth) {
        end = index;
        if (depth >= MaxInterpolationDepth) { end = code.Length; return true; }
        var c = code[index];
        if (c == '"') {
            var quotes = CountQuotes(code, index);
            end = quotes >= 3 ? SkipRawString(code, index, quotes, dollarCount: 0, depth)
                : SkipQuotedString(code, index, verbatim: false, interpolated: false, depth);
            return true;
        }
        if (c == '\'') { end = SkipCharLiteral(code, index); return true; }
        if (c == '@' && index + 1 < code.Length && code[index + 1] == '"') {
            end = SkipQuotedString(code, index + 1, verbatim: true, interpolated: false, depth);
            return true;
        }
        if (c == '$') {
            var dollarCount = 0;
            while (index + dollarCount < code.Length && code[index + dollarCount] == '$') dollarCount++;
            var afterDollars = index + dollarCount;
            if (afterDollars < code.Length && code[afterDollars] == '"') {
                var quotes = CountQuotes(code, afterDollars);
                if (quotes >= 3) { end = SkipRawString(code, afterDollars, quotes, dollarCount, depth); return true; }
                if (dollarCount == 1) { end = SkipQuotedString(code, afterDollars, verbatim: false, interpolated: true, depth); return true; }
            }
            if (dollarCount == 1 && index + 2 < code.Length && code[index + 1] == '@' && code[index + 2] == '"') {
                end = SkipQuotedString(code, index + 2, verbatim: true, interpolated: true, depth);
                return true;
            }
        }
        if (c == '@' && index + 2 < code.Length && code[index + 1] == '$' && code[index + 2] == '"') {
            end = SkipQuotedString(code, index + 2, verbatim: true, interpolated: true, depth);
            return true;
        }
        return false;
    }
    private static int SkipRawString(string code, int quoteIndex, int quoteCount, int dollarCount, int depth) {
        var i = quoteIndex + quoteCount;
        while (i < code.Length) {
            if (dollarCount > 0 && code[i] == '{') {
                var braceCount = 0;
                while (i + braceCount < code.Length && code[i + braceCount] == '{') braceCount++;
                if (braceCount >= dollarCount) { i = SkipRawInterpolationExpression(code, i + (braceCount - dollarCount), dollarCount, depth + 1); continue; }
                i += braceCount;
                continue;
            }
            if (code[i] == '"') {
                var found = CountQuotes(code, i);
                if (found >= quoteCount) return i + found;
                i += found;
                continue;
            }
            i++;
        }
        return code.Length;
    }
    private static int SkipRawInterpolationExpression(string code, int openBraceStart, int dollarCount, int depth) {
        if (depth >= MaxInterpolationDepth) return code.Length;
        var innerDepth = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var ternaryDepth = 0;
        var inFormat = false;
        for (var i = openBraceStart + dollarCount; i < code.Length;) {
            var c = code[i];
            if (inFormat) {
                if (c == '}') {
                    var closeCount = 0;
                    while (i + closeCount < code.Length && code[i + closeCount] == '}' && closeCount < dollarCount) closeCount++;
                    if (closeCount >= dollarCount) return i + dollarCount;
                    i += Math.Max(1, closeCount);
                    continue;
                }
                i++;
                continue;
            }
            if (StartsWith(code, i, "//")) { var end = code.IndexOf('\n', i); i = end < 0 ? code.Length : end; continue; }
            if (StartsWith(code, i, "/*")) { var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? code.Length : end + 2; continue; }
            if (TrySkipLiteral(code, i, out var literalEnd, depth + 1)) { i = literalEnd; continue; }
            if (c == '{') { innerDepth++; i++; continue; }
            if (c == '}') {
                if (innerDepth > 0) { innerDepth--; i++; continue; }
                var closeCount = 0;
                while (i + closeCount < code.Length && code[i + closeCount] == '}' && closeCount < dollarCount) closeCount++;
                if (closeCount >= dollarCount) return i + dollarCount;
                i += Math.Max(1, closeCount);
                continue;
            }
            if (innerDepth == 0) i += UpdateInterpolationFormatState(code, i, c, ref parenDepth, ref bracketDepth, ref ternaryDepth, ref inFormat);
            i++;
        }
        return code.Length;
    }
    private static int SkipCharLiteral(string code, int quoteIndex) {
        var i = quoteIndex + 1;
        while (i < code.Length) {
            if (code[i] == '\\') { i += 2; continue; }
            if (code[i] == '\'' || code[i] == '\n' || code[i] == '\r') return i < code.Length && code[i] == '\'' ? i + 1 : i;
            i++;
        }
        return code.Length;
    }
    private static int SkipQuotedString(string code, int quoteIndex, bool verbatim, bool interpolated, int depth) {
        if (depth >= MaxInterpolationDepth) return code.Length;
        var i = quoteIndex + 1;
        while (i < code.Length) {
            var c = code[i];
            if (!verbatim && c is '\n' or '\r') return i;
            if (c == '"') {
                if (verbatim && i + 1 < code.Length && code[i + 1] == '"') { i += 2; continue; }
                return i + 1;
            }
            if (!verbatim && c == '\\') { i += 2; continue; }
            if (interpolated && c == '{') {
                if (i + 1 < code.Length && code[i + 1] == '{') { i += 2; continue; }
                i = SkipInterpolationExpression(code, i, depth + 1, verbatim);
                continue;
            }
            i++;
        }
        return code.Length;
    }

    /// <summary>Skips a {...} interpolation expression, including alignment/format specifiers.</summary>
    private static int SkipInterpolationExpression(string code, int openBrace, int depth, bool verbatim) {
        if (depth >= MaxInterpolationDepth) return code.Length;
        var braceDepth = 0;
        var parenDepth = 0;
        var bracketDepth = 0;
        var ternaryDepth = 0;
        var inFormat = false;
        for (var i = openBrace; i < code.Length;) {
            var c = code[i];
            if (inFormat) {
                if (!verbatim && c is '\n' or '\r') return i;
                if (c == '}') return i + 1;
                if (!verbatim && c == '\\') {
                    i += (i + 1 < code.Length && code[i + 1] != '}') ? 2 : 1;
                    continue;
                }
                if (verbatim && c == '"' && i + 1 < code.Length && code[i + 1] == '"') { i += 2; continue; }
                if (c == '"') return i;
                i++;
                continue;
            }
            if (StartsWith(code, i, "//")) { var end = code.IndexOf('\n', i); i = end < 0 ? code.Length : end; continue; }
            if (StartsWith(code, i, "/*")) { var end = code.IndexOf("*/", i + 2, StringComparison.Ordinal); i = end < 0 ? code.Length : end + 2; continue; }
            if (TrySkipLiteral(code, i, out var literalEnd, depth + 1)) { i = literalEnd; continue; }
            if (c == '{') braceDepth++;
            else if (c == '}') {
                braceDepth--;
                if (braceDepth == 0) return i + 1;
            } else if (braceDepth == 1) { i += UpdateInterpolationFormatState(code, i, c, ref parenDepth, ref bracketDepth, ref ternaryDepth, ref inFormat); }
            i++;
        }
        return code.Length;
    }
    private static int UpdateInterpolationFormatState(string code, int index, char c,
        ref int parenDepth, ref int bracketDepth, ref int ternaryDepth, ref bool inFormat) {
        switch (c) {
            case '(': parenDepth++; break;
            case ')' when parenDepth > 0: parenDepth--; break;
            case '[': bracketDepth++; break;
            case ']' when bracketDepth > 0: bracketDepth--; break;
            case '?' when parenDepth == 0 && bracketDepth == 0:
                if (index + 1 < code.Length && code[index + 1] is '.' or '[' or '?') return 1;
                ternaryDepth++;
                break;
            case ':' when parenDepth == 0 && bracketDepth == 0:
                if (index + 1 < code.Length && code[index + 1] == ':') return 1;
                if (ternaryDepth > 0) ternaryDepth--;
                else inFormat = true;
                break;
        }
        return 0;
    }
}
