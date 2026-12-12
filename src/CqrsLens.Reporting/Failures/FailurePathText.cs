namespace CqrsLens;

/// <summary>Shared wording for failure paths (R8) across the Markdown, HTML and agent outputs.</summary>
internal static class FailurePathText {
    /// <summary>"404 (mapped)", "400 (convention)", "500 (unhandled)", "409 (direct)", "computed (direct)", "unknown (ambiguous mapping)" or "unknown".</summary>
    internal static string Status(FailurePathInfo path) => (path.StatusCode, path.StatusSource) switch {
        ({ } code, FailureStatusSources.Unmapped) when path.Kind != "result" => $"{code} (unhandled)",
        ({ } code, var source) => $"{code} ({source})",
        (null, FailureStatusSources.Mapped) => "unknown (ambiguous mapping)",
        (null, FailureStatusSources.Direct) => "computed (direct)",
        _ => "unknown",
    };

    /// <summary>"validator CreateTodoListCommandValidator", "domain Colour.From", "service X.Y", "behavior X", "endpoint X.Y" or "handler".</summary>
    internal static string Origin(FailurePathInfo path) => path.Via is null ? path.Origin : $"{path.Origin} {path.Via}";

    internal static IEnumerable<CqrsRequest> RequestsWithFailures(AnalysisResult result) =>
        result.Requests.Where(r => r.FailurePaths.Count > 0).OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.FullName, StringComparer.Ordinal);
}
