using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// evo-arch publishes integration events through a static factory (<c>var e = ContractSignedEvent.Create(...); Publish(e)</c>), so the
/// publish scanner, which typed only <c>new T(...)</c> and declared locals, missed the flow. A factory types its result only when the
/// class declares a static member of that name returning itself.
/// </summary>
public sealed class FactoryPublishedEventTests
{
    private static HardeningFixture Fixture(string publisherBody)
    {
        var fx = new HardeningFixture("factory-publish");
        fx.Project("Contracts.Events")
          .Project("Contracts.App", "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>")
          .Project("Passes.Api", "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("Contracts.Events/ContractSignedEvent.cs", """
              namespace Acme.Contracts.Events;
              public sealed record ContractSignedEvent(System.Guid Id)
              {
                  public static ContractSignedEvent Create(System.Guid id) => new(id);
                  public static string Describe(System.Guid id) => id.ToString();
                  public ContractSignedEvent With() => this;
              }
              """)
          .File("Contracts.App/SignHandler.cs", $$"""
              using MassTransit;
              using Acme.Contracts.Events;
              namespace Acme.Contracts.App;
              public sealed class SignHandler(IPublishEndpoint publishEndpoint)
              {
                  public async System.Threading.Tasks.Task Handle(System.Guid id)
                  {
                      {{publisherBody}}
                  }
              }
              """)
          .File("Passes.Api/ContractSignedEventConsumer.cs", """
              using MassTransit;
              using Acme.Contracts.Events;
              namespace Acme.Passes.Api;
              public sealed class ContractSignedEventConsumer : IConsumer<ContractSignedEvent>
              {
                  public System.Threading.Tasks.Task Consume(ConsumeContext<ContractSignedEvent> context) => System.Threading.Tasks.Task.CompletedTask;
              }
              """);
        return fx;
    }

    public static TheoryData<AnalysisMode, string> Factories => new()
    {
        { AnalysisMode.Text, "var @event = ContractSignedEvent.Create(id);\n        await publishEndpoint.Publish(@event);" },
        { AnalysisMode.Roslyn, "var @event = ContractSignedEvent.Create(id);\n        await publishEndpoint.Publish(@event);" },
        { AnalysisMode.Text, "await publishEndpoint.Publish(ContractSignedEvent.Create(id));" },
        { AnalysisMode.Roslyn, "await publishEndpoint.Publish(ContractSignedEvent.Create(id));" },
    };

    [Theory]
    [MemberData(nameof(Factories))]
    public void StaticFactoryResult_IsThePublishedType(AnalysisMode mode, string body)
    {
        using var fx = Fixture(body);

        var flow = Assert.Single(Analyzer.Analyze(fx.Root, mode).IntegrationFlows, f => f.Kind == IntegrationFlowKind.IntegrationEvent);

        Assert.Equal(("Contracts.App", "Passes.Api", "Acme.Contracts.Events.ContractSignedEvent"), (flow.FromProject, flow.ToProject, flow.MessageType));
    }

    [Theory]
    [InlineData("var e = ContractSignedEvent.Describe(id);\n        await publishEndpoint.Publish(e);")]
    [InlineData("var e = ContractSignedEvent.Create(id).With();\n        await publishEndpoint.Publish(e);")]
    [InlineData("await publishEndpoint.Publish(ContractSignedEvent.Create(id).With());")]
    [InlineData("var e = Unknown.Create(id);\n        await publishEndpoint.Publish(e);")]
    public void CallsThatAreNotASelfReturningFactory_AreNotGuessed(string body)
    {
        using var fx = Fixture(body);

        Assert.DoesNotContain(Analyzer.Analyze(fx.Root, AnalysisMode.Text).IntegrationFlows, f => f.Kind == IntegrationFlowKind.IntegrationEvent);
    }
}
