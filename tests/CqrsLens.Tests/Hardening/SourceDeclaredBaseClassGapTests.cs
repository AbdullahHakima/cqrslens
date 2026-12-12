using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: text mode said "`RequestHandlerWrapperImpl` looks like a handler through `RequestHandlerWrapper`, but that
/// contract has no source declaration" although <c>RequestHandlerWrapper</c> is an abstract class in the same repo
/// (jbogard/MediatR). Only interfaces were looked up. Roslyn mode reported nothing, so the modes disagreed.
/// </summary>
public sealed class SourceDeclaredBaseClassGapTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Source_declared_base_class_is_not_an_unresolved_contract(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("base-class-gap");
        fx.Project("Lib").File("Lib/Wrappers.cs", """
            namespace Lib.Wrappers;
            public abstract class RequestHandlerBase { }
            public abstract class RequestHandlerWrapper<TResponse> : RequestHandlerBase { }
            public class RequestHandlerWrapperImpl<TRequest, TResponse> : RequestHandlerWrapper<TResponse> { }
            """);

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == AnalysisResult.UnresolvedContractCode);
        Assert.Empty(result.Handlers);
    }

    [Fact]
    public void Truly_external_handler_wrapper_is_still_reported()
    {
        using var fx = new HardeningFixture("base-class-gap-external");
        fx.Project("App").File("App/H.cs", """
            namespace App;
            public sealed record PingCommand : IRequest;
            public sealed class PingHandler : ExternalCommandHandler<PingCommand> { }
            """);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Contains(result.Diagnostics, d => d.Code == AnalysisResult.UnresolvedContractCode && d.Message.Contains("ExternalCommandHandler", StringComparison.Ordinal));
    }
}
