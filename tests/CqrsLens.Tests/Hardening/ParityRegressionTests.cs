using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P7.5: text/Roslyn deltas found by widening the parity run to every testbed repo.</summary>
public sealed class ParityRegressionTests
{
    /// <summary>ardalis: events derive from a package base class, so they are materialised from the handlers; their namespace is the event's.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void NotificationMaterialisedFromAHandler_TakesTheEventsNamespace(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("parity-event-namespace")
            .Project("Core")
            .File("Core/Events/ContributorDeletedEvent.cs", """
                namespace Shop.Core.Events;
                public sealed class ContributorDeletedEvent(int id) : SharedKernel.DomainEventBase { public int Id { get; } = id; }
                """)
            .File("Core/Handlers/ContributorDeletedHandler.cs", """
                using Shop.Core.Events;
                namespace Shop.Core.Handlers;
                public sealed class ContributorDeletedHandler : INotificationHandler<ContributorDeletedEvent>
                {
                    public Task Handle(ContributorDeletedEvent notification, CancellationToken ct) => Task.CompletedTask;
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal("Shop.Core.Events.ContributorDeletedEvent", Assert.Single(result.Notifications).FullName);
    }

    /// <summary>brighter: a handler deriving from <c>RequestHandler&lt;T&gt;</c> with Brighter evidence was listed twice in text mode.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void BrighterHandlerAlsoMatchedByTheMediatorScanner_IsListedOnce(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("parity-brighter-duplicate")
            .Project("App")
            .File("App/Brighter.cs", """
                namespace Paramore.Brighter
                {
                    public interface IRequest { }
                    public class Command : IRequest { }
                    public abstract class RequestHandler<TRequest> where TRequest : class, IRequest { public virtual TRequest Handle(TRequest command) => command; }
                }
                """)
            .File("App/Commands/GreetingRequest.cs", "namespace App.Commands; public sealed class GreetingRequest : Paramore.Brighter.Command { }")
            .File("App/Handlers/GreetingRequestHandler.cs", """
                using App.Commands;
                using Paramore.Brighter;
                namespace App.Handlers;
                public sealed class GreetingRequestHandler : RequestHandler<GreetingRequest>
                {
                    public override GreetingRequest Handle(GreetingRequest command) => base.Handle(command);
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Single(result.Handlers, h => h.Name == "GreetingRequestHandler");
    }

    /// <summary>brighter tests: a nested message handled by a nested Brighter handler was listed twice in Roslyn mode.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void NestedBrighterHandlerOfANestedMessage_IsListedOnce(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("parity-brighter-nested")
            .Project("App")
            .File("App/Brighter.cs", """
                namespace Paramore.Brighter
                {
                    public interface IRequest { }
                    public class Command : IRequest { }
                    public abstract class RequestHandler<TRequest> where TRequest : class, IRequest { public virtual TRequest Handle(TRequest command) => command; }
                }
                """)
            .File("App/FactoryTests.cs", """
                using Paramore.Brighter;
                namespace App.Tests;
                public class FactoryTests
                {
                    private class ErrorCommand : Command { }
                    private class SimpleHandler : RequestHandler<ErrorCommand> { public override ErrorCommand Handle(ErrorCommand command) => command; }
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Single(result.Handlers, h => h.Name == "SimpleHandler");
    }
}
