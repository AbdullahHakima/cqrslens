using System.Xml.Linq;
using Xunit;

namespace CqrsLens.Tests;

/// <summary>
/// Targeted regression tests covering bugs and performance fixes across Phases 1–6:
/// duplicate projects, cycle handling, SourceMask raw strings/#if, false-positive guards,
/// EF primary constructors, Minimal API chained MapGroup, TRX timeout/skip gating, transitive
/// claim verification, SVG marker/layout/entity decoding, empty System-at-a-Glance suppression,
/// Diff multiset & severity deltas, MCP ancestor fingerprinting, and SourceLocation lookup.
/// </summary>
public sealed class AuditRegressionFixesTests : IDisposable
{
    private readonly string _root;

    public AuditRegressionFixesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cqrslens-audit-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string WriteFile(string relativePath, string content)
    {
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    [Fact]
    public void SourceMask_MasksRawInterpolatedStrings_AndPreprocessorInactiveBranches()
    {
        const string code = """"
            namespace Demo;
            public class Sample
            {
                public string Make()
                {
                    var s = $$"""
                        {{ "}}" + "\"\"\"" }}
                        class FakeCommand : IRequest { }
                        """;
            #if false
                    public class DeadCommand : IRequest { }
            #endif
                    return s;
                }
            }
            public class RealAfterRaw { }
            """";

        var mask = SourceMask.Build(code);
        Assert.False(mask.ContainsCodeToken("FakeCommand"));
        Assert.False(mask.ContainsCodeToken("DeadCommand"));
        Assert.True(mask.ContainsCodeToken("RealAfterRaw"));
        Assert.True(mask.ContainsCodeToken("Sample"));
    }

    [Fact]
    public void DuplicateProjectNames_AndCircularReferences_AnalyzeWithoutCrashing()
    {
        var dir = Path.Combine(_root, "dup-cycle");
        WriteFile("dup-cycle/A/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../B/App.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile("dup-cycle/B/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="../A/App.csproj" />
              </ItemGroup>
            </Project>
            """);
        WriteFile("dup-cycle/A/Ping.cs", """
            using MediatR;
            namespace AppA;
            public sealed record PingAQuery : IRequest<int>;
            public sealed class PingAHandler : IRequestHandler<PingAQuery, int>
            {
                public Task<int> Handle(PingAQuery request, CancellationToken ct) => Task.FromResult(1);
            }
            """);
        WriteFile("dup-cycle/B/Pong.cs", "namespace AppB; public sealed class Helper { }");

        var result = Analyzer.Analyze(dir, AnalysisMode.Text);

        Assert.Equal(2, result.Projects.Count);
        Assert.Contains(result.Requests, r => r.Name == "PingAQuery");
    }

    [Fact]
    public void MinimalApi_ChainedMapGroup_AndNoFalseGrpcOrSqlLiterals()
    {
        var dir = Path.Combine(_root, "web-no-false");
        WriteFile("web-no-false/Shop.Api/Shop.Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>");
        WriteFile("web-no-false/Shop.Api/Program.cs", """
            using Microsoft.AspNetCore.Builder;
            var builder = WebApplication.CreateBuilder(args);
            var app = builder.Build();
            app.MapGroup("/api/v1")
               .MapGroup("/orders")
               .MapPost("/submit", () => "SELECT * FROM Orders");
            app.Run();

            public class OrderBase { }
            public class FakeService : OrderBase
            {
                public string Query => "app.MapGet(\"/fake\", () => 1);";
            }
            """);

        var result = Analyzer.Analyze(dir, AnalysisMode.Text);

        Assert.Contains(result.SystemEntrypoints, e =>
            e.Kind == SystemEntrypointKind.Http &&
            e.Method == "POST" &&
            e.RouteOrTrigger == "/api/v1/orders/submit");
        Assert.DoesNotContain(result.SystemEntrypoints, e => e.RouteOrTrigger == "/fake");
        Assert.DoesNotContain(result.SystemEntrypoints, e => e.Kind == SystemEntrypointKind.Grpc);
        Assert.DoesNotContain(result.DataStores, d => d.Kind == DataStoreKind.AdoNet);
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void EfCorePrimaryConstructor_AndFluentBlockLambda_DiscoverEntitiesAndKeys(AnalysisMode mode)
    {
        var dir = Path.Combine(_root, "ef-primary-" + mode);
        WriteFile($"ef-primary-{mode}/Shop.Data/Shop.Data.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        WriteFile($"ef-primary-{mode}/Shop.Data/AppDbContext.cs", """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;
            namespace Shop.Data;

            public class Invoice
            {
                public Guid InvoiceNumber { get; set; }
            }

            public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
            {
                public DbSet<Invoice> Invoices => Set<Invoice>();

                protected override void OnModelCreating(ModelBuilder modelBuilder)
                {
                    modelBuilder.Entity<Invoice>(b =>
                    {
                        b.HasKey(x => x.InvoiceNumber);
                    });
                }
            }
            """);

        var result = Analyzer.Analyze(dir, mode);

        var ctx = Assert.Single(result.DbContexts, c => c.Name == "AppDbContext");
        var invoice = Assert.Single(ctx.Entities, e => e.Name == "Invoice");
        Assert.Contains(invoice.Properties, p => p.Name == "InvoiceNumber" && p.IsKey);
    }

    [Fact]
    public void TrxTestResults_TimeoutAndSkippedOutcome_BlockVerifiedTddVerdict()
    {
        const string trx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <TestDefinitions>
                <UnitTest name="CreateOrder_TimeoutTest" id="id-1">
                  <TestMethod className="Shop.Tests.CreateOrderHandlerTests, Shop.Tests" name="CreateOrder_TimeoutTest" />
                </UnitTest>
              </TestDefinitions>
              <Results>
                <UnitTestResult testId="id-1" testName="CreateOrder_TimeoutTest" outcome="Timeout" />
              </Results>
            </TestRun>
            """;

        var summary = TrxTestResultsParser.Parse(new StringReader(trx), "run.trx");
        Assert.Single(summary.Results);
        Assert.Equal("other", summary.Results[0].Outcome);
        Assert.Equal("Shop.Tests.CreateOrderHandlerTests.CreateOrder_TimeoutTest", summary.Results[0].TestName);

        var design = new SliceDesign(
            1, "Shop.Application", "CreateOrderCommand", "Command", "int",
            "Shop.Application.CreateOrderHandler", null, null,
            new[] { new SliceDesignScenario("TimeoutCheck", "Valid order", "Command executes", "Returns order id") });
        var result = new AnalysisResult { RootPath = _root, ScannerName = "text", FlowAnalyzed = true };
        result.Projects.Add(new ProjectInfo { Name = "Shop.Application", FilePath = "Shop.Application.csproj", DirectoryPath = "Shop.Application", Layer = "Application" });
        result.Requests.Add(new CqrsRequest
        {
            Name = "CreateOrderCommand",
            Namespace = "Shop.Application",
            ProjectName = "Shop.Application",
            Kind = "Command",
            ResponseType = "int",
            Handlers = { "Shop.Application.CreateOrderHandler" },
        });
        result.Handlers.Add(new HandlerInfo
        {
            Name = "CreateOrderHandler",
            Namespace = "Shop.Application",
            RequestName = "Shop.Application.CreateOrderCommand",
            ProjectName = "Shop.Application",
        });

        var eval = TddCycleEvaluator.Evaluate(result, design, summary);
        Assert.NotEqual("verified", eval.Phase);
    }

    [Fact]
    public void AgentClaimVerifier_TransitiveServiceCallToDataStore_AndFilteredLayerGuard()
    {
        var result = new AnalysisResult { RootPath = _root, ScannerName = "text", FlowAnalyzed = true };
        result.Projects.Add(new ProjectInfo { Name = "Shop.Api", FilePath = "Shop.Api/Shop.Api.csproj", DirectoryPath = "Shop.Api", Layer = "Api" });
        result.Handlers.Add(new HandlerInfo
        {
            Name = "CheckoutHandler",
            Namespace = "Shop.Api",
            RequestName = "Shop.Api.CheckoutCommand",
            ProjectName = "Shop.Api",
            Location = new SourceLocation("Shop.Api/CheckoutHandler.cs", 5, 1),
        });
        result.Requests.Add(new CqrsRequest
        {
            Name = "CheckoutCommand",
            Namespace = "Shop.Api",
            ProjectName = "Shop.Api",
            Kind = "Command",
            Handlers = { "Shop.Api.CheckoutHandler" },
            Location = new SourceLocation("Shop.Api/CheckoutCommand.cs", 3, 1),
        });
        result.ServiceCallEdges.Add(new ServiceCallEdge
        {
            From = "Shop.Api.CheckoutHandler",
            Via = "ICache",
            Method = "Set",
            To = "Shop.Api.RedisCache",
            ProjectName = "Shop.Api",
        });
        result.ServiceClassEffects["Shop.Api.RedisCache"] = new ServiceClassEffect(
            ProjectName: "Shop.Api",
            Location: new SourceLocation("Shop.Api/RedisCache.cs", 4, 1),
            CalledServices: Array.Empty<string>(),
            TouchedDbContexts: Array.Empty<string>(),
            TouchedDataStores: new[] { "Redis" },
            TouchedEntities: Array.Empty<string>(),
            PublishedMessages: Array.Empty<string>());
        result.DataStores.Add(new DataStoreInfo
        {
            Name = "Redis",
            Kind = DataStoreKind.Redis,
            Technology = "Redis",
            ProjectName = "Shop.Api",
            Location = new SourceLocation("Shop.Api/Shop.Api.csproj", 1, 1),
        });

        var claim = AgentClaimVerifier.Verify(result, "CheckoutHandler", "uses data store", "Redis");
        Assert.Equal(ClaimVerdict.Supported, claim.Verdict);

        var filteredResult = new AnalysisResult { RootPath = _root, ScannerName = "text", HasSourceFilters = true };
        filteredResult.Projects.Add(new ProjectInfo { Name = "Shop.Api", FilePath = "Shop.Api/Shop.Api.csproj", DirectoryPath = "Shop.Api", Layer = "Api" });
        var layerCheck = AgentClaimVerifier.Verify(filteredResult, "Shop.Api", "belongs to layer", "Api");
        Assert.Equal(ClaimVerdict.NotDeterminable, layerCheck.Verdict);
    }

    [Fact]
    public void MermaidSvgAndLayout_HandleCycles_UniquePrefixes_AndDecodedEntities()
    {
        const string cyclicFlow = """
            flowchart LR
                a["Alpha"] --> b["Beta"]
                b --> c["Gamma"]
                c --> b
            """;
        var flowSvg1 = MermaidSvgRenderer.Render(cyclicFlow);
        var flowSvg2 = MermaidSvgRenderer.Render("flowchart LR\n    x[\"One\"] --> y[\"Two\"]");
        Assert.Contains("data-marker-prefix=\"", flowSvg1);
        var doc1 = XDocument.Parse(ExtractSvg(flowSvg1));
        var doc2 = XDocument.Parse(ExtractSvg(flowSvg2));
        Assert.NotEqual(
            doc1.Root!.Attribute("data-marker-prefix")?.Value,
            doc2.Root!.Attribute("data-marker-prefix")?.Value);

        const string seqMermaid = """
            sequenceDiagram
                %% Request sequence: Test#lt;T#gt;
                participant a as Service#quot;A#quot;
                participant b as Store#lt;B#gt;
                a->>b: Send#quot;Payload#quot;WithVeryLongMessageWrappingTwoLines
                Note over a,b: Transactional#38;SafeBoundaryThatIsWide
            """;
        var seqSvg = MermaidSvgRenderer.Render(seqMermaid);
        Assert.DoesNotContain("#quot;", seqSvg);
        Assert.DoesNotContain("#lt;", seqSvg);
        Assert.Contains("data-marker-prefix=\"", seqSvg);
        var seqDoc = XDocument.Parse(ExtractSvg(seqSvg));
        Assert.NotNull(seqDoc.Root);
    }

    [Fact]
    public void SystemViewFilter_SuppressesEmptyOverview_AndSplitsBlazorCqrsStyle()
    {
        var result = new AnalysisResult { RootPath = _root, ScannerName = "text" };
        result.Projects.Add(new ProjectInfo { Name = "Shop.Tests", FilePath = "Shop.Tests.csproj", DirectoryPath = "Shop.Tests", Layer = "Tests" });
        result.ServiceProfiles.Add(new ServiceProfileInfo { ProjectName = "Shop.Tests", RuntimeRole = ServiceRuntimeRole.Tests });
        result.SystemEntrypoints.Add(new SystemEntrypointInfo
        {
            Name = "CounterPage",
            Kind = SystemEntrypointKind.Blazor,
            ExecutionStyle = SystemExecutionStyle.Cqrs,
            Method = "BLAZOR",
            RouteOrTrigger = "/counter",
            ProjectName = "Shop.Web",
        });

        var (cqrs, direct) = SystemViewFilter.EndpointStyleCounts(result, "Shop.Web");
        Assert.Equal(1, cqrs);
        Assert.Equal(0, direct);

        var onlyHiddenTests = new AnalysisResult { RootPath = _root, ScannerName = "text" };
        onlyHiddenTests.ServiceProfiles.Add(new ServiceProfileInfo { ProjectName = "Shop.Tests", RuntimeRole = ServiceRuntimeRole.Tests });
        var md = ReportGenerator.Generate(onlyHiddenTests, CqrsMapSplitMode.Count, ReportViewMode.Full, null, excludeTests: true);
        Assert.DoesNotContain("## System at a Glance", md);
        var html = HtmlReportGenerator.Generate(onlyHiddenTests, DiagramRenderMode.Svg, CqrsMapSplitMode.Count, ReportViewMode.Full, null, excludeTests: true);
        Assert.DoesNotContain("System at a Glance", html);
    }

    [Fact]
    public void DiffComparers_TrackSeverityChanges_DuplicateHandlers_AndSummaryDeltas()
    {
        var baseChecks = new[]
        {
            new JsonCheckFinding { Code = "R01", Severity = "warning", Target = "Foo", Project = "App" },
        };
        var headChecks = new[]
        {
            new JsonCheckFinding { Code = "R01", Severity = "error", Target = "Foo", Project = "App" },
        };
        var checkDiff = CheckDiffComparer.Compare(baseChecks, headChecks);
        Assert.Single(checkDiff.NewFindings);
        Assert.Single(checkDiff.ResolvedFindings);

        var baseHandlers = new[]
        {
            new JsonHandler { FullName = "App.H", Name = "H", RequestName = "App.Q" },
            new JsonHandler { FullName = "App.H", Name = "H", RequestName = "App.Q" },
        };
        var headHandlers = new[]
        {
            new JsonHandler { FullName = "App.H", Name = "H", RequestName = "App.Q" },
        };
        var handlerDiff = HandlerDiffComparer.Compare(baseHandlers, headHandlers);
        Assert.Empty(handlerDiff.Added);
        Assert.Single(handlerDiff.Removed);

        var baseDoc = new JsonReportDocument
        {
            SchemaVersion = JsonReportGenerator.CurrentSchemaVersion,
            RootName = "App",
        };
        var headDoc = new JsonReportDocument
        {
            SchemaVersion = JsonReportGenerator.CurrentSchemaVersion,
            RootName = "App",
            Projects = new List<JsonProject> { new() { Name = "NewProj", Layer = "Api" } },
        };
        var diff = ArchitectureDiffer.Compare(baseDoc, headDoc);
        var consoleSummary = ArchitectureDiffer.FormatConsoleSummary(diff);
        Assert.Contains("project(s)", consoleSummary);
    }

    [Fact]
    public void McpFingerprint_PrunesBinAndTracksAncestors_AndSourceLocationMatchesLinearScan()
    {
        var projDir = Path.Combine(_root, "fp-parent/sub");
        WriteFile("fp-parent/sub/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        WriteFile("fp-parent/sub/bin/Debug/App.cs", "class Ignored { }");
        var fp1 = McpScanFingerprintCalculator.Calculate(projDir, null, null);

        WriteFile("fp-parent/sub/bin/Debug/NewIgnored.cs", "class Ignored2 { }");
        var fpAfterBinEdit = McpScanFingerprintCalculator.Calculate(projDir, null, null);
        Assert.Equal(fp1, fpAfterBinEdit);

        WriteFile("fp-parent/Directory.Build.props", "<Project />");
        var fpAfterAncestorProps = McpScanFingerprintCalculator.Calculate(projDir, null, null);
        Assert.NotEqual(fp1, fpAfterAncestorProps);

        const string sample = "line1\nline2\r\nline3\nend";
        for (var idx = 0; idx <= sample.Length; idx++)
        {
            var actual = SourceLocation.Create(Path.Combine(projDir, "File.cs"), projDir, sample, idx);
            var (expectedLine, expectedCol) = NaiveLineCol(sample, idx);
            Assert.NotNull(actual);
            Assert.Equal(expectedLine, actual!.Line);
            Assert.Equal(expectedCol, actual.Column);
        }
    }

    private static (int Line, int Col) NaiveLineCol(string code, int index)
    {
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < index; i++)
        {
            if (code[i] != '\n') continue;
            line++;
            lineStart = i + 1;
        }
        return (line, index - lineStart + 1);
    }

    private static string ExtractSvg(string htmlWrapper)
    {
        var start = htmlWrapper.IndexOf("<svg ", StringComparison.Ordinal);
        var end = htmlWrapper.LastIndexOf("</svg>", StringComparison.Ordinal);
        return htmlWrapper.Substring(start, end + "</svg>".Length - start);
    }
}
