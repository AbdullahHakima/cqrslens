using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Stateless source-navigation, shared regex patterns, safe-regex, and candidate-disambiguation helpers for deep slices.</summary>
internal static partial class DeepSliceSyntax {
    [GeneratedRegex(@"^(?:(?:params|in|ref|out|this)\s+)+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ParamModifiersRegex();

    [GeneratedRegex(@"^(?<type>.+?)\s+@?[A-Za-z_]\w*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex ParamTypeNameRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s@?(?<name>[A-Za-z_]\w*)$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex TrailingParamNameRegex();

    [GeneratedRegex(@"(?<name>[A-Za-z_]\w*)\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex TrailingIdentRegex();

    [GeneratedRegex(@"\bnew\s+(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[\(\{]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex ObjectCreationRegex();

    [GeneratedRegex(@"\.\s*(?:Publish|Send|SendAsync|PublishAsync|InvokeAsync)\s*<\s*(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[,>]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex GenericDispatchRegex();

    [GeneratedRegex(@"\b(?<type>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s+@?[A-Za-z_]\w*\s*[,)=]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex ParameterTypeRegex();

    [GeneratedRegex(@"\.\s*(?<prop>[A-Za-z_]\w*)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)] internal static partial Regex MemberAccessRegex();

    [GeneratedRegex(@"\.\s*Set\s*<\s*(?<entity>[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*>\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex DbContextSetMethodRegex();

    [GeneratedRegex(@"\b(?:I\w*Repository|\w*Repository|DbSet)\s*<\s*(?<entity>(?:global::)?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*)\s*[,>]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex GenericRepositoryRegex();

    [GeneratedRegex(@"^I?(?<entity>[A-Z]\w+?)Repository$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex NamedRepositoryRegex();

    [GeneratedRegex(@"\b(?<type>[A-Z]\w*)\s*\.\s*(?<method>[A-Z]\w*)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    internal static partial Regex StaticMethodCallRegex();
    internal static IReadOnlyList<Match> SafeMatches(Regex regex, string input, int startAt = 0) {
        try { return regex.Matches(input, startAt); }
        catch (RegexMatchTimeoutException) { return Array.Empty<Match>(); }
    }
    internal static Match SafeMatch(Regex regex, string input) {
        try { return regex.Match(input); }
        catch (RegexMatchTimeoutException) { return Match.Empty; }
    }
    internal static bool SafeIsMatch(Regex regex, string input) {
        try { return regex.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }
    internal static void AddUnique(List<string> target, string value) {
        if (!string.IsNullOrEmpty(value) && !target.Contains(value, StringComparer.Ordinal)) target.Add(value);
    }
    internal static string? ExtractParameterType(string rawParameter) {
        var p = StripDefaultValue(StripLeadingAttributes(rawParameter.Trim()));
        if (p.Length == 0) return null;
        p = ParamModifiersRegex().Replace(p, "");
        var match = SafeMatch(ParamTypeNameRegex(), p.Trim());
        if (!match.Success) return null;
        var type = WhitespaceRegex().Replace(match.Groups["type"].Value.Trim(), " ");
        return type.Length > 0 ? type : null;
    }
    internal static string? ExtractParameterName(string rawParameter) {
        var p = StripDefaultValue(StripLeadingAttributes(rawParameter.Trim()));
        if (p.Length == 0) return null;
        var match = SafeMatch(TrailingParamNameRegex(), p);
        return match.Success ? match.Groups["name"].Value : null;
    }
    private static string StripLeadingAttributes(string parameter) {
        while (parameter.StartsWith('[')) {
            var depth = 0;
            var close = -1;
            for (var i = 0; i < parameter.Length; i++) {
                if (parameter[i] == '[') depth++;
                else if (parameter[i] == ']' && --depth == 0) { close = i; break; }
            }
            if (close < 0) break;
            parameter = parameter[(close + 1)..].TrimStart();
        }
        return parameter;
    }
    private static string StripDefaultValue(string parameter) {
        int angle = 0, paren = 0;
        for (var i = 0; i < parameter.Length; i++) {
            switch (parameter[i]) {
                case '<': angle++; break;
                case '>' when angle > 0: angle--; break;
                case '(': paren++; break;
                case ')' when paren > 0: paren--; break;
                case '=' when angle == 0 && paren == 0: return parameter[..i].TrimEnd();
            }
        }
        return parameter;
    }
    internal static int FindMethodEnd(string code, SourceMask mask, int afterParamsIndex, int maxEnd) {
        for (var i = afterParamsIndex; i < maxEnd; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '{') { var close = mask.FindMatchingBrace(i); return close > i ? Math.Min(maxEnd, close + 1) : maxEnd; }
            if (code[i] == ';') return i + 1;
        }
        return maxEnd;
    }
    internal static int FindMatchingParen(string code, SourceMask mask, int openParenIndex) {
        var depth = 0;
        for (var i = openParenIndex; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }
    internal static CSharpScanner.ClassDecl? InnermostClass(IReadOnlyList<CSharpScanner.ClassDecl> classes, int index) {
        CSharpScanner.ClassDecl? owner = null;
        foreach (var candidate in classes) {
            if (index >= candidate.BodySpan.Start && index < candidate.BodySpan.End && (owner is null || candidate.BodySpan.Start > owner.BodySpan.Start))
                owner = candidate;
        }
        return owner;
    }
    internal static string? FindEnclosingMember(string code, SourceMask mask, CSharpScanner.ClassDecl decl, int targetIndex) {
        var end = Math.Min(code.Length, decl.BodySpan.End);
        var open = FindBodyOpenBrace(code, mask, decl.BodySpan.Start, end);
        if (open < 0 || targetIndex <= open) return null;
        var headerStart = open + 1;
        for (var i = headerStart; i < end; i++) {
            if (!mask.IsCode(i)) continue;
            var ch = code[i];
            if (ch == '(') { var cp = FindMatchingParen(code, mask, i); if (cp > i) i = cp; }
            else if (ch == '{') {
                var closeBrace = mask.FindMatchingBrace(i);
                if (closeBrace <= i) break;
                if (targetIndex >= headerStart && targetIndex <= closeBrace) return ExtractMemberNameFromHeader(code[headerStart..i]);
                i = closeBrace; headerStart = closeBrace + 1;
            } else if (ch == ';') {
                if (targetIndex >= headerStart && targetIndex <= i) return ExtractMemberNameFromHeader(code[headerStart..i]);
                headerStart = i + 1;
            }
        }
        return null;
    }
    private static int FindBodyOpenBrace(string code, SourceMask mask, int declarationStart, int end) {
        for (var i = declarationStart; i < end; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '(') { var c = FindMatchingParen(code, mask, i); if (c < i) return -1; i = c; }
            else if (code[i] == '{') return i;
            else if (code[i] == ';') return -1;
        }
        return -1;
    }
    private static string? ExtractMemberNameFromHeader(string rawHeader) {
        var header = StripLeadingAttributes(rawHeader.Trim());
        var arrow = header.IndexOf("=>", StringComparison.Ordinal);
        if (arrow > 0) header = header[..arrow].TrimEnd();
        var openParen = header.IndexOf('(');
        if (openParen > 0) {
            var before = header[..openParen].TrimEnd();
            if (before.Length > 0 && SafeMatch(TrailingParamNameRegex(), " " + before) is { Success: true } m) return m.Groups["name"].Value;
            var match = SafeMatch(TrailingIdentRegex(), before);
            return match.Success ? match.Groups["name"].Value : null;
        }
        var prop = SafeMatch(TrailingIdentRegex(), header);
        return prop.Success ? prop.Groups["name"].Value : null;
    }
    internal static CqrsRequest? PickRequest(List<CqrsRequest> candidates, string? projectName, IReadOnlyList<UsingDirective>? usings = null) {
        if (candidates.Count == 1) return candidates[0];
        if (!string.IsNullOrEmpty(projectName)) {
            var same = candidates.Where(c => string.Equals(c.ProjectName, projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (same.Count == 1) return same[0];
        }
        if (usings is { Count: > 0 }) {
            var imported = usings.SelectMany(d => d.NamespaceCandidates()).ToHashSet(StringComparer.Ordinal);
            var byImport = candidates.Where(c => !string.IsNullOrEmpty(c.Namespace) && imported.Contains(c.Namespace)).ToList();
            if (byImport.Count == 1) return byImport[0];
        }
        return null;
    }
    internal static IReadOnlyList<HandlerInfo> PickHandlers(List<HandlerInfo> candidates, string? projectName)
        => PickByProject(candidates, projectName, h => h.ProjectName);
    internal static IReadOnlyList<NotificationHandlerInfo> PickNotificationHandlers(List<NotificationHandlerInfo> candidates, string? projectName)
        => PickByProject(candidates, projectName, h => h.ProjectName);
    private static IReadOnlyList<T> PickByProject<T>(List<T> candidates, string? projectName, Func<T, string?> proj) {
        if (candidates.Count <= 1) return candidates;
        if (!string.IsNullOrEmpty(projectName)) {
            var same = candidates.Where(c => string.Equals(proj(c), projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (same.Count > 0) return same;
        }
        return candidates.Select(proj).Distinct(StringComparer.OrdinalIgnoreCase).Count() <= 1 ? candidates : Array.Empty<T>();
    }
    internal static CqrsNotification? PickNotification(List<CqrsNotification> candidates, string? callerNamespace, string? projectName) {
        if (candidates.Count == 1) return candidates[0];
        if (!string.IsNullOrEmpty(callerNamespace)) {
            var sameNs = candidates.Where(c => string.Equals(c.Namespace, callerNamespace, StringComparison.Ordinal)).ToList();
            if (sameNs.Count == 1) return sameNs[0];
        }
        if (!string.IsNullOrEmpty(projectName)) {
            var sameProj = candidates.Where(c => string.Equals(c.ProjectName, projectName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (sameProj.Count == 1) return sameProj[0];
        }
        return null;
    }
}
