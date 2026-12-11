namespace CqrsLens;

/// <summary>How a failure path's HTTP status was decided.</summary>
public static class FailureStatusSources {
    /// <summary>A key → status mapping found in the scanned source.</summary>
    public const string Mapped = "mapped";

    /// <summary>A well-known library default; no mapping was found in source.</summary>
    public const string Convention = "convention";

    /// <summary>No mapping and no convention: an exception surfaces as an unhandled 500; a result's status is unknown.</summary>
    public const string Unmapped = "unmapped";

    /// <summary>The endpoint returns the status itself (<c>TypedResults.NotFound()</c>, <c>Problem(statusCode: 409)</c>); P5.3.</summary>
    public const string Direct = "direct";
}
