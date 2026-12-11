using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>Custom rules end to end: SARIF descriptors, --strict exit codes and the MCP check_architecture tool.</summary>
public sealed class ArchitectureRuleIntegrationTests
{
    private static HardeningFixture Fixture(string severity)
    {
        var fx = new HardeningFixture("archrule-int");
        fx.Project("Shop.Domain", "<ItemGroup><ProjectReference Include=\"../Shop.Infrastructure/Shop.Infrastructure.csproj\" /></ItemGroup>")
          .Project("Shop.Infrastructure")
          .File("Shop.Domain/Ping.cs", """
              namespace Shop.Domain;
              public sealed record PingCommand : IRequest;
              public sealed class PingHandler : IRequestHandler<PingCommand> { }
              public sealed class PingCommandValidator : AbstractValidator<PingCommand> { }
              """)
          .File(ConfigurationLoader.FileName, $$"""
              {
                "rules": { "LayerViolation": "off", "UnreachableRequest": "off" },
                "architectureRules": [
                  { "id": "domain-pure", "from": ["layer:Domain"], "mustNotDependOn": ["layer:Infrastructure"], "severity": "{{severity}}", "because": "Domain stays persistence-free." }
                ]
              }
              """);
        return fx;
    }

    private static (int Code, string Stdout, string Stderr) Run(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = CliRunner.Run(args, stdout, stderr);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public void Error_rule_fails_strict_and_is_described_in_sarif()
    {
        using var fx = Fixture("error");
        var sarifPath = Path.Combine(fx.Root, "out.sarif");

        var run = Run(fx.Root, "-o", Path.Combine(fx.Root, "ARCHITECTURE.md"), "--sarif", sarifPath, "--strict", "--generated-at", "2026-12-01T00:00:00Z");

        Assert.Equal(ExitCodes.StrictFailure, run.Code);
        var sarif = JsonNode.Parse(File.ReadAllText(sarifPath))!;
        var rule = sarif["runs"]![0]!["tool"]!["driver"]!["rules"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == "domain-pure")!;
        Assert.Equal("error", rule["defaultConfiguration"]!["level"]!.GetValue<string>());
        Assert.Equal("Custom rule: layer:Domain must not depend on layer:Infrastructure. Domain stays persistence-free.",
            rule["shortDescription"]!["text"]!.GetValue<string>());
        var finding = sarif["runs"]![0]!["results"]!.AsArray().Single(r => r!["ruleId"]!.GetValue<string>() == "domain-pure")!;
        Assert.Equal("error", finding["level"]!.GetValue<string>());
    }

    [Fact]
    public void Warning_rule_does_not_fail_strict()
    {
        using var fx = Fixture("warning");

        var run = Run(fx.Root, "-o", Path.Combine(fx.Root, "ARCHITECTURE.md"), "--strict", "--generated-at", "2026-12-01T00:00:00Z");

        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.Contains("domain-pure", File.ReadAllText(Path.Combine(fx.Root, "ARCHITECTURE.md")));
    }

    [Fact]
    public void Mcp_check_architecture_reports_custom_rule_findings()
    {
        using var fx = Fixture("error");
        var json = McpToolInvoker.Call(JsonValue.Create(1),
            new JsonObject { ["name"] = "check_architecture", ["arguments"] = new JsonObject { ["code"] = "domain-pure" } },
            new CliOptions { Path = fx.Root, Mcp = true }, new McpScanCache());

        var text = JsonNode.Parse(json)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Shop.Domain -> Shop.Infrastructure", text);
    }
}
