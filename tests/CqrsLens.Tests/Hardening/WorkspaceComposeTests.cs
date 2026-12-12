using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>Compose evidence for cross-solution microservices: explicit <c>depends_on</c> and environment URLs between services whose
/// builds map to scanned projects. Infrastructure images never map, and co-deployment alone is not a link.</summary>
public sealed class WorkspaceComposeTests
{
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private static string Slnx(params string[] projects) => "<Solution>" + string.Concat(projects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>";

    private static HardeningFixture Api(HardeningFixture fx, string dir) => fx.Project(dir, sdk: "Microsoft.NET.Sdk.Web").File($"{dir}/Program.cs", WebProgram);

    [Fact]
    public void Parse_ReadsBuildsDependsOnAndEnvironment_InEveryBlockForm()
    {
        var services = ComposeFileReader.Parse("""
            version: "3.4"
            x-common: &common
              restart: always
            services:
              # the gateway
              web:
                build:
                  context: .
                  dockerfile: src/Web/Dockerfile   # comment
                depends_on:
                  - ordering-api
                  - "rabbitmq"
                environment:
                  - Urls__Ordering=http://ordering-api:80
                  - ASPNETCORE_ENVIRONMENT=Development
              ordering-api: &ordering
                build: ./src/Ordering.Api
                depends_on:
                  sqldata:
                    condition: service_healthy
                  rabbitmq:
                    condition: service_started
                environment:
                  ConnectionString: "Server=sqldata;Database=orders"
                  Basket__Url: http://basket-api
              basket-api:
                image: eshop/basket
                depends_on: [redis, rabbitmq]
              rabbitmq:
                image: rabbitmq:3-management
            volumes:
              data:
            """);

        Assert.Equal(["web", "ordering-api", "basket-api", "rabbitmq"], services.Select(s => s.Name));
        var web = services[0];
        Assert.Equal((".", "src/Web/Dockerfile"), (web.BuildContext, web.Dockerfile));
        Assert.Equal(["ordering-api", "rabbitmq"], web.DependsOn.Select(d => d.Target));
        Assert.Equal(["http://ordering-api:80", "Development"], web.Environment.Select(e => e.Value));
        var ordering = services[1];
        Assert.Equal(("./src/Ordering.Api", (string?)null), (ordering.BuildContext, ordering.Dockerfile));
        Assert.Equal(["sqldata", "rabbitmq"], ordering.DependsOn.Select(d => d.Target));
        Assert.Equal(["Server=sqldata;Database=orders", "http://basket-api"], ordering.Environment.Select(e => e.Value));
        Assert.Equal(["redis", "rabbitmq"], services[2].DependsOn.Select(d => d.Target));
        Assert.Null(services[3].BuildContext);
        Assert.Equal(16, ordering.Line);
    }

    [Theory]
    [InlineData("docker-compose.yml", true)]
    [InlineData("docker-compose.override.yaml", true)]
    [InlineData("compose.yaml", true)]
    [InlineData("Compose.Prod.YML", true)]
    [InlineData("build.yml", false)]
    [InlineData("docker-compose.dcproj", false)]
    public void ComposeFileNames(string name, bool expected) => Assert.Equal(expected, ComposeFileReader.IsComposeFileName(name));

    private static HardeningFixture ComposeFixture(string name, string compose)
    {
        var fx = new HardeningFixture(name);
        Api(fx, "src/ordering/Ordering.Api").File("src/ordering/Ordering.Api/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nENTRYPOINT [\"dotnet\", \"Ordering.Api.dll\"]\n")
          .File("src/ordering/Ordering.slnx", Slnx("Ordering.Api/Ordering.Api.csproj"));
        Api(fx, "src/web/Shop.Web")
          .File("src/web/Web.slnx", Slnx("Shop.Web/Shop.Web.csproj"))
          // A Dockerfile outside the project folder, found through its ENTRYPOINT.
          .File("docker/web.Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nCOPY . .\nENTRYPOINT dotnet Shop.Web.dll\n")
          .File("docker-compose.yml", compose);
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void DependsOnAndEnvironmentUrls_LinkTheProjectsTheServicesBuild(AnalysisMode mode)
    {
        using var fx = ComposeFixture("ws-compose", """
            services:
              web:
                build:
                  context: .
                  dockerfile: docker/web.Dockerfile
                depends_on:
                  - ordering
                  - rabbitmq
                environment:
                  - Ordering__Url=http://ordering:8080
              ordering:
                build: src/ordering/Ordering.Api
                depends_on:
                  - rabbitmq
              rabbitmq:
                image: rabbitmq:3-management
            """);

        var ws = Analyzer.Analyze(fx.Root, mode).Workspace!;

        var link = Assert.Single(ws.Links);
        Assert.Equal((WorkspaceLinkKind.Compose, "Web", "Ordering", "Shop.Web", "Ordering.Api", "ordering", "docker-compose.yml", 7),
            (link.Kind, link.FromUnit, link.ToUnit, link.FromProject, link.ToProject, link.Label, link.Location!.File, link.Location.Line));
        Assert.True(ws.IsDistributed);
        Assert.Empty(ws.RefusedLinks);
    }

    [Fact]
    public void ServicesOnlyCoDeployed_OrWiredToInfrastructure_AreNotLinked()
    {
        using var fx = ComposeFixture("ws-compose-codeploy", """
            services:
              web:
                build:
                  context: .
                  dockerfile: docker/web.Dockerfile
                depends_on: [rabbitmq]
              ordering:
                build: src/ordering/Ordering.Api
                environment:
                  - Bus=amqp://rabbitmq
              tool:
                build: ./tools/unknown
              rabbitmq:
                image: rabbitmq
            """);

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Empty(ws.Links);
        Assert.False(ws.IsDistributed);
        Assert.Equal(1, ws.RefusedLinks["compose-service-unmapped"]);
    }

    [Fact]
    public void OverrideFile_AddsLinksToServicesBuiltInTheBaseFile()
    {
        using var fx = ComposeFixture("ws-compose-override", """
            services:
              web:
                build:
                  context: .
                  dockerfile: docker/web.Dockerfile
              ordering:
                build: src/ordering/Ordering.Api
            """);
        fx.File("docker-compose.override.yml", """
            services:
              web:
                environment:
                  Ordering__Url: "http://ordering"
            """);

        var link = Assert.Single(Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!.Links);

        Assert.Equal(("docker-compose.override.yml", "ordering"), (link.Location!.File, link.Label));
    }

    [Fact]
    public void EditingTheComposeFile_InvalidatesAWarmScan()
    {
        using var fx = ComposeFixture("ws-compose-cache", """
            services:
              web:
                build:
                  context: .
                  dockerfile: docker/web.Dockerfile
              ordering:
                build: src/ordering/Ordering.Api
            """);
        var first = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = DateTimeOffset.UnixEpoch });
        Assert.Empty(first.Workspace!.Links);

        System.IO.File.AppendAllText(Path.Combine(fx.Root, "docker-compose.yml"), "\n    depends_on:\n      - web\n");
        var second = Analyzer.Analyze(fx.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = DateTimeOffset.UnixEpoch });

        Assert.Equal(("Ordering", "Web"), (Assert.Single(second.Workspace!.Links).FromUnit, second.Workspace.Links[0].ToUnit));
    }
}
