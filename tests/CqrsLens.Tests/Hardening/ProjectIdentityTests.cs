using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

public sealed class ProjectIdentityTests
{
    private static int Run(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = CliRunner.Run(args, stdout, stderr);
        Assert.True(code is ExitCodes.Success or ExitCodes.StrictFailure, stderr.ToString());
        return code;
    }

    [Theory]
    [InlineData("text", true)]
    [InlineData("roslyn", true)]
    [InlineData("text", false)]
    [InlineData("roslyn", false)]
    public void Strict_uses_the_referenced_Orders_and_not_its_namesake(string mode, bool closesCycle)
    {
        using var fx = new HardeningFixture("cycle");
        const string toBilling = """<ItemGroup><ProjectReference Include="../Billing/Billing.csproj" /></ItemGroup>""";
        fx.Project("Shop/Billing", """<ItemGroup><ProjectReference Include="..\Orders\Orders.csproj" /></ItemGroup>""")
          .Project("Shop/Orders", closesCycle ? toBilling : null)
          .Project("Archive/Orders", """<ItemGroup><ProjectReference Include="../../Shop/Billing/Billing.csproj" /></ItemGroup>""");

        var report = Path.Combine(fx.Root, "report.json");
        var code = Run(fx.Root, "--analysis", mode, "--strict", "-o", report);
        var json = JsonNode.Parse(File.ReadAllText(report))!;
        var cycles = json["checks"]!.AsArray().Where(c => c!["code"]!.GetValue<string>() == ArchitectureChecker.CircularProjectDependencyCode);
        Assert.Equal(closesCycle ? ExitCodes.StrictFailure : ExitCodes.Success, code);
        if (closesCycle)
        {
            var cycle = Assert.Single(cycles)!;
            Assert.Equal("Billing -> Shop/Orders/Orders.csproj -> Billing", cycle["target"]!.GetValue<string>());
            Assert.Equal("Shop/Billing/Billing.csproj", cycle["location"]!["file"]!.GetValue<string>());
        }
        else Assert.Empty(cycles);
    }

    [Fact]
    public void Same_named_projects_are_distinct_vertices_not_self_edges()
    {
        using var fx = new HardeningFixture("same-name");
        fx.Project("A/Api", """<ItemGroup><ProjectReference Include="../../B/Api/Api.csproj" /></ItemGroup>""")
          .Project("B/Api", """<ItemGroup><ProjectReference Include="../../A/Api/Api.csproj" /></ItemGroup>""");
        var cycle = Assert.Single(Analyzer.Analyze(fx.Root).Checks, c => c.Code == ArchitectureChecker.CircularProjectDependencyCode);
        Assert.Equal("A/Api/Api.csproj -> B/Api/Api.csproj -> A/Api/Api.csproj", cycle.Target);
    }

    [SkippableFact]
    public void Case_sensitive_paths_remain_separate_vertices()
    {
        Skip.If(PathComparer.Ordinal.Equals("A", "a"), "Case-insensitive project paths.");
        using var fx = new HardeningFixture("case");
        fx.Project("A/Api", """<ItemGroup><ProjectReference Include="../../a/Api/Api.csproj" /></ItemGroup>""")
          .Project("a/Api", """<ItemGroup><ProjectReference Include="../../A/Api/Api.csproj" /></ItemGroup>""");
        var result = Analyzer.Analyze(fx.Root);
        Assert.Equal(2, result.Projects.Count);
        var cycle = Assert.Single(result.Checks, c => c.Code == ArchitectureChecker.CircularProjectDependencyCode);
        Assert.Equal("A/Api/Api.csproj -> a/Api/Api.csproj -> A/Api/Api.csproj", cycle.Target);
    }

    [Fact]
    public void Name_only_models_report_ambiguity_without_guessing_a_cycle()
    {
        using var fx = new HardeningFixture("name-only");
        fx.Project("Shop/Billing").Project("Shop/Orders").Project("Archive/Orders");
        var result = Analyzer.Analyze(fx.Root);
        result.Projects.Single(p => p.Name == "Billing").ReferenceNames.Add("Orders");
        foreach (var orders in result.Projects.Where(p => p.Name == "Orders")) orders.ReferenceNames.Add("Billing");
        var checks = ArchitectureChecker.RunChecks(result);
        Assert.Contains(checks, c => c.Code == ArchitectureChecker.AmbiguousProjectNameCode && c.Target == "Orders");
        Assert.DoesNotContain(checks, c => c.Code == ArchitectureChecker.CircularProjectDependencyCode);
    }

    [Fact]
    public void Scoped_scan_does_not_retarget_an_excluded_reference_to_its_namesake()
    {
        using var fx = new HardeningFixture("scope");
        fx.Project("Shop/Billing", """<ItemGroup><ProjectReference Include="../Orders/Orders.csproj" /></ItemGroup>""")
          .Project("Shop/Orders")
          .Project("Archive/Orders", """<ItemGroup><ProjectReference Include="../../Shop/Billing/Billing.csproj" /></ItemGroup>""")
          .File("Subset.slnx", """<Solution><Project Path="Shop/Billing/Billing.csproj" /><Project Path="Archive/Orders/Orders.csproj" /></Solution>""");
        Assert.Equal(ExitCodes.Success, Run(Path.Combine(fx.Root, "Subset.slnx"), "--strict", "-o", Path.Combine(fx.Root, "report.json")));
    }

