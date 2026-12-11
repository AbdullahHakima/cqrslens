using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>gRPC evidence for cross-solution microservices: a client stub of a .proto service links to the one project serving it.</summary>
public sealed class WorkspaceGrpcTests
{
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private const string Proto = """
        syntax = "proto3";
        option csharp_namespace = "Basket.Grpc";
        package BasketApi;

        service Basket {
          rpc GetBasket (BasketRequest) returns (BasketReply);
        }
        // service Commented { }
        message BasketRequest { string id = 1; }
        message BasketReply { string id = 1; }
        """;

    private static string Slnx(params string[] projects) => "<Solution>" + string.Concat(projects.Select(p => $"<Project Path=\"{p}\" />")) + "</Solution>";

    private static string Protobuf(string include, string role) => $"<ItemGroup><Protobuf Include=\"{include}\" GrpcServices=\"{role}\" /></ItemGroup>";

    private static HardeningFixture Fixture(string name, string serverRole, string clientRole, bool secondServer = false)
    {
        var fx = new HardeningFixture(name);
        fx.File("protos/basket.proto", Proto)
          .Project("basket/Basket.Api", Protobuf("../../protos/basket.proto", serverRole), sdk: "Microsoft.NET.Sdk.Web").File("basket/Basket.Api/Program.cs", WebProgram)
          .File("basket/Basket.slnx", Slnx("Basket.Api/Basket.Api.csproj"))
          .Project("web/Web.Bff", Protobuf("../../protos/basket.proto", clientRole), sdk: "Microsoft.NET.Sdk.Web").File("web/Web.Bff/Program.cs", WebProgram)
          .File("web/Web.slnx", Slnx("Web.Bff/Web.Bff.csproj"));
        if (secondServer)
            fx.Project("legacy/Legacy.Api", Protobuf("../../protos/basket.proto", "Server"), sdk: "Microsoft.NET.Sdk.Web").File("legacy/Legacy.Api/Program.cs", WebProgram)
              .File("legacy/Legacy.slnx", Slnx("Legacy.Api/Legacy.Api.csproj"));
        return fx;
    }

    [Fact]
    public void ParseServices_QualifiesByPackage_AndSkipsComments()
    {
        Assert.Equal([("BasketApi.Basket", 5)], WorkspaceGrpcLinks.ParseServices(Proto));
        Assert.Equal([("Greeter", 1)], WorkspaceGrpcLinks.ParseServices("service Greeter {\n}"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void ClientStub_LinksToTheProjectServingTheService(AnalysisMode mode)
    {
        using var fx = Fixture("ws-grpc", "Server", "Client");

        var ws = Analyzer.Analyze(fx.Root, mode).Workspace!;

        var link = Assert.Single(ws.Links);
        Assert.Equal((WorkspaceLinkKind.GrpcProto, "Web", "Basket", "Web.Bff", "Basket.Api", "BasketApi.Basket", "protos/basket.proto", 5),
            (link.Kind, link.FromUnit, link.ToUnit, link.FromProject, link.ToProject, link.Label, link.Location!.File, link.Location.Line));
        Assert.True(ws.IsDistributed);
    }

    [Fact]
    public void BothRoles_AreNeitherClientNorServer()
    {
        using var fx = Fixture("ws-grpc-both", "Both", "Client");

        Assert.Empty(Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!.Links);
    }

    [Fact]
    public void TwoServersForOneService_RefuseTheLink()
    {
        using var fx = Fixture("ws-grpc-two", "Server", "Client", secondServer: true);

        var ws = Analyzer.Analyze(fx.Root, AnalysisMode.Text).Workspace!;

        Assert.Empty(ws.Links);
        Assert.Equal(1, ws.RefusedLinks["ambiguous-grpc-server"]);
    }
}
