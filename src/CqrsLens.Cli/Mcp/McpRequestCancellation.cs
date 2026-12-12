namespace CqrsLens;

/// <summary>The cancellation token of the MCP request being processed on this flow; scans started for it observe it.</summary>
internal static class McpRequestCancellation {
    private static readonly AsyncLocal<CancellationToken> CurrentToken = new();
    public static CancellationToken Current => CurrentToken.Value;

    public static IDisposable Enter(CancellationToken token) {
        var previous = CurrentToken.Value;
        CurrentToken.Value = token;
        return new Scope(previous);
    }

    private sealed class Scope(CancellationToken previous) : IDisposable {
        public void Dispose() => CurrentToken.Value = previous;
    }
}
