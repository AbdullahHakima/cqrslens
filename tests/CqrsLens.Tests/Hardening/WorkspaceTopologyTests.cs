using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Cross-solution microservices (docs/design/cross-solution-microservices.md): a system whose services live in separate solutions
/// is distributed only when evidence links them; duplicate, subset and umbrella solutions never count as services talking.
/// </summary>
public sealed class WorkspaceTopologyTests
{
    private const string Micro = "Microservices / Distributed";
    private const string MassTransit = "<ItemGroup><PackageReference Include=\"MassTransit\" Version=\"8.0.0\" /></ItemGroup>";
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private static string Slnx(params string[] projects) => "<Solution>" + string.Concat(projects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>";

    private static HardeningFixture Api(HardeningFixture fx, string dir, string? items = null)
        => fx.Project(dir, items, sdk: "Microsoft.NET.Sdk.Web").File($"{dir}/Program.cs", WebProgram);

    /// <summary>Two services in two solutions: Contracts publishes ContractSigned (its own IntegrationEvents project, shipped as a
    /// package), Passes consumes it through that package.</summary>
    private static HardeningFixture LinkedByEvent(string name, bool consumerReferencesPackage = true, bool withPublisher = true)
    {
        var fx = new HardeningFixture(name);
        fx.File("contracts/Directory.Build.props", "<Project><PropertyGroup><AssemblyName>Acme.$(MSBuildProjectName)</AssemblyName></PropertyGroup></Project>")
          .Project("contracts/Contracts.IntegrationEvents", MassTransit)
          .File("contracts/Contracts.IntegrationEvents/ContractSignedEvent.cs", """
              namespace Acme.Contracts.IntegrationEvents;
              public sealed record ContractSignedEvent(System.Guid Id)
              {
                  public static ContractSignedEvent Create(System.Guid id) => new(id);
              }
              """);
        Api(fx, "contracts/Contracts.Api", MassTransit + "<ItemGroup><ProjectReference Include=\"..\\Contracts.IntegrationEvents\\Contracts.IntegrationEvents.csproj\" /></ItemGroup>")
          .File("contracts/Contracts.Api/SignHandler.cs", withPublisher ? """
              using MassTransit;
              using Acme.Contracts.IntegrationEvents;
              namespace Acme.Contracts.Api;
              public sealed class SignHandler(IPublishEndpoint publishEndpoint)
              {
                  public async System.Threading.Tasks.Task Handle(System.Guid id)
                  {
                      var @event = ContractSignedEvent.Create(id);
                      await publishEndpoint.Publish(@event);
                  }
              }
              """ : "namespace Acme.Contracts.Api; public sealed class Nothing { }")
          .File("contracts/Contracts.slnx", Slnx("Contracts.Api/Contracts.Api.csproj", "Contracts.IntegrationEvents/Contracts.IntegrationEvents.csproj"));
        Api(fx, "passes/Passes.Api", MassTransit + (consumerReferencesPackage
                ? "<ItemGroup><PackageReference Include=\"Acme.Contracts.IntegrationEvents\" Version=\"1.0.0\" /></ItemGroup>" : ""))
          .File("passes/Passes.Api/ContractSignedEventConsumer.cs", """
              using MassTransit;
              using Acme.Contracts.IntegrationEvents;
              namespace Acme.Passes.Api;
              public sealed class ContractSignedEventConsumer : IConsumer<ContractSignedEvent>
              {
                  public System.Threading.Tasks.Task Consume(ConsumeContext<ContractSignedEvent> context) => System.Threading.Tasks.Task.CompletedTask;
              }
              """)
          .File("passes/Passes.slnx", Slnx("Passes.Api/Passes.Api.csproj"));
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void ServicesInSeparateSolutions_LinkedByAnEventAndItsContractPackage_AreDistributed(AnalysisMode mode)
    {
        using var fx = LinkedByEvent("ws-linked-event");

        var result = Analyzer.Analyze(fx.Root, mode);

        var ws = Assert.IsType<WorkspaceTopologyInfo>(result.Workspace);
        Assert.Equal(["contracts/Contracts.slnx", "passes/Passes.slnx"], ws.Solutions.Select(s => s.Path));
        Assert.All(ws.Solutions, s => Assert.Equal(WorkspaceSolutionRole.Unit, s.Role));
        Assert.Equal([("Contracts", WorkspaceUnitKind.Service), ("Passes", WorkspaceUnitKind.Service)], ws.Units.Select(u => (u.Name, u.Kind)));
        Assert.Equal(
            [(WorkspaceLinkKind.IntegrationEvent, "Contracts", "Passes", "Contracts.Api", "Passes.Api", "ContractSignedEvent"),
             (WorkspaceLinkKind.ContractPackage, "Contracts", "Passes", "Contracts.IntegrationEvents", "Passes.Api", "ContractSignedEvent")],
            ws.Links.Select(l => (l.Kind, l.FromUnit, l.ToUnit, l.FromProject, l.ToProject, l.Label)));
        var system = Assert.Single(ws.Systems);
        Assert.True(system.Distributed);
        Assert.Equal(["Contracts", "Passes"], system.Units);
        Assert.Empty(ws.RefusedLinks);
        // Each solution alone has one host, so only the workspace makes the repository distributed.
        Assert.All(result.SolutionStyles, s => Assert.DoesNotContain(Micro, s.Styles));
        Assert.Equal(Micro, result.ArchitectureStyles[0]);
    }

    [Fact]
    public void ContractTypeWithoutAPackageOrProjectReference_IsRefused()
    {
        using var fx = LinkedByEvent("ws-unreferenced", consumerReferencesPackage: false, withPublisher: false);

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Empty(ws.Links);
        Assert.Equal(1, ws.RefusedLinks["unreferenced-contract"]);
        Assert.All(ws.Systems, s => Assert.False(s.Distributed));
    }

    [Fact]
    public void ContractConsumedThroughAProjectReferenceAcrossSolutions_IsAContractProjectLink()
    {
        using var fx = LinkedByEvent("ws-contract-project", consumerReferencesPackage: false, withPublisher: false);
        fx.Project("passes/Passes.Api", MassTransit + "<ItemGroup><ProjectReference Include=\"..\\..\\contracts\\Contracts.IntegrationEvents\\Contracts.IntegrationEvents.csproj\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web");

        var link = Assert.Single(Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!.Links);

        Assert.Equal((WorkspaceLinkKind.ContractProject, "Contracts", "Passes"), (link.Kind, link.FromUnit, link.ToUnit));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void SolutionAndItsAllSolution_AreOneUnit_NotMicroservices(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("ws-overlap");
        Api(fx, "src/Shop.Api");
        Api(fx, "src/Shop.Worker");
        fx.Project("src/Shop.Domain")
          .Project("tests/Shop.Tests", "<ItemGroup><PackageReference Include=\"xunit\" Version=\"2.9.0\" /></ItemGroup>")
          .File("Shop.sln", """
              Microsoft Visual Studio Solution File, Format Version 12.00
              Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Shop.Api", "src\Shop.Api\Shop.Api.csproj", "{11111111-1111-1111-1111-111111111111}"
              EndProject
              Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Shop.Domain", "src\Shop.Domain\Shop.Domain.csproj", "{22222222-2222-2222-2222-222222222222}"
              EndProject
              """)
          .File("Shop.All.slnx", Slnx("src/Shop.Api/Shop.Api.csproj", "src/Shop.Domain/Shop.Domain.csproj", "src/Shop.Worker/Shop.Worker.csproj", "tests/Shop.Tests/Shop.Tests.csproj"))
          .File("Shop.Copy.slnx", Slnx("src/Shop.Api/Shop.Api.csproj", "src/Shop.Domain/Shop.Domain.csproj"));

        var result = Analyzer.Analyze(fx.Root, mode);

        var ws = result.Workspace!;
        // Path order decides which of two identical solutions is the original: Shop.Copy.slnx sorts before Shop.sln.
        Assert.Equal([("Shop.All.slnx", WorkspaceSolutionRole.Unit, ""), ("Shop.Copy.slnx", WorkspaceSolutionRole.Subset, "Shop.All.slnx"), ("Shop.sln", WorkspaceSolutionRole.Duplicate, "Shop.Copy.slnx")],
            ws.Solutions.Select(s => (s.Path, s.Role, string.Join(",", s.Of))));
        var unit = Assert.Single(ws.Units);
        Assert.Equal(("Shop.All", WorkspaceUnitKind.Service), (unit.Name, unit.Kind));
        Assert.Equal(["Shop.Api", "Shop.Worker"], unit.Hosts);
        Assert.False(ws.IsDistributed);
        Assert.Empty(ws.Links);
    }

    [Fact]
    public void UmbrellaSolutionOverUnlinkedServices_IsAnAggregate_AndAddsNoEvidence()
    {
        using var fx = new HardeningFixture("ws-umbrella");
        Api(fx, "orders/Orders.Api").File("orders/Orders.slnx", Slnx("Orders.Api/Orders.Api.csproj"));
        Api(fx, "billing/Billing.Api").File("billing/Billing.slnx", Slnx("Billing.Api/Billing.Api.csproj"));
        fx.File("All.slnx", Slnx("orders/Orders.Api/Orders.Api.csproj", "billing/Billing.Api/Billing.Api.csproj"));

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var ws = result.Workspace!;
        var all = Assert.Single(ws.Solutions, s => s.Path == "All.slnx");
        Assert.Equal(WorkspaceSolutionRole.Aggregate, all.Role);
        Assert.Equal(["billing/Billing.slnx", "orders/Orders.slnx"], all.Of.Order(StringComparer.Ordinal));
        Assert.Equal(["Billing", "Orders"], ws.Units.Select(u => u.Name));
        Assert.Equal(2, ws.Systems.Count);
        Assert.False(ws.IsDistributed);
        // The umbrella itself still reports its two hosts per solution (P3 behaviour), so the repository stays Microservices through it.
        Assert.Contains(result.SolutionStyles, s => s.Path == "All.slnx" && s.Styles.Contains(Micro));
    }

    [Fact]
    public void ServicesSharingALibrarySolution_AreNotLinkedByIt()
    {
        using var fx = new HardeningFixture("ws-shared-kernel");
        // evo-arch shape: the shared kernel has its own solution and ships as a package the services reference.
        fx.Project("common/Common.Core").File("common/Common.Core/Clock.cs", "namespace Common.Core; public sealed class Clock { }")
          .File("common/Common.slnx", Slnx("Common.Core/Common.Core.csproj"));
        const string pkg = "<ItemGroup><PackageReference Include=\"Common.Core\" Version=\"1.0.0\" /></ItemGroup>";
        Api(fx, "orders/Orders.Api", pkg).File("orders/Orders.slnx", Slnx("Orders.Api/Orders.Api.csproj"));
        Api(fx, "billing/Billing.Api", pkg).File("billing/Billing.slnx", Slnx("Billing.Api/Billing.Api.csproj"));

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Equal([("Billing", WorkspaceUnitKind.Service), ("Common", WorkspaceUnitKind.Library), ("Orders", WorkspaceUnitKind.Service)], ws.Units.Select(u => (u.Name, u.Kind)));
        Assert.Empty(ws.Links);
        Assert.False(ws.IsDistributed);
    }

    [Fact]
    public void LibraryListedByTwoServiceSolutions_IsShared_NotALink()
    {
        using var fx = new HardeningFixture("ws-shared-listed");
        fx.Project("common/Common.Core").File("common/Common.Core/Clock.cs", "namespace Common.Core; public sealed class Clock { }");
        const string refCommon = "<ItemGroup><ProjectReference Include=\"..\\..\\common\\Common.Core\\Common.Core.csproj\" /></ItemGroup>";
        Api(fx, "orders/Orders.Api", refCommon).File("orders/Orders.slnx", Slnx("Orders.Api/Orders.Api.csproj", "../common/Common.Core/Common.Core.csproj"));
        Api(fx, "billing/Billing.Api", refCommon).File("billing/Billing.slnx", Slnx("Billing.Api/Billing.Api.csproj", "../common/Common.Core/Common.Core.csproj"));

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Equal(["Billing", "Orders"], ws.Units.Select(u => u.Name));
        Assert.All(ws.Units, u => Assert.Equal(["Common.Core"], u.SharedProjects));
        Assert.Empty(ws.Links);
        Assert.False(ws.IsDistributed);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void HttpClientWhoseBaseAddressNamesAServiceInAnotherSolution_LinksThem(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("ws-http");
        Api(fx, "ordering/Ordering.Api").File("ordering/Ordering.slnx", Slnx("Ordering.Api/Ordering.Api.csproj"));
        Api(fx, "web/Shop.Web")
          .File("web/Shop.Web/Registrations.cs", """
              namespace Shop.Web;
              public static class Registrations
              {
                  public static void Add(IServiceCollection services)
                      => services.AddHttpClient<OrderingClient>(c => c.BaseAddress = new System.Uri("http://ordering-api"));
              }
              public sealed class OrderingClient { }
              """)
          .File("web/Web.slnx", Slnx("Shop.Web/Shop.Web.csproj"));

        var ws = Analyzer.Analyze(fx.Root, mode).Workspace!;

        var link = Assert.Single(ws.Links);
        Assert.Equal((WorkspaceLinkKind.HttpClient, "Web", "Ordering", "Shop.Web", "Ordering.Api", "OrderingClient"),
            (link.Kind, link.FromUnit, link.ToUnit, link.FromProject, link.ToProject, link.Label));
        Assert.True(ws.IsDistributed);
    }

    [Fact]
    public void AppHostDeployingServicesFromOtherSolutions_LinksThemThroughIt()
    {
        using var fx = new HardeningFixture("ws-aspire");
        Api(fx, "ordering/Ordering.Api").File("ordering/Ordering.slnx", Slnx("Ordering.Api/Ordering.Api.csproj"));
        Api(fx, "basket/Basket.Api").File("basket/Basket.slnx", Slnx("Basket.Api/Basket.Api.csproj"));
        fx.File("apphost/Shop.AppHost/Shop.AppHost.csproj", """
              <Project Sdk="Aspire.AppHost.Sdk/9.0.0"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
              """)
          .File("apphost/Shop.AppHost/Program.cs", """
              var builder = DistributedApplication.CreateBuilder(args);
              builder.AddProject<Projects.Ordering_Api>("ordering");
              builder.AddProject("basket", "../../basket/Basket.Api/Basket.Api.csproj");
              builder.Build().Run();
              """)
          .File("apphost/AppHost.slnx", Slnx("Shop.AppHost/Shop.AppHost.csproj"));

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Equal(WorkspaceUnitKind.Orchestration, Assert.Single(ws.Units, u => u.Name == "AppHost").Kind);
        Assert.Equal([("AppHost", "Basket", "basket"), ("AppHost", "Ordering", "ordering")],
            ws.Links.Where(l => l.Kind == WorkspaceLinkKind.AspireOrchestration).Select(l => (l.FromUnit, l.ToUnit, l.Label)));
        var system = Assert.Single(ws.Systems);
        Assert.True(system.Distributed);
        Assert.Equal(["AppHost", "Basket", "Ordering"], system.Units.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RepeatedProjectNames_ArePinnedByLocation_EachCopyLinksToItsOwnService()
    {
        using var fx = new HardeningFixture("ws-copies");
        // Two copies of the same two-solution system (book chapters). Each copy's web client must link to its own Ordering.Api.
        foreach (var chapter in new[] { "chapter-1", "chapter-2" })
        {
            Api(fx, $"{chapter}/ordering/Ordering.Api").File($"{chapter}/ordering/Ordering.slnx", Slnx("Ordering.Api/Ordering.Api.csproj"));
            Api(fx, $"{chapter}/web/Shop.Web")
              .File($"{chapter}/web/Shop.Web/Registrations.cs", """
                  namespace Shop.Web;
                  public static class Registrations
                  {
                      public static void Add(IServiceCollection services) => services.AddHttpClient("ordering-api", c => c.BaseAddress = new System.Uri("http://ordering-api"));
                  }
                  """)
              .File($"{chapter}/web/Web.slnx", Slnx("Shop.Web/Shop.Web.csproj"));
        }

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Equal(["chapter-1/ordering/Ordering", "chapter-1/web/Web", "chapter-2/ordering/Ordering", "chapter-2/web/Web"], ws.Units.Select(u => u.Name));
        Assert.Equal([("chapter-1/web/Web", "chapter-1/ordering/Ordering"), ("chapter-2/web/Web", "chapter-2/ordering/Ordering")],
            ws.Links.Select(l => (l.FromUnit, l.ToUnit)));
        Assert.Equal(2, ws.Systems.Count(s => s.Distributed));
    }

    [Fact]
    public void EquidistantCandidates_AreRefused()
    {
        var root = Path.Combine(Path.GetTempPath(), "ws-pick");
        ProjectInfo P(string dir) => new() { Name = "Ordering.Api", FilePath = Path.Combine(root, dir, "Ordering.Api.csproj"), DirectoryPath = Path.Combine(root, dir) };
        var a = P("a/Ordering.Api"); var b = P("b/Ordering.Api");

        Assert.Null(WorkspaceTopologyBuilder.PickNearest([a, b], Path.Combine(root, "web")));
        Assert.Same(a, WorkspaceTopologyBuilder.PickNearest([a, b], Path.Combine(root, "a", "web")));
    }

    [Fact]
    public void SingleSolutionRepository_HasNoWorkspace_AndItsJsonIsUnchanged()
    {
        using var fx = new HardeningFixture("ws-single");
        Api(fx, "src/Shop.Api").File("Shop.slnx", Slnx("src/Shop.Api/Shop.Api.csproj"));

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Null(result.Workspace);
        Assert.DoesNotContain("\"workspace\"", JsonReportGenerator.Generate(result));
    }

    [Fact]
    public void ExplicitSolutions_FormTheWorkspace_EvenWithAProjectScope()
    {
        using var fx = LinkedByEvent("ws-explicit");
        fx.File("unrelated/Other.slnx", Slnx("../passes/Passes.Api/Passes.Api.csproj"));
        var contracts = Path.Combine(fx.Root, "contracts", "Contracts.slnx");
        var passes = Path.Combine(fx.Root, "passes", "Passes.slnx");
        var scope = SolutionFileReader.Read(contracts).ProjectPaths.Concat(SolutionFileReader.Read(passes).ProjectPaths).ToHashSet(PathComparer.Ordinal);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { ProjectScope = scope, WorkspaceSolutions = [contracts, passes] });

        Assert.Equal(["contracts/Contracts.slnx", "passes/Passes.slnx"], result.Workspace!.Solutions.Select(s => s.Path));
        Assert.True(result.Workspace.IsDistributed);
        // A project scope without named solutions (one .sln) has no workspace.
        Assert.Null(Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { ProjectScope = scope }).Workspace);
    }

    [Fact]
    public void Json_CarriesTheWorkspace()
    {
        using var fx = LinkedByEvent("ws-json");

        var json = JsonReportGenerator.Generate(Analyzer.Analyze(fx.Root, AnalysisMode.Text));

        Assert.Contains("\"workspace\": {", json);
        Assert.Contains("\"distributed\": true", json);
        Assert.Contains("\"kind\": \"contractPackage\"", json);
        Assert.Contains("\"role\": \"unit\"", json);
    }
}
