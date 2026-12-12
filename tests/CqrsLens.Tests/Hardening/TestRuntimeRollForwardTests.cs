using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>R11: the test assembly rolls forward to a newer major runtime, so the suite runs on machines with only .NET 10.</summary>
public sealed class TestRuntimeRollForwardTests
{
    [Fact]
    public void TestAssembly_RollsForwardToTheNextMajorRuntime()
    {
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CqrsLens.Tests.runtimeconfig.json")))!;
        Assert.Equal("Major", config["runtimeOptions"]!["rollForward"]?.GetValue<string>());
        Assert.Equal("net8.0", config["runtimeOptions"]!["tfm"]!.GetValue<string>());
    }
}
