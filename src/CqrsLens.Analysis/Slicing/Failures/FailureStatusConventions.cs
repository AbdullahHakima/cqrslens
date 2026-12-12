using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Library-default HTTP statuses for failures that have no mapping in source, and the status tokens that a mapping arm
/// can contain. See docs/design/failure-paths.md.
/// </summary>
internal static partial class FailureStatusConventions {
    private static readonly Dictionary<string, int> ResultDefaults = new(StringComparer.Ordinal) {
        // Ardalis.Result.AspNetCore defaults.
        ["Result.NotFound"] = 404, ["Result.Invalid"] = 400, ["Result.Error"] = 422, ["Result.Conflict"] = 409,
        ["Result.Unauthorized"] = 401, ["Result.Forbidden"] = 403, ["Result.CriticalError"] = 500, ["Result.Unavailable"] = 503,
        // ErrorOr templates' Problem() mapping.
        ["Error.NotFound"] = 404, ["Error.Validation"] = 400, ["Error.Conflict"] = 409, ["Error.Unauthorized"] = 401,
        ["Error.Forbidden"] = 403, ["Error.Failure"] = 500, ["Error.Unexpected"] = 500,
    };

    private static readonly Dictionary<string, int> HttpStatusCodeNames = new(StringComparer.Ordinal) {
        ["BadRequest"] = 400, ["Unauthorized"] = 401, ["PaymentRequired"] = 402, ["Forbidden"] = 403, ["NotFound"] = 404,
        ["MethodNotAllowed"] = 405, ["NotAcceptable"] = 406, ["RequestTimeout"] = 408, ["Conflict"] = 409, ["Gone"] = 410,
        ["PreconditionFailed"] = 412, ["UnsupportedMediaType"] = 415, ["UnprocessableEntity"] = 422, ["UnprocessableContent"] = 422,
        ["Locked"] = 423, ["TooManyRequests"] = 429, ["InternalServerError"] = 500, ["NotImplemented"] = 501,
        ["BadGateway"] = 502, ["ServiceUnavailable"] = 503, ["GatewayTimeout"] = 504,
    };

    private static readonly Dictionary<string, int> ResultHelpers = new(StringComparer.Ordinal) {
        ["NotFound"] = 404, ["BadRequest"] = 400, ["ValidationProblem"] = 400, ["Conflict"] = 409, ["Unauthorized"] = 401,
        ["Forbid"] = 403, ["UnprocessableEntity"] = 422,
    };

    [GeneratedRegex(@"\bStatusCodes\s*\.\s*Status(?<code>[1-5]\d\d)\w*|\bHttpStatusCode\s*\.\s*(?<name>[A-Za-z]\w*)|\b[Ss]tatus(?:Code)?\s*[=:]\s*(?<code>[45]\d\d)\b|(?<![\w.])(?:(?:Results|TypedResults)\s*\.\s*)?(?<helper>NotFound|BadRequest|ValidationProblem|Conflict|Unauthorized|Forbid|UnprocessableEntity)(?:Object)?(?:Result)?\s*[<(]",
        RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex StatusTokenRegex();

    /// <summary>The first HTTP status token in <paramref name="code"/>[start, end), ignoring comments and strings.</summary>
    internal static int? FirstStatus(string code, SourceMask mask, int start, int end) {
        end = Math.Min(end, code.Length);
        if (start < 0 || end <= start) return null;
        try {
            for (var m = StatusTokenRegex().Match(code, start, end - start); m.Success; m = m.NextMatch()) {
                if (!mask.IsCode(m.Index)) continue;
                if (m.Groups["code"].Success) return int.Parse(m.Groups["code"].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (m.Groups["name"].Success) { if (HttpStatusCodeNames.TryGetValue(m.Groups["name"].Value, out var named)) return named; continue; }
                if (m.Groups["helper"].Success && ResultHelpers.TryGetValue(m.Groups["helper"].Value, out var helper)) return helper;
            }
        } catch (RegexMatchTimeoutException) { }
        return null;
    }

    /// <summary>Convention status for a failure (and, for exceptions, its source-declared ancestors), or null.</summary>
    internal static int? Convention(string failure) {
        if (ResultDefaults.TryGetValue(failure, out var result)) return result;
        if (failure.StartsWith("Result.", StringComparison.Ordinal) || failure.StartsWith("Error.", StringComparison.Ordinal)) return null;
        return failure switch {
            "ValidationException" => 400,
            "KeyNotFoundException" => 404,
            "UnauthorizedAccessException" => 401,
            "ForbiddenAccessException" => 403,
            "DbUpdateConcurrencyException" => 409,
            _ when failure.EndsWith("NotFoundException", StringComparison.Ordinal) => 404,
            _ when failure.EndsWith("UnauthorizedException", StringComparison.Ordinal) => 401,
            _ when failure.EndsWith("ForbiddenException", StringComparison.Ordinal) => 403,
            _ when failure.EndsWith("ConflictException", StringComparison.Ordinal) => 409,
            _ => null,
        };
    }
}
