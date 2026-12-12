namespace CqrsLens;

/// <summary>One way a slice can fail: an exception or failure result raised on its path, and the HTTP status a caller sees.</summary>
public sealed class FailurePathInfo {
    /// <summary>Exception simple name (<c>NotFoundException</c>) or result factory (<c>Result.NotFound</c>, <c>Error.Conflict</c>).</summary>
    public required string Failure { get; init; }

    /// <summary><c>exception</c>, <c>result</c>, <c>validation</c>, <c>framework</c> (documented framework-thrown) or <c>status</c> (returned by the endpoint).</summary>
    public required string Kind { get; init; }

    /// <summary><c>handler</c>, <c>validator</c>, <c>behavior</c>, <c>service</c> or <c>domain</c>.</summary>
    public required string Origin { get; init; }

    /// <summary>The member that raises it when it is not the handler itself, e.g. <c>DeleteContributorService.DeleteContributor</c>.</summary>
    public string? Via { get; init; }

    /// <summary>HTTP status the caller sees; null when it cannot be determined.</summary>
    public int? StatusCode { get; set; }

    /// <summary><c>mapped</c>, <c>convention</c> or <c>unmapped</c>.</summary>
    public string StatusSource { get; set; } = FailureStatusSources.Unmapped;

    /// <summary>Where the mapping that decided <see cref="StatusCode"/> lives, when it came from source.</summary>
    public SourceLocation? MappingLocation { get; set; }
    public SourceLocation? Location { get; init; }
}
