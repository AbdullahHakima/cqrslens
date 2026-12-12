using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: <c>&lt;Compile Remove&gt;</c> was ignored, so test resources and snapshots excluded from the build
/// (martinothamar/Mediator keeps dozens of copies of <c>Some.Nested.Types.PingHandler</c> in <c>resources\*.cs</c>)
/// were scanned as real handlers in text mode and made Roslyn bindings ambiguous.
/// </summary>
public sealed class CompileRemoveTests
{
    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("compile-remove");
        fx.Project("App", """
              <ItemGroup>
                <Compile Remove="resources\*.cs" />
                <Compile Remove="_snapshots\**" />
                <Compile Remove="Kept\Again.cs" />
                <Compile Include="Kept\Again.cs" />
              </ItemGroup>
              """)
          .File("App/Ping.cs", """
              namespace App;
              public sealed record PingCommand : IRequest;
              public sealed class PingHandler : IRequestHandler<PingCommand> { }
              """)
          .File("App/resources/Copy1.cs", "namespace Some.Nested; public sealed record StaleCommand : MediatR.IRequest; public sealed class StaleHandler : MediatR.IRequestHandler<StaleCommand> { }")
          .File("App/resources/Copy2.cs", "namespace Some.Nested; public sealed record StaleCommand : MediatR.IRequest; public sealed class StaleHandler : MediatR.IRequestHandler<StaleCommand> { }")
          .File("App/_snapshots/deep/Snap.cs", "namespace Snap; public sealed record SnapQuery : MediatR.IRequest<int>;")
          .File("App/Kept/Again.cs", "namespace App; public sealed record AgainQuery : IRequest<int>; public sealed class AgainHandler : IRequestHandler<AgainQuery, int> { }");
        return fx;
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Removed_compile_items_are_not_scanned_but_re_included_ones_are(AnalysisMode mode)
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.Equal(["AgainQuery", "PingCommand"], result.Requests.Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["AgainHandler", "PingHandler"], result.Handlers.Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MissingHandlerCode);
        Assert.Contains(result.Diagnostics, d => d.Code == AnalysisResult.SourceNotCompiledCode);
    }
}
