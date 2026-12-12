using CqrsLens.Tests.Hardening;
using Xunit;

namespace CqrsLens.Tests;

public sealed class ProjectCycleGroupTests
{
    private const string Heading = "### Cyclic project groups";

    private static string References(params string[] projects) =>
        "<ItemGroup>" + string.Concat(projects.Select(p =>
            $"<ProjectReference Include=\"../{p}/{p}.csproj\" />")) + "</ItemGroup>";

    private static string Run(HardeningFixture fx, int expectedCode, params string[] options)
    {
        var report = Path.Combine(fx.Root, "report.md");
        using var error = new StringWriter();
        var code = CliRunner.Run([fx.Root, "-o", report, .. options], TextWriter.Null, error);
        Assert.True(expectedCode == code, $"Exit {code}: {error}");
        return File.ReadAllText(report);
    }

    [Theory]
    [InlineData("text", "full")]
    [InlineData("roslyn", "overview")]
    public void Groups_overlapping_loops_separates_one_way_neighbors_and_keeps_strict_baselines(string mode, string view)
    {
        using var fx = new HardeningFixture("project-groups");
        // A -> B -> C -> A and A -> C -> A. Prefer the shorter loop, not the first DFS path.
        fx.Project("A", References("B", "C")).Project("B", References("C"))
            .Project("C", References("A", "D")).Project("D", References("D"))
            .Project("Client", References("A"));
        var baseline = Path.Combine(fx.Root, "baseline.json");
        string[] scan = ["--analysis", mode, "--view", view];
        var report = Run(fx, ExitCodes.StrictFailure, [.. scan, "--strict"]);
        Assert.Contains(Heading, report);
        Assert.Contains("| 3 | A, B, C | A/A.csproj → C/C.csproj → A/A.csproj |", report);
        Assert.Contains("| 1 | D | D/D.csproj → D/D.csproj |", report);
        Run(fx, ExitCodes.Success, [.. scan, "--write-baseline", baseline]);
        Assert.Equal(3, BaselineStore.Read(baseline).Findings.Count);
        var known = Run(fx, ExitCodes.Success, [.. scan, "--strict", "--baseline", baseline]);
        Assert.Contains("0 new error(s), 0 new warning(s); 3 known finding(s)", known);
        Assert.Contains(Heading, known);
    }

    [Fact]
    public void Resolves_namesakes_by_path_and_omits_section_for_acyclic_or_disabled_checks()
    {
        using var fx = new HardeningFixture("project-paths");
        fx.Project("Shop/Billing", References("Orders")).Project("Shop/Orders").Project("Archive/Orders");
        Assert.DoesNotContain(Heading, Run(fx, ExitCodes.Success, "--strict"));
        fx.Project("Shop/Orders", References("Billing"));
        var report = Run(fx, ExitCodes.StrictFailure, "--strict");
        Assert.Contains("| 2 | Billing, Shop/Orders/Orders.csproj | Shop/Billing/Billing.csproj → Shop/Orders/Orders.csproj → Shop/Billing/Billing.csproj |", report);
        fx.File(".cqrslens.json", """{"rules":{"CircularProjectDependency":"off"}}""");
        Assert.DoesNotContain(Heading, Run(fx, ExitCodes.Success, "--strict"));
    }

    [Fact]
    public void A_self_reference_does_not_split_a_larger_group_or_hide_a_cross_project_loop()
    {
        using var fx = new HardeningFixture("self-in-group");
        fx.Project("A", References("A", "B")).Project("B", References("A", "C"))
            .Project("C", References("D")).Project("D", References("C"));
        var result = Analyzer.Analyze(fx.Root);
        Assert.Equal(3, result.Checks.Count(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode));
        Assert.Collection(ProjectLayerChecks.CyclicProjectGroups(result),
            first => Assert.Equal(["A/A.csproj", "B/B.csproj", "A/A.csproj"], first.Example),
            second => Assert.Equal(["C/C.csproj", "D/D.csproj", "C/C.csproj"], second.Example));
    }

    [Fact]
    public void Includes_members_beyond_the_cycle_cap_and_is_stable_across_input_permutations()
    {
        using var fx = new HardeningFixture("project-cap");
        string[] dense = ["A", "B", "C", "D", "E"];
        foreach (var p in dense)
        {
            var targets = dense.Where(q => q != p).ToList();
            if (p == "A") targets.Add("Z");
            fx.Project(p, References(targets.ToArray()));
        }
        fx.Project("Z", References("A"));
        var result = Analyzer.Analyze(fx.Root);
        Assert.Equal(50, result.Checks.Count(c => c.Code == ArchitectureChecker.CircularProjectDependencyCode));
        Assert.DoesNotContain(result.Checks, f => f.Target?.Contains('Z') == true);
        const string row = "| 6 | A, B, C, D, E, Z | A/A.csproj → B/B.csproj → A/A.csproj |";
        Assert.Single(ProjectLayerChecks.CyclicProjectGroups(result));
        Assert.Contains(row, ReportGenerator.Generate(result));
        result.Projects.Reverse();
        foreach (var project in result.Projects) project.ReferenceIncludes.Reverse();
        Assert.Contains(row, ReportGenerator.Generate(result));
    }
}
