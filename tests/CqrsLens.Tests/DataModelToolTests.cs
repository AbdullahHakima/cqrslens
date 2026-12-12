using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests;

/// <summary>Issue #6: the <c>get_data_model</c> MCP tool returns the EF Core ER diagram and mapping per DbContext. Runs against the in-repo Golden corpus.</summary>
public sealed class DataModelToolTests
{
    private static readonly string GoldenRoot = Path.Combine(FindRepositoryRoot(), "tests", "fixtures", "GoldenCorpus");

    [Fact]
    public void ToolsList_DescribesGetDataModel_AsReadOnly()
    {
        var tools = JsonNode.Parse(McpToolCatalog.List(JsonValue.Create(1)))!["result"]!["tools"]!.AsArray();
        var tool = Assert.Single(tools, t => t!["name"]!.GetValue<string>() == "get_data_model")!;

        Assert.True(tool["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        var properties = tool["inputSchema"]!["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("dbContext"));
        Assert.True(properties.ContainsKey("entity"));
        Assert.True(properties.ContainsKey("format"));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("roslyn")]
    public void Text_HasTheErDiagramAndMappingTable(string analysis)
    {
        var text = Text(Call(new JsonObject { ["analysis"] = analysis }));

        Assert.Contains("## ShopDbContext (Golden.Infrastructure) — 3 entities, 2 relationships", text);
        Assert.Contains("```mermaid\nerDiagram", text);
        Assert.Contains("Guid Id PK", text);
        Assert.Contains("| Entity | Key | Mapping | Source |", text);
        Assert.Contains("| Customer | Id | — | Golden.Domain/Entities.cs:", text);
    }

    [Fact]
    public void EntityFilter_KeepsTheEntityAndItsDirectNeighbours()
    {
        var text = Text(Call(new JsonObject { ["entity"] = "customer" }));

        Assert.Contains("— 2 entities, 1 relationships", text);
        Assert.Contains("| Customer |", text);
        Assert.Contains("| Order |", text);
        Assert.DoesNotContain("| OrderLine |", text);
    }

    [Fact]
    public void Json_ReturnsStructuredEntitiesAndRelationships()
    {
        var result = Call(new JsonObject { ["format"] = "json", ["dbContext"] = "ShopDbContext" });
        var context = result["structuredContent"]!["dbContexts"]!.AsArray().Single()!;

        Assert.Equal("ShopDbContext", context["name"]!.GetValue<string>());
        Assert.Equal(["Golden.Domain.Customer", "Golden.Domain.Order", "Golden.Domain.OrderLine"],
            context["entities"]!.AsArray().Select(e => e!["fullName"]!.GetValue<string>()).ToArray());
        Assert.Equal(2, context["relationships"]!.AsArray().Count);
        Assert.Equal(0, result["structuredContent"]!["omittedDbContexts"]!.GetValue<int>());
    }

    [Fact]
    public void UnknownContextOrEntity_ExplainsWhatExists()
    {
        Assert.Contains("No DbContext named `Nope`. Known DbContexts: ShopDbContext.", Text(Call(new JsonObject { ["dbContext"] = "Nope" })));
        Assert.Contains("No entity matches `Invoice`.", Text(Call(new JsonObject { ["entity"] = "Invoice" })));
    }

    [Fact]
    public void InvalidFormat_IsRejected()
    {
        var result = Call(new JsonObject { ["format"] = "svg" });

        Assert.True(result["isError"]!.GetValue<bool>());
        Assert.Contains("'format' must be 'text' or 'json'", Text(result));
    }

    private static string Text(JsonObject result) => result["content"]![0]!["text"]!.GetValue<string>().ReplaceLineEndings("\n");

    private static JsonObject Call(JsonObject arguments)
    {
        var parameters = new JsonObject { ["name"] = "get_data_model", ["arguments"] = arguments };
        var json = McpToolInvoker.Call(JsonValue.Create(1), parameters, new CliOptions { Path = GoldenRoot, Mcp = true }, new McpScanCache());
        return JsonNode.Parse(json)!.AsObject()["result"]!.AsObject();
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "CqrsLens.sln"))) return directory.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }
}
