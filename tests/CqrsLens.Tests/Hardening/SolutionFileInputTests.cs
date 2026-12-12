using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: `cqrslens MySolution.sln` (the natural invocation for a .NET developer) failed with
/// "path not found" even though the file existed. Solution files now scope the scan to the projects they list,
/// which also separates the independent solutions that share one repository (ardalis template + sample,
/// eShop.slnx vs eShop.Web.slnf).
/// </summary>
public sealed class SolutionFileInputTests
{
    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("solution-input");
        fx.Project("src/Shop.Application")
          .Project("src/Shop.Domain")
          .Project("samples/Demo.App")
          .File("src/Shop.Application/A.cs", """
              namespace Shop.Application;
              public sealed record PlaceOrderCommand : IRequest;
              public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand> { }
              """)
          .File("src/Shop.Domain/D.cs", "namespace Shop.Domain; public sealed class Order { }")
          .File("samples/Demo.App/Demo.cs", "namespace Demo.App; public sealed record DemoCommand : IRequest;")
          .File("Shop.sln", """
              Microsoft Visual Studio Solution File, Format Version 12.00
              Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Shop.Application", "src\Shop.Application\Shop.Application.csproj", "{11111111-1111-1111-1111-111111111111}"
              EndProject
              Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Shop.Domain", "src\Shop.Domain\Shop.Domain.csproj", "{22222222-2222-2222-2222-222222222222}"
              EndProject
              Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "docs", "docs", "{33333333-3333-3333-3333-333333333333}"
              EndProject
              """)
          .File("Shop.slnx", """
              <Solution>
                <Folder Name="/src/">
                  <Project Path="src/Shop.Application/Shop.Application.csproj" />
                  <Project Path="src/Shop.Domain/Shop.Domain.csproj" />
                </Folder>
                <Project Path="src/Gone/Gone.csproj" />
              </Solution>
              """)
          .File("Shop.Domain.slnf", """
              { "solution": { "path": "Shop.sln", "projects": [ "src\\Shop.Domain\\Shop.Domain.csproj" ] } }
              """);
        return fx;
    }

    [Theory]
    [InlineData("Shop.sln", 2)]
    [InlineData("Shop.slnx", 2)]
    [InlineData("Shop.Domain.slnf", 1)]
    public void Reader_ListsCSharpProjects(string file, int expected)
    {
        using var fx = Build();
        var scope = SolutionFileReader.Read(Path.Combine(fx.Root, file));
        Assert.Equal(expected, scope.ProjectPaths.Count);
        Assert.All(scope.ProjectPaths, p => Assert.True(File.Exists(p)));
        Assert.Equal(fx.Root, scope.RootPath); // common directory of the solution file and its projects
    }

    [Fact]
    public void Reader_ReportsMissingProjects_AndRejectsSolutionsWithoutCSharpProjects()
    {
        using var fx = Build();
        var scope = SolutionFileReader.Read(Path.Combine(fx.Root, "Shop.slnx"));
        Assert.EndsWith("Gone.csproj", Assert.Single(scope.MissingProjectPaths));
        fx.File("Empty.slnx", "<Solution><Folder Name=\"/docs/\" /></Solution>");
        Assert.Throws<InvalidDataException>(() => SolutionFileReader.Read(Path.Combine(fx.Root, "Empty.slnx")));
        fx.File("Evil.slnx", "<!DOCTYPE x [<!ENTITY a \"b\">]><Solution />");
        Assert.Throws<InvalidDataException>(() => SolutionFileReader.Read(Path.Combine(fx.Root, "Evil.slnx")));
    }

    [Fact]
    public void Cli_ScansOnlyTheProjectsTheSolutionLists()
    {
        using var fx = Build();
        var output = Path.Combine(fx.Root, "out.json");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = CliRunner.Run(new[] { Path.Combine(fx.Root, "Shop.slnx"), "--format", "json", "-o", output, "--no-banner", "--no-color" }, stdout, stderr);

        Assert.Equal(ExitCodes.Success, code);
        var json = File.ReadAllText(output);
        Assert.Contains("PlaceOrderCommand", json);
        Assert.DoesNotContain("DemoCommand", json);       // samples/ is not in the solution
        Assert.Contains("\"ProjectNotFound\"", json);     // src/Gone is listed but missing
        Assert.Contains("\"canRunStrictChecks\": false", json);
    }

    [Fact]
    public void Cli_RejectsNonSolutionFiles_WithAUsageError()
    {
        using var fx = Build();
        fx.File("notes.txt", "hello");
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = CliRunner.Run(new[] { Path.Combine(fx.Root, "notes.txt"), "--no-banner" }, stdout, stderr);

        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains(".sln/.slnx/.slnf", stderr.ToString());
    }
}
