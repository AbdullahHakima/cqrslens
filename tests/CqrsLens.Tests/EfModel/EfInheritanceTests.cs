using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: an entity whose base class is also an entity in the same context records it, and the ER diagram draws the link.</summary>
public sealed class EfInheritanceTests
{
    private const string Model = """
        using Microsoft.EntityFrameworkCore;
        namespace App;

        public abstract class AuditableEntity { public System.DateTime CreatedAt { get; set; } }
        public abstract class Payment : AuditableEntity { public int Id { get; set; } public decimal Amount { get; set; } }
        public class CardPayment : Payment { public string Last4 { get; set; } = ""; }
        public class WirePayment : Payment { public string Iban { get; set; } = ""; }
        public class PremiumCardPayment : CardPayment { public int Tier { get; set; } }

        public class AppDbContext : DbContext
        {
            public DbSet<Payment> Payments { get; set; } = null!;
            public DbSet<CardPayment> CardPayments { get; set; } = null!;
            public DbSet<PremiumCardPayment> PremiumCardPayments { get; set; } = null!;
            protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<WirePayment>();
        }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DerivedEntities_PointAtTheNearestBaseEntity(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-inheritance", Model);

        Assert.Equal(["CardPayment", "Payment", "PremiumCardPayment", "WirePayment"],
            context.Entities.Select(e => e.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Null(Entity(context, "Payment").BaseEntity);
        Assert.Equal("App.Payment", Entity(context, "CardPayment").BaseEntity);
        Assert.Equal("App.Payment", Entity(context, "WirePayment").BaseEntity);
        Assert.Equal("App.CardPayment", Entity(context, "PremiumCardPayment").BaseEntity);
        Assert.Equal(["Id", "Amount", "CreatedAt", "Iban"], PropertyNames(Entity(context, "WirePayment")));

        var diagram = DiagramBuilder.ErDiagram(context)!;
        Assert.Contains("0 relationships, 3 inheritance links.", diagram);
        Assert.Equal(3, diagram.Split('\n').Count(l => l.Contains("||..o|") && l.Contains("\"inherits\"")));
    }
}
