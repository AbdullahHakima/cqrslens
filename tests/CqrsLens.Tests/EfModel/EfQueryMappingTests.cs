using System.Text.Json;
using CqrsLens.Tests.Hardening;
using Xunit;
using static CqrsLens.Tests.EfModel.EfModelTestSupport;

namespace CqrsLens.Tests.EfModel;

public sealed class EfQueryMappingTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void LocalBuilders_FollowEntityAndConfigurationReceiversWithinEachContext(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("ef-local-builders").Project("App")
            .File("App/Ef.cs", EfStubs)
            .File("App/Model.cs", """
                using Microsoft.EntityFrameworkCore;
                namespace App;
                public class Sale { public int Id { get; set; } }
                public class SaleConfig : IEntityTypeConfiguration<Sale>
                {
                    public void Configure(EntityTypeBuilder<Sale> b)
                    {
                        helpers.ForEach(b => {
                            var unrelated = b;
                            unrelated.ToView("unrelated");
                        });
                        var sale = b;
                        sale.ToTable("history", "archive");
                    }
                }
                public class Archive : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                        => model.ApplyConfiguration(new SaleConfig());
                }
                public class Reports : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                    {
                        var sale = model.Entity<Sale>();
                        var query = sale.HasNoKey();
                        query.ToView("daily", schema: "reporting");
                        sale.ToSqlQuery("SELECT Id FROM private_ledger");
                    }
                }
                public class Live : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                    {
                        model.Entity<Sale>(b => {
                            EntityTypeBuilder<Sale> local = b;
                            local.ToTable("sales");
                        });
                    }
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);
        EntityInfo Sale(string name) => Entity(Assert.Single(result.DbContexts, c => c.Name == name), "Sale");

        Assert.Equal("archive.history", Sale("Archive").Table);
        Assert.Null(Sale("Archive").View);
        Assert.False(Sale("Archive").HasSqlQuery);
        Assert.True(Assert.Single(Sale("Archive").Properties).IsKey);
        Assert.Equal("reporting.daily", Sale("Reports").View);
        Assert.True(Sale("Reports").HasSqlQuery);
        Assert.True(Sale("Reports").IsKeyless);
        Assert.Null(Sale("Reports").Table);
        Assert.Equal("sales", Sale("Live").Table);
        Assert.False(Sale("Live").IsKeyless);
        Assert.DoesNotContain("private_ledger", JsonReportGenerator.Generate(result));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void LocalBuilders_RespectBlockScopeAndStopAtReassignment(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-local-scope", """
            using Microsoft.EntityFrameworkCore;
            namespace App;
            public class Row { public int Id { get; set; } }
            public class Other { public int Id { get; set; } }
            public class Reports : DbContext
            {
                    private ExternalBuilder item;
                protected void OnModelCreating(ModelBuilder model)
                {
                    {
                        var item = model.Entity<Row>();
                        item.ToTable("rows");
                        if (enabled) item = External();
                        item.ToView("stale");
                    }
                    {
                        var item = model.Entity<Other>();
                        item.ToView("others");
                        Replace(ref item);
                        item.HasNoKey();
                    }
                    var unknown = external.Entity<Row>();
                    unknown.HasNoKey();
                    unknown.ToSqlQuery("ignored");
                    item.ToSqlQuery("out of scope");
                    var pair = model.Entity<Row>();
                    (pair, _) = Next();
                    pair.HasNoKey();
                    var replaced = model.Entity<Other>();
                    Replace(out replaced);
                    replaced.ToSqlQuery("ignored");
                    var modelAgain = model.Entity<Row>(x => { });
                    modelAgain.ToView("not an entity builder");
                }
            }
            """);

        var row = Entity(context, "Row");
        var other = Entity(context, "Other");
        Assert.Equal("rows", row.Table);
        Assert.Null(row.View);
        Assert.Equal("others", other.View);
        Assert.Null(other.Table);
        Assert.All(context.Entities, entity =>
        {
            Assert.False(entity.HasSqlQuery);
            Assert.False(entity.IsKeyless);
        });
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void QueryMappings_AreLocalToTheContextThatAppliesThem(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("ef-query-scope").Project("App")
            .File("App/Ef.cs", EfStubs)
            .File("App/Model.cs", """
                using Microsoft.EntityFrameworkCore;
                namespace App;
                public class Sale { public int Id { get; set; } }
                public class SaleConfig : IEntityTypeConfiguration<Sale>
                {
                    public void Configure(EntityTypeBuilder<Sale> builder)
                        => builder.HasNoKey().ToView(name: "sales", schema: "analytics");
                }
                public class Reports : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                        => model.ApplyConfiguration(new SaleConfig());
                }
                public class Exports : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                        => model.ApplyConfigurationsFromAssembly(typeof(SaleConfig).Assembly);
                }
                public class Orders : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                    {
                        model.Entity<Sale>(b => { b.ToTable("orders"); b.ToView("live", "sales"); });
                    }
                }
                public class Archive : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                        => model.Entity<Sale>(e => e.HasNoKey().ToSqlQuery("SELECT Id, Total FROM History"));
                }
                public class Online : DbContext
                {
                    protected void OnModelCreating(ModelBuilder model)
                        => model.Entity<Sale>(b => b.ToTable("orders", "online").ToView("current"));
                }
                public class Plain : DbContext
                {
                    public DbSet<Sale> Sales { get; set; }
                    protected void OnModelCreating(ModelBuilder model)
                    {
                        // model.ApplyConfiguration(new SaleConfig());
                        /* model.Entity<Sale>().ToTable("ignored"); */
                    }
                }
                """);

        var result = Analyzer.Analyze(fx.Root, mode);
        EntityInfo Sale(string name) => Entity(Assert.Single(result.DbContexts, c => c.Name == name), "Sale");

        Assert.Equal("analytics.sales", Sale("Reports").View);
        Assert.Equal("analytics.sales", Sale("Exports").View);
        Assert.Null(Sale("Reports").Table);
        Assert.True(Sale("Reports").IsKeyless);
        Assert.DoesNotContain(Sale("Reports").Properties, p => p.IsKey);
        Assert.Equal("orders", Sale("Orders").Table);
        Assert.Equal("sales.live", Sale("Orders").View);
        Assert.False(Sale("Orders").IsKeyless);
        Assert.True(Assert.Single(Sale("Orders").Properties).IsKey);
        Assert.False(Sale("Orders").HasSqlQuery);
        Assert.True(Sale("Archive").HasSqlQuery);
        Assert.True(Sale("Archive").IsKeyless);
        Assert.Null(Sale("Archive").View);
        Assert.Equal("online.orders", Sale("Online").Table);
        Assert.Equal("current", Sale("Online").View);
        Assert.Null(Sale("Plain").View);
        Assert.Null(Sale("Plain").Table);
        Assert.False(Sale("Plain").HasSqlQuery);
        Assert.True(Assert.Single(Sale("Plain").Properties).IsKey);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void QueryMappings_ReachReportsAndFilteredAgentResults_WithoutSqlText(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-query-reports", """"
            using Microsoft.EntityFrameworkCore;
            namespace App;
            public class Rollup { public int Count { get; set; } }
            public class Totals { public decimal Sum { get; set; } }
            public class Reports : DbContext
            {
                protected void OnModelCreating(ModelBuilder model)
                {
                    model.Entity<Rollup>().HasNoKey().ToView("daily", schema: "reporting");
                    model.Entity<Totals>().HasNoKey().ToSqlQuery("""
                        SELECT sum("Amount") AS Sum FROM private_ledger
                        """);
                }
            }
            """");
        var result = new AnalysisResult { RootPath = Path.GetTempPath() };
        result.DbContexts.Add(context);

        var json = JsonReportGenerator.Generate(result);
        using var document = JsonDocument.Parse(json);
        var entities = document.RootElement.GetProperty("dbContexts")[0].GetProperty("entities");
        Assert.Equal("reporting.daily", entities[0].GetProperty("view").GetString());
        Assert.False(entities[0].TryGetProperty("table", out _));
        Assert.False(entities[0].TryGetProperty("hasSqlQuery", out _));
        Assert.True(entities[1].GetProperty("hasSqlQuery").GetBoolean());
        Assert.False(entities[1].TryGetProperty("view", out _));
        Assert.DoesNotContain("private_ledger", json);

        var agent = AgentDataModelGenerator.GenerateJson(result, entity: "Totals");
        var total = Assert.Single(agent["dbContexts"]![0]!["entities"]!.AsArray());
        Assert.True(total!["hasSqlQuery"]!.GetValue<bool>());
        Assert.DoesNotContain("private_ledger", agent.ToJsonString());
        foreach (var report in new[] { ReportGenerator.Generate(result), HtmlReportGenerator.Generate(result), AgentDataModelGenerator.GenerateText(result) })
        {
            Assert.Contains("view reporting.daily", report);
            Assert.Contains("SQL query", report);
            Assert.DoesNotContain("private_ledger", report);
        }
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void QueryMappings_SkipUnresolvedNamesCommentsAndUnrelatedCalls(AnalysisMode mode)
    {
        var context = ScanSingleContext(mode, "ef-query-negative", """
            using Microsoft.EntityFrameworkCore;
            namespace App;
            public class Row { public int Id { get; set; } }
            public class Reports : DbContext
            {
                protected void OnModelCreating(ModelBuilder model)
                {
                    // model.Entity<Row>().ToView("ignored");
                    model.Entity<Row>(b =>
                    {
                        b.ToView(GetName());
                        b.ToView($"report_{tenant}");
                        b.ToView("report_" + tenant);
                        b.ToSqlQuery(null);
                        b.ToSqlQuery("");
                        // b.HasNoKey();
                        /* b.ToSqlQuery("not a query"); */
                        other.ToView("unrelated");
                        other.ToSqlQuery("unrelated");
                    });
                }
            }
            """);

        var row = Entity(context, "Row");
        Assert.Null(row.View);
        Assert.False(row.HasSqlQuery);
        Assert.True(Assert.Single(row.Properties).IsKey);
    }
}
