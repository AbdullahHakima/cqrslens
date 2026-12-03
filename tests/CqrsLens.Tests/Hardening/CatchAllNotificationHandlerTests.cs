using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: <c>INotificationHandler&lt;INotification&gt;</c> (MediatR and Mediator both document it as a catch-all) was
/// materialised as a notification named <c>INotification</c> and then reported as "never published". Its namespace and
/// file also differed between text and Roslyn mode (MediatR.Examples.INotification vs MediatR.INotification).
/// </summary>
public sealed class CatchAllNotificationHandlerTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Catch_all_handler_is_not_a_notification(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("catch-all");
        fx.Project("App").File("App/N.cs", """
            namespace App.Examples;
            public sealed record Pinged : INotification;
            public sealed class PingedHandler : INotificationHandler<Pinged> { }
            public sealed class GenericHandler : INotificationHandler<INotification> { }
            public sealed class Sender(IMediator mediator) { public Task Go() => mediator.Publish(new Pinged()); }
            """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal("Pinged", Assert.Single(result.Notifications).Name);
        Assert.Equal(["App.Examples.PingedHandler"], result.Notifications[0].Handlers);
        Assert.DoesNotContain(result.Checks, c => c.Target?.Contains("INotification", StringComparison.Ordinal) == true);
        Assert.Contains(result.NotificationHandlers, h => h.Name == "GenericHandler");
    }
}
