using System.Text.Json.Nodes;
using CqrsLens.Tests.Hardening;
using Xunit;

namespace CqrsLens.Tests;

public sealed class SolutionDirectoryReferenceTests
{
    private const string Item = """<ItemGroup><ProjectReference Include="$(SolutionDir)\Web\Web.csproj" /></ItemGroup>""";
    private const string Solution = """<Solution><Project Path="Plugin/Plugin.csproj"/><Project Path="Web/Web.csproj"/></Solution>""";
    private const string Warning = "UnresolvedSolutionReference";

    private static JsonNode Scan(HardeningFixture fx, string mode, int exit, params string[] selectors)
    {
        var output = Path.Combine(fx.Root, "report.json");
        using var stderr = new StringWriter();
        var code = CliRunner.Run([.. selectors.Select(p => Path.Combine(fx.Root, p)), "--analysis", mode, "--strict", "-o", output],
            TextWriter.Null, stderr);
        Assert.True(code == exit, $"Exit {code}, expected {exit}: {stderr}");
        return JsonNode.Parse(File.ReadAllText(output))!;
    }

    private static JsonArray References(JsonNode doc) =>
        doc["projects"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "Plugin")!["references"]!.AsArray();

    [Theory]
    [InlineData("text")]
    [InlineData("roslyn")]
    public void Folder_and_selected_solution_resolve_the_same_cycle_with_original_includes(string mode)
    {
        using var fx = new HardeningFixture("solution-property");
        fx.Project("src/Plugin", Item)
            .Project("src/Web", """<ItemGroup><ProjectReference Include="../Plugin/Plugin.csproj"/></ItemGroup>""")
            .File("src/Store.slnx", Solution);
        foreach (var path in new[] { ".", "src/Store.slnx" })
        {
            var doc = Scan(fx, mode, ExitCodes.StrictFailure, path);
            Assert.Equal("Web", Assert.Single(References(doc))!.GetValue<string>());
            Assert.Contains(doc["checks"]!.AsArray(), c => c!["target"]!.GetValue<string>() == "Plugin -> Web -> Plugin");
        }
        var plugin = Analyzer.Analyze(fx.Root).Projects.Single(p => p.Name == "Plugin");
        Assert.Equal(@"$(SolutionDir)\Web\Web.csproj", Assert.Single(plugin.ReferenceIncludes));
        Assert.Equal(plugin.ReferenceIncludes, CsprojParser.GetProjectReferenceIncludes(plugin.FilePath));
    }

    [Fact]
    public void A_declaration_must_include_the_source_and_changes_invalidate_cached_folder_results()
    {
        using var fx = new HardeningFixture("solution-change");
        fx.Project("src/Plugin", Item).Project("src/Web").Project("Web");
        const string file = "src/Store.slnx";
        const string unlisted = """<Solution><Project Path="Web/Web.csproj"/></Solution>""";
        void Check(bool linked)
        {
            var result = Analyzer.Analyze(fx.Root);
            var plugin = result.Projects.Single(p => p.Name == "Plugin");
            Assert.Equal(linked, plugin.ReferenceNames.Contains("Web"));
            Assert.Equal(!linked, result.Diagnostics.Any(d => d.Code == Warning && d.ProjectName == "Plugin"));
        }
        Check(false);
        fx.File(file, Solution);
        Check(true);
        Check(true);
        fx.File(file, unlisted);
        Check(false);
    }

    [Fact]
    public void Same_members_different_solution_dirs_stay_separate_across_cli_and_mcp_scans()
    {
        using var fx = new HardeningFixture("two-solutions");
        const string both = """<Solution><Project Path="../Plugin/Plugin.csproj"/><Project Path="../A/Web/Web.csproj"/><Project Path="../B/Web/Web.csproj"/></Solution>""";
        fx.Project("Plugin", Item)
            .Project("A/Web", """<ItemGroup><ProjectReference Include="../../Plugin/Plugin.csproj"/></ItemGroup>""")
            .Project("B/Web").File("A/Store.slnx", both).File("B/Store.slnx", both);
        var cache = new McpScanCache();
        foreach (var dir in new[] { "A", "B", "A" })
        {
            var selector = dir + "/Store.slnx";
            var doc = Scan(fx, "text", dir == "A" ? ExitCodes.StrictFailure : ExitCodes.Success, selector);
            Assert.Single(References(doc));
            var target = ScanPreparer.ResolveScanTarget(Path.Combine(fx.Root, selector));
            var analysis = McpScanProvider.GetOrRun(target, "text", new CliOptions(), cache);
            Assert.Equal(dir == "A", analysis.Checks.Any(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode));
            Assert.Equal(dir == "A", ArchitectureChecker.RunChecks(analysis).Any(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode));
        }
        foreach (var doc in new[] { Scan(fx, "text", 0, "."), Scan(fx, "text", 0, "B/Store.slnx", "A/Store.slnx") })
        {
            Assert.Empty(References(doc));
            Assert.Contains(doc["diagnostics"]!.AsArray(), d => d!["code"]!.GetValue<string>() == Warning);
        }
    }

