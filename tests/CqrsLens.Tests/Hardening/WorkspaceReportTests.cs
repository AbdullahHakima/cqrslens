using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>Every report surface carries the workspace topology when one exists, and none mentions it for a single solution.</summary>
public sealed class WorkspaceReportTests
{
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private static string Slnx(string project) => $"<Solution><Project Path=\"{project}\" /></Solution>";

    private static HardeningFixture TwoServices(string name)
    {
        var fx = new HardeningFixture(name);
        fx.File("protos/basket.proto", "package BasketApi;\nservice Basket {\n}\n")
          .Project("basket/Basket.Api", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Server\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("basket/Basket.Api/Program.cs", WebProgram).File("basket/Basket.slnx", Slnx("Basket.Api/Basket.Api.csproj"))
          .Project("web/Web.Bff", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Client\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("web/Web.Bff/Program.cs", WebProgram).File("web/Web.slnx", Slnx("Web.Bff/Web.Bff.csproj"));
        return fx;
    }

    [Fact]
    public void MarkdownHtmlAgentAndConsole_ShowTheTopology()
    {
        using var fx = TwoServices("ws-report");
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var md = ReportGenerator.Generate(result);
        Assert.Contains("## Workspace Topology", md);
        Assert.Contains("_2 solution(s), 2 unit(s) (2 service(s)), 1 link(s), 1 system(s), 1 distributed.", md);
        Assert.Contains("    ws_Web -->|\"gRPC proto\"| ws_Basket", md);
        Assert.Contains("| Web / Web.Bff | Basket / Basket.Api | gRPC proto | BasketApi.Basket | protos/basket.proto:2:1 |", md);
        Assert.Contains("| basket/Basket.slnx | unit | Basket | 1 |", md);

        var html = HtmlReportGenerator.Generate(result, DiagramRenderMode.Mermaid);
        Assert.Contains("<section id=\"workspace-topology\">", html);
        Assert.Contains("<a href=\"#workspace-topology\">Workspace Topology</a>", html);
        Assert.Contains("<td>gRPC proto</td><td>BasketApi.Basket</td>", html);

        var agent = AgentReportGenerator.Generate(result) + AgentReportGenerator.GenerateDnaAndIndex(result, includeIndex: true);
        Assert.Contains("- **Workspace Topology**: 2 solution(s)", agent);
        Assert.Contains("  - `Web` → `Basket`: gRPC proto", agent);

        Assert.Contains("2 unit(s) (2 service(s)), 1 link(s)", ConsoleArtwork.RenderSummaryCard(result, "ARCHITECTURE.md", useColor: false, width: 160));
    }

    [Fact]
    public void SingleSolution_HasNoTopologySection()
    {
        using var fx = new HardeningFixture("ws-report-single");
        fx.Project("Api", sdk: "Microsoft.NET.Sdk.Web").File("Api/Program.cs", WebProgram).File("App.slnx", Slnx("Api/Api.csproj"));
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.DoesNotContain("Workspace Topology", ReportGenerator.Generate(result));
        Assert.DoesNotContain("workspace-topology", HtmlReportGenerator.Generate(result, DiagramRenderMode.Mermaid));
        Assert.DoesNotContain("Workspace Topology", AgentReportGenerator.GenerateDnaAndIndex(result, includeIndex: true));
    }
}
