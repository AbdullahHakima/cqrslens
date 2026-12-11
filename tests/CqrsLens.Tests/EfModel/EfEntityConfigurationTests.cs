using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: keys, tables and by-name members that EF Core reads from type attributes and Fluent configuration.</summary>
public sealed class EfEntityConfigurationTests
{
    private const string Model = """
        using System;
        using System.ComponentModel.DataAnnotations.Schema;
        using Microsoft.EntityFrameworkCore;
        namespace App;

        [PrimaryKey(nameof(StudentId), nameof(CourseId))]
        public sealed partial class Enrollment { public int StudentId { get; set; } public int CourseId { get; set; } public int Id { get; set; } }

        [Keyless]
        public class SalesRow { public int Id { get; set; } public decimal Total { get; set; } }

        public class Report { public int Id { get; set; } }

        [Serializable]
        [Table("legacy_people", Schema = "hr"), Obsolete]
        public class Person { public int PersonId { get; set; } }

        public class Payment
        {
            public int Id { get; set; }
            private string _cardNumber = "";
            private readonly DateTime? _expiry;
            public void Touch() { var _local = 1; }
        }

        public class AppDbContext : DbContext
        {
            public DbSet<Enrollment> Enrollments { get; set; } = null!;
            public DbSet<SalesRow> Sales { get; set; } = null!;
            public DbSet<Report> Reports { get; set; } = null!;
            public DbSet<Person> People { get; set; } = null!;
            public DbSet<Payment> Payments { get; set; } = null!;
            protected void OnModelCreating(ModelBuilder modelBuilder)
            {
                modelBuilder.Entity<Report>().HasNoKey().ToView("reports");
                modelBuilder.Entity<Payment>(b =>
                {
                    b.ToTable("payments", schema: "billing");
                    b.Property<int>("BuyerId");
                    b.Property("_cardNumber").HasColumnName("CardNumber").HasMaxLength(20);
                    b.Property("_expiry");
                    b.Property("_local");
                    b.Property("Missing");
                });
            }
        }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void AttributesAndFluentConfiguration_SetKeysTablesAndByNameMembers(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-entity-configuration", Model);

        var enrollment = Entity(context, "Enrollment");
        Assert.Equal(["CourseId", "StudentId"], enrollment.Properties.Where(p => p.IsKey).Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());

        var sales = Entity(context, "SalesRow");
        Assert.True(sales.IsKeyless);
        Assert.DoesNotContain(sales.Properties, p => p.IsKey);
        var report = Entity(context, "Report");
        Assert.True(report.IsKeyless);
        Assert.DoesNotContain(report.Properties, p => p.IsKey);

        Assert.Equal("hr.legacy_people", Entity(context, "Person").Table);
        Assert.Null(enrollment.Table);

        var payment = Entity(context, "Payment");
        Assert.Equal("billing.payments", payment.Table);
        Assert.False(payment.IsKeyless);
        Assert.Equal(["Id", "BuyerId", "CardNumber", "_expiry"], PropertyNames(payment));
        Assert.Equal(("int", "shadow"), (payment.Properties[1].Type, payment.Properties[1].MappedFrom));
        Assert.Equal(("string", "field"), (payment.Properties[2].Type, payment.Properties[2].MappedFrom));
        Assert.Equal(("DateTime?", "field"), (payment.Properties[3].Type, payment.Properties[3].MappedFrom));
        Assert.Null(payment.Properties[0].MappedFrom);
    }

    [Fact]
    public void LeadingAttributes_AreReadAcrossModifiersAndAttributeLists_ButNotAssemblyAttributes()
    {
        var scan = SourceFileScanner.ScanText("""
            [assembly: System.Reflection.AssemblyTitle("x")]
            namespace App;
            [A] [B(1), C("x, y")]
            public sealed partial class Thing { }
            """);

        Assert.Equal(["[A]", "[B(1)]", "[C(\"x, y\")]"], Assert.Single(scan.Classes).Attributes);
    }
}
