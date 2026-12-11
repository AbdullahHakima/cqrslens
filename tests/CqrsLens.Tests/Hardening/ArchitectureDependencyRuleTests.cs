using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>User-defined dependency rules ("layer A must not depend on B") over project references, packages and usings.</summary>
public sealed class ArchitectureDependencyRuleTests
{
    private static string Ref(string name) => $"<ItemGroup><ProjectReference Include=\"../{name}/{name}.csproj\" /></ItemGroup>";

    /// <summary>Shop.Domain -> Shop.Common -> Shop.Infrastructure (which pulls EF Core): the domain leaks transitively.</summary>
    private static HardeningFixture Shop(string rulesJson)
    {
        var fx = new HardeningFixture("archrule-dep");
        fx.Project("Shop.Domain", Ref("Shop.Common"))
          .Project("Shop.Common", Ref("Shop.Infrastructure"))
          .Project("Shop.Infrastructure", "<ItemGroup><PackageReference Include=\"Microsoft.EntityFrameworkCore.SqlServer\" Version=\"8.0.0\" /></ItemGroup>")
          .File("Shop.Domain/Order.cs", """
              using System;
              using Microsoft.EntityFrameworkCore;
              // using Shop.Infrastructure.Data;
              namespace Shop.Domain.Orders;
              public class Order { }
              """)
          .File("Shop.Domain/Clean.cs", "namespace Shop.Domain.Customers; public class Customer { }")
          .File("Shop.Common/Util.cs", "using Shop.Infrastructure.Data;\nnamespace Shop.Common;\npublic class Util { }")
          .File("Shop.Infrastructure/Db.cs", "namespace Shop.Infrastructure.Data; public class Db { }")
          .File(ConfigurationLoader.FileName, $$"""{ "layers": { "Shop.Common": "Shared" }, "architectureRules": [ {{rulesJson}} ] }""");
        return fx;
    }

    private static AnalysisResult Analyze(HardeningFixture fx, AnalysisMode mode)
    {
        var settings = ConfigurationLoader.Load(fx.Root);
        return Analyzer.Analyze(fx.Root, mode, new AnalysisOptions { ArchitectureRules = settings.ArchitectureRules, LayerOverrides = settings.LayerOverrides });
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Layer_rule_reports_transitive_project_dependency_with_its_path(AnalysisMode mode)
    {
        using var fx = Shop("""{ "id": "domain-pure", "from": ["layer:Domain"], "mustNotDependOn": ["layer:Infrastructure"], "severity": "error", "because": "keep it clean" }""");

        var finding = Assert.Single(Analyze(fx, mode).Checks, c => c.Code == "domain-pure");

        Assert.Equal(CheckSeverity.Error, finding.Severity);
        Assert.Equal("Shop.Domain -> Shop.Infrastructure", finding.Target);
        Assert.Contains("via Shop.Domain -> Shop.Common -> Shop.Infrastructure", finding.Message);
        Assert.EndsWith("Reason: keep it clean", finding.Message);
        Assert.Equal("Shop.Domain/Shop.Domain.csproj", finding.Location!.File);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Non_transitive_rule_only_sees_direct_references(AnalysisMode mode)
    {
        using var fx = Shop("""{ "id": "domain-direct", "from": ["project:Shop.Domain"], "mustNotDependOn": ["project:Shop.Infrastructure"], "transitive": false }""");

        Assert.DoesNotContain(Analyze(fx, mode).Checks, c => c.Code == "domain-direct");
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Package_rule_follows_references_to_the_package_owner(AnalysisMode mode)
    {
        using var fx = Shop("""{ "id": "no-ef", "from": ["layer:Domain"], "mustNotDependOn": ["package:Microsoft.EntityFrameworkCore*"] }""");

        var finding = Assert.Single(Analyze(fx, mode).Checks, c => c.Code == "no-ef");

        Assert.Equal(CheckSeverity.Warning, finding.Severity);
        Assert.Equal("Shop.Domain -> package:Microsoft.EntityFrameworkCore.SqlServer", finding.Target);
        Assert.Contains("through Shop.Domain -> Shop.Common -> Shop.Infrastructure", finding.Message);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Namespace_target_flags_written_usings_but_not_commented_ones(AnalysisMode mode)
    {
        using var fx = Shop("""{ "id": "no-ef-ns", "from": ["project:Shop.Domain"], "mustNotDependOn": ["namespace:Microsoft.EntityFrameworkCore.*", "namespace:Shop.Infrastructure.*"] }""");

        var finding = Assert.Single(Analyze(fx, mode).Checks, c => c.Code == "no-ef-ns");

        Assert.Equal("Shop.Domain -> namespace:Microsoft.EntityFrameworkCore", finding.Target);
        Assert.Equal("Shop.Domain/Order.cs", finding.Location!.File);
        Assert.Equal(2, finding.Location.Line);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Namespace_from_checks_files_by_declared_namespace(AnalysisMode mode)
    {
        using var fx = Shop("""{ "id": "common-no-infra", "from": ["namespace:Shop.Common.*"], "mustNotDependOn": ["namespace:Shop.*"] }""");

        var finding = Assert.Single(Analyze(fx, mode).Checks, c => c.Code == "common-no-infra");

        Assert.Equal("Shop.Common -> namespace:Shop.Infrastructure.Data", finding.Target);
        Assert.Equal("Shop.Common/Util.cs", finding.Location!.File);
    }

    [Fact]
    public void Changing_rules_between_scans_is_not_served_from_the_cache()
    {
        using var fx = Shop("""{ "id": "domain-pure", "from": ["layer:Domain"], "mustNotDependOn": ["layer:Infrastructure"] }""");

        var withoutRules = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions());
        var withRules = Analyze(fx, AnalysisMode.Text);

        Assert.DoesNotContain(withoutRules.Checks, c => c.Code == "domain-pure");
        Assert.Single(withRules.Checks, c => c.Code == "domain-pure");
    }
}
