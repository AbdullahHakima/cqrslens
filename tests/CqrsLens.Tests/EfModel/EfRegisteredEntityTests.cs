using CqrsLens.Tests.Hardening;
using Xunit;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: entity types a context registers without a DbSet (<c>Entity&lt;T&gt;()</c>, <c>ApplyConfiguration</c>, <c>ApplyConfigurationsFromAssembly</c>) belong to that context only.</summary>
public sealed class EfRegisteredEntityTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void RegisteredEntities_JoinTheirContext_AndNoOther(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("ef-registered")
            .Project("Domain")
            .File("Domain/Ef.cs", EfModelTestSupport.EfStubs + """

                namespace Microsoft.EntityFrameworkCore
                {
                    public interface IEntityTypeConfiguration<T> where T : class { void Configure(object builder); }
                }
                """)
            .File("Domain/Model.cs", """
                namespace Shop.Domain;
                public class Order { public int Id { get; set; } }
                public class AuditEntry { public int Id { get; set; } }
                public class Tag { public int Id { get; set; } }
                public class Coupon { public int Id { get; set; } }
                public class Region { public int Id { get; set; } }
                public interface IDomainMarker { }
                """)
            .File("Domain/DomainConfigurations.cs", """
                using Microsoft.EntityFrameworkCore;
                namespace Shop.Domain;
                public sealed class RegionConfiguration : IEntityTypeConfiguration<Region> { public void Configure(object builder) { } }
                """)
            .Project("Infra", """<ItemGroup><ProjectReference Include="../Domain/Domain.csproj" /></ItemGroup>""")
            .File("Infra/Configurations.cs", """
                using Microsoft.EntityFrameworkCore;
                using Shop.Domain;
                namespace Shop.Infra;
                public sealed class TagConfiguration : IEntityTypeConfiguration<Tag> { public void Configure(object builder) { } }
                public sealed class CouponConfiguration : IEntityTypeConfiguration<Coupon> { public void Configure(object builder) { } }
                """)
            .File("Infra/Contexts.cs", """
                using System.Reflection;
                using Microsoft.EntityFrameworkCore;
                using Shop.Domain;
                namespace Shop.Infra;
                public class ShopContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected void OnModelCreating(ModelBuilder modelBuilder)
                    {
                        modelBuilder.Entity<AuditEntry>();
                        modelBuilder.ApplyConfiguration(new TagConfiguration());
                    }
                }
                public class AssemblyContext : DbContext
                {
                    protected void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
                }
                public class MarkerContext : DbContext
                {
                    protected void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyConfigurationsFromAssembly(typeof(IDomainMarker).Assembly);
                }
                public class PlainContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);

        string[] EntitiesOf(string context) => result.DbContexts.Single(c => c.Name == context).Entities.Select(e => e.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["AuditEntry", "Order", "Tag"], EntitiesOf("ShopContext"));
        Assert.Equal(["Coupon", "Tag"], EntitiesOf("AssemblyContext"));
        Assert.Equal(["Region"], EntitiesOf("MarkerContext"));
        Assert.Equal(["Order"], EntitiesOf("PlainContext"));
    }
}
