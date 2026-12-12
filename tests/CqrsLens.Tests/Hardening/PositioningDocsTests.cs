using System.Text.RegularExpressions;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>R7: the public docs state the real MCP tool count and make no "only tool with MCP" claim.</summary>
public sealed class PositioningDocsTests
{
    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CqrsLens.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, relative));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/competitive-analysis-and-security-audit.md")]
    public void Docs_StateTheCatalogsToolCount(string file)
    {
        var text = RepoFile(file);
        var counts = Regex.Matches(text, @"\*{0,2}(\d+)\*{0,2} (?:evidence-backed |read-only )?(?:MCP )?tools\b").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.NotEmpty(counts);
        // Every digit count in these files is ours; NDepend's server count is spelled out in words so it cannot be mistaken for a stale one of ours.
        Assert.All(counts, c => Assert.Equal(McpToolCatalog.KnownTools.Count, c));
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/competitive-analysis-and-security-audit.md")]
    [InlineData("docs/README.md")]
    public void Docs_DoNotClaimToBeTheOnlyToolWithMcp(string file) =>
        Assert.DoesNotMatch(new Regex(@"(?<!read-)\b(only|first|sole)\b[^.\n]{0,60}\bMCP\b|\bMCP\b[^.\n]{0,60}\b(no other|unique)\b", RegexOptions.IgnoreCase), RepoFile(file));
}
