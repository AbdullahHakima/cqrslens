using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P5.2: metrics for services, entities, aggregate roots, endpoint classes, controllers and DbContexts. Design: docs/design/component-metrics.md.</summary>
public sealed class ComponentMetricsTests
{
    private const string Domain = """
        namespace App.Domain;
        public abstract class Entity<TKey> { public TKey Id { get; protected set; } = default!; }
        public abstract class AggregateRoot<TKey> : Entity<TKey> { }
        public sealed class Order : AggregateRoot<int>
        {
            private readonly List<OrderLine> _lines = new();
            public Order(int customerId, string? note) { CustomerId = customerId; }
            public int CustomerId { get; private set; }
            public void AddLine(int productId, int quantity)
            {
                if (quantity <= 0 || productId <= 0) throw new ArgumentException("bad line");
                _lines.Add(new OrderLine(productId, quantity));
            }
        }
        public sealed class OrderLine : Entity<int>
        {
            public OrderLine(int productId, int quantity) { ProductId = productId; Quantity = quantity; }
            public int ProductId { get; } public int Quantity { get; }
        }
        public sealed class Money { public decimal Amount { get; init; } }
        """;

    private const string Infrastructure = """
        using App.Domain;
        using Microsoft.EntityFrameworkCore;
        namespace App.Data;
        public interface IAppDb { DbSet<Order> Orders { get; } }
        public sealed class AppDb : DbContext, IAppDb
        {
            public AppDb(DbContextOptions<AppDb> options) : base(options) { }
            public DbSet<Order> Orders => Set<Order>();
        }
        public interface IOrderService { Task<int> PlaceAsync(int customerId); }
        public sealed class OrderService(IAppDb db, TimeProvider clock) : IOrderService
        {
            public async Task<int> PlaceAsync(int customerId)
            {
                var order = new Order(customerId, null);
                return customerId > 0 ? order.CustomerId : await Task.FromResult(0);
            }
        }
        """;

    private const string Web = """
        using App.Data;
        using Microsoft.AspNetCore.Mvc;
        namespace App.Web;
        [ApiController]
        [Route("api/orders")]
        public sealed class OrdersController : ControllerBase
        {
            private readonly IOrderService _orders;
            public OrdersController(IOrderService orders) { _orders = orders; }
            [HttpPost]
            public async Task<IActionResult> Place(int customerId) => Ok(await _orders.PlaceAsync(customerId));
        }
        public static class PingApi
        {
            public static IEndpointRouteBuilder MapPing(this IEndpointRouteBuilder app)
            {
                app.MapGet("/ping", () => "pong");
                return app;
            }
        }
        """;

    private const string Slice = """
        namespace App.Web;
        public sealed record PingQuery : IRequest<int>;
        public interface IPingHandler { }
        public sealed class PingHandler : IRequestHandler<PingQuery, int>, IPingHandler
        {
            public Task<int> Handle(PingQuery request, CancellationToken ct) => Task.FromResult(1);
        }
        """;

    private static HardeningFixture Fixture(string name, string? config = null)
    {
        var fx = new HardeningFixture(name);
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Domain.cs", Domain).File("App/Infrastructure.cs", Infrastructure).File("App/Web.cs", Web).File("App/Slice.cs", Slice);
        if (config is not null) fx.File(ConfigurationLoader.FileName, config);
        return fx;
    }

    /// <summary>Everything but the framework fan-out, which only Roslyn mode sets.</summary>
    private static string Describe(ComponentMetricsInfo c) =>
        $"{c.Kind} {c.FullName} {c.Location?.File}:{c.Location?.Line} {c.Metrics.Lines}/{c.Metrics.ConstructorDependencies}/{c.Metrics.FanOut}/{c.Metrics.CyclomaticComplexity}/{c.Metrics.MostComplexMember}";

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void EachKindIsMeasuredOnceWithTheMostSpecificKind(AnalysisMode mode)
    {
        using var fx = Fixture($"component-metrics-{mode}");
        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(string.Join("\n", new[] {
            // Expression-bodied Orders ties the constructor at 1 and a non-constructor member is named, as for handlers.
            // Fan-out counts source types only: IAppDb and Order here; DbContext, DbSet and TimeProvider are not source-declared.
            "DbContext App.Data.AppDb App/Infrastructure.cs:5 5/1/2/1/Orders",
            "Service App.Data.OrderService App/Infrastructure.cs:11 8/2/3/2/PlaceAsync",
            // AddLine = 1 + if + ||. The base classes themselves are abstract and not listed.
            "AggregateRoot App.Domain.Order App/Domain.cs:4 11/2/2/3/AddLine",
            "Entity App.Domain.OrderLine App/Domain.cs:15 5/2/1/1/ProductId",
            // Attribute lines belong to the declaration, so they count as code lines.
            "Controller App.Web.OrdersController App/Web.cs:6 9/1/1/1/Place",
            "Endpoint App.Web.PingApi App/Web.cs:13 8/0/0/1/MapPing",
            // PingHandler implements IPingHandler, so it is a resolved service too; handlers are never listed here.
        }.OrderBy(s => s.Split(' ')[1], StringComparer.Ordinal)), string.Join("\n", result.ComponentMetrics.Select(Describe)));
    }

