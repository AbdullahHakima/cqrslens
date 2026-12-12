using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Message-bus consumers (MassTransit, NServiceBus, Rebus, Brighter) are modelled as CQRS slices so tracing,
/// drafting, impact and checks see them. Before this, MassTransit/Sample-Twitch reported 0 requests.
/// </summary>
public sealed class MessageBusConsumerTests
{
    private static HardeningFixture MassTransitFixture()
    {
        var fx = new HardeningFixture("bus-masstransit");
        fx.Project("Shop.Contracts", "<ItemGroup><PackageReference Include=\"MassTransit.Abstractions\" Version=\"8.0.0\" /></ItemGroup>")
          .Project("Shop.Components", "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>")
          .Project("Shop.Api", "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("Shop.Contracts/Messages.cs", """
              namespace Shop.Contracts;
              public interface SubmitOrder { System.Guid OrderId { get; } }
              public interface OrderSubmitted { System.Guid OrderId { get; } }
              public record AuditTick;
              """)
          .File("Shop.Components/Consumers.cs", """
              using MassTransit;
              using Shop.Contracts;
              namespace Shop.Components;
              public sealed class SubmitOrderConsumer : IConsumer<SubmitOrder>
              {
                  public async System.Threading.Tasks.Task Consume(ConsumeContext<SubmitOrder> context)
                      => await context.Publish<OrderSubmitted>(new { context.Message.OrderId });
              }
              public sealed class FaultObserver : IConsumer<Fault<SubmitOrder>> { }
              public sealed class AuditBatchConsumer : IConsumer<Batch<AuditTick>> { }
              public sealed class OrderStateMachine : MassTransitStateMachine<OrderState>
              {
                  public Event<OrderSubmitted> Submitted { get; private set; }
              }
              public sealed class OrderState { }
              """)
          .File("Shop.Api/OrdersController.cs", """
              using MassTransit;
              using Shop.Contracts;
              namespace Shop.Api;
              public sealed class OrdersController(ISendEndpointProvider provider)
              {
                  public async System.Threading.Tasks.Task Post(ISendEndpoint endpoint) => await endpoint.Send<SubmitOrder>(new { OrderId = System.Guid.NewGuid() });
              }
              """);
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void MassTransit_ConsumersAndSagasBecomeSlices(AnalysisMode mode)
    {
        using var fx = MassTransitFixture();
        var result = Analyzer.Analyze(fx.Root, mode);

        var submit = Assert.Single(result.Requests, r => r.Name == "SubmitOrder");
        Assert.Equal(MessageBusConventions.MassTransit, submit.ViaMarker);
        Assert.Equal(["Shop.Components.SubmitOrderConsumer"], submit.Handlers);

        var submitted = Assert.Single(result.Notifications, n => n.Name == "OrderSubmitted");
        Assert.Equal(MessageBusConventions.MassTransit, submitted.ViaMarker);
        Assert.Contains("Shop.Components.OrderStateMachine", submitted.Handlers);

        // Batch<T> is unwrapped; Fault<T> observers are not handlers of T.
        Assert.Contains(result.Notifications, n => n.Name == "AuditTick" && n.Handlers.Contains("Shop.Components.AuditBatchConsumer"));
        Assert.DoesNotContain(result.Handlers, h => h.Name == "FaultObserver");
        Assert.DoesNotContain(result.Checks, c => c.Severity == CheckSeverity.Error);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void NServiceBus_UsesMarkersAndConventionsForKind(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("bus-nsb");
        fx.Project("Sales.Messages")
          .Project("Sales", "<ItemGroup><PackageReference Include=\"NServiceBus\" Version=\"9.0.0\" /></ItemGroup>")
          .Project("Shipping", "<ItemGroup><PackageReference Include=\"NServiceBus\" Version=\"9.0.0\" /></ItemGroup>")
          .File("Sales.Messages/Commands/PlaceOrder.cs", "namespace Sales.Messages.Commands; public class PlaceOrder { }")
          .File("Sales.Messages/Events/OrderPlaced.cs", "namespace Sales.Messages.Events; public class OrderPlaced : NServiceBus.IEvent { }")
          .File("Sales/PlaceOrderHandler.cs", """
              using NServiceBus;
              using Sales.Messages.Commands;
              namespace Sales;
              public class PlaceOrderHandler : IHandleMessages<PlaceOrder> { }
              """)
          .File("Shipping/ShippingPolicy.cs", """
              using NServiceBus;
              namespace Shipping;
              public class ShippingPolicy : Saga<ShippingData>, IAmStartedByMessages<Sales.Messages.Events.OrderPlaced> { }
              public class ShippingData : ContainSagaData { }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(["Sales.PlaceOrderHandler"], Assert.Single(result.Requests, r => r.Name == "PlaceOrder").Handlers);
        Assert.Equal(["Shipping.ShippingPolicy"], Assert.Single(result.Notifications, n => n.Name == "OrderPlaced").Handlers);
        Assert.Equal(MessageBusConventions.NServiceBus, result.Requests.Single(r => r.Name == "PlaceOrder").ViaMarker);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void RebusAndBrighter_AreRecognised(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("bus-rebus-brighter");
        fx.Project("Billing")
          .File("Billing/Rebus.cs", """
              using Rebus.Handlers;
              namespace Billing;
              public record InvoiceRaised;
              public class InvoiceRaisedHandler : IHandleMessages<InvoiceRaised> { }
              """)
          .File("Billing/Brighter.cs", """
              using Paramore.Brighter;
              namespace Billing.Ports;
              public class ChargeCard : Command { public ChargeCard() : base(System.Guid.NewGuid()) { } }
              public class ChargeCardHandler : RequestHandlerAsync<ChargeCard> { }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(MessageBusConventions.Rebus, Assert.Single(result.Notifications, n => n.Name == "InvoiceRaised").ViaMarker);
        var charge = Assert.Single(result.Requests, r => r.Name == "ChargeCard");
        Assert.Equal(MessageBusConventions.Brighter, charge.ViaMarker);
        Assert.Equal(["Billing.Ports.ChargeCardHandler"], charge.Handlers);
    }

    [Fact]
    public void ConsumerInterfacesWithoutBusEvidence_AreIgnored()
    {
        using var fx = new HardeningFixture("bus-none");
        fx.Project("App").File("App/A.cs", """
            namespace App;
            public interface IConsumer<T> { }
            public record Tick;
            public class TickConsumer : IConsumer<Tick> { }
            """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.DoesNotContain(result.Notifications, n => n.Name == "Tick");
        Assert.DoesNotContain(result.Requests, r => r.Name == "Tick");
    }
}