    [Theory]
    [InlineData("Store.slnf")]
    [InlineData("Plugin/Plugin.csproj")]
    [InlineData("Partial.slnx")]
    public void Scoped_scans_do_not_borrow_an_unselected_solution_or_excluded_target(string selector)
    {
        using var fx = new HardeningFixture("subset");
        fx.Project("Plugin", Item).Project("Web").File("Store.slnx", Solution)
            .File("Partial.slnx", """<Solution><Project Path="Plugin/Plugin.csproj"/></Solution>""")
            .File("Store.slnf", """{"solution":{"path":"Store.slnx","projects":["Plugin/Plugin.csproj","Web/Web.csproj"]}}""");
        var doc = Scan(fx, "text", 0, selector);
        Assert.Empty(References(doc));
        Assert.Contains(doc["diagnostics"]!.AsArray(), d => d!["code"]!.GetValue<string>() == Warning);
    }

    [Fact]
    public void Mixed_property_includes_and_missing_targets_are_not_fabricated()
    {
        using var fx = new HardeningFixture("missing");
        fx.Project("Plugin", """
            <ItemGroup>
              <ProjectReference Include="$(SolutionDir)$(Subdir)/Web.csproj"/>
              <ProjectReference Include="$(SolutionDir)/Missing/Web.csproj"/>
              <ProjectReference Include="$(SolutionDir)/Web/Web.csproj" Condition="'$(Configuration)'=='Debug'"/>
            </ItemGroup>
            """).Project("Web").File("Store.slnx", Solution);
        var result = Analyzer.Analyze(fx.Root);
        var plugin = result.Projects.Single(p => p.Name == "Plugin");
        Assert.Empty(plugin.ReferenceNames);
        Assert.Single(plugin.ConditionalReferences);
        Assert.Equal(2, result.Diagnostics.Count(d => d.Code == Warning));
    }

    [Fact]
    public void An_unresolved_solution_reference_does_not_suppress_unrelated_strict_errors()
    {
        using var fx = new HardeningFixture("strict");
        fx.Project("Plugin", Item)
            .Project("A", """<ItemGroup><ProjectReference Include="../B/B.csproj"/></ItemGroup>""")
            .Project("B", """<ItemGroup><ProjectReference Include="../A/A.csproj"/></ItemGroup>""");
        var doc = Scan(fx, "text", ExitCodes.StrictFailure, ".");
        Assert.Empty(References(doc));
        Assert.Contains(doc["diagnostics"]!.AsArray(), d => d!["code"]!.GetValue<string>() == Warning);
    }

    [Fact]
    public void Downstream_graphs_follow_the_same_normalized_path()
    {
        using var fx = new HardeningFixture("consumers");
        fx.Project("Plugin", Item.Replace(@"$(SolutionDir)\Web\", "$(solutiondir)Web/")).Project("Web").File("Store.slnx", Solution);
        var result = Analyzer.Analyze(fx.Root);
        var proposal = ArchitectureProposalEvaluator.Evaluate(result, [], [new("Web", "Plugin")]);
        Assert.Contains(proposal.Findings, f => f.Code == ArchitectureChecker.CircularProjectDependencyCode);
        var impact = ChangeImpactAnalyzer.Analyze(result, "Web", "project");
        Assert.Contains(impact.ImpactedItems, item => item.Kind == "project" && item.Name == "Plugin");
        var projects = result.Projects.ToDictionary(p => p.FilePath, PathComparer.Ordinal);
        Assert.True(WorkspaceTopologyBuilder.ReferencesTransitively(
            result.Projects.Single(p => p.Name == "Plugin"), result.Projects.Single(p => p.Name == "Web"), projects));
    }
}