    [Fact]
    public void Snapshot_diff_matches_namesakes_by_relative_path_across_checkouts()
    {
        using var baseline = new HardeningFixture("base");
        using var head = new HardeningFixture("head");
        foreach (var fx in new[] { baseline, head })
            fx.Project("Billing/Api", """<ItemGroup><PackageReference Include="Billing.Storage" /></ItemGroup>""")
              .Project("Orders/Api", """<ItemGroup><PackageReference Include="Orders.Storage" /></ItemGroup>""");

        var snapshot = Path.Combine(baseline.Root, "snapshot.json");
        var diff = Path.Combine(head.Root, "diff.json");
        var report = Path.Combine(head.Root, "report.json");
        Run(baseline.Root, "-o", snapshot);
        Run(head.Root, "-o", report, "--diff", snapshot, "--diff-output", diff);
        Assert.False(JsonNode.Parse(File.ReadAllText(diff))!["hasChanges"]!.GetValue<bool>());

        head.Project("Orders/Api", """<ItemGroup><PackageReference Include="Updated.Storage" /></ItemGroup>""");
        Run(head.Root, "-o", report, "--diff", snapshot, "--diff-output", diff);
        var modified = Assert.Single(JsonNode.Parse(File.ReadAllText(diff))!["projects"]!["modified"]!.AsArray())!;
        Assert.Equal("Orders/Api/Api.csproj", modified["path"]!.GetValue<string>());
        Assert.Equal("Orders.Storage", Assert.Single(modified["removedPackages"]!.AsArray())!.GetValue<string>());
        Assert.Equal("Updated.Storage", Assert.Single(modified["addedPackages"]!.AsArray())!.GetValue<string>());

        File.Delete(Path.Combine(head.Root, "Orders/Api/Api.csproj"));
        Run(head.Root, "-o", report, "--diff", snapshot, "--diff-output", diff);
        var projects = JsonNode.Parse(File.ReadAllText(diff))!["projects"]!;
        Assert.Equal("Orders/Api/Api.csproj", Assert.Single(projects["removed"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Empty(projects["modified"]!.AsArray());
        Assert.Empty(projects["added"]!.AsArray());
    }

    [Fact]
    public void Different_paths_with_the_same_unique_name_are_not_a_silent_rename()
    {
        var old = new JsonReportDocument { Projects = [new JsonProject { Name = "Api", Path = "Billing/Api.csproj" }] };
        var current = new JsonReportDocument { Projects = [new JsonProject { Name = "Api", Path = "Orders/Api.csproj" }] };
        var diff = ArchitectureDiffer.Compare(old, current);
        Assert.True(diff.HasChanges);
        Assert.Equal("Billing/Api.csproj", Assert.Single(diff.Projects.Removed).Path);
        Assert.Equal("Orders/Api.csproj", Assert.Single(diff.Projects.Added).Path);
        Assert.Empty(diff.Projects.Modified);
        Assert.Contains("Billing/Api.csproj", ArchitectureDiffer.GenerateMarkdown(diff));
        Assert.Contains("Orders/Api.csproj", ArchitectureDiffer.GenerateMarkdown(diff));

        current.Projects[0].Path = @"Billing\Api.csproj";
        Assert.False(ArchitectureDiffer.Compare(old, current).HasChanges);
    }

    [Fact]
    public void Legacy_snapshot_matches_unique_names_but_does_not_guess_between_duplicates()
    {
        using var fx = new HardeningFixture("legacy");
        fx.Project("Billing/Api");
        var old = new JsonReportDocument { Projects = [new JsonProject { Name = "Api", Layer = "Api" }] };
        var current = JsonReportGenerator.CreateDocument(Analyzer.Analyze(fx.Root));
        old.Projects[0].Layer = current.Projects[0].Layer;
        Assert.False(ArchitectureDiffer.Compare(old, current).Projects.HasChanges);

        fx.Project("Orders/Api");
        var ambiguous = JsonReportGenerator.CreateDocument(Analyzer.Analyze(fx.Root));
        var ex = Assert.Throws<DiffException>(() => ArchitectureDiffer.Compare(old, ambiguous));
        Assert.Contains("Api", ex.Message);
        Assert.Contains("regenerate", ex.Message);

        fx.File("legacy.json", """{"schemaVersion":1,"projects":[{"name":"Api"}]}""");
        var response = McpToolInvoker.Call(JsonValue.Create(1),
            new JsonObject { ["name"] = "diff_architecture", ["arguments"] = new JsonObject { ["base"] = Path.Combine(fx.Root, "legacy.json") } },
            new CliOptions { Path = fx.Root, Mcp = true }, new McpScanCache());
        Assert.True(JsonNode.Parse(response)!["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("regenerate", response);
    }
}
