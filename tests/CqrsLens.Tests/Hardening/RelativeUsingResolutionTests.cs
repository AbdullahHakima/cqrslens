using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: a using directive written inside a namespace (<c>using Common.Infrastructure.Events;</c>
/// inside <c>Company.Fitnet.Offers.Api</c>) was only tried against the immediate namespace and as written,
/// never against ancestors, so text mode fell back to repository-wide simple-name matching and reported
/// AmbiguousContract instead of discovering the notification (evolutionary-architecture-by-example: 5
/// integration events missing in text mode, found by Roslyn).
/// </summary>
public sealed class RelativeUsingResolutionTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void RelativeUsingInsideNamespace_ResolvesAgainstAncestorNamespaces(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("relative-using");
        fx.Project("Fitnet.Common")
          .Project("Fitnet.Offers", """<ItemGroup><ProjectReference Include="..\Fitnet.Common\Fitnet.Common.csproj" /></ItemGroup>""")
          .Project("Legacy.Common")
          .File("Fitnet.Common/IIntegrationEvent.cs", """
              namespace Company.Fitnet.Common.Infrastructure.Events;
              public interface IIntegrationEvent : INotification { }
              public interface IIntegrationEventHandler<in T> : INotificationHandler<T> where T : IIntegrationEvent { }
              """)
          .File("Legacy.Common/IIntegrationEvent.cs", """
              namespace Legacy.Common.Infrastructure.Events;
              public interface IIntegrationEvent { }
              """)
          .File("Fitnet.Offers/OfferPreparedEvent.cs", """
              namespace Company.Fitnet.Offers.Api.Prepare;

              using Common.Infrastructure.Events;

              internal sealed record OfferPreparedEvent(Guid OfferId) : IIntegrationEvent;
              internal sealed class OfferPreparedHandler : IIntegrationEventHandler<OfferPreparedEvent> { }
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        var evt = Assert.Single(result.Notifications);
        Assert.Equal("Company.Fitnet.Offers.Api.Prepare.OfferPreparedEvent", evt.FullName);
        Assert.Equal(new[] { "Company.Fitnet.Offers.Api.Prepare.OfferPreparedHandler" }, evt.Handlers);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == AnalysisResult.AmbiguousContractCode);
    }

    [Fact]
    public void NamespaceCandidates_FollowCSharpLookupOrder()
    {
        var directive = new UsingDirective("Common.Events", ContainerNamespace: "Company.Orders.Api");
        Assert.Equal(
            new[] { "Company.Orders.Api.Common.Events", "Company.Orders.Common.Events", "Company.Common.Events", "Common.Events" },
            directive.NamespaceCandidates().ToArray());
        Assert.Equal(new[] { "System.Text" }, new UsingDirective("global::System.Text", ContainerNamespace: "Company").NamespaceCandidates().ToArray());
    }
}
