using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: aggregates that buffer events with <c>_domainEvents.Add(new X())</c>
/// (amantinband/clean-architecture) or <c>RegisterDomainEvent(..)</c> (ardalis/CleanArchitecture)
/// were not recognised as publishers, producing UnpublishedNotification false positives.
/// </summary>
public sealed class DomainEventPublisherPatternTests
{
    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("domain-events");
        fx.Project("Shop.Domain")
          .File("Shop.Domain/Events.cs", """
              namespace Shop.Domain;
              public interface IDomainEvent : INotification { }
              public sealed record ReminderSetEvent(int Id) : IDomainEvent;
              public sealed record ReminderDeletedEvent(int Id) : IDomainEvent;
              public sealed record NameUpdatedEvent(int Id) : IDomainEvent;
              public sealed record QueuedEvent(int Id) : IDomainEvent;
              public sealed record NeverRaisedEvent(int Id) : IDomainEvent;
              public sealed record NotAnEventCollectionEvent(int Id) : IDomainEvent;

              public abstract class EntityBase
              {
                  protected readonly List<IDomainEvent> _domainEvents = new();
                  protected void RegisterDomainEvent(IDomainEvent e) => _domainEvents.Add(e);
              }

              public sealed class User : EntityBase
              {
                  private readonly Queue<IDomainEvent> PendingEvents = new();
                  private readonly List<object> _audit = new();
                  public void SetReminder(int id) { _domainEvents.Add(new ReminderSetEvent(id)); }
                  public void Delete(int id) => this._domainEvents.Add(new ReminderDeletedEvent(id));
                  public void Rename(int id) { RegisterDomainEvent(new NameUpdatedEvent(id)); }
                  public void Queue(int id) { PendingEvents.Enqueue(new QueuedEvent(id)); }
                  public void Audit(int id) { _audit.Add(new NotAnEventCollectionEvent(id)); }
              }
              """)
          .File("Shop.Domain/Handlers.cs", """
              namespace Shop.Domain;
              public sealed class H1 : INotificationHandler<ReminderSetEvent> { }
              public sealed class H2 : INotificationHandler<ReminderDeletedEvent> { }
              public sealed class H3 : INotificationHandler<NameUpdatedEvent> { }
              public sealed class H4 : INotificationHandler<QueuedEvent> { }
              public sealed class H5 : INotificationHandler<NeverRaisedEvent> { }
              public sealed class H6 : INotificationHandler<NotAnEventCollectionEvent> { }
              """);
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void EventCollectionAddsAndRegisterDomainEvent_CountAsPublishers(AnalysisMode mode)
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, mode);

        var unpublished = result.Checks.Where(c => c.Code == ArchitectureChecker.UnpublishedNotificationCode)
            .Select(c => c.Target).OrderBy(t => t, StringComparer.Ordinal).ToArray();
        // `_audit` is not an event buffer, and NeverRaisedEvent is genuinely never raised.
        Assert.Equal(new[] { "Shop.Domain.NeverRaisedEvent", "Shop.Domain.NotAnEventCollectionEvent" }, unpublished);
        Assert.Contains(result.DispatchCallSites, s => s.TargetFullName == "Shop.Domain.ReminderSetEvent" && s.SenderFullName == "Shop.Domain.User");
    }
}
