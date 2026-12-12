using System.Text.Json;
using Xunit;

namespace CqrsLens.Tests.EfModel;

/// <summary>Issue #6: table, ownership, keyless and base entity reach the Markdown data model and the JSON report.</summary>
public sealed class EfMappingReportTests
{
    private static AnalysisResult Result()
    {
        var context = new DbContextInfo { Name = "ShopContext", Namespace = "App" };
        context.Entities.Add(new EntityInfo { Name = "Payment", Namespace = "App", Table = "billing.payments" });
        context.Entities.Add(new EntityInfo { Name = "CardPayment", Namespace = "App", BaseEntity = "App.Payment" });
        context.Entities.Add(new EntityInfo { Name = "Address", Namespace = "App", Ownership = "owned" });
        context.Entities.Add(new EntityInfo { Name = "SalesView", Namespace = "App", IsKeyless = true });
        var result = new AnalysisResult { RootPath = Path.GetTempPath() };
        result.DbContexts.Add(context);
        return result;
    }

    [Fact]
    public void MarkdownDataModel_ShowsHowEachEntityMaps()
    {
        var markdown = ReportGenerator.Generate(Result());

        Assert.Contains("| Entity | Key | Mapped DbSet | Mapping |", markdown);
        Assert.Contains("| Payment | — | — | table billing.payments |", markdown);
        Assert.Contains("| CardPayment | — | — | inherits Payment |", markdown);
        Assert.Contains("| Address | — | — | owned |", markdown);
        Assert.Contains("| SalesView | — | — | keyless |", markdown);
    }

    [Fact]
    public void JsonEntities_CarryMappingFields_AndOmitThemWhenUnknown()
    {
        using var json = JsonDocument.Parse(JsonReportGenerator.Generate(Result()));
        var entities = json.RootElement.GetProperty("dbContexts")[0].GetProperty("entities").EnumerateArray()
            .ToDictionary(e => e.GetProperty("name").GetString()!);

        Assert.Equal("billing.payments", entities["Payment"].GetProperty("table").GetString());
        Assert.Equal("App.Payment", entities["CardPayment"].GetProperty("baseEntity").GetString());
        Assert.Equal("owned", entities["Address"].GetProperty("ownership").GetString());
        Assert.True(entities["SalesView"].GetProperty("keyless").GetBoolean());
        Assert.False(entities["Payment"].TryGetProperty("baseEntity", out _));
        Assert.False(entities["Payment"].TryGetProperty("keyless", out _));
    }
}
