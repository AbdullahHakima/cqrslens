using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// R4: MCP tools accept the same scan paths as the CLI (folder, .sln/.slnx/.slnf, .csproj). Solution files are a new way to
/// name files to read, so the guard must also hold for every project the solution lists.
/// </summary>
public sealed class McpSolutionPathTests
{
    private static HardeningFixture Build(out string workspace, out string outside)
    {
        var fx = new HardeningFixture("mcp-solution");
        fx.Project("repo/src/Shop.App")
          .Project("repo/src/Shop.Other")
          .Project("outside/Evil")
          .File("repo/src/Shop.App/A.cs", """
              namespace Shop.App;
              public sealed record PlaceOrderCommand : IRequest;
              public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand> { }
              """)
          .File("repo/src/Shop.Other/B.cs", "namespace Shop.Other; public sealed record OtherCommand : IRequest;")
          .File("outside/Evil/E.cs", "namespace Evil; public sealed record SecretCommand : IRequest;")
          .File("repo/Shop.slnx", """<Solution><Project Path="src/Shop.App/Shop.App.csproj" /></Solution>""")
          .File("repo/Escape.slnx", """<Solution><Project Path="src/Shop.App/Shop.App.csproj" /><Project Path="../outside/Evil/Evil.csproj" /></Solution>""")
          .File("repo/MissingOutside.slnx", """<Solution><Project Path="src/Shop.App/Shop.App.csproj" /><Project Path="../outside/Gone/Gone.csproj" /></Solution>""")
          .File("repo/OnlyOutsideGone.slnx", """<Solution><Project Path="../outside/Gone/Gone.csproj" /></Solution>""")
          .File("repo/OnlyOutsideEvil.slnx", """<Solution><Project Path="../outside/Evil/Evil.csproj" /></Solution>""")
          .File("repo/notes.txt", "not a solution");
        workspace = Path.Combine(fx.Root, "repo");
        outside = Path.Combine(fx.Root, "outside");
        return fx;
    }

    [Theory]
    [InlineData("Shop.slnx", 1)]
    [InlineData("src/Shop.App/Shop.App.csproj", 1)]
    [InlineData(".", null)]
    public void Guard_AcceptsFoldersSolutionsAndProjectsInsideTheWorkspace(string raw, int? scopeCount)
    {
        using var fx = Build(out var workspace, out _);
        Assert.True(McpPathGuard.TryValidateScanTarget(raw, workspace, [], false, out var target, out var error), error);
        Assert.Equal(scopeCount, target.ProjectScope?.Count);
    }

    [Fact]
    public void Guard_RejectsSolutionsListingProjectsOutsideTheRoot_EvenMissingOnes()
    {
        using var fx = Build(out var workspace, out _);
        Assert.False(McpPathGuard.TryValidateScanTarget("Escape.slnx", workspace, [], false, out _, out var error));
        Assert.Contains("outside the allowed MCP workspace roots", error);
        Assert.False(McpPathGuard.TryValidateScanTarget("MissingOutside.slnx", workspace, [], false, out _, out error));
        Assert.Contains("outside the allowed MCP workspace roots", error);
        // Same answer whether the outside project exists or not: the guard is not a file-existence probe.
        Assert.False(McpPathGuard.TryValidateScanTarget("OnlyOutsideGone.slnx", workspace, [], false, out _, out var gone));
        Assert.False(McpPathGuard.TryValidateScanTarget("OnlyOutsideEvil.slnx", workspace, [], false, out _, out var evil));
        Assert.Equal(gone!.Replace("Gone", "X"), evil!.Replace("Evil", "X"));
        // An explicit opt-in still allows it, exactly as for folders.
        Assert.True(McpPathGuard.TryValidateScanTarget("Escape.slnx", workspace, [], true, out _, out _));
    }

    [Theory]
    [InlineData("../outside/Evil/Evil.csproj")]
    [InlineData("src/../../outside/Evil/Evil.csproj")]
    [InlineData("notes.txt")]
    [InlineData("Nope.sln")]
    [InlineData("Shop.slnx\0")]
    public void Guard_RejectsTraversalOutsidePathsAndNonSolutionFiles(string raw)
    {
        using var fx = Build(out var workspace, out _);
        Assert.False(McpPathGuard.TryValidateScanTarget(raw, workspace, [], false, out _, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [SkippableFact]
    public void Guard_RejectsSymlinkedSolutionsAndProjectsThatLeadOutside()
    {
        using var fx = Build(out var workspace, out var outside);
        File.WriteAllText(Path.Combine(outside, "Out.slnx"), """<Solution><Project Path="Evil/Evil.csproj" /></Solution>""");
        try
        {
            File.CreateSymbolicLink(Path.Combine(workspace, "Linked.slnx"), Path.Combine(outside, "Out.slnx"));
            Directory.CreateSymbolicLink(Path.Combine(workspace, "src", "EvilLink"), Path.Combine(outside, "Evil"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Skip.If(true, $"Symbolic link creation requires elevated permissions: {ex.Message}");
        }
        File.WriteAllText(Path.Combine(workspace, "ViaLink.slnx"), """<Solution><Project Path="src/EvilLink/Evil.csproj" /></Solution>""");

        Assert.False(McpPathGuard.TryValidateScanTarget("Linked.slnx", workspace, [], false, out _, out var e1));
        Assert.Contains("escapes allowed MCP workspace roots", e1);
        Assert.False(McpPathGuard.TryValidateScanTarget("ViaLink.slnx", workspace, [], false, out _, out var e2));
        Assert.Contains("outside the allowed MCP workspace roots", e2);
    }

    [Fact]
    public void Server_ScansOnlyTheSolutionsProjects_AndKeepsSeparateCacheEntries()
    {
        using var fx = Build(out var workspace, out _);
        var requests = string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_architecture_dna","arguments":{"path":"Shop.slnx","includeIndex":true}}}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_architecture_dna","arguments":{"includeIndex":true}}}""",
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_architecture_dna","arguments":{"path":"Escape.slnx","includeIndex":true}}}""") + "\n";
        using var stdin = new StringReader(requests);
        using var stdout = new StringWriter();

        McpServer.Run(new CliOptions { Path = workspace, Mcp = true }, stdin, stdout, new StringWriter());

        var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);
        Assert.DoesNotContain("OtherCommand", lines[0]);
        Assert.Contains("PlaceOrderCommand", lines[0]);
        Assert.Contains("OtherCommand", lines[1]); // the folder scan is not served from the solution's cache entry
        var escape = JsonNode.Parse(lines[2])!["result"]!;
        Assert.True(escape["isError"]!.GetValue<bool>());
        Assert.DoesNotContain("SecretCommand", lines[2]);
    }
}
