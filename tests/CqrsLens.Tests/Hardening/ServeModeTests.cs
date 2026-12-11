using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P5.1: the <c>cqrslens --serve</c> protocol, its cancellation, and warm runs through the real CLI. Design: docs/design/serve-mode.md.</summary>
[Collection("CacheEnvTests")]
public sealed class ServeModeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>A running server over in-memory pipes.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly Thread _thread;
        public readonly ServeChannel Requests = new();
        public readonly ServeChannel Responses = new();

        public Harness(ServeSession.Executor? execute = null)
        {
            var writer = Responses.AsWriter();
            _thread = new Thread(() =>
            {
                using var session = new ServeSession(writer, TextWriter.Null, execute);
                while (!session.ShutdownRequested && Requests.ReadLine() is { } line) session.Handle(line);
                session.Stop();
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Send(object request) => Requests.Send(System.Text.Json.JsonSerializer.Serialize(request));

        public JsonObject Receive()
        {
            Assert.True(Responses.TryReceive(out var line, Wait), "no response from the server");
            return JsonNode.Parse(line)!.AsObject();
        }

        public void Dispose()
        {
            Requests.Complete();
            Assert.True(_thread.Join(Wait), "the server did not stop");
        }
    }

    private static object Run(int id, params string[] args) => new { jsonrpc = "2.0", id, method = "run", @params = new { args } };

    private static object Cancel(int id) => new { jsonrpc = "2.0", method = "$/cancelRequest", @params = new { id } };

    /// <summary>A stand-in for the CLI that blocks until its run is cancelled and records which runs started.</summary>
    private sealed class BlockingExecutor : IDisposable
    {
        public readonly List<string> Started = new();
        public readonly ManualResetEventSlim FirstStarted = new();

        public int Execute(string[] args, IReadOnlyDictionary<string, string> overlays, TextWriter stdout, TextWriter stderr, CancellationToken token)
        {
            lock (Started) Started.Add(args[0]);
            FirstStarted.Set();
            token.WaitHandle.WaitOne();
            token.ThrowIfCancellationRequested();
            return 0;
        }

        public void Dispose() => FirstStarted.Dispose();
    }

    [Fact]
    public void Initialize_ReportsProtocolAndMethods()
    {
        using var server = new Harness();
        server.Send(new { jsonrpc = "2.0", id = 1, method = "initialize" });
        var result = server.Receive()["result"]!;
        Assert.Equal(ServeSession.ProtocolVersion, result["protocol"]!.GetValue<int>());
        Assert.Equal(["initialize", "run", "$/cancelRequest", "shutdown"], result["methods"]!.AsArray().Select(m => m!.GetValue<string>()));
    }

    [Fact]
    public void RunningRun_IsCancelled_AndControlMessagesAreAnsweredMeanwhile()
    {
        using var executor = new BlockingExecutor();
        using var server = new Harness(executor.Execute);
        server.Send(Run(1, "a"));
        Assert.True(executor.FirstStarted.Wait(Wait));
        server.Send(new { jsonrpc = "2.0", id = 2, method = "initialize" });
        Assert.Equal(2, server.Receive()["id"]!.GetValue<int>());
        server.Send(Cancel(1));
        var cancelled = server.Receive();
        Assert.Equal(1, cancelled["id"]!.GetValue<int>());
        Assert.Equal(ServeSession.RequestCancelled, cancelled["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public void QueuedRun_CancelledBeforeItStarts_NeverRuns()
    {
        using var executor = new BlockingExecutor();
        using var server = new Harness(executor.Execute);
        server.Send(Run(1, "first"));
        Assert.True(executor.FirstStarted.Wait(Wait));
        server.Send(Run(2, "second"));
        server.Send(Cancel(2));
        var queued = server.Receive();
        Assert.Equal(2, queued["id"]!.GetValue<int>());
        Assert.Equal(ServeSession.RequestCancelled, queued["error"]!["code"]!.GetValue<int>());
        server.Send(Cancel(1));
        Assert.Equal(1, server.Receive()["id"]!.GetValue<int>());
        lock (executor.Started) Assert.Equal(["first"], executor.Started);
    }

    [Theory]
    [InlineData("not json", ServeSession.ParseError)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"nope"}""", ServeSession.MethodNotFound)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"run","params":{"args":"--format json"}}""", ServeSession.InvalidParams)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"run","params":{"args":["--mcp"]}}""", ServeSession.InvalidParams)]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"run","params":{"args":[".","--serve"]}}""", ServeSession.InvalidParams)]
    [InlineData("""[1,2]""", ServeSession.InvalidRequest)]
    public void BadRequests_GetJsonRpcErrors(string line, int code)
    {
        using var server = new Harness((_, _, _, _, _) => throw new InvalidOperationException("must not run"));
        server.Requests.Send(line);
        Assert.Equal(code, server.Receive()["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public void DuplicateInFlightId_IsRejected()
    {
        using var executor = new BlockingExecutor();
        using var server = new Harness(executor.Execute);
        server.Send(Run(1, "a"));
        Assert.True(executor.FirstStarted.Wait(Wait));
        server.Send(Run(1, "b"));
        Assert.Equal(ServeSession.InvalidRequest, server.Receive()["error"]!["code"]!.GetValue<int>());
        server.Send(Cancel(1));
        server.Receive();
    }

    [Fact]
    public void Shutdown_AnswersAndStopsTheLoop()
    {
        using var server = new Harness();
        server.Send(new { jsonrpc = "2.0", id = 7, method = "shutdown" });
        var response = server.Receive();
        Assert.Equal(7, response["id"]!.GetValue<int>());
        Assert.True(response.ContainsKey("result"));
    }

    [Fact]
    public void RealRuns_AreWarm_AndMatchAColdOneShotAfterAnEdit()
    {
        using var fixture = new HardeningFixture("serve-real").Project("App").File("App/PlaceOrder.cs", """
            namespace App;
            public sealed record PlaceOrderCommand(int Id) : IRequest<int>;
            public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int>
            {
                public Task<int> Handle(PlaceOrderCommand request, CancellationToken ct) => Task.FromResult(request.Id);
            }
            """);
        var warmPath = Path.Combine(fixture.Root, "warm.json");
        var coldPath = Path.Combine(fixture.Root, "cold.json");
        string[] ScanTo(string output) => [fixture.Root, "--format", "json", "-o", output, "--no-banner", "--generated-at", "2026-12-11T00:00:00Z"];

        using var server = new Harness();
        server.Send(Run(1, ScanTo(warmPath)));
        Assert.Equal(0, server.Receive()["result"]!["exitCode"]!.GetValue<int>());
        fixture.File("App/Cancel.cs", "namespace App;\npublic sealed record CancelOrderCommand(int Id) : IRequest<bool>;\n");
        server.Send(Run(2, ScanTo(warmPath)));
        var second = server.Receive()["result"]!;
        Assert.Equal(0, second["exitCode"]!.GetValue<int>());
        Assert.Contains("Report written to", second["stdout"]!.GetValue<string>());

        var previous = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
        try
        {
            Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
            Assert.Equal(0, CliRunner.Run(ScanTo(coldPath), TextWriter.Null, TextWriter.Null));
        }
        finally { Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", previous); }
        var warm = File.ReadAllText(warmPath);
        Assert.Contains("CancelOrderCommand", warm);
        Assert.Equal(File.ReadAllText(coldPath), warm);
    }

    [Fact]
    public void Initialize_AdvertisesTheOverlaysCapability()
    {
        using var server = new Harness();
        server.Send(new { jsonrpc = "2.0", id = 1, method = "initialize" });
        var result = server.Receive()["result"]!;
        Assert.Equal(1, result["protocol"]!.GetValue<int>());
        Assert.True(result["capabilities"]!["overlays"]!.GetValue<bool>());
    }

    [Fact]
    public void Run_PassesOverlaysToTheExecutor_AndRejectsMalformedOnes()
    {
        IReadOnlyDictionary<string, string>? seen = null;
        using var server = new Harness((_, overlays, _, _, _) => { seen = overlays; return 0; });
        server.Send(new { jsonrpc = "2.0", id = 1, method = "run", @params = new { args = new[] { "." }, overlays = new Dictionary<string, string> { ["/r/A.cs"] = "class A {}" } } });
        Assert.Equal(0, server.Receive()["result"]!["exitCode"]!.GetValue<int>());
        Assert.Equal("class A {}", Assert.Single(seen!).Value);

        server.Send(Run(2, "."));
        server.Receive();
        Assert.Empty(seen!);

        server.Send(new { jsonrpc = "2.0", id = 3, method = "run", @params = new { args = new[] { "." }, overlays = new { a = 1 } } });
        Assert.Equal(-32602, server.Receive()["error"]!["code"]!.GetValue<int>());
        server.Send(new { jsonrpc = "2.0", id = 4, method = "run", @params = new { args = new[] { "." }, overlays = new[] { "x" } } });
        Assert.Equal(-32602, server.Receive()["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public void RealRuns_ScanAnUnsavedBuffer_ThenTheDiskAgainOnceItIsDropped()
    {
        using var fixture = new HardeningFixture("serve-overlay").Project("App").File("App/PlaceOrder.cs", """
            namespace App;
            public sealed record PlaceOrderCommand(int Id) : IRequest<int>;
            """);
        var output = Path.Combine(fixture.Root, "r.json");
        var args = new[] { fixture.Root, "--format", "json", "-o", output, "--no-banner", "--generated-at", "2026-12-11T00:00:00Z" };
        var buffer = "namespace App;\npublic sealed record PlaceOrderCommand(int Id) : IRequest<int>;\npublic sealed record DraftOrderCommand(int Id) : IRequest<int>;\n";
        using var server = new Harness();

        server.Send(new { jsonrpc = "2.0", id = 1, method = "run", @params = new { args, overlays = new Dictionary<string, string> { [Path.Combine(fixture.Root, "App", "PlaceOrder.cs")] = buffer } } });
        Assert.Equal(0, server.Receive()["result"]!["exitCode"]!.GetValue<int>());
        Assert.Contains("DraftOrderCommand", File.ReadAllText(output));

        server.Send(Run(2, args));
        Assert.Equal(0, server.Receive()["result"]!["exitCode"]!.GetValue<int>());
        Assert.DoesNotContain("DraftOrderCommand", File.ReadAllText(output));
    }

    [Fact]
    public void CliRunner_WithACancelledToken_ThrowsInsteadOfReportingAFailure()
    {
        using var fixture = new HardeningFixture("serve-cancel").Project("App").File("App/A.cs", "namespace App; public sealed record A : IRequest<int>;");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            CliRunner.Run([fixture.Root, "--format", "json", "-o", Path.Combine(fixture.Root, "r.json")], TextWriter.Null, TextWriter.Null, cts.Token));
    }

    [Fact]
    public void Analyzer_CancelledMidScan_StopsAndCachesNothing()
    {
        using var fixture = new HardeningFixture("serve-midscan").Project("App").File("App/A.cs", "namespace App; public sealed record A : IRequest<int>;");
        using var cts = new CancellationTokenSource();
        var phases = new List<string>();
        var options = new AnalysisOptions
        {
            CancellationToken = cts.Token,
            Progress = p => { phases.Add(p.Phase); if (p.Phase == "Parsing C# files") cts.Cancel(); },
        };
        Assert.ThrowsAny<OperationCanceledException>(() => Analyzer.Analyze(fixture.Root, AnalysisMode.Text, options));
        Assert.DoesNotContain("Scan complete", phases);
        // Nothing was stored: the next scan is a miss, not a hit.
        Assert.NotEqual("Cache hit", Analyzer.Analyze(fixture.Root, AnalysisMode.Text, new AnalysisOptions()).PhaseTimings.First().Name);
    }

    [Fact]
    public void Parser_RejectsServeCombinedWithOtherArguments()
    {
        Assert.Equal(CliCommandKind.Error, CliParser.Parse(["--serve", "."]).Kind);
        Assert.True(CliParser.Parse(["--serve"]).Options!.Serve);
    }
}
