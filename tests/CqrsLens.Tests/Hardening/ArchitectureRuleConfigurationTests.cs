using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>Parsing and validation of the <c>architectureRules</c> array in .cqrslens.json.</summary>
public sealed class ArchitectureRuleConfigurationTests
{
    private static CqrsLensSettings Load(string json)
    {
        using var fx = new HardeningFixture("archrule-config");
        fx.File(ConfigurationLoader.FileName, json);
        return ConfigurationLoader.Load(fx.Root);
    }

    private static string Fails(string rulesJson) =>
        Assert.Throws<ConfigurationException>(() => Load($$"""{ "architectureRules": [ {{rulesJson}} ] }""")).Message;

    [Fact]
    public void Dependency_and_convention_rules_are_parsed()
    {
        var settings = Load("""
            {
              "architectureRules": [
                { "id": "domain-pure", "from": ["layer:Domain"], "mustNotDependOn": ["layer:Infrastructure", "package:Microsoft.EntityFrameworkCore*"],
                  "severity": "error", "because": "Domain stays persistence-free" },
                { "id": "handlers-named", "types": "handlers", "nameMatches": "*Handler" },
                { "id": "commands-home", "types": "commands", "namespaceMatches": "*.Commands", "in": ["project:*.Application"] }
              ]
            }
            """);

        Assert.Equal(3, settings.ArchitectureRules.Count);
        var dependency = settings.ArchitectureRules[0];
        Assert.Equal(ArchitectureRuleKind.Dependency, dependency.Kind);
        Assert.Equal(CheckSeverity.Error, dependency.Severity);
        Assert.Equal("Domain stays persistence-free", dependency.Because);
        Assert.True(dependency.Transitive);
        Assert.Equal([RuleSelectorKind.Layer, RuleSelectorKind.Package], dependency.MustNotDependOn.Select(s => s.Kind));
        Assert.True(dependency.MustNotDependOn[1].Pattern.IsMatch("Microsoft.EntityFrameworkCore.SqlServer", ignoreCase: true));

        var naming = settings.ArchitectureRules[1];
        Assert.Equal(ArchitectureRuleKind.Convention, naming.Kind);
        Assert.Equal(CheckSeverity.Warning, naming.Severity);
        Assert.Equal(RuleTypeSet.Handlers, naming.Types);
        Assert.True(naming.NameMatches!.IsMatch("CreateOrderHandler", ignoreCase: false));
        Assert.False(naming.NameMatches.IsMatch("CreateOrderProcessor", ignoreCase: false));

        Assert.Equal(RuleTypeSet.Commands, settings.ArchitectureRules[2].Types);
        Assert.Single(settings.ArchitectureRules[2].In);
    }

    [Theory]
    [InlineData("""{ "id": "MissingHandler", "types": "handlers", "nameMatches": "*Handler" }""", "built-in")]
    [InlineData("""{ "id": "has space", "types": "handlers", "nameMatches": "*Handler" }""", "letters, digits")]
    [InlineData("""{ "id": "x", "types": "handlers", "nameMatches": "*Handler" }, { "id": "X", "types": "handlers", "nameMatches": "*H" }""", "more than once")]
    [InlineData("""{ "id": "x", "types": "handlers", "nameMatches": "*Handler", "severity": "info" }""", "invalid severity")]
    [InlineData("""{ "id": "x", "from": ["layer:Domain"] }""", "needs both")]
    [InlineData("""{ "id": "x", "from": ["tier:Domain"], "mustNotDependOn": ["layer:Infra"] }""", "unknown kind")]
    [InlineData("""{ "id": "x", "from": ["layer:"], "mustNotDependOn": ["layer:Infra"] }""", "kind:pattern")]
    [InlineData("""{ "id": "x", "from": ["package:Foo"], "mustNotDependOn": ["layer:Infra"] }""", "cannot select packages")]
    [InlineData("""{ "id": "x", "from": ["namespace:A.*"], "mustNotDependOn": ["layer:Infra"] }""", "namespace targets")]
    [InlineData("""{ "id": "x", "types": "handlers" }""", "nameMatches and/or namespaceMatches")]
    [InlineData("""{ "id": "x", "types": "widgets", "nameMatches": "*" }""", "types must be one of")]
    [InlineData("""{ "id": "x", "types": "handlers", "nameMatches": "*", "from": ["layer:A"], "mustNotDependOn": ["layer:B"] }""", "either a dependency rule")]
    [InlineData("""{ "id": "x" }""", "either a dependency rule")]
    [InlineData("""{ "id": "x", "types": "handlers", "nameMatches": "*", "transitive": false }""", "only applies to dependency")]
    [InlineData("""{ "id": "x", "types": "handlers", "nameMatches": "*", "unknownKey": 1 }""", "unknownKey")]
    public void Invalid_rules_are_rejected_with_a_specific_message(string rulesJson, string expected) =>
        Assert.Contains(expected, Fails(rulesJson), StringComparison.OrdinalIgnoreCase);
}
