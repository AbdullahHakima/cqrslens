namespace CqrsLens;

/// <summary>One production slice with its size and, when history is available, its churn.</summary>
public sealed record SliceHotspot(string Request, string FullName, string Kind, int HandlerLines, IReadOnlyList<string> Files,
    int? Commits, int? Authors, long? Score);
