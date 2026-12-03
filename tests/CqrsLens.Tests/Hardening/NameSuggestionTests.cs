using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: a mistyped <c>--focus</c>, <c>--impact</c> or <c>--draft-slice</c> target silently produced an
/// unfocused report or an empty not_found answer. Each now names the closest real targets.
/// </summary>
public sealed class NameSuggestionTests
{
    [Fact]
    public void Suggest_RanksContainmentThenEditDistance_AndIgnoresRoleSuffixes()
    {
        var candidates = new[] { "Shop.CreateOrderCommand", "Shop.CancelOrderCommand", "Shop.GetOrdersQuery", "Billing.Invoice" };

        Assert.Equal("Shop.CreateOrderCommand", NameSuggester.Suggest("CreateOrdr", candidates)[0]);
        Assert.Equal("Shop.GetOrdersQuery", NameSuggester.Suggest("GetOrders", candidates)[0]);
        Assert.Empty(NameSuggester.Suggest("Zebra", candidates));
    }

    [Fact]
    public void DraftSlice_NotFound_ListsCandidates()
    {
        using var fx = new HardeningFixture("suggest-draft");
        fx.Project("Shop").File("Shop/A.cs", """
            namespace Shop;
            public sealed record CreateOrderCommand : IRequest;
            public sealed class CreateOrderHandler : IRequestHandler<CreateOrderCommand> { }
            """);
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var draft = SliceDesignDrafter.Draft(result, "CreateOrdr");

        Assert.Equal("not_found", draft.Status);
        Assert.Equal(["Shop.CreateOrderCommand"], draft.Candidates);
    }

    [Fact]
    public void Focus_ThatMatchesNothing_WarnsWithSuggestions()
    {
        using var fx = new HardeningFixture("suggest-focus");
        fx.Project("Ordering.Api").File("Ordering.Api/A.cs", "namespace Ordering.Api; public sealed class A { }");
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = CliRunner.Run([fx.Root, "--focus", "Ordering.Apl", "--format", "json", "-o", Path.Combine(fx.Root, "r.json"), "--no-banner"], stdout, stderr);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("warning: --focus 'Ordering.Apl' matches no project", stderr.ToString());
        Assert.Contains("Did you mean: Ordering.Api?", stderr.ToString());
    }
}
