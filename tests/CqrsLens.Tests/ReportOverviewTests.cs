using Xunit;

namespace CqrsLens.Tests;

public class ReportOverviewTests
{
    [Theory]
    [InlineData(ReportViewMode.Full)]
    [InlineData(ReportViewMode.Overview)]
    public void ReviewStartsWithErrorsAndLimitsOnlyThePreview(ReportViewMode view)
    {
        var result = new AnalysisResult { RootPath = "/tmp", BaselineApplied = true };
        result.Checks.Add(new(CheckSeverity.Error, "KnownProblem", "Already accepted.", IsKnown: true));
        result.Checks.Add(new(CheckSeverity.Warning, "ZRule", "Last."));
        result.Checks.Add(new(CheckSeverity.Warning, "ARule", "First by name."));
        result.Checks.Add(new(CheckSeverity.Warning, "UnreachableRequest", "Missing caller."));
        result.Checks.Add(new(CheckSeverity.Warning, "UnreachableRequest", "Missing caller.", Location: new("Shop/Create.cs", 7, 9)));
        result.Checks.Add(new(CheckSeverity.Error, "MissingHandler", "Handler needed.", Target: "Shop.Delete"));

        var markdown = ReportGenerator.Generate(result, viewMode: view);
        var html = HtmlReportGenerator.Generate(result, DiagramRenderMode.Svg, viewMode: view);
        var mdSection = markdown.Split("## Review first")[1].Split("[See architecture checks]")[0];
        var htmlSection = html.Split("id=\"review\"")[1].Split("</section>")[0];
        foreach (var section in new[] { mdSection, htmlSection })
        {
            Assert.DoesNotContain("KnownProblem", section);
            Assert.DoesNotContain("ZRule", section);
            Assert.Contains("Shop.Delete", section);
            Assert.Contains("Shop/Create.cs:7:9", section);
            Assert.Contains("production handler", section);
            Assert.Contains("ARule", section);
            Assert.True(section.IndexOf("MissingHandler", StringComparison.Ordinal) < section.IndexOf("UnreachableRequest", StringComparison.Ordinal));
            Assert.True(section.IndexOf("UnreachableRequest", StringComparison.Ordinal) < section.IndexOf("ARule", StringComparison.Ordinal));
        }
        Assert.Contains("Warning | 2 |", mdSection);
        Assert.Contains("ZRule", markdown);
        Assert.Contains("ZRule", html);
        Assert.Contains("1 new error(s), 4 new warning(s)", markdown);
        Assert.Contains("1 new error(s), 4 new warning(s)", html);
    }

    [Fact]
    public void IncompleteScanDoesNotReportSuccess()
    {
        var result = new AnalysisResult { RootPath = "/tmp" };
        result.Diagnostics.Add(new(AnalysisResult.SourceFileSkippedCode, AnalysisDiagnosticSeverity.Warning, "File skipped."));
        Assert.Contains("Scan incomplete", ConsoleArtwork.RenderSummaryCard(result, "report.md", useColor: false, width: 100));
        foreach (var report in new[] { ReportGenerator.Generate(result), HtmlReportGenerator.Generate(result) })
        {
            Assert.Contains("Scan incomplete", report);
            Assert.DoesNotContain("All checks passed", report);
            Assert.DoesNotContain("Review first", report);
        }
    }

    [Fact]
    public void ReviewEscapesCodeAndLocations()
    {
        var result = new AnalysisResult { RootPath = "/tmp" };
        result.Checks.Add(new(CheckSeverity.Warning, "A|B", "Review.", Location: new("file\n``<script>|.cs", 4, 5)));
        var html = HtmlReportGenerator.Generate(result, DiagramRenderMode.Svg);
        var markdown = ReportGenerator.Generate(result);
        Assert.Contains("file\n``&lt;script&gt;|.cs:4:5", html);
        Assert.Contains(@"`A\|B`", markdown);
        Assert.Contains(@"```file ``<script>\|.cs:4:5```", markdown);
    }

    [Fact]
    public void OverLimitNotificationsRetainEveryRowAndThePublicDiagram()
    {
        var result = new AnalysisResult { RootPath = "/tmp" };
        for (int i = 0; i <= MermaidDiagramText.MaxMermaidEdges; i++)
            result.Notifications.Add(new CqrsNotification { Name = $"Event{i}", Handlers = { $"Shop.Handler{i}" } });

        Assert.Null(NotificationDiagramBuilder.ForReport(result));
        var map = DiagramBuilder.NotificationMap(result)!;
        var markdown = ReportGenerator.Generate(result);
        var html = HtmlReportGenerator.Generate(result);
        Assert.Contains("Diagram omitted", markdown);
        Assert.Contains("Diagram omitted", html);
        foreach (var n in result.Notifications)
        {
            Assert.Contains($"[\"{n.Name}\"]", map);
            Assert.Contains($"| {n.Name} |", markdown);
            Assert.Contains($">{n.Name}<", html);
        }
    }

    [Fact]
    public void FeatureMatchIgnoresCasingAcrossProjectSegments()
    {
        Assert.Equal("Orders", CqrsRequestOrdering.FeatureName("Store.SHOP.Contracts.Features.Orders", "Shop.contracts"));
    }

    [Fact]
    public void BatchLabelsUseTheShortestUnambiguousSuffixAndKeepGenericOwners()
    {
        string[] names = ["A.One.Saved", "A.Two.Saved", "B.One.Saved", "B.Two.Saved",
                          "A.Create.Handler", "B.Create.Handler", "A.Search.Handler", "A.Search.Handler"];
        var labels = MermaidDiagramText.BuildShortNameMap(names);
        Assert.Equal(7, labels.Count);
        foreach (var name in names.Take(6)) Assert.Equal(name, labels[name]);
        Assert.Equal("Search.Handler", labels["A.Search.Handler"]);
    }
}
