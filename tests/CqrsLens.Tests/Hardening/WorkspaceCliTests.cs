using System.Text.Json;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary><c>cqrslens A.sln B.slnx</c> scans several solutions as one workspace, and <c>--workspace</c> prints only its topology.</summary>
public sealed class WorkspaceCliTests
{
    private const string WebProgram = "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();";

    private static string Slnx(string project) => $"<Solution><Project Path=\"{project}\" /></Solution>";

    private static HardeningFixture Fixture(string name)
    {
        var fx = new HardeningFixture(name);
        fx.File("protos/basket.proto", "package BasketApi;\nservice Basket {\n}\n")
          .Project("basket/Basket.Api", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Server\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("basket/Basket.Api/Program.cs", WebProgram).File("basket/Basket.slnx", Slnx("Basket.Api/Basket.Api.csproj"))
          .Project("web/Web.Bff", "<ItemGroup><Protobuf Include=\"../../protos/basket.proto\" GrpcServices=\"Client\" /></ItemGroup>", sdk: "Microsoft.NET.Sdk.Web")
          .File("web/Web.Bff/Program.cs", WebProgram).File("web/Web.slnx", Slnx("Web.Bff/Web.Bff.csproj"))
          // A third, unrelated solution that the explicit list leaves out.
          .Project("tools/Tool.Api", sdk: "Microsoft.NET.Sdk.Web").File("tools/Tool.Api/Program.cs", WebProgram)
          .File("tools/Tools.slnx", Slnx("Tool.Api/Tool.Api.csproj"));
        return fx;
    }

    private static (int Code, string Stdout, string Stderr) Run(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = CliRunner.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void TwoSolutionFiles_ScanAsOneWorkspace_AndLeaveOtherSolutionsOut()
    {
        using var fx = Fixture("ws-cli");
        var (code, stdout, stderr) = Run(Path.Combine(fx.Root, "basket", "Basket.slnx"), Path.Combine(fx.Root, "web", "Web.slnx"),
            "--workspace", "--format", "json");

        Assert.True(code == 0, stderr);
        using var doc = JsonDocument.Parse(stdout);
        Assert.True(doc.RootElement.GetProperty("distributed").GetBoolean());
        Assert.Equal(["basket/Basket.slnx", "web/Web.slnx"], doc.RootElement.GetProperty("solutions").EnumerateArray().Select(s => s.GetProperty("path").GetString()));
        var link = Assert.Single(doc.RootElement.GetProperty("links").EnumerateArray());
        Assert.Equal(("grpcProto", "Web", "Basket"), (link.GetProperty("kind").GetString(), link.GetProperty("fromUnit").GetString(), link.GetProperty("toUnit").GetString()));
    }

    [Fact]
    public void WorkspaceFlag_PrintsMarkdownByDefault_ForAFolder()
    {
        using var fx = Fixture("ws-cli-md");
        var (code, stdout, stderr) = Run(fx.Root, "--workspace");

        Assert.True(code == 0, stderr);
        Assert.StartsWith("## Workspace Topology", stdout);
        Assert.Contains("| tools/Tools.slnx | unit | Tools | 1 |", stdout);
        Assert.Contains("ws_Web -->|\"gRPC proto\"| ws_Basket", stdout);
    }

    [Fact]
    public void WorkspaceFlag_OnOneSolution_SaysThereIsNoTopology()
    {
        using var fx = Fixture("ws-cli-one");
        var (code, stdout, _) = Run(Path.Combine(fx.Root, "web", "Web.slnx"), "--workspace");

        Assert.Equal(0, code);
        Assert.Contains("No workspace topology", stdout);
    }

    [Fact]
    public void FullScan_OfTwoSolutions_ReportsTheTopology()
    {
        using var fx = Fixture("ws-cli-full");
        var output = Path.Combine(fx.Root, "out.md");
        var (code, _, stderr) = Run(Path.Combine(fx.Root, "basket", "Basket.slnx"), Path.Combine(fx.Root, "web", "Web.slnx"), "-o", output, "--no-banner");

        Assert.True(code == 0, stderr);
        var md = File.ReadAllText(output);
        Assert.Contains("## Workspace Topology", md);
        Assert.DoesNotContain("Tool.Api", md);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("project")]
    public void SeveralPaths_MustAllBeSolutions(string second)
    {
        using var fx = Fixture("ws-cli-bad");
        var other = second == "folder" ? Path.Combine(fx.Root, "tools") : Path.Combine(fx.Root, "tools", "Tool.Api", "Tool.Api.csproj");
        var (code, _, stderr) = Run(Path.Combine(fx.Root, "web", "Web.slnx"), other);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("several paths must all be .sln/.slnx/.slnf solutions", stderr);
    }

    [Fact]
    public void WorkspaceFlag_RejectsOtherFormats()
    {
        using var fx = Fixture("ws-cli-format");
        var (code, _, stderr) = Run(fx.Root, "--workspace", "--format", "html");

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--workspace supports --format json or md", stderr);
    }

    [Fact]
    public void CommonDirectory_IsTheDeepestSharedFolder()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cq-common"));
        Assert.Equal(root, ScanPreparer.CommonDirectory([Path.Combine(root, "a", "b"), Path.Combine(root, "a2"), root + Path.DirectorySeparatorChar]));
        Assert.Equal(Path.Combine(root, "a"), ScanPreparer.CommonDirectory([Path.Combine(root, "a", "b"), Path.Combine(root, "a", "c", "d")]));
    }
}
