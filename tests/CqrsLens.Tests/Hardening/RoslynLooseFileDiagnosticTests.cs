using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: Roslyn mode warned "could not bind IRequest ... in project `(no project)`" for dotnet-new item templates
/// that sit outside every project (jasontaylordev/CleanArchitecture <c>templates/</c>). Text mode reported nothing, and
/// the files are never compiled, so the warning was noise and a text/Roslyn difference.
/// </summary>
public sealed class RoslynLooseFileDiagnosticTests
{
    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void Loose_template_files_do_not_raise_binding_warnings(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("loose-files");
        fx.Project("App").File("App/Ping.cs", "namespace App; public sealed record PingCommand : IRequest; public sealed class PingHandler : IRequestHandler<PingCommand> { }")
          .File("templates/use-case/UseCase.cs", "namespace FeatureName; public record UseCaseCommand : IRequest<int>; public class UseCaseValidator : AbstractValidator<UseCaseCommand> { }");

        var result = Analyzer.Analyze(fx.Root, mode);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == AnalysisResult.RoslynUnresolvedContractsCode);
        Assert.Contains(result.Requests, r => r.Name == "PingCommand");
    }

    [Fact]
    public void Unbound_contracts_inside_a_project_are_still_reported()
    {
        using var fx = new HardeningFixture("loose-files-project");
        fx.File("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
          .File("Lib/UseCase.cs", "namespace Lib; public record UseCaseCommand : IRequest<int>;");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn);

        Assert.Contains(result.Diagnostics, d => d.Code == AnalysisResult.RoslynUnresolvedContractsCode);
    }
}
