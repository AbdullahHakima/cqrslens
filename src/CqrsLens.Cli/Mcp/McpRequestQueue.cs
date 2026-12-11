using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CqrsLens;

/// <summary>
/// The MCP server's ordered request queue with cancellation by JSON-RPC id. Each request with an id gets its own token source; a
/// <c>notifications/cancelled</c> for an id that is queued or running cancels it. Ids are compared by their JSON text, so 1 and "1"
/// are different requests, as in JSON-RPC.
/// </summary>
internal sealed class McpRequestQueue : IDisposable {
    private readonly BlockingCollection<Entry> _queue = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);

    private sealed record Entry(string Payload, bool UseContentLength, string? Id, CancellationToken Token);

    public void Add(string payload, bool useContentLength) {
        var id = ReadId(payload);
        var token = CancellationToken.None;
        if (id is not null) {
            lock (_gate) {
                // A reused id replaces nothing: the earlier request keeps its source and the new one is not cancellable by id.
                if (!_pending.ContainsKey(id)) { var source = new CancellationTokenSource(); _pending[id] = source; token = source.Token; }
                else id = null;
            }
        }
        _queue.Add(new Entry(payload, useContentLength, id, token));
    }

    public IEnumerable<(string Payload, bool UseContentLength, string? Id, CancellationToken Token)> Consume() {
        foreach (var entry in _queue.GetConsumingEnumerable()) yield return (entry.Payload, entry.UseContentLength, entry.Id, entry.Token);
    }

    /// <summary>Forgets a processed request; true when it was cancelled, so its response must not be sent.</summary>
    public bool Finish(string? id) {
        if (id is null) return false;
        lock (_gate) {
            if (!_pending.Remove(id, out var source)) return false;
            var cancelled = source.IsCancellationRequested;
            source.Dispose();
            return cancelled;
        }
    }

    public void Cancel(string id) {
        lock (_gate) if (_pending.TryGetValue(id, out var source)) source.Cancel();
    }

    public void Complete() => _queue.CompleteAdding();

    public void Dispose() {
        _queue.Dispose();
        lock (_gate) { foreach (var source in _pending.Values) source.Dispose(); _pending.Clear(); }
    }

    /// <summary>A <c>notifications/cancelled</c> message (no id) and the JSON text of the request id it names.</summary>
    public static bool TryReadCancellation(string payload, out string requestId) {
        requestId = "";
        try {
            if (JsonNode.Parse(payload) is not JsonObject message || message.ContainsKey("id") ||
                message["method"]?.GetValueKind() != JsonValueKind.String || (string?)message["method"] != "notifications/cancelled")
                return false;
            if (message["params"] is not JsonObject parameters || parameters["requestId"] is not JsonValue id ||
                id.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number))
                return false;
            requestId = id.ToJsonString();
            return true;
        } catch (JsonException) {
            return false;
        }
    }

    private static string? ReadId(string payload) {
        try {
            return JsonNode.Parse(payload) is JsonObject { } message && message["id"] is JsonValue id &&
                id.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? id.ToJsonString() : null;
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            return null;
        }
    }
}
