using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>Bus-aware hygiene checks: competing consumers on separate endpoints are not duplicate handlers, bus
/// contracts are not expected to carry FluentValidation validators, and a consumer with no producer in the scan
/// says the producer may be another service.</summary>
public sealed class MessageBusCheckTests
{
    private const string Nsb = "<ItemGroup><PackageReference Include=\"NServiceBus\" Version=\"9.0.0\" /></ItemGroup>";

    [Fact]
    public void BusCommands_HandledOnSeparateEndpoints_AreNotMultipleHandlers()
    {
        using var fx = new HardeningFixture("bus-checks-competing");
        fx.Project("Messages").Project("Billing", Nsb).Project("Audit", Nsb)
          .File("Messages/ChargeCommand.cs", "namespace Messages; public class ChargeCommand : NServiceBus.ICommand { }")
          .File("Billing/H.cs", "using NServiceBus; namespace Billing; public class ChargeHandler : IHandleMessages<Messages.ChargeCommand> { }")
          .File("Audit/H.cs", "using NServiceBus; namespace Audit; public class ChargeAuditHandler : IHandleMessages<Messages.ChargeCommand> { }");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(2, result.Requests.Single(r => r.Name == "ChargeCommand").Handlers.Count);
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MultipleHandlersCode);
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.CommandWithoutValidatorCode);
        var unreachable = Assert.Single(result.Checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode);
        Assert.Contains("produced by another service", unreachable.Message);
    }

    [Fact]
    public void BusCommands_WithTwoHandlersInOneEndpoint_AreStillMultipleHandlers()
    {
        using var fx = new HardeningFixture("bus-checks-same");
        fx.Project("Billing", Nsb)
          .File("Billing/M.cs", "namespace Billing; public class ChargeCommand : NServiceBus.ICommand { }")
          .File("Billing/H.cs", """
              using NServiceBus;
              namespace Billing;
              public class ChargeHandler : IHandleMessages<ChargeCommand> { }
              public class ChargeAgainHandler : IHandleMessages<ChargeCommand> { }
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Single(result.Checks, c => c.Code == ArchitectureChecker.MultipleHandlersCode);
    }

    [Fact]
    public void MediatorCommands_KeepTheirChecks()
    {
        using var fx = new HardeningFixture("bus-checks-mediatr");
        fx.Project("App").File("App/A.cs", """
            namespace App;
            public sealed record PayCommand : IRequest;
            public sealed class PayHandler : IRequestHandler<PayCommand> { }
            public sealed class PayAgainHandler : IRequestHandler<PayCommand> { }
            """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Contains(result.Checks, c => c.Code == ArchitectureChecker.MultipleHandlersCode);
        Assert.Contains(result.Checks, c => c.Code == ArchitectureChecker.CommandWithoutValidatorCode);
    }
}
