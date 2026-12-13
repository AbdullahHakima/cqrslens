using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// R5: an Aspire AppHost plus one API was labelled "Microservices / Distributed" (ardalis/CleanArchitecture), as were
/// repositories holding several independent solutions (template + sample, book chapters). Styles are now decided per
/// solution, and a class library that maps endpoints is not a runnable API.
/// </summary>
public sealed class ArchitectureStyleSolutionTests
{
    private const string Micro = "Microservices / Distributed";
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";
    private const string AppHostCsproj = """
        <Project Sdk="Aspire.AppHost.Sdk/9.0.0"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
        """;

    private static HardeningFixture Api(HardeningFixture fx, string dir) =>
        fx.Project(dir, sdk: "Microsoft.NET.Sdk.Web").File($"{dir}/Program.cs", WebProgram);

    [Fact]
    public void AppHostWithOneApi_IsNotMicroservices()
    {
        using var fx = new HardeningFixture("style-apphost-one");
        Api(fx, "Shop.Web")
          .File("Shop.AppHost/Shop.AppHost.csproj", AppHostCsproj)
          .File("Shop.AppHost/Program.cs", """
              var builder = DistributedApplication.CreateBuilder(args);
              var db = builder.AddPostgres("pg").AddDatabase("shop");
              builder.AddProject<Projects.Shop_Web>("web").WithReference(db);
              builder.Build().Run();
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Contains(result.ServiceProfiles, p => p.RuntimeRole == ServiceRuntimeRole.Orchestrator);
        Assert.NotEmpty(result.IntegrationFlows);
        Assert.DoesNotContain(Micro, result.ArchitectureStyles);
    }

    [Fact]
    public void AppHostWithTwoApis_IsMicroservices()
    {
        using var fx = new HardeningFixture("style-apphost-two");
        Api(fx, "Ordering.Api");
        Api(fx, "Basket.Api")
          .File("Shop.AppHost/Shop.AppHost.csproj", AppHostCsproj)
          .File("Shop.AppHost/Program.cs", "var builder = DistributedApplication.CreateBuilder(args); builder.Build().Run();");

        Assert.Contains(Micro, Analyzer.Analyze(fx.Root, AnalysisMode.Text).ArchitectureStyles);
    }

    [Fact]
    public void LibraryThatMapsEndpoints_IsNotARunnableApi()
    {
        using var fx = new HardeningFixture("style-module-endpoints");
        Api(fx, "Shop.Web")
          .Project("Shop.Modules.Orders")
          .File("Shop.Modules.Orders/OrdersModule.cs", """
              namespace Shop.Modules.Orders;
              public static class OrdersModule
              {
                  public static void MapOrders(this IEndpointRouteBuilder app) => app.MapGet("/orders", () => "[]");
              }
              """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(ServiceRuntimeRole.Library, Assert.Single(result.ServiceProfiles, p => p.ProjectName == "Shop.Modules.Orders").RuntimeRole);
        Assert.DoesNotContain(Micro, result.ArchitectureStyles);
    }

    [Fact]
    public void IndependentSolutions_AreClassifiedSeparately_EvenWithRepeatedProjectNames()
    {
        using var fx = new HardeningFixture("style-solutions");
        // Two book chapters, each a single API named "Fitnet": together they are not a distributed system.
        Api(fx, "chapter-1/Fitnet").File("chapter-1/Fitnet.slnx", """<Solution><Project Path="Fitnet/Fitnet.csproj" /></Solution>""");
        Api(fx, "chapter-2/Fitnet");
        Api(fx, "chapter-2/Payments").File("chapter-2/Fitnet.slnx", """
            <Solution><Project Path="Fitnet/Fitnet.csproj" /><Project Path="Payments/Payments.csproj" /></Solution>
            """);
        Api(fx, "chapter-1-copy/Fitnet").File("chapter-1-copy/Fitnet.sln", """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Fitnet", "Fitnet\Fitnet.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(["chapter-1-copy/Fitnet.sln", "chapter-1/Fitnet.slnx", "chapter-2/Fitnet.slnx"], result.SolutionStyles.Select(s => s.Path));
        Assert.Equal([1, 1, 2], result.SolutionStyles.Select(s => s.HostCount));
        Assert.DoesNotContain(Micro, result.SolutionStyles[0].Styles);
        Assert.Contains(Micro, result.SolutionStyles[2].Styles);
        // The repository is distributed only because chapter 2 is.
        Assert.Contains(Micro, result.ArchitectureStyles);

        var report = JsonReportGenerator.Generate(result);
        Assert.Contains("\"solutions\"", report);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void ControllerSourceSignals_StayWithTheirOwningProjects(AnalysisMode mode)
    {
        const string mvc = "MVC / Controllers";
        using var fx = new HardeningFixture("style-controllers");
        fx.Project("one/Web")
          .File("one/Web/Ignore.cs", """
              // app.MapControllers();
              public abstract class Shared : ControllerBase { }
              """)
          .Project("one/Web.Tests")
          .File("one/Web.Tests/Fake.cs", "public class Fake : ControllerBase { }")
          .File("one.slnx", """<Solution><Project Path="one/Web/Web.csproj" /><Project Path="one/Web.Tests/Web.Tests.csproj" /></Solution>""")
          .Project("two/Web")
          .File("two/Web/Catalog.cs", "public class Catalog : ControllerBase { }")
          .File("two.slnx", """<Solution><Project Path="two/Web/Web.csproj" /></Solution>""")
          .Project("three/Api")
          .File("three/Api/Program.cs", "app.MapDefaultControllerRoute();")
          .File("three.slnx", """<Solution><Project Path="three/Api/Api.csproj" /></Solution>""");

        var result = Analyzer.Analyze(fx.Root, mode);
        var styles = result.SolutionStyles.ToDictionary(s => s.Path, s => s.Styles);
        Assert.DoesNotContain(mvc, styles["one.slnx"]);
        Assert.Contains(mvc, styles["two.slnx"]);
        Assert.Contains(mvc, styles["three.slnx"]);
        Assert.Contains(mvc, result.ArchitectureStyles);
    }

    [Fact]
    public void ControllerInUnlistedProject_OnlyContributesToRepositoryStyles()
    {
        const string mvc = "MVC / Controllers";
        using var fx = new HardeningFixture("style-unlisted");
        fx.Project("One").File("One.slnx", """<Solution><Project Path="One/One.csproj" /></Solution>""")
          .Project("Two").File("Two.slnx", """<Solution><Project Path="Two/Two.csproj" /></Solution>""")
          .Project("Unlisted").File("Unlisted/Program.cs", "app.MapControllers();");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        Assert.Equal(2, result.SolutionStyles.Count);
        Assert.All(result.SolutionStyles, s => Assert.DoesNotContain(mvc, s.Styles));
        Assert.Contains(mvc, result.ArchitectureStyles);
    }

    [Fact]
    public void IndependentSingleApiSolutions_DoNotAddUpToMicroservices()
    {
        using var fx = new HardeningFixture("style-template-sample");
        Api(fx, "src/Clean.Web").File("Clean.slnx", """<Solution><Project Path="src/Clean.Web/Clean.Web.csproj" /></Solution>""");
        Api(fx, "sample/src/Sample.Web").File("sample/Sample.slnx", """<Solution><Project Path="src/Sample.Web/Sample.Web.csproj" /></Solution>""");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(2, result.SolutionStyles.Count);
        Assert.DoesNotContain(Micro, result.ArchitectureStyles);
        // Scanning one solution file reports that solution only, with no per-solution breakdown.
        var single = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions {
            ProjectScope = new HashSet<string>(PathComparer.Ordinal) { Path.Combine(fx.Root, "src", "Clean.Web", "Clean.Web.csproj") } });
        Assert.Empty(single.SolutionStyles);
    }
}
