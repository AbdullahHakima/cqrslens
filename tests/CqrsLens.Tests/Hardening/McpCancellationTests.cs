using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P7.4: <c>notifications/cancelled</c> stops a queued or running MCP request, which then gets no response.</summary>
public sealed class McpCancellationTests
{
    private static string Ping(int id) => $$"""{"jsonrpc":"2.0","id":{{id}},"method":"ping"}""";
    private static string Cancel(object id) =>
        "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":" + (id is string s ? "\"" + s + "\"" : id) + ",\"reason\":\"user\"}}";

    private static int[] ResponseIds(StringWriter stdout) =>
        stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!["id"]!.GetValue<int>()).ToArray();

    [Fact]
    public async Task QueuedRequest_IsDroppedWhenCancelled_OthersAreAnsweredInOrder()
    {
        using var stdin = new QueueReader();
        using var stdout = new StringWriter();
        using var firstRunning = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var server = Task.Run(() => McpServer.Run(new CliOptions { Mcp = true }, stdin, stdout, new StringWriter(), id => {
            if (id == "1") { firstRunning.Set(); release.Wait(TimeSpan.FromSeconds(30)); }
        }));
        stdin.WriteLine(Ping(1));
        Assert.True(firstRunning.Wait(TimeSpan.FromSeconds(30)));
        stdin.WriteLine(Ping(2));
        stdin.WriteLine(Cancel(2));
        stdin.WriteLine(Cancel(99)); // unknown ids are ignored
        stdin.WriteLine(Cancel("3")); // "3" is not 3
        stdin.WriteLine(Ping(3));
        stdin.WaitUntilDrained();
        release.Set();
        stdin.Complete();
        Assert.Equal(0, await server.WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(new[] { 1, 3 }, ResponseIds(stdout));
    }

    [Fact]
    public async Task RunningToolCall_IsCancelled_AndGetsNoResponse()
    {
        using var fx = new HardeningFixture("mcp-cancel");
        fx.Project("App").File("App/A.cs", """
            namespace App;
            public sealed record PlaceOrder : IRequest;
            public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrder> { public Task Handle(PlaceOrder r, CancellationToken ct) => Task.CompletedTask; }
            """);
        using var stdin = new QueueReader();
        using var stdout = new StringWriter();
        using var running = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var server = Task.Run(() => McpServer.Run(new CliOptions { Path = fx.Root, Mcp = true }, stdin, stdout, new StringWriter(), id => {
            if (id == "1") { running.Set(); release.Wait(TimeSpan.FromSeconds(30)); }
        }));
        stdin.WriteLine("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_architecture_dna","arguments":{}}}""");
        Assert.True(running.Wait(TimeSpan.FromSeconds(30)));
        stdin.WriteLine(Cancel(1));
        stdin.WriteLine("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_architecture_dna","arguments":{}}}""");
        stdin.WaitUntilDrained();
        release.Set();
        stdin.Complete();
        await server.WaitAsync(TimeSpan.FromSeconds(60));

        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { 2 }, ResponseIds(stdout));
        Assert.Contains("1 request(s)", lines[0]);
    }

    [Fact]
    public void ScanProvider_ObservesTheRequestToken()
    {
        using var fx = new HardeningFixture("mcp-cancel-scan");
        fx.Project("App").File("App/A.cs", "namespace App; public sealed record PlaceOrder : IRequest;");
        using var source = new CancellationTokenSource();
        source.Cancel();
        using (McpRequestCancellation.Enter(source.Token))
            Assert.ThrowsAny<OperationCanceledException>(() => McpScanProvider.GetOrRun(fx.Root, null, new CliOptions { Mcp = true }, new McpScanCache()));
        Assert.NotNull(McpScanProvider.GetOrRun(fx.Root, null, new CliOptions { Mcp = true }, new McpScanCache()));
    }

    /// <summary>A blocking stdin: <see cref="Read"/> waits for written text; <see cref="WaitUntilDrained"/> returns once the server has
    /// consumed everything written and asked for more, so every earlier message has been handled by the reading loop.</summary>
    private sealed class QueueReader : TextReader
    {
        private readonly BlockingCollection<char> _chars = new();
        private readonly ManualResetEventSlim _drained = new();
        public void WriteLine(string line) { _drained.Reset(); foreach (var c in line + "\n") _chars.Add(c); }
        public void Complete() => _chars.CompleteAdding();
        public void WaitUntilDrained() => Assert.True(_drained.Wait(TimeSpan.FromSeconds(30)));
        public override int Peek() => throw new NotSupportedException("the server only peeks after \\r");
        public override int Read()
        {
            if (_chars.TryTake(out var c)) return c;
            _drained.Set();
            try { return _chars.Take(); } catch (InvalidOperationException) { return -1; }
        }
        protected override void Dispose(bool disposing) { if (disposing) { _chars.Dispose(); _drained.Dispose(); } base.Dispose(disposing); }
    }
}