    /// <summary>P7.4: a partial type is one component measured over all its declarations in the project, in both modes.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void PartialTypes_AreMeasuredOverAllTheirDeclarations(AnalysisMode mode)
    {
        using var fx = new HardeningFixture($"component-metrics-partial-{mode}");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Contracts.cs", """
              namespace App.Reports;
              public interface IReportService { int Count(); }
              public interface IClock { DateTime Now { get; } }
              public interface IStore { int Size { get; } }
              public sealed class Money { public decimal Amount { get; init; } }
              """)
          .File("App/ReportService.cs", """
              namespace App.Reports;
              public partial class ReportService : IReportService
              {
                  private readonly IStore _store;
                  public ReportService(IClock clock, IStore store) { _store = store; }
                  public int Count() => _store.Size;
              }
              """)
          .File("App/ReportService.Rules.cs", """
              namespace App.Reports;
              public partial class ReportService
              {
                  private sealed class Row { }
                  public int Score(int x)
                  {
                      if (x > 0 && x < 5) return x;
                      throw new ArgumentException("x");
                  }
                  private Money Price() => new Money();
                  private Row First() => new Row();
              }
              """)
          .File("App/ReportService.Designer.cs", """
              namespace App.Reports;
              public partial class ReportService
              {
                  private int Layout(int a) { if (a > 1) { if (a > 2) { if (a > 3) return 3; } } return 0; }
              }
              """)
          .Project("Copy/App")
          .File("Copy/App/ReportService.Extra.cs", """
              namespace App.Reports;
              public partial class ReportService
              {
                  private int Other(int a) { if (a > 1) { if (a > 2) { if (a > 3) return 3; } } return 0; }
              }
              """)
          .File("App/Ping.cs", """
              namespace App.Reports;
              public sealed record PingQuery : IRequest<int>;
              public sealed partial class PingHandler : IRequestHandler<PingQuery, int>
              {
                  public Task<int> Handle(PingQuery request, CancellationToken ct) => Task.FromResult(Check(1));
              }
              """)
          .File("App/Ping.Check.cs", """
              namespace App.Reports;
              public sealed partial class PingHandler
              {
                  private static int Check(int value) => value > 0 ? value : throw new InvalidOperationException();
              }
              """);
        var result = Analyzer.Analyze(fx.Root, mode);

        var service = Assert.Single(result.ComponentMetrics, c => c.Name == "ReportService");
        // 6 + 11 code lines; Score = 1 + if + && beats Count; fan-out IReportService, IStore, IClock, Money (Row is nested in a part).
        // The designer part (complexity 4) and the same-named type in the other App project are not added.
        Assert.Equal("Service App.Reports.ReportService App/ReportService.cs:2 17/2/4/3/Score", Describe(service));
        var handler = Assert.Single(result.Handlers).Metrics!;
        // 4 + 4 lines; Check (1 + ?:) is in the other part.
        Assert.Equal((8, 2, "Check"), (handler.Lines, handler.CyclomaticComplexity, handler.MostComplexMember));
        if (mode == AnalysisMode.Roslyn)
        {
            // The first part references source types only; ArgumentException comes from the second part.
            Assert.Equal(1, service.Metrics.FrameworkFanOut);
            // IRequestHandler<,> (shim), Task<T>, Task, CancellationToken, and InvalidOperationException from the second part.
            Assert.Equal(5, handler.FrameworkFanOut);
        }
    }

    [Fact]
    public void JsonReport_ListsComponentMetricsWithKindAndLocation()
    {
        using var fx = Fixture("component-metrics-json");
        var json = JsonNode.Parse(JsonReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Text)))!;
        var order = json["componentMetrics"]!.AsArray().Single(c => (string?)c!["name"] == "Order")!;
        Assert.Equal("aggregateRoot", (string?)order["kind"]);
        Assert.Equal("App.Domain.Order", (string?)order["fullName"]);
        Assert.Equal("App", (string?)order["project"]);
        Assert.Equal("App/Domain.cs", (string?)order["location"]!["file"]);
        Assert.Equal(11, (int)order["metrics"]!["lines"]!);
        Assert.Equal("AddLine", (string?)order["metrics"]!["mostComplexMember"]);
        Assert.Equal(new[] { "aggregateRoot", "controller", "dbContext", "endpoint", "entity", "service" },
            json["componentMetrics"]!.AsArray().Select(c => (string)c!["kind"]!).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void JsonReport_OmitsTheSectionWhenNothingIsMeasured()
    {
        using var fx = new HardeningFixture("component-metrics-empty");
        fx.Project("App").File("App/Slice.cs", Slice);
        var json = JsonNode.Parse(JsonReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Text)))!;
        Assert.Null(json["componentMetrics"]);
    }

    [Fact]
    public void FrameworkFanOut_IsSetOnlyInRoslynModeAndLeavesTheOtherNumbersAlone()
    {
        using var fx = Fixture("component-metrics-framework");
        var text = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        using var fx2 = Fixture("component-metrics-framework-roslyn");
        var roslyn = Analyzer.Analyze(fx2.Root, AnalysisMode.Roslyn);

        Assert.All(text.ComponentMetrics, c => Assert.Null(c.Metrics.FrameworkFanOut));
        Assert.Equal(text.ComponentMetrics.Select(Describe), roslyn.ComponentMetrics.Select(Describe));
        var framework = roslyn.ComponentMetrics.ToDictionary(c => c.Name, c => c.Metrics.FrameworkFanOut);
        // DbContext, DbContextOptions<T> and DbSet<T> bind to the EF shims; Set<Order>() is a method, not a type.
        Assert.Equal(3, framework["AppDb"]);
        // TimeProvider, Task<T> and Task (Task.FromResult); int and string are keyword types; IAppDb and Order are source types.
        Assert.Equal(3, framework["OrderService"]);
        // List<T> and ArgumentException; List<OrderLine> counts as its definition once.
        Assert.Equal(2, framework["Order"]);
        Assert.Equal(0, framework["OrderLine"]);
        // Only Task<T>: ControllerBase, IActionResult and the MVC attributes are package types with no reference, so the count is a lower bound.
        Assert.Equal(1, framework["OrdersController"]);
        Assert.Equal(0, framework["PingApi"]);
    }

    [Fact]
    public void FrameworkFanOut_AppearsInJsonOnlyInRoslynMode()
    {
        using var fx = Fixture("component-metrics-framework-json");
        var text = JsonNode.Parse(JsonReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Text)))!;
        var roslyn = JsonNode.Parse(JsonReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn)))!;
        JsonNode Service(JsonNode json) => json["componentMetrics"]!.AsArray().Single(c => (string?)c!["name"] == "OrderService")!["metrics"]!;
        Assert.Null(Service(text)["frameworkFanOut"]);
        Assert.Equal(3, (int)Service(roslyn)["frameworkFanOut"]!);
        Assert.Equal(4, (int)roslyn["handlers"]!.AsArray().Single()!["metrics"]!["frameworkFanOut"]!);
    }

    [Fact]
    public void RoslynCompilation_IsReleasedWhenTheAnalysisEnds()
    {
        using var fx = Fixture("component-metrics-release");
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn);
        Assert.Null(RoslynSemanticContext.Take(result));
    }

    [Fact]
    public void Thresholds_AreOptInPerGroupInclusiveAndSkipTestProjects()
    {
        using var fx = Fixture("component-metrics-thresholds");
        fx.Project("App.Tests", extraItems: """<PackageReference Include="xunit" Version="2.9.0" /><ProjectReference Include="../App/App.csproj" />""")
          .File("App.Tests/Fakes.cs", """
              namespace App.Tests;
              public interface IFakeClock { DateTime Now { get; } }
              public sealed class FakeClock : IFakeClock
              {
                  public DateTime Now => DateTime.UnixEpoch;
              }
              """);

        var unconfigured = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        Assert.Contains(unconfigured.ComponentMetrics, c => c.Name == "FakeClock");
        Assert.DoesNotContain(unconfigured.Checks, c => MetricThresholdChecks.Codes.Contains(c.Code));

        // Run on the same root right after: the limits are part of the cache key, so the cached result must not be reused.
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions {
            MetricThresholds = new MetricThresholds {
                Service = new ComponentMetricLimits { MaxLines = 1 },
                Entity = new ComponentMetricLimits { MaxCyclomaticComplexity = 2 },
                Endpoint = new ComponentMetricLimits { MaxConstructorDependencies = 1 },
                DbContext = new ComponentMetricLimits { MaxFanOut = 1 },
            },
            RuleSeverities = new Dictionary<string, CheckSeverity?>(StringComparer.OrdinalIgnoreCase) { [MetricThresholdChecks.ComponentHighFanOutCode] = CheckSeverity.Error },
        });

        var findings = result.Checks.Where(c => MetricThresholdChecks.Codes.Contains(c.Code))
            .Select(c => (c.Severity, c.Code, c.Target)).OrderBy(c => c.Code, StringComparer.Ordinal).ThenBy(c => c.Target, StringComparer.Ordinal).ToList();
        // OrdersController takes exactly 1 parameter (inclusive, passes); FakeClock is over the service limit but in a test project.
        // No handler limit is set, so PingHandler is never checked.
        Assert.Equal([
            (CheckSeverity.Error, MetricThresholdChecks.ComponentHighFanOutCode, "App.Data.AppDb"),
            (CheckSeverity.Warning, MetricThresholdChecks.ComponentTooComplexCode, "App.Domain.Order"),
            (CheckSeverity.Warning, MetricThresholdChecks.ComponentTooLongCode, "App.Data.OrderService"),
        ], findings);
        Assert.Equal("Aggregate root `App.Domain.Order` has cyclomatic complexity 3 in `AddLine` (limit 2).",
            result.Checks.Single(c => c.Code == MetricThresholdChecks.ComponentTooComplexCode).Message);
        Assert.Equal("App/Domain.cs", result.Checks.Single(c => c.Code == MetricThresholdChecks.ComponentTooComplexCode).Location?.File);
    }

    [Fact]
    public void Configuration_ParsesComponentLimitsAndRejectsBadOnes()
    {
        using var fx = new HardeningFixture("component-metrics-config");
        fx.File(ConfigurationLoader.FileName, """
            { "metrics": { "maxHandlerLines": 150, "components": { "service": { "maxLines": 300, "maxFanOut": 20 }, "dbContext": { "maxLines": 500 } } },
              "rules": { "ComponentTooLong": "error" } }
            """);
        var settings = ConfigurationLoader.Load(fx.Root);
        Assert.Equal(new MetricThresholds {
            MaxHandlerLines = 150,
            Service = new ComponentMetricLimits { MaxLines = 300, MaxFanOut = 20 },
            DbContext = new ComponentMetricLimits { MaxLines = 500 },
        }, settings.MetricThresholds);
        Assert.Equal(CheckSeverity.Error, settings.RuleSeverities[MetricThresholdChecks.ComponentTooLongCode]);
        Assert.Same(settings.MetricThresholds.Service, settings.MetricThresholds.LimitsFor(ComponentKind.Service));
        Assert.Null(settings.MetricThresholds.LimitsFor(ComponentKind.Controller));

        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "components": { "entity": { "maxCyclomaticComplexity": 0 } } } }""");
        Assert.Contains("metrics.components.entity.maxCyclomaticComplexity must be a positive whole number",
            Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(fx.Root)).Message);
        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "components": { "repository": { "maxLines": 3 } } } }""");
        Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(fx.Root));
        fx.File(ConfigurationLoader.FileName, """{ "metrics": { "components": { "service": { "maxHandlerLines": 3 } } } }""");
        Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(fx.Root));
    }

    [Theory]
    [InlineData("service")]
    [InlineData("entity")]
    [InlineData("endpoint")]
    [InlineData("dbContext")]
    public void CacheKey_ChangesWithEveryComponentLimit(string group)
    {
        var limits = new ComponentMetricLimits { MaxLines = 1 };
        var thresholds = group switch {
            "service" => new MetricThresholds { Service = limits }, "entity" => new MetricThresholds { Entity = limits },
            "endpoint" => new MetricThresholds { Endpoint = limits }, _ => new MetricThresholds { DbContext = limits },
        };
        var keys = new[] { MetricThresholds.None, thresholds, thresholds with { } }.Select(t => t.ToString()).ToList();
        Assert.NotEqual(keys[0], keys[1]);
        Assert.Equal(keys[1], keys[2]);
        Assert.True(thresholds.Any);
        Assert.False(thresholds.AnyHandlerLimit);
    }

    [Fact]
    public void Sarif_DescribesTheComponentRules()
    {
        using var fx = Fixture("component-metrics-sarif");
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions {
            MetricThresholds = new MetricThresholds { Service = new ComponentMetricLimits { MaxLines = 1 } },
        });
        var sarif = JsonNode.Parse(SarifReportGenerator.Generate(result))!;
        var rule = sarif["runs"]![0]!["tool"]!["driver"]!["rules"]!.AsArray().Single(r => (string?)r!["id"] == MetricThresholdChecks.ComponentTooLongCode)!;
        Assert.Equal("ComponentTooLong", (string?)rule["name"]);
        Assert.Contains("more lines of code than the configured limit", (string?)rule["shortDescription"]!["text"]);
        var finding = sarif["runs"]![0]!["results"]!.AsArray().Single(r => (string?)r!["ruleId"] == MetricThresholdChecks.ComponentTooLongCode)!;
        Assert.Equal("warning", (string?)finding["level"]);
    }

    [Fact]
    public void Reports_ShowComponentMetricsInMarkdownHtmlAndTheMcpOverview()
    {
        using var fx = Fixture("component-metrics-surfaces", """{ "metrics": { "components": { "entity": { "maxCyclomaticComplexity": 2 } } } }""");
        var settings = ConfigurationLoader.Load(fx.Root);
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { MetricThresholds = settings.MetricThresholds });

        var markdown = ReportGenerator.Generate(result);
        Assert.Contains("## Component Metrics", markdown);
        Assert.Contains("Limits: entity: complexity ≤ 2.", markdown);
        Assert.Contains("| Order | Aggregate root | 11 | 2 | 2 | 3 (AddLine) | ⚠ complexity | App/Domain.cs:4:", markdown);
        Assert.Contains("| AppDb | DbContext | 5 | 1 | 2 | 1 (Orders) |  | App/Infrastructure.cs:5:", markdown);

        var html = HtmlReportGenerator.Generate(result);
        Assert.Contains("<h2>Component Metrics</h2>", html);
        Assert.Contains("<tr><td>OrderService</td><td>Service</td><td>8</td><td>2</td><td>3</td><td>2 (PlaceAsync)</td><td></td>", html);

        var call = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_system_overview","arguments":{}}}""" + "\n";
        using var stdout = new StringWriter();
        McpServer.Run(new CliOptions { Path = fx.Root, Mcp = true }, new StringReader(call), stdout, new StringWriter());
        var text = JsonNode.Parse(stdout.ToString())!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("## Most Complex Components (6)", text);
        Assert.Contains("- `Order` (Aggregate root, `App`): 11 lines · 2 constructor dependencies · fan-out 2 · complexity 3 (AddLine) ⚠ over limit: complexity (`App/Domain.cs:4`)", text);
    }

    [Fact]
    public void Markdown_ShowsComponentMetricsForASystemWithoutCqrs()
    {
        using var fx = new HardeningFixture("component-metrics-no-cqrs");
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web").File("App/Domain.cs", Domain).File("App/Infrastructure.cs", Infrastructure);
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        Assert.Empty(result.Requests);
        Assert.Contains("| OrderService | Service | 8 | 2 | 3 | 2 (PlaceAsync) |", ReportGenerator.Generate(result));
        Assert.Contains("<h2>Component Metrics</h2>", HtmlReportGenerator.Generate(result));
        // Roslyn mode adds the framework types next to the source fan-out.
        Assert.Contains("| OrderService | Service | 8 | 2 | 3 (+3 framework) | 2 (PlaceAsync) |", ReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn)));
    }
}
