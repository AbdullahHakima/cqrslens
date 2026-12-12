using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CqrsLens;

/// <summary>
/// Protocol state for <c>--serve</c>. <see cref="Handle"/> never blocks on work: runs are queued and execute one at a time, while
/// <c>$/cancelRequest</c>, <c>initialize</c> and <c>shutdown</c> are answered at once.
/// </summary>
internal sealed class ServeSession : IDisposable {
    internal const int ProtocolVersion = 1;
    internal const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, InternalError = -32603,
        RequestCancelled = -32800;

    /// <summary>Options that start another process-level mode or only print, which make no sense inside a run.</summary>
    private static readonly HashSet<string> RejectedRunArguments = new(StringComparer.Ordinal) { "--mcp", "--serve", "--help", "-h", "--version" };

    /// <param name="overlays">Unsaved editor buffers sent with the run (path → text); empty when none.</param>
    internal delegate int Executor(string[] args, IReadOnlyDictionary<string, string> overlays, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken);

    private readonly TextWriter _protocol;
    private readonly TextWriter _log;
    private readonly Executor _execute;
    private readonly object _writeGate = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    public ServeSession(TextWriter protocol, TextWriter log, Executor? execute = null) {
        _protocol = protocol;
        _log = log;
        _execute = execute ?? ((args, overlays, stdout, stderr, token) => CliRunner.Run(args, stdout, stderr, overlays, token));
    }

    public bool ShutdownRequested { get; private set; }

    public void Handle(string line) {
        if (string.IsNullOrWhiteSpace(line)) return;
        JsonObject request;
        try {
            if (JsonNode.Parse(line) is not JsonObject parsed) { WriteError(null, InvalidRequest, "Expected a JSON-RPC request object."); return; }
            request = parsed;
        } catch (JsonException ex) { WriteError(null, ParseError, $"Invalid JSON: {ex.Message}"); return; }

        var id = request["id"]?.DeepClone();
        var method = request["method"] is JsonValue m && m.TryGetValue<string>(out var name) ? name : null;
        var parameters = request["params"] as JsonObject;
        if (method is null) { WriteError(id, InvalidRequest, "Missing \"method\"."); return; }
        switch (method) {
            case "initialize":
                if (id is not null) WriteResult(id, new JsonObject {
                    ["protocol"] = ProtocolVersion, ["version"] = ToolInfo.Version,
                    ["methods"] = new JsonArray("initialize", "run", "$/cancelRequest", "shutdown"),
                    // Additive to protocol 1: `run` accepts params.overlays.
                    ["capabilities"] = new JsonObject { ["overlays"] = true },
                });
                break;
            case "$/cancelRequest":
                if (parameters?["id"] is { } target && _pending.TryGetValue(Key(target), out var cts)) cts.Cancel();
                break;
            case "shutdown":
                ShutdownRequested = true;
                if (id is not null) WriteResult(id, null);
                break;
            case "run":
                StartRun(id, parameters);
                break;
            default:
                if (id is not null) WriteError(id, MethodNotFound, $"Unknown method '{method}'.");
                break;
        }
    }

    private void StartRun(JsonNode? id, JsonObject? parameters) {
        // A run without an id could never be cancelled or answered.
        if (id is null) return;
        if (parameters?["args"] is not JsonArray rawArgs || rawArgs.Any(a => a is not JsonValue v || !v.TryGetValue<string>(out _))) {
            WriteError(id, InvalidParams, "run needs params.args: an array of strings, as for a one-shot cqrslens invocation.");
            return;
        }
        var args = rawArgs.Select(a => a!.GetValue<string>()).ToArray();
        var overlays = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters["overlays"] is { } rawOverlays) {
            if (rawOverlays is not JsonObject overlayObject || overlayObject.Any(kv => kv.Value is not JsonValue v || !v.TryGetValue<string>(out _))) {
                WriteError(id, InvalidParams, "run params.overlays must be an object of absolute file path -> buffer text.");
                return;
            }
            foreach (var (path, text) in overlayObject) overlays[path] = text!.GetValue<string>();
        }
        if (args.FirstOrDefault(RejectedRunArguments.Contains) is { } rejected) {
            WriteError(id, InvalidParams, $"'{rejected}' cannot be used inside a run.");
            return;
        }
        var key = Key(id);
        var cts = new CancellationTokenSource();
        if (!_pending.TryAdd(key, cts)) {
            cts.Dispose();
            WriteError(id, InvalidRequest, $"Request id {key} is already in flight.");
            return;
        }
        Task? task = null;
        task = Task.Run(async () => {
            try {
                await ExecuteRun(id, args, overlays, cts.Token).ConfigureAwait(false);
            } finally {
                _pending.TryRemove(key, out _);
                cts.Dispose();
                if (task is not null) _inFlight.TryRemove(task, out _);
            }
        });
        _inFlight.TryAdd(task, 0);
        if (task.IsCompleted) _inFlight.TryRemove(task, out _);
    }

    private async Task ExecuteRun(JsonNode id, string[] args, IReadOnlyDictionary<string, string> overlays, CancellationToken token) {
        try {
            await _runGate.WaitAsync(token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            WriteError(id, RequestCancelled, "Cancelled before it started.");
            return;
        }
        try {
            var watch = Stopwatch.StartNew();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exitCode = _execute(args, overlays, stdout, stderr, token);
            WriteResult(id, new JsonObject {
                ["exitCode"] = exitCode, ["stdout"] = stdout.ToString(), ["stderr"] = stderr.ToString(), ["elapsedMs"] = watch.ElapsedMilliseconds,
            });
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            WriteError(id, RequestCancelled, "Cancelled.");
        } catch (Exception ex) {
            lock (_writeGate) _log.WriteLine($"serve: run failed: {ex}");
            WriteError(id, InternalError, ex.Message);
        } finally {
            _runGate.Release();
        }
    }

    /// <summary>Cancels every pending run and waits for them to answer.</summary>
    public void Stop() {
        foreach (var cts in _pending.Values) {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        Task.WaitAll(_inFlight.Keys.ToArray());
    }

    private static string Key(JsonNode id) => id.ToJsonString();

    private void WriteResult(JsonNode id, JsonNode? result) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });

    private void WriteError(JsonNode? id, int code, string message) => Write(new JsonObject {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });

    private void Write(JsonObject message) {
        var line = message.ToJsonString();
        lock (_writeGate) {
            _protocol.WriteLine(line);
            _protocol.Flush();
        }
    }

    public void Dispose() => _runGate.Dispose();
}
