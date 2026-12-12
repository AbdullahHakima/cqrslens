using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: the text scanner treated every <c>#if SYMBOL</c> branch as live, so a type behind an undefined
/// symbol produced a false MissingHandler and the text and Roslyn scanners disagreed (mediator-sg: 682 vs 82
/// requests from one <c>#if Mediator_Large_Project</c> file). Both scanners now see the default Debug build.
/// </summary>
public sealed class ConditionalCompilationTests
{
    private static bool? Symbols(string name) => name switch { "DEBUG" => true, "NET8_0_OR_GREATER" => true, "MAYBE" => null, _ => false };

    [Theory]
    [InlineData("DEBUG", true)]
    [InlineData("!DEBUG", false)]
    [InlineData("DEBUG && NEVER", false)]
    [InlineData("NEVER || (DEBUG && NET8_0_OR_GREATER)", true)]
    [InlineData("DEBUG == true", true)]
    [InlineData("NEVER != false", false)]
    [InlineData("MAYBE", null)]
    [InlineData("MAYBE && NEVER", false)]
    [InlineData("MAYBE || DEBUG", true)]
    [InlineData("!MAYBE", null)]
    [InlineData("DEBUG &&", null)]
    public void Expression_UsesThreeValuedLogic(string condition, bool? expected)
        => Assert.Equal(expected, PreprocessorExpression.Evaluate(condition, Symbols));

    [Fact]
    public void Apply_KeepsTheSelectedBranch_AndPreservesLineNumbers()
    {
        var code = "class A {}\r\n#if NEVER\r\nclass Ghost {}\r\n#elif DEBUG\r\nclass Live {}\r\n#else\r\nclass Other {}\r\n#endif\r\nclass B {}\r\n";

        var applied = ConditionalCompilation.Apply(code, Symbols);

        Assert.Equal(code.Length, applied.Length);
        Assert.Equal(code.Split('\n').Length, applied.Split('\n').Length);
        Assert.Contains("class Live {}", applied);
        Assert.DoesNotContain("Ghost", applied);
        Assert.DoesNotContain("Other", applied);
        Assert.DoesNotContain("#", applied);
        Assert.Equal(code.Count(c => c == '\r'), applied.Count(c => c == '\r'));
    }

    [Fact]
    public void Apply_LeavesUndecidableGroups_AndResolvesTheirNestedGroups()
    {
        var code = "#if MAYBE\nclass M {}\n#if NEVER\nclass Ghost {}\n#endif\n#endif\n";

        var applied = ConditionalCompilation.Apply(code, Symbols);

        Assert.Contains("#if MAYBE", applied);
        Assert.Contains("class M {}", applied);
        Assert.DoesNotContain("Ghost", applied);
    }

    [Theory]
    [InlineData("#if NEVER\nclass Ghost {}\n")]
    [InlineData("#endif\nclass A {}\n")]
    [InlineData("#if NEVER\n#else\n#else\n#endif\n")]
    public void Apply_LeavesUnbalancedFilesUntouched(string code)
        => Assert.Equal(code, ConditionalCompilation.Apply(code, Symbols));

    [Fact]
    public void Apply_HonoursFileLevelDefines()
    {
        var code = "#define FEATURE\n#undef DEBUG\n#if FEATURE && !DEBUG\nclass On {}\n#endif\n";
        Assert.Contains("class On {}", ConditionalCompilation.Apply(code, Symbols));
    }

    [Theory]
    [InlineData("net8.0", "NET8_0", true)]
    [InlineData("net8.0", "NET6_0_OR_GREATER", true)]
    [InlineData("net8.0", "NET9_0_OR_GREATER", false)]
    [InlineData("net8.0-windows", "WINDOWS", true)]
    [InlineData("net48", "NETFRAMEWORK", true)]
    [InlineData("net48", "NET472_OR_GREATER", true)]
    [InlineData("netstandard2.0", "NETSTANDARD2_0", true)]
    [InlineData("netstandard2.0", "NETSTANDARD2_1_OR_GREATER", false)]
    public void Symbols_FollowTheTargetFramework(string tfm, string symbol, bool expected)
    {
        var project = new ProjectInfo { Name = "P", FilePath = "/p/P.csproj", DirectoryPath = "/p" };
        project.TargetFrameworks.Add(tfm);
        Assert.Equal(expected, PreprocessorSymbols.For(project).IsDefined(symbol));
    }

    [Fact]
    public void Symbols_AreUnknownForFrameworkChecks_WhenNoTargetFrameworkIsKnown()
    {
        var project = new ProjectInfo { Name = "P", FilePath = "/p/P.csproj", DirectoryPath = "/p" };
        var symbols = PreprocessorSymbols.For(project);
        Assert.Null(symbols.IsDefined("NET8_0_OR_GREATER"));
        Assert.True(symbols.IsDefined("DEBUG"));
        Assert.False(symbols.IsDefined("SOME_FEATURE"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void InactiveRegions_AreNotScanned_InEitherMode(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("conditional");
        fx.Project("Shop", """<PropertyGroup><DefineConstants>$(DefineConstants);SHOP_FEATURE</DefineConstants></PropertyGroup>""")
          .File("Shop/A.cs", """
              namespace Shop;
              #if LARGE_BENCHMARK
              public sealed record GhostCommand : IRequest;
              #endif
              #if SHOP_FEATURE && NET8_0_OR_GREATER && DEBUG
              public sealed record LiveCommand : IRequest;
              public sealed class LiveHandler : IRequestHandler<LiveCommand> { }
              #endif
              """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(result.Requests, r => r.Name == "GhostCommand");
        Assert.Contains(result.Requests, r => r.Name == "LiveCommand");
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MissingHandlerCode);
    }
}
