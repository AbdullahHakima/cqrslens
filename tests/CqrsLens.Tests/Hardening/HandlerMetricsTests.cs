using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>R3: handler metrics from syntax, and opt-in threshold checks. Design: docs/design/handler-metrics.md.</summary>
public sealed class HandlerMetricsTests
{
    private const string Shapes = """
        namespace App;
        public sealed record PlaceOrderCommand(int Id, string? Coupon) : IRequest<int>;
        public sealed record PingQuery : IRequest<int>;
        public sealed record OrderPlaced(int Id) : INotification;
        public interface IOrders { Order? Find(int id); }
        public interface IClock { }
        public sealed class Order { public bool Paid { get; set; } }
        """;

    private const string PlaceOrderHandler = """
        namespace App;
        public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int>
        {
            // Comments and blank lines are not code.

            private readonly IOrders _orders;
            public PlaceOrderHandler(IOrders orders, IClock clock, ILogger<PlaceOrderHandler> logger) { _orders = orders; }

            public async Task<int> Handle(PlaceOrderCommand request, CancellationToken ct)
            {
                var order = _orders.Find(request.Id) ?? throw new InvalidOperationException();
                if (order.Paid && request.Coupon is not null) return 0;
                foreach (var c in request.Coupon ?? "") { }
                try { } catch (Exception) { }
                return request.Id switch { 0 => 1, 1 => 2, _ => 3 };
            }
            private sealed class Nested { }
        }
        """;

    private const string OtherHandlers = """
        namespace App;
        public sealed class PingHandler(IOrders orders, IClock clock) : IRequestHandler<PingQuery, int>
        {
            public Task<int> Handle(PingQuery request, CancellationToken ct) => Task.FromResult(orders is null ? 0 : 1);
        }
        public sealed class OrderPlacedHandler : INotificationHandler<OrderPlaced>
        {
            public Task Handle(OrderPlaced notification, CancellationToken ct) => Task.CompletedTask;
        }
        """;

    private static HardeningFixture Fixture(string name, string? config = null)
    {
        var fx = new HardeningFixture(name);
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Shapes.cs", Shapes).File("App/PlaceOrderHandler.cs", PlaceOrderHandler).File("App/OtherHandlers.cs", OtherHandlers);
        if (config is not null) fx.File(ConfigurationLoader.FileName, config);
        return fx;
    }

    private static HandlerMetrics? Metrics(AnalysisResult result, string handler) => result.Handlers.Single(h => h.Name == handler).Metrics;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Metrics_CountCodeLinesDependenciesFanOutAndComplexity(AnalysisMode mode)
    {
        using var fx = Fixture($"metrics-{mode}");
        var result = Analyzer.Analyze(fx.Root, mode);

        // 14 code lines (comment and blank lines skipped); 3 constructor parameters; PlaceOrderCommand, IOrders and IClock
        // (ILogger is not source-declared, Nested and the handler are its own); Handle = 1 + ?? + if + && + foreach + ?? + catch + 2 arms.
        // Framework fan-out (Roslyn only): IRequestHandler<,> (shim), Task<T>, CancellationToken, InvalidOperationException and Exception;
        // ILogger<T> has no reference or shim, so it does not bind and is not counted.
        int? Framework(int count) => mode == AnalysisMode.Roslyn ? count : null;
        Assert.Equal(new HandlerMetrics(14, 3, 3, 9, "Handle", Framework(5)), Metrics(result, "PlaceOrderHandler"));
        // A primary constructor counts as the constructor; a single ?: gives 2. Framework: IRequestHandler<,>, Task<T>, CancellationToken, Task.
        Assert.Equal(new HandlerMetrics(4, 2, 3, 2, "Handle", Framework(4)), Metrics(result, "PingHandler"));
        Assert.Equal(new HandlerMetrics(4, 0, 1, 1, "Handle", Framework(3)), result.NotificationHandlers.Single().Metrics);
    }

