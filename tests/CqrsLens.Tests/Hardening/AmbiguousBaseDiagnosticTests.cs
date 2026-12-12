using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: every class whose base was ambiguous got an AmbiguousContract info, even when it was not
/// request-shaped (`App`, `FakeBusinessRule`, DbContexts on abp), and the message printed the literal
/// word `base` instead of the ambiguous type name.
/// </summary>
public sealed class AmbiguousBaseDiagnosticTests
{
    private static HardeningFixture Build()
    {
        var fx = new HardeningFixture("ambiguous-base");
        fx.Project("A")
          .File("A/Rules.cs", """
              namespace One { public interface IBusinessRule { } public abstract class CommandBase : IRequest { } }
              namespace Two { public interface IBusinessRule { } public abstract class CommandBase : IRequest { } }
              namespace Three
              {
                  public sealed class AdultRule : IBusinessRule { }
                  public sealed class ShipCommand : CommandBase { }
              }
              """);
        return fx;
    }

    [Fact]
    public void OnlyRequestShapedTypes_GetAmbiguousBaseDiagnostics_NamingTheType()
    {
        using var fx = Build();
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AnalysisResult.AmbiguousContractCode);
        Assert.Contains("`ShipCommand` references `CommandBase` as a request base", diagnostic.Message);
        Assert.DoesNotContain(result.Diagnostics, d => d.Message.Contains("AdultRule", StringComparison.Ordinal));
    }
}
