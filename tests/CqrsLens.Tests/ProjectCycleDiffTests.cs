using CqrsLens.Tests.Hardening;
using Xunit;

namespace CqrsLens.Tests;

public sealed class ProjectCycleDiffTests
{
    private const string Heading = "### Added project references on cycles";
    private static string Refs(params string[] projects) =>
        "<ItemGroup>" + string.Concat(projects.Select(p =>
            $"<ProjectReference Include=\"../{p}/{Path.GetFileName(p)}.csproj\" />")) + "</ItemGroup>";

    private static (string Text, string Console) Diff(HardeningFixture head, string baseline, int exit = ExitCodes.StrictFailure,
        string? scope = null, string extension = "md", params string[] extra)
    {
        var path = Path.Combine(head.Root, "diff." + extension);
        using var error = new StringWriter();
        using var output = new StringWriter();
        var code = CliRunner.Run([scope ?? head.Root, "--diff", baseline, "--diff-output", path,
            "--strict", "--generated-at", "2026-10-25T12:05:00Z", "-o", Path.Combine(head.Root, "report.md"), .. extra], output, error);
        Assert.True(exit == code, $"Expected {exit}, got {code}: {error}");
        return (File.ReadAllText(path), output.ToString());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("roslyn")]
    public void Retargeting_a_namesake_is_visible_even_when_references_still_say_Orders(string mode)
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        foreach (var fx in new[] { before, head })
            fx.Project("Archive/Orders").Project("Shop/Orders", Refs("../App"));
        before.Project("App", Refs("Archive/Orders"));
        head.Project("App", Refs("Shop/Orders"));
        var (report, summary) = Diff(head, before.Root, extra: ["--analysis", mode]);
        Assert.Contains(Heading, report);
        Assert.Contains("| App/App.csproj → Shop/Orders/Orders.csproj | Shop/Orders/Orders.csproj → App/App.csproj | Unchanged return path |", report);
        Assert.Contains("1 added project reference(s) on cycles", summary);
        Assert.DoesNotContain(head.Root, report);
        Assert.DoesNotContain(before.Root, report);
    }

    [Fact]
    public void A_solution_directory_edge_can_prove_the_unchanged_return_path()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        foreach (var fx in new[] { before, head })
            fx.Project("Plugin", """<ItemGroup><ProjectReference Include="$(SolutionDir)Web/Web.csproj"/></ItemGroup>""")
                .File("Shop.slnx", """<Solution><Project Path="Plugin/Plugin.csproj"/><Project Path="Web/Web.csproj"/></Solution>""");
        before.Project("Web");
        head.Project("Web", Refs("Plugin"));
        var report = Diff(head, before.Root).Text;
        Assert.Contains("| Web/Web.csproj → Plugin/Plugin.csproj | Plugin/Plugin.csproj → Web/Web.csproj | Unchanged return path |", report);
    }

    [Fact]
    public void Two_additions_in_one_loop_are_joint_and_one_way_callers_are_excluded()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        before.Project("A").Project("B").Project("C", Refs("A")).Project("Client");
        head.Project("A", Refs("B")).Project("B", Refs("C")).Project("C", Refs("A")).Project("Client", Refs("A"));
        var report = Diff(head, before.Root).Text;
        Assert.Contains("| A/A.csproj → B/B.csproj | B/B.csproj → C/C.csproj → A/A.csproj | Uses other added references |", report);
        Assert.Contains("| B/B.csproj → C/C.csproj | C/C.csproj → A/A.csproj → B/B.csproj | Uses other added references |", report);
        Assert.DoesNotContain("| Client/Client.csproj →", report);
    }

    [Fact]
    public void Prefer_an_intact_return_route_to_a_shorter_new_one_and_distinguish_existing_groups()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        foreach (var fx in new[] { before, head })
            fx.Project("C", Refs("A")).Project("D", Refs("B"));
        before.Project("B", Refs("C")).Project("A", Refs("D"));
        head.Project("B", Refs("A", "C")).Project("A", Refs("D", "B"));
        var report = Diff(head, before.Root).Text;
        Assert.Contains("| A/A.csproj → B/B.csproj | B/B.csproj → C/C.csproj → A/A.csproj | Already cyclic; unchanged return path |", report);
        Assert.Contains("| B/B.csproj → A/A.csproj | A/A.csproj → D/D.csproj → B/B.csproj | Already cyclic; unchanged return path |", report);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Gaining_or_losing_a_namesake_does_not_add_an_edge(bool gain)
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        foreach (var fx in new[] { before, head })
            fx.Project("App", Refs("Shop/Orders")).Project("Shop/Orders", Refs("../App"));
        (gain ? head : before).Project("Archive/Orders");
        Assert.DoesNotContain(Heading, Diff(head, before.Root).Text);
    }

    [Fact]
    public void Snapshot_or_incomplete_scope_explains_missing_evidence_and_does_not_guess()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        before.Project("A").Project("B", Refs("A"));
        head.Project("A", Refs("B")).Project("B", Refs("A"));
        var snapshot = Path.Combine(before.Root, "base.json");
        Assert.Equal(0, CliRunner.Run([before.Root, "-o", snapshot], TextWriter.Null, TextWriter.Null));
        var saved = Diff(head, snapshot).Text;
        Assert.DoesNotContain(Heading, saved);
        Assert.Contains("snapshot", saved);
        Assert.Contains("--diff", saved);
        foreach (var flags in new[] { Array.Empty<string>(), new[] { "--legacy-diff-json" } })
            Assert.Equal(Diff(head, snapshot, extension: "json", extra: flags).Text,
                Diff(head, before.Root, extension: "json", extra: flags).Text);
        foreach (var fx in new[] { before, head })
            fx.File("Subset.slnx", """<Solution><Project Path="A/A.csproj" /><Project Path="B/B.csproj" /></Solution>""");
        var scoped = Diff(head, before.Root, scope: Path.Combine(head.Root, "Subset.slnx")).Text;
        Assert.DoesNotContain(Heading, scoped);
        Assert.Contains("matching folders", scoped);
        before.Project("A", Refs("Missing"));
        var unresolved = Diff(head, before.Root).Text;
        Assert.DoesNotContain(Heading, unresolved);
        Assert.Contains("unresolved", unresolved);
    }

    [Fact]
    public void Self_loop_is_evidence_but_a_baselined_cycle_is_not_a_new_error()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        before.Project("A");
        head.Project("A", Refs("A"));
        Assert.Contains("| A/A.csproj → A/A.csproj | A/A.csproj | Self-reference |", Diff(head, before.Root).Text);
        var baseline = Path.Combine(head.Root, "known.json");
        Assert.Equal(0, CliRunner.Run([head.Root, "--write-baseline", baseline, "-o", Path.Combine(head.Root, "scan.md")],
            TextWriter.Null, TextWriter.Null));
        Assert.DoesNotContain(Heading, Diff(head, before.Root, ExitCodes.Success, extra: ["--baseline", baseline]).Text);
    }

    [Fact]
    public void A_shortcut_does_not_override_a_longer_unchanged_path_or_sorted_tie_break()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        foreach (var fx in new[] { before, head })
            fx.Project("C", Refs("A")).Project("D", Refs("A"));
        before.Project("A").Project("B", Refs("D", "C"));
        head.Project("A", Refs("B")).Project("B", Refs("A", "D", "C"));
        var report = Diff(head, before.Root).Text;
        // The new B -> A shortcut is shorter, but B -> C -> A survived. D ties with C.
        Assert.Contains("| A/A.csproj → B/B.csproj | B/B.csproj → C/C.csproj → A/A.csproj | Unchanged return path |", report);
        Assert.Contains("| B/B.csproj → A/A.csproj | A/A.csproj → B/B.csproj | Uses other added references |", report);
    }

    [Fact]
    public void Dense_changes_bound_witnesses_not_the_total()
    {
        using var before = new HardeningFixture("old");
        using var head = new HardeningFixture("new");
        string[] names = ["F", "E", "D", "C", "B", "A"];
        foreach (var name in names)
        {
            before.Project(name);
            head.Project(name, Refs(names.Where(other => other != name).ToArray()));
        }
        var report = Diff(head, before.Root).Text;
        Assert.Contains("Showing 20 of 30 added references on cycles.", report);
        Assert.Equal(20, report.Split('\n').Count(line => line.Contains("| Uses other added references |")));
    }
}
