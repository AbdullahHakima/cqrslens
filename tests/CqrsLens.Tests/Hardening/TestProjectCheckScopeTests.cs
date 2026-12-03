using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: request/notification fixtures declared in test projects (MediatR's own tests,
/// amantinband/clean-architecture authorization tests) produced MissingHandler errors that fail --strict.
/// </summary>
public sealed class TestProjectCheckScopeTests
{
    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("test-scope");
        fx.Project("Shop.Application")
          .Project("Shop.Application.UnitTests",
              """<ItemGroup><PackageReference Include="xunit" Version="2.9.0" /><ProjectReference Include="..\Shop.Application\Shop.Application.csproj" /></ItemGroup>""")
          .File("Shop.Application/Orders.cs", """
              namespace Shop.Application;
              public sealed record PlaceOrderCommand(int Id) : IRequest;
              public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand> { public Task Handle(PlaceOrderCommand c, CancellationToken t) => Task.CompletedTask; }
              public sealed record OrphanCommand(int Id) : IRequest;
              """)
          .File("Shop.Application.UnitTests/Fixtures.cs", """
              namespace Shop.Application.UnitTests;
              public sealed record RequestWithoutHandlerCommand : IRequest;
              public sealed record FixtureEvent : INotification;
              public sealed class FixtureValidator : AbstractValidator<NotARequest> { }
              public sealed class FakePlaceOrderHandler : IRequestHandler<Shop.Application.PlaceOrderCommand> { public Task Handle(Shop.Application.PlaceOrderCommand c, CancellationToken t) => Task.CompletedTask; }
              """);
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void FixturesInTestProjects_DoNotProduceHygieneFindings(AnalysisMode mode)
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(result.Checks, c => c.ProjectName == "Shop.Application.UnitTests");
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MultipleHandlersCode);
        // Production findings are still reported.
        Assert.Contains(result.Checks, c => c.Code == ArchitectureChecker.MissingHandlerCode && c.Target == "Shop.Application.OrphanCommand");
    }

    [Fact]
    public void ProductionRequestHandledOnlyInTests_IsStillMissingAHandler()
    {
        using var fx = new HardeningFixture("test-only-handler");
        fx.Project("Shop.Application")
          .Project("Shop.Tests", """<ItemGroup><PackageReference Include="xunit" Version="2.9.0" /></ItemGroup>""")
          .File("Shop.Application/A.cs", "namespace Shop.Application; public sealed record ShipCommand : IRequest;")
          .File("Shop.Tests/B.cs", "namespace Shop.Tests; public sealed class FakeShip : IRequestHandler<Shop.Application.ShipCommand> { }");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var finding = Assert.Single(result.Checks, c => c.Code == ArchitectureChecker.MissingHandlerCode);
        Assert.Contains("only test-project handler", finding.Message);
    }
}
