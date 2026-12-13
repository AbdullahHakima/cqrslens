using System.Text.Json.Nodes;
using CqrsLens.Tests.Hardening;
using Xunit;

namespace CqrsLens.Tests;

public sealed class ScopedDiffTests
{
    private const string OnlyShop = """<Solution><Project Path="Shop/Shop.csproj" /></Solution>""";
    private static string At(HardeningFixture fx, string path) => Path.Combine(fx.Root, path);

    private static (int Code, string Error) Run(params string[] args)
    {
        using var error = new StringWriter();
        return (CliRunner.Run(args, TextWriter.Null, error), error.ToString());
    }

    private static JsonNode Diff(HardeningFixture head, string selector, string baseline,
        string mode = "text", int expected = ExitCodes.Success, params string[] more)
    {
        var diff = At(head, "diff.json");
        var run = Run([At(head, selector), .. more, "--analysis", mode, "--strict", "-o", At(head, "head.md"),
            "--diff", baseline, "--diff-output", diff, "--generated-at", "2026-10-25T12:05:00Z"]);
        Assert.True(run.Code == expected, $"Expected {expected}, got {run.Code}: {run.Error}");
        return JsonNode.Parse(File.ReadAllText(diff))!;
    }

    [Theory]
    [InlineData("Shop.slnx", "text")]
    [InlineData("Shop.slnx", "roslyn")]
    [InlineData("Shop.sln", "text")]
    [InlineData("Shop.slnf", "roslyn")]
    public void Solution_and_filter_diffs_ignore_unselected_projects_in_both_worktrees(string selector, string mode)
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        foreach (var fx in new[] { before, head })
            fx.Project("Shop").Project("Other")
                .File("Other/Ping.cs", "public record PingCommand : IRequest<int>;");
        before.Project("Outside");
        var contents = selector switch
        {
            "Shop.slnx" => OnlyShop,
            "Shop.slnf" => """{"solution":{"path":"All.sln","projects":["Shop/Shop.csproj"]}}""",
            _ => "Project(\"{111}\") = \"Shop\", \"Shop/Shop.csproj\", \"{222}\""
        };
        foreach (var fx in new[] { before, head }) fx.File(selector, contents);
        var result = Diff(head, selector, before.Root, mode);
        Assert.False(result["hasChanges"]!.GetValue<bool>());
        Assert.Equal(1, result["summary"]!["projects"]!["base"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(result, Diff(head, selector, At(before, selector), mode)));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("roslyn")]
    public void Solution_directory_is_bound_to_each_worktree_not_their_common_scan_roots(string mode)
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        const string selector = "Store/Shop.slnx";
        foreach (var fx in new[] { before, head })
            fx.Project("Plugin", """<ItemGroup><ProjectReference Include="$(SolutionDir)Web/Web.csproj"/></ItemGroup>""")
                .Project("Store/Web")
                .File(selector, """<Solution><Project Path="../Plugin/Plugin.csproj"/><Project Path="Web/Web.csproj"/></Solution>""");
        var result = Diff(head, selector, before.Root, mode);
        Assert.False(result["hasChanges"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(result, Diff(head, selector, At(before, selector), mode)));
    }

    [Fact]
    public void Reads_the_base_solution_membership_instead_of_replaying_the_current_project_list()
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        before.Project("Shop").Project("Legacy").Project("Unrelated")
            .File("Shop.slnx", """<Solution><Project Path="Shop/Shop.csproj"/><Project Path="Legacy/Legacy.csproj"/></Solution>""");
        head.Project("Shop").Project("Legacy").File("Shop.slnx", OnlyShop);
        var result = Diff(head, "Shop.slnx", before.Root);
        Assert.Equal("Legacy", Assert.Single(result["projects"]!["removed"]!.AsArray())!["name"]!.GetValue<string>());
        Assert.Equal(2, result["summary"]!["projects"]!["base"]!.GetValue<int>());
    }

    [Fact]
    public void Single_project_stays_scoped_and_a_real_new_strict_error_still_fails()
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        foreach (var fx in new[] { before, head })
            fx.Project("Shop").Project("Shop/Other");
        var result = Diff(head, "Shop/Shop.csproj", At(before, "Shop"));
        Assert.False(result["hasChanges"]!.GetValue<bool>());
        head.File("Shop/Ping.cs", "using MediatR; public record PingCommand : IRequest<int>;");
        var changed = Diff(head, "Shop/Shop.csproj", At(before, "Shop/Shop.csproj"), expected: ExitCodes.StrictFailure);
        Assert.Empty(changed["projects"]!["removed"]!.AsArray());
        Assert.NotEmpty(changed["checks"]!["newFindings"]!.AsArray());
    }

    [Fact]
    public void Workspace_uses_all_corresponding_solutions_and_no_others()
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        foreach (var fx in new[] { before, head })
            fx.Project("Shop").Project("Other").Project("NotSelected")
                .File("Shop.slnx", OnlyShop)
                .File("Other.slnx", """<Solution><Project Path="Other/Other.csproj"/></Solution>""");
        var result = Diff(head, "Shop.slnx", before.Root, more: [At(head, "Other.slnx")]);
        Assert.False(result["hasChanges"]!.GetValue<bool>());
        Assert.Equal(2, result["summary"]!["projects"]!["base"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-file")]
    [InlineData("missing-member")]
    [InlineData("folder-head")]
    [InlineData("partial-workspace")]
    public void Mismatch_stops_before_any_report_or_baseline_write(string scenario)
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        before.Project("Shop").Project("Unrelated").File("Different.slnx", OnlyShop);
        head.Project("Shop").File("Shop.slnx", OnlyShop).File("Extra.slnx", OnlyShop);
        if (scenario == "missing-member")
            before.File("Shop.slnx", """<Solution><Project Path="Shop/Shop.csproj"/><Project Path="Gone/Gone.csproj"/></Solution>""");
        if (scenario == "partial-workspace") before.File("Shop.slnx", OnlyShop);
        var selector = scenario == "folder-head" ? head.Root : At(head, "Shop.slnx");
        var baseline = scenario is "folder-head" or "wrong-file" ? At(before, "Different.slnx") : before.Root;
        string[] rest = scenario == "partial-workspace" ? [At(head, "Extra.slnx")] : [];
        var report = At(head, "report.md");
        var diff = At(head, "diff.md");
        var known = At(head, "known.json");
        var run = Run([selector, .. rest, "--diff", baseline, "--diff-output", diff, "-o", report, "--write-baseline", known]);
        Assert.Equal(ExitCodes.Usage, run.Code);
        Assert.Contains("--diff", run.Error);
        Assert.Contains("scope", run.Error);
        Assert.False(File.Exists(report));
        Assert.False(File.Exists(diff));
        Assert.False(File.Exists(known));
    }

    [Fact]
    public void Automatically_selected_base_is_protected_as_an_input()
    {
        using var before = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        foreach (var fx in new[] { before, head }) fx.Project("Shop").File("Shop.slnx", OnlyShop);
        var run = Run(At(head, "Shop.slnx"), "--diff", before.Root, "-o", At(before, "Shop.slnx"));
        Assert.Equal(ExitCodes.Usage, run.Code);
        Assert.Equal(OnlyShop, File.ReadAllText(At(before, "Shop.slnx")));
    }
}
