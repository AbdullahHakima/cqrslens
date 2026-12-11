namespace CqrsLens;

internal sealed class JsonExceptionMapping {
    public string Failure { get; set; } = ""; public int StatusCode { get; set; }
    public string? Project { get; set; } public JsonLocation? Location { get; set; }
}
