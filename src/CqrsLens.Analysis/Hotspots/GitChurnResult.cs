namespace CqrsLens;

/// <summary>The outcome of reading history: churn, or the reason there is none.</summary>
public sealed record GitChurnResult(GitChurn? Churn, string? UnavailableReason);
