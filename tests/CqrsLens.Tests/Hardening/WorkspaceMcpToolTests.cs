using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>The <c>get_workspace_topology</c> MCP tool answers with the same topology as the CLI, as text or structured JSON.</summary>
public sealed class WorkspaceMcpToolTests
{
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private static string Slnx(string project) => $"<Solution><Project Path=\"{project}\" /></Solution>";

    private static HardeningFixture Fixture()
    {
        var fx = new HardeningFixture("ws-mcp");
        fx.File("protos/basket.proto", "package BasketApi;\nservice Basket {\n}\n")
          .Project("basket/Basket.Api", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Server\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("basket/Basket.Api/Program.cs", WebProgram).File("basket/Basket.slnx", Slnx("Basket.Api/Basket.Api.csproj"))
          .Project("web/Web.Bff", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Client\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("web/Web.Bff/Program.cs", WebProgram).File("web/Web.slnx", Slnx("Web.Bff/Web.Bff.csproj"));
        return fx;
    }

    private static JsonObject Call(string root, JsonObject arguments)
    {
        var parameters = new JsonObject { ["name"] = "get_workspace_topology", ["arguments"] = arguments };
        var json = McpToolInvoker.Call(JsonValue.Create(1), parameters, new CliOptions { Path = root, Mcp = true }, new McpScanCache());
        return JsonNode.Parse(json)!.AsObject();
    }

    [Fact]
    public void TextAndJson_DescribeTheSameLink()
    {
        using var fx = Fixture();

        var text = Call(fx.Root, new JsonObject())["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("| Web / Web.Bff | Basket / Basket.Api | gRPC proto | BasketApi.Basket |", text);

        var structured = Call(fx.Root, new JsonObject { ["format"] = "json" })["result"]!["structuredContent"]!;
        Assert.True(structured["distributed"]!.GetValue<bool>());
        Assert.Equal("grpcProto", structured["links"]![0]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public void UnknownFormat_IsRejected()
    {
        using var fx = Fixture();

        var response = Call(fx.Root, new JsonObject { ["format"] = "html" });

        Assert.Contains("'format' must be 'text' or 'json'", response.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
