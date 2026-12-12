using System.Globalization;
using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// P5.3: error statuses (4xx/5xx) an endpoint returns itself: <c>Results</c>/<c>TypedResults</c> factories, controller helpers and
/// result types, and FastEndpoints send helpers. Success results are ignored. Design: docs/design/failure-paths-2.md §2.
/// </summary>
internal static partial class EndpointStatusScanner {
    internal readonly record struct StatusSite(string Failure, int? StatusCode, int Index);

    [GeneratedRegex(@"(?<![\w.])(?<type>TypedResults|Results)\s*\.\s*(?<factory>NotFound|BadRequest|Conflict|Unauthorized|Forbid|UnprocessableEntity|ValidationProblem|InternalServerError|Problem|StatusCode)\s*(?:<[^<>();]*>)?\s*\(" +
                    @"|(?<![\w.])(?:this\s*\.\s*)?(?<helper>NotFound|BadRequest|Conflict|Unauthorized|Forbid|UnprocessableEntity|ValidationProblem|Problem|StatusCode)\s*\(" +
                    @"|\bnew\s+(?:[A-Za-z_]\w*\.)*(?<result>(?:NotFound|BadRequest|Conflict|Unauthorized|UnprocessableEntity)(?:Object)?Result|ForbidResult)\s*\(" +
                    @"|(?:\bSend\s*\.\s*(?<fe>NotFound|Unauthorized|Forbidden|Errors)Async|(?<![\w.])Send(?<fe5>NotFound|Unauthorized|Forbidden|Errors)Async)\s*\(" +
                    @"|(?<![\w.])(?<throwError>ThrowError)\s*\(",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StatusRegex();

    [GeneratedRegex(@"^\s*(?:(?:global::)?Microsoft\.AspNetCore\.Http\.)?StatusCodes\s*\.\s*Status(?<code>\d{3})\w*\s*$|^\s*(?<code>\d{3})\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StatusValueRegex();

    [GeneratedRegex(@"^\s*statusCode\s*:\s*(?<value>.+)$", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NamedStatusRegex();

    [GeneratedRegex(@"^\s*[A-Za-z_]\w*\s*:(?!:)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NamedArgumentRegex();

    /// <param name="isController">Unqualified helpers (<c>NotFound()</c>) are controller methods only inside a controller.</param>
    /// <param name="isFastEndpoint">FastEndpoints helpers count only inside a FastEndpoints endpoint class.</param>
    internal static List<StatusSite> Scan(string code, SourceMask mask, int start, int end, bool isController, bool isFastEndpoint) {
        var sites = new List<StatusSite>();
        end = Math.Min(end, code.Length);
        if (start < 0 || end <= start) return sites;
        try {
            for (var m = StatusRegex().Match(code, start, end - start); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index)) continue;
                var openParen = m.Index + m.Length - 1;
                if (m.Groups["factory"].Success) {
                    var factory = m.Groups["factory"].Value;
                    Add($"{m.Groups["type"].Value}.{factory}", FactoryStatus(factory, code, mask, openParen), m.Index);
                }
                else if (m.Groups["helper"].Success) {
                    if (!isController) continue;
                    var helper = m.Groups["helper"].Value;
                    Add($"{helper}()", FactoryStatus(helper, code, mask, openParen), m.Index);
                }
                else if (m.Groups["result"].Success) {
                    var type = m.Groups["result"].Value;
                    Add($"new {type}", ResultTypeStatus(type), m.Index);
                }
                else if (m.Groups["fe"].Success || m.Groups["fe5"].Success) {
                    if (!isFastEndpoint) continue;
                    var op = m.Groups["fe"].Success ? m.Groups["fe"].Value : m.Groups["fe5"].Value;
                    Add(m.Groups["fe"].Success ? $"Send.{op}Async" : $"Send{op}Async", FastEndpointsStatus(op, code, mask, openParen), m.Index);
                }
                else if (m.Groups["throwError"].Success && isFastEndpoint) Add("ThrowError", 400, m.Index);
            }
        } catch (RegexMatchTimeoutException) { }
        return sites;

        void Add(string failure, Status status, int index) {
            if (status.IsSuccess) return;
            sites.Add(new StatusSite(failure, status.Code, index));
        }
    }

    /// <summary>A status: a known error code, an unknown one (computed at run time), or a success that is not a failure.</summary>
    private readonly record struct Status(int? Code, bool IsSuccess) {
        public static implicit operator Status(int code) => new(code, code < 400);
    }

    private static readonly Status Unknown = new(null, false);

    private static Status FactoryStatus(string factory, string code, SourceMask mask, int openParen) => factory switch {
        "NotFound" => 404, "BadRequest" or "ValidationProblem" => 400, "Conflict" => 409, "Unauthorized" => 401, "Forbid" => 403,
        "UnprocessableEntity" => 422, "InternalServerError" => 500,
        "Problem" => ProblemStatus(Arguments(code, mask, openParen)),
        "StatusCode" => Arguments(code, mask, openParen) is [var first, ..] ? Parse(first) : Unknown,
        _ => Unknown,
    };

    /// <summary><c>Problem(detail, instance, statusCode, ...)</c>: the named or third argument; 500 when absent (its documented default).</summary>
    private static Status ProblemStatus(List<string> arguments) {
        foreach (var argument in arguments)
            if (NamedStatusRegex().Match(argument) is { Success: true } named) return Parse(named.Groups["value"].Value);
        var positional = arguments.Where(a => !NamedArgumentRegex().IsMatch(a)).ToList();
        return positional.Count >= 3 && positional.Count == arguments.Count ? Parse(positional[2]) : 500;
    }

    private static Status Parse(string value) {
        var trimmed = value.Trim();
        if (trimmed is "null" or "default") return 500;
        return StatusValueRegex().Match(trimmed) is { Success: true } m && int.TryParse(m.Groups["code"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var code)
            ? code : Unknown;
    }

    private static Status ResultTypeStatus(string type) => type switch {
        _ when type.StartsWith("NotFound", StringComparison.Ordinal) => 404,
        _ when type.StartsWith("BadRequest", StringComparison.Ordinal) => 400,
        _ when type.StartsWith("Conflict", StringComparison.Ordinal) => 409,
        _ when type.StartsWith("Unauthorized", StringComparison.Ordinal) => 401,
        _ when type.StartsWith("UnprocessableEntity", StringComparison.Ordinal) => 422,
        "ForbidResult" => 403,
        _ => Unknown,
    };

    private static Status FastEndpointsStatus(string op, string code, SourceMask mask, int openParen) => op switch {
        "NotFound" => 404, "Unauthorized" => 401, "Forbidden" => 403,
        // SendErrorsAsync(int statusCode = 400, ...)
        "Errors" => Arguments(code, mask, openParen).Select(a => NamedStatusRegex().Match(a)).FirstOrDefault(m => m.Success) is { } named
            ? Parse(named.Groups["value"].Value) : 400,
        _ => Unknown,
    };

    private static List<string> Arguments(string code, SourceMask mask, int openParen) {
        var close = DeepSliceSyntax.FindMatchingParen(code, mask, openParen);
        if (close < 0) return [];
        var inner = mask.CodeOnly(openParen + 1, close - openParen - 1);
        return inner.Trim().Length == 0 ? [] : CSharpScanner.SplitTopLevel(inner);
    }
}
