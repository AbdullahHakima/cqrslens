using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: files were attributed to projects purely by folder. A legacy (pre-SDK) project compiles only its
/// &lt;Compile&gt; items, so stale files left in its folder produced false MissingHandler errors, and linked files
/// (<c>..\Shared\X.cs</c>) outside every project folder got no project at all.
/// </summary>
public sealed class CompileItemOwnershipTests
{
    private const string LegacyCsproj = """
        <?xml version="1.0" encoding="utf-8"?>
        <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
          <PropertyGroup><OutputType>Library</OutputType><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup>
          <ItemGroup>
            <Compile Include="Commands\Ping.cs" />
            <Compile Include="..\Shared\Linked.cs"><Link>Linked.cs</Link></Compile>
          </ItemGroup>
        </Project>
        """;

    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("compile-items");
        fx.File("Legacy/Legacy.csproj", LegacyCsproj)
          .File("Legacy/Commands/Ping.cs", """
              namespace Legacy.Commands;
              public sealed class PingCommand : MediatR.IRequest { }
              public sealed class PingHandler : MediatR.IRequestHandler<PingCommand> { }
              """)
          .File("Legacy/Excluded.cs", "namespace Legacy; public sealed class StaleCommand : MediatR.IRequest { }")
          .File("Shared/Linked.cs", """
              namespace Shared;
              public sealed class LinkedQuery : MediatR.IRequest<int> { }
              public sealed class LinkedHandler : MediatR.IRequestHandler<LinkedQuery, int> { }
              """);
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void LegacyProject_ScansOnlyItsCompileItems_AndOwnsLinkedFiles(AnalysisMode mode)
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(result.Requests, r => r.Name == "StaleCommand");
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MissingHandlerCode);
        Assert.Equal("Legacy", Assert.Single(result.Requests, r => r.Name == "LinkedQuery").ProjectName);
        var info = Assert.Single(result.Diagnostics, d => d.Code == AnalysisResult.SourceNotCompiledCode);
        Assert.Contains("`Legacy`", info.Message);
    }

    [Fact]
    public void SdkProjectWithDefaultItems_KeepsEveryFileInItsFolder()
    {
        using var fx = new HardeningFixture("compile-items-sdk");
        fx.Project("Shop", """<ItemGroup><Compile Include="..\Shared\*.cs" /></ItemGroup>""")
          .File("Shop/A.cs", "namespace Shop; public sealed class ACommand : IRequest { } public sealed class AHandler : IRequestHandler<ACommand> { }")
          .File("Shared/B.cs", "namespace Shared; public sealed class BCommand : MediatR.IRequest { } public sealed class BHandler : MediatR.IRequestHandler<BCommand> { }");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal("Shop", Assert.Single(result.Requests, r => r.Name == "ACommand").ProjectName);
        Assert.Equal("Shop", Assert.Single(result.Requests, r => r.Name == "BCommand").ProjectName);
        Assert.DoesNotContain(result.Diagnostics, d => d.Code == AnalysisResult.SourceNotCompiledCode);
    }

    /// <summary>R12 (P7.4): later lookups (failure mappings, service profiles, reports) agree with the source scan on linked files.</summary>
    [Fact]
    public void ProjectLocator_OwnsLinkedFilesLikeTheSourceScan()
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);
        var linked = Path.Combine(fx.Root, "Shared", "Linked.cs");

        Assert.Equal("Legacy", ProjectLocator.FindOwningProject(result.Projects, linked)?.Name);
        Assert.Null(ProjectLocator.FindByFolder(result.Projects, linked));
        Assert.Equal("Legacy", ProjectLocator.FindOwningProject(result.Projects, Path.Combine(fx.Root, "Legacy", "Commands", "Ping.cs"))?.Name);
        Assert.Null(ProjectLocator.FindOwningProject(result.Projects, Path.Combine(fx.Root, "Shared", "NotLinked.cs")));
    }
}
