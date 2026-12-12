using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Bus dispatch verbs that the mediator-oriented flow analysis missed: MassTransit IRequestClient&lt;T&gt;.GetResponse,
/// NServiceBus SendLocal and Brighter Post. Without them every request-client or SendLocal command was reported
/// as UnreachableRequest.
/// </summary>
public sealed class MessageBusDispatchTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void BusVerbs_ProduceCallSites(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("bus-dispatch");
        fx.Project("Shop", """
              <ItemGroup>
                <PackageReference Include="MassTransit" Version="8.0.0" />
                <PackageReference Include="NServiceBus" Version="9.0.0" />
                <PackageReference Include="Paramore.Brighter" Version="10.0.0" />
              </ItemGroup>
              """)
          .File("Shop/Messages.cs", """
              namespace Shop;
              public record CheckStock;
              public record StockStatus;
              public class ReserveStockCommand : NServiceBus.ICommand { }
              public class ChargeCard : Paramore.Brighter.Command { }
              """)
          .File("Shop/Consumers.cs", """
              using MassTransit;
              using NServiceBus;
              using Paramore.Brighter;
              namespace Shop;
              public sealed class CheckStockConsumer : IConsumer<CheckStock> { }
              public sealed class ReserveStockHandler : IHandleMessages<ReserveStockCommand> { }
              public sealed class ChargeCardHandler : RequestHandler<ChargeCard> { }
              """)
          .File("Shop/Callers.cs", """
              using MassTransit;
              using NServiceBus;
              using Paramore.Brighter;
              namespace Shop;
              public sealed class StockGateway
              {
                  private readonly IRequestClient<CheckStock> _client;
                  public StockGateway(IRequestClient<CheckStock> client) => _client = client;
                  public async System.Threading.Tasks.Task Check() => await _client.GetResponse<StockStatus>(new { });
              }
              public sealed class Checkout
              {
                  public async System.Threading.Tasks.Task Run(IMessageHandlerContext context, IAmACommandProcessor processor)
                  {
                      await context.SendLocal(new ReserveStockCommand());
                      processor.Post(new ChargeCard());
                  }
              }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Contains(result.DispatchCallSites, s => s.TargetFullName == "Shop.CheckStock" && s.SenderFullName == "Shop.StockGateway");
        Assert.Contains(result.DispatchCallSites, s => s.TargetFullName == "Shop.ReserveStockCommand");
        Assert.Contains(result.DispatchCallSites, s => s.TargetFullName == "Shop.ChargeCard");
        Assert.DoesNotContain(result.DispatchCallSites, s => s.TargetFullName == "Shop.StockStatus");
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode);
    }
}
