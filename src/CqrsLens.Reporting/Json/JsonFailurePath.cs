namespace CqrsLens;

internal sealed class JsonFailurePath {
    public string Failure { get; set; } = ""; public string Kind { get; set; } = ""; public string Origin { get; set; } = "";
    public string? Via { get; set; } public int? StatusCode { get; set; } public string StatusSource { get; set; } = "";
    public JsonLocation? MappingLocation { get; set; } public JsonLocation? Location { get; set; }
}