    [Fact]
    public void Thresholds_AreOptInAndHonourRuleSeverities()
    {
        using var fx = Fixture("metrics-thresholds");
        fx.Project("App.Tests", extraItems: """<PackageReference Include="xunit" Version="2.9.0" /><ProjectReference Include="../App/App.csproj" />""")
          .File("App.Tests/FakeHandler.cs", """
              namespace App.Tests;
              public sealed record FakeQuery : IRequest<int>;
              public sealed class FakeHandler(App.IOrders a, App.IClock b, object c, object d) : IRequestHandler<FakeQuery, int>
              {
                  public Task<int> Handle(FakeQuery request, CancellationToken ct) => Task.FromResult(a is null ? 0 : b is null ? 1 : 2);
              }
              """);

        var unconfigured = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        Assert.DoesNotContain(unconfigured.Checks, c => MetricThresholdChecks.Codes.Contains(c.Code));

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions {
            MetricThresholds = new MetricThresholds { MaxHandlerLines = 14, MaxConstructorDependencies = 2, MaxFanOut = 3, MaxCyclomaticComplexity = 5 },
            RuleSeverities = new Dictionary<string, CheckSeverity?>(StringComparer.OrdinalIgnoreCase) { [MetricThresholdChecks.HandlerTooComplexCode] = CheckSeverity.Error },
        });

        var findings = result.Checks.Where(c => MetricThresholdChecks.Codes.Contains(c.Code))
            .Select(c => (c.Severity, c.Code, c.Target)).OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        // Limits are inclusive (14 lines, fan-out 3 pass); the test-project handler exceeds the dependency limit but is never checked.
        Assert.Equal([
            (CheckSeverity.Error, MetricThresholdChecks.HandlerTooComplexCode, "App.PlaceOrderHandler"),
            (CheckSeverity.Warning, MetricThresholdChecks.HandlerTooManyDependenciesCode, "App.PlaceOrderHandler"),
        ], findings);
        Assert.Contains("cyclomatic complexity 9 in `Handle` (limit 5)", result.Checks.Single(c => c.Code == MetricThresholdChecks.HandlerTooComplexCode).Message);
    }

    [Fact]
    public void Configuration_ParsesMetricsAndRejectsNonPositiveLimits()
    {
        using var fx = new HardeningFixture("metrics-config");
        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "maxHandlerLines": 150, "maxCyclomaticComplexity": 10 }, "rules": { "HandlerTooLong": "error" } }""");
        var settings = ConfigurationLoader.Load(fx.Root);
        Assert.Equal(new MetricThresholds { MaxHandlerLines = 150, MaxCyclomaticComplexity = 10 }, settings.MetricThresholds);
        Assert.Equal(CheckSeverity.Error, settings.RuleSeverities[MetricThresholdChecks.HandlerTooLongCode]);

        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "maxFanOut": 0 } }""");
        Assert.Contains("metrics.maxFanOut must be a positive whole number", Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(fx.Root)).Message);
        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "maxComplexity": 3 } }""");
        Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(fx.Root));
    }

    [Fact]
    public void Metrics_AppearInJsonMarkdownAgentAndMcp()
    {
        using var fx = Fixture("metrics-surfaces", """{ "metrics": { "maxCyclomaticComplexity": 5 } }""");
        var settings = ConfigurationLoader.Load(fx.Root);
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { MetricThresholds = settings.MetricThresholds });

        var json = JsonNode.Parse(JsonReportGenerator.Generate(result))!;
        var metrics = json["handlers"]!.AsArray().Single(h => h!["name"]!.GetValue<string>() == "PlaceOrderHandler")!["metrics"]!;
        Assert.Equal(9, metrics["cyclomaticComplexity"]!.GetValue<int>());
        Assert.Equal("Handle", metrics["mostComplexMember"]!.GetValue<string>());
        Assert.NotNull(json["notificationHandlers"]![0]!["metrics"]);

        var markdown = ReportGenerator.Generate(result);
        Assert.Contains("## Handler Metrics", markdown);
        Assert.Contains("Limits: complexity ≤ 5.", markdown);
        Assert.Contains("| PlaceOrderHandler | 14 | 3 | 3 | 9 (Handle) | ⚠ complexity | App/PlaceOrderHandler.cs:2:", markdown);
        Assert.Contains("- **Metrics**: 14 lines · 3 constructor dependencies · fan-out 3 · complexity 9 (Handle) ⚠ over limit: complexity",
            AgentReportGenerator.Generate(result, "PlaceOrder"));

        var call = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"trace_slice","arguments":{"query":"PlaceOrder","format":"json"}}}""" + "\n";
        using var stdout = new StringWriter();
        McpServer.Run(new CliOptions { Path = fx.Root, Mcp = true }, new StringReader(call), stdout, new StringWriter());
        var text = JsonNode.Parse(stdout.ToString())!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Matches("\"cyclomaticComplexity\":\\s*9", text);
    }
}
