namespace CqrsLens;

/// <summary>A failure → HTTP status mapping declared in source (exception handler, middleware switch, result-to-HTTP extension).</summary>
public sealed class ExceptionMappingInfo {
    /// <summary>Exception simple name, <c>Result.X</c> (Ardalis <c>ResultStatus.X</c>) or <c>Error.X</c> (ErrorOr <c>ErrorType.X</c>).</summary>
    public required string Failure { get; init; }
    public required int StatusCode { get; init; }
    public string? ProjectName { get; init; }
    public SourceLocation? Location { get; init; }
}
