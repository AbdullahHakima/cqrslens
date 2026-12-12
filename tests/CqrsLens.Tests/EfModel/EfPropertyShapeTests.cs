using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: property shapes that EF Core maps but the text scanner used to miss (found on eShop and jt-clean).</summary>
public sealed class EfPropertyShapeTests
{
    /// <summary>eShop's <c>Entity</c> base declares <c>Id</c> with accessor bodies; jt-clean's <c>TodoItem.Done</c> has a setter body.</summary>
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void PropertiesWithAccessorBodies_AreMapped(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-accessor-bodies", """
            using Microsoft.EntityFrameworkCore;
            namespace App;
            public abstract class Entity
            {
                int _id;
                public virtual int Id
                {
                    get { return _id; }
                    protected set { _id = value; }
                }
            }
            public class TodoItem : Entity
            {
                private bool _done;
                public bool Done
                {
                    get => _done;
                    set { if (value && !_done) { Completed = true; } _done = value; }
                }
                public bool Completed { get; private set; }
                public string Computed { get { return "x"; } }
            }
            public class AppDbContext : DbContext { public DbSet<TodoItem> Items { get; set; } = null!; }
            """);

        var item = Entity(context, "TodoItem");
        Assert.Equal(["Id", "Completed", "Done"], PropertyNames(item));
        Assert.True(item.Properties[0].IsKey);
    }
}

/// <summary>Issue #6: getter-only members, which DDD aggregates (eShop <c>Order.OrderItems =&gt; _orderItems.AsReadOnly()</c>) use for navigations.</summary>
public sealed class EfGetterOnlyMemberTests
{
    private const string Model = """
        using System.Collections.Generic;
        using System.Linq;
        using Microsoft.EntityFrameworkCore;
        namespace App;
        public enum Kind { A, B }
        public class Order
        {
            private readonly List<OrderLine> _lines = new();
            public int Id { get; set; }
            public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();
            public List<Note> Notes { get; } = new();
            public IEnumerable<Tag> Tags { get { return _tags; } }
            private readonly List<Tag> _tags = new();
            public int BuyerId { get; private set; }
            public Buyer Buyer { get; }
            public Supplier Supplier { get; }
            public decimal Total => _lines.Sum(l => l.Price);
            public int Computed { get; }
            public OrderLine[] Snapshot => _lines.ToArray();
            public string Label => Kind switch { Kind.A => "a", _ => "b" };
            public Kind Kind { get; set; }
            public List<DomainEvent> DomainEvents { get; } = new();
            public string Ignored { get; set; } = "";
            private IList<Note> Hidden => Notes;
        }
        public class OrderLine { public int Id { get; set; } public int OrderId { get; set; } public decimal Price { get; set; } }
        public class Note { public int Id { get; set; } }
        public class Tag { public int Id { get; set; } }
        public class Buyer { public int Id { get; set; } }
        public class Supplier { public int Id { get; set; } }
        public class DomainEvent { public int Id { get; set; } }
        public class AppDbContext : DbContext
        {
            public DbSet<Order> Orders { get; set; } = null!;
            protected void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<Order>().HasOne(o => o.Buyer).WithMany().HasForeignKey(o => o.BuyerId);
                modelBuilder.Entity<Order>().Ignore(o => o.Ignored);
                modelBuilder.Ignore<DomainEvent>();
            }
        }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void GetterOnlyCollectionsAndFluentNamedMembers_AreMapped_OtherGetterOnlyMembersAndIgnoredOnesAreNot(AnalysisMode mode)
    {
        var context = EfModelTestSupport.ScanSingleContext(mode, "ef-getter-only", Model);

        var order = EfModelTestSupport.Entity(context, "Order");
        // Lines/Notes/Tags: getter-only collections (by convention). Buyer: getter-only but named by HasOne. Supplier, Total, Computed,
        // Snapshot (array), Label: getter-only and not configured. Ignored: Fluent Ignore. DomainEvents: element type ignored. Hidden: private.
        Assert.Equal(["Id", "Buyer", "BuyerId", "Kind", "Lines", "Notes", "Tags"], EfModelTestSupport.PropertyNames(order));
        Assert.Equal(["Buyer", "Note", "Order", "OrderLine", "Tag"], context.Entities.Select(e => e.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Contains(context.Relationships, r => r.PrincipalEntity == "App.Order" && r.DependentEntity == "App.OrderLine" && r.PrincipalNavigation == "Lines"
                                                  && r.ForeignKey == "OrderId" && r.Kind == EntityRelationshipKind.OneToMany);
        Assert.Contains(context.Relationships, r => r.PrincipalEntity == "App.Buyer" && r.DependentEntity == "App.Order" && r.DependentNavigation == "Buyer"
                                                  && r.ForeignKey == "BuyerId");
    }
}
