using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: when sibling actions reuse a variable name with different types (`command` in every
/// controller action / minimal-API handler), the class-wide receiver map dropped the name as
/// conflicting and every <c>sender.Send(command)</c> became an unresolved dispatch
/// (jasontaylordev/CleanArchitecture, amantinband/clean-architecture).
/// </summary>
public sealed class MemberScopedDispatchTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void SameVariableNameInSiblingMembers_ResolvesPerMember(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("member-scope");
        fx.Project("Shop.Api", sdk: "Microsoft.NET.Sdk.Web")
          .File("Shop.Api/Requests.cs", """
              namespace Shop.Api.Orders;
              public sealed record CreateOrderCommand(int Id) : IRequest<int>;
              public sealed record CancelOrderCommand(int Id) : IRequest;
              public sealed record ArchiveOrderCommand(int Id) : IRequest;
              public sealed class CreateOrderHandler : IRequestHandler<CreateOrderCommand, int> { public Task<int> Handle(CreateOrderCommand c, CancellationToken t) => Task.FromResult(1); }
              public sealed class CancelOrderHandler : IRequestHandler<CancelOrderCommand> { public Task Handle(CancelOrderCommand c, CancellationToken t) => Task.CompletedTask; }
              public sealed class ArchiveOrderHandler : IRequestHandler<ArchiveOrderCommand> { public Task Handle(ArchiveOrderCommand c, CancellationToken t) => Task.CompletedTask; }
              """)
          .File("Shop.Api/OrdersEndpoints.cs", """
              using Shop.Api.Orders;
              namespace Shop.Api;
              public sealed class OrdersEndpoints
              {
                  private readonly IMediator _mediator;
                  public OrdersEndpoints(IMediator mediator) => _mediator = mediator;

                  public static async Task<int> Create(ISender sender, CreateOrderCommand command) => await sender.Send(command);

                  public static async Task Cancel(ISender sender, CancelOrderCommand command)
                  {
                      await sender.Send(command);
                  }

                  public async Task Archive(int id)
                  {
                      var command = new ArchiveOrderCommand(id);
                      await _mediator.Send(command);
                  }
              }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Empty(result.UnresolvedDispatches);
        var targets = result.DispatchCallSites.Select(s => s.TargetFullName).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "Shop.Api.Orders.ArchiveOrderCommand", "Shop.Api.Orders.CancelOrderCommand", "Shop.Api.Orders.CreateOrderCommand" }, targets);
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode);
    }

    [Fact]
    public void LocalVariableShadowsFieldOfDifferentType()
    {
        using var fx = new HardeningFixture("member-shadow");
        fx.Project("Shop.App")
          .File("Shop.App/A.cs", """
              namespace Shop.App;
              public sealed record PingCommand : IRequest;
              public sealed record PongCommand : IRequest;
              public sealed class PingHandler : IRequestHandler<PingCommand> { }
              public sealed class PongHandler : IRequestHandler<PongCommand> { }
              public sealed class Worker(ISender sender)
              {
                  private readonly PingCommand request = new();
                  public Task Run() { var request = new PongCommand(); return sender.Send(request); }
              }
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var site = Assert.Single(result.DispatchCallSites);
        Assert.Equal("Shop.App.PongCommand", site.TargetFullName);
    }
}
