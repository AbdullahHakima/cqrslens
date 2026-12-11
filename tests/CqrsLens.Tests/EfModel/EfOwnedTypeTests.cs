using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: owned and complex types (value objects stored with their owner) appear in the model with an ownership relationship.</summary>
public sealed class EfOwnedTypeTests
{
    private const string Model = """
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations.Schema;
        using Microsoft.EntityFrameworkCore;
        namespace App;

        public class Order
        {
            public int Id { get; set; }
            public Address ShipTo { get; set; } = null!;
            public Money Total { get; set; } = null!;
            public Period Window { get; set; } = null!;
            public List<OrderNote> Notes { get; } = new();
            public Audit Audit { get; set; } = null!;
        }
        public class Address { public string Street { get; set; } = ""; public Geo Geo { get; set; } = null!; }
        public class Geo { public double Lat { get; set; } public double Lng { get; set; } }
        [Owned] public class Money { public decimal Amount { get; set; } public string Currency { get; set; } = ""; }
        [ComplexType] public class Period { public System.DateTime From { get; set; } }
        public class OrderNote { public string Text { get; set; } = ""; }
        public class Audit { public string By { get; set; } = ""; }

        public class AppDbContext : DbContext
        {
            public DbSet<Order> Orders { get; set; } = null!;
            protected void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Owned<Audit>();
                modelBuilder.Entity<Order>(order =>
                {
                    order.OwnsOne(o => o.ShipTo, address =>
                    {
                        address.Property(a => a.Street).HasMaxLength(200);
                        address.OwnsOne(a => a.Geo);
                    });
                    order.OwnsMany(o => o.Notes, note => { note.ToTable("order_notes"); });
                });
            }
        }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void OwnedAndComplexTypes_AreEntitiesLinkedToTheirOwner(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-owned", Model);

        Assert.Equal(["Address", "Audit", "Geo", "Money", "Order", "OrderNote", "Period"],
            context.Entities.Select(e => e.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Null(Entity(context, "Order").Ownership);
        Assert.Equal("complex", Entity(context, "Period").Ownership);
        foreach (var name in (string[])["Address", "Audit", "Geo", "Money", "OrderNote"]) Assert.Equal("owned", Entity(context, name).Ownership);
        Assert.Equal("order_notes", Entity(context, "OrderNote").Table);

        var owned = context.Relationships.Where(r => r.ConfiguredBy is "owned" or "complex")
            .Select(r => $"{r.PrincipalEntity}.{r.PrincipalNavigation}->{r.DependentEntity}:{r.Kind}:{r.ConfiguredBy}:{r.IsRequired}").Order(StringComparer.Ordinal).ToArray();
        Assert.Equal([
            "App.Address.Geo->App.Geo:OneToOne:owned:False",
            "App.Order.Audit->App.Audit:OneToOne:owned:False",
            "App.Order.Notes->App.OrderNote:OneToMany:owned:False",
            "App.Order.ShipTo->App.Address:OneToOne:owned:False",
            "App.Order.Total->App.Money:OneToOne:owned:False",
            "App.Order.Window->App.Period:OneToOne:complex:True",
        ], owned);
    }

    [Fact]
    public void ErDiagram_DrawsOwnershipFromTheOwner()
    {
        var context = ScanSingleContext(AnalysisMode.Text, "ef-owned-er", Model);

        var er = DiagramBuilder.ErDiagram(context)!;

        Assert.Contains("ent_Order ||--o| ent_Address : \"ShipTo (owned)\"", er);
        Assert.Contains("ent_Order ||--o{ ent_OrderNote : \"Notes (owned)\"", er);
        Assert.Contains("ent_Order ||--|| ent_Period : \"Window (complex)\"", er);
    }
}
