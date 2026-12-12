using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// eventsourcing publishes <c>new EventEnvelope&lt;CartFinalized&gt;(...)</c>. Matching on the wrapper's simple name linked the
/// publisher to every handler of any envelope (ElasticSearch and Marten projections, Payments), so a generic publish stays unlinked.
/// </summary>
public sealed class GenericEnvelopePublishTests
{
    private const string MassTransit = "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>";

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void GenericEnvelopePublish_DoesNotLinkToHandlersOfOtherPayloads(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("generic-envelope");
        fx.Project("Core")
          .File("Core/Envelope.cs", "namespace Acme.Core; public sealed record Envelope<T>(T Data);")
          .Project("Carts", MassTransit + "<ItemGroup><ProjectReference Include=\"../Core/Core.csproj\" /></ItemGroup>")
          .File("Carts/Finalizer.cs", """
              using MassTransit;
              using Acme.Core;
              namespace Acme.Carts;
              public sealed record CartFinalized(System.Guid Id);
              public sealed record CartOpened(System.Guid Id);
              public sealed class Finalizer(IPublishEndpoint bus)
              {
                  public async System.Threading.Tasks.Task Finalize(System.Guid id)
                  {
                      var external = new Envelope<CartFinalized>(new CartFinalized(id));
                      await bus.Publish(external);
                      await bus.Publish(new CartOpened(id));
                  }
              }
              """)
          .Project("Payments", MassTransit + "<ItemGroup><ProjectReference Include=\"../Core/Core.csproj\" /><ProjectReference Include=\"../Carts/Carts.csproj\" /></ItemGroup>")
          .File("Payments/Handlers.cs", """
              using MassTransit;
              using Acme.Core;
              namespace Acme.Payments;
              public sealed record PaymentRequested(System.Guid Id);
              public sealed class PaymentConsumer : IConsumer<Envelope<PaymentRequested>>
              {
                  public System.Threading.Tasks.Task Consume(ConsumeContext<Envelope<PaymentRequested>> context) => System.Threading.Tasks.Task.CompletedTask;
              }
              public sealed class OpenedConsumer : IConsumer<Acme.Carts.CartOpened>
              {
                  public System.Threading.Tasks.Task Consume(ConsumeContext<Acme.Carts.CartOpened> context) => System.Threading.Tasks.Task.CompletedTask;
              }
              """);

        var flows = Analyzer.Analyze(fx.Root, mode).IntegrationFlows.Where(f => f.Kind == IntegrationFlowKind.IntegrationEvent).ToList();

        Assert.Equal([("Carts", "Payments", "CartOpened")], flows.Select(f => (f.FromProject, f.ToProject, f.Label)));
    }
}
