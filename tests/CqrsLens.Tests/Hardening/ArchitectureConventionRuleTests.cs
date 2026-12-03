using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>User-defined naming and namespace conventions ("handlers must be named *Handler", "commands live in X").</summary>
public sealed class ArchitectureConventionRuleTests
{
    private static AnalysisResult Analyze(string rulesJson, AnalysisMode mode)
    {
        using var fx = new HardeningFixture("archrule-conv");
        fx.Project("Shop.Application").Project("Shop.Api")
          .File("Shop.Application/Orders.cs", """
              namespace Shop.Application.Orders.Commands
              {
                  public sealed record PlaceOrderCommand : IRequest<int>;
                  public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int> { }
              }
              namespace Shop.Application.Orders
              {
                  public sealed record CancelOrderCommand : IRequest;
                  public sealed class CancelOrderProcessor : IRequestHandler<CancelOrderCommand> { }
                  public sealed record GetOrderQuery : IRequest<int>;
                  public sealed class GetOrderHandler : IRequestHandler<GetOrderQuery, int> { }
              }
              """)
          .File("Shop.Api/Ping.cs", """
              namespace Shop.Api;
              public sealed record PingCommand : IRequest;
              public sealed class PingWorker : IRequestHandler<PingCommand> { }
              """)
          .File(ConfigurationLoader.FileName, $$"""{ "architectureRules": [ {{rulesJson}} ] }""");
        var settings = ConfigurationLoader.Load(fx.Root);
        return Analyzer.Analyze(fx.Root, mode, new AnalysisOptions { ArchitectureRules = settings.ArchitectureRules });
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Handlers_must_be_named_Handler(AnalysisMode mode)
    {
        var findings = Analyze("""{ "id": "handler-names", "types": "handlers", "nameMatches": "*Handler", "severity": "error" }""", mode)
            .Checks.Where(c => c.Code == "handler-names").ToList();

        Assert.Equal(["Shop.Api.PingWorker", "Shop.Application.Orders.CancelOrderProcessor"], findings.Select(f => f.Target).Order(StringComparer.Ordinal));
        Assert.All(findings, f => Assert.Equal(CheckSeverity.Error, f.Severity));
        Assert.Contains("its name does not match `*Handler`", findings[0].Message);
        Assert.NotNull(findings[0].Location);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Commands_must_live_in_a_namespace_within_a_scope(AnalysisMode mode)
    {
        var finding = Assert.Single(Analyze("""
            { "id": "commands-home", "types": "commands", "namespaceMatches": "*.Commands", "in": ["project:*.Application"] }
            """, mode).Checks, c => c.Code == "commands-home");

        Assert.Equal("Shop.Application.Orders.CancelOrderCommand", finding.Target);
        Assert.Contains("namespace `Shop.Application.Orders` does not match `*.Commands`", finding.Message);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Queries_are_selected_separately_and_namespace_scope_works(AnalysisMode mode)
    {
        var result = Analyze("""
            { "id": "queries-home", "types": "queries", "namespaceMatches": "*.Queries" },
            { "id": "api-names", "types": "requests", "nameMatches": "*Request", "in": ["namespace:Shop.Api.*"] }
            """, mode);

        Assert.Equal("Shop.Application.Orders.GetOrderQuery", Assert.Single(result.Checks, c => c.Code == "queries-home").Target);
        Assert.Equal("Shop.Api.PingCommand", Assert.Single(result.Checks, c => c.Code == "api-names").Target);
    }
}
