using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// R6: a folder holding two copies of a codebase (evo-arch's book chapters) declares the same event type twice. Roslyn
/// binds the folder as one compilation, so the handler's <c>INotificationHandler&lt;ContractSigned&gt;</c> is ambiguous
/// and silently dropped (evo-arch: 33 warnings in Roslyn mode, 32 in text mode). The scan now says why.
/// </summary>
public sealed class RoslynDuplicateTypeTests
{
    private static HardeningFixture Chapter(HardeningFixture fx, string chapter) =>
        fx.Project($"{chapter}/Fitnet.Contracts")
          .File($"{chapter}/Fitnet.Contracts/ContractSigned.cs", "namespace Fitnet.Contracts; public sealed record ContractSigned : MediatR.INotification;")
          .Project($"{chapter}/Fitnet.Passes", extraItems: """<ProjectReference Include="../Fitnet.Contracts/Fitnet.Contracts.csproj" />""")
          .File($"{chapter}/Fitnet.Passes/ContractSignedHandler.cs", """
              using Fitnet.Contracts;
              namespace Fitnet.Passes;
              public sealed class ContractSignedHandler : INotificationHandler<ContractSigned>
              {
                  public Task Handle(ContractSigned notification, CancellationToken cancellationToken) => Task.CompletedTask;
              }
              public static class Extensions { }
              """);

    [Fact]
    public void SameTypeInTwoProjects_UsedByAShape_IsReported()
    {
        using var fx = new HardeningFixture("roslyn-duplicate-types");
        Chapter(Chapter(fx, "chapter-1"), "chapter-2");

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn);

        var diagnostic = Assert.Single(result.Diagnostics, d => d.Code == AnalysisResult.RoslynDuplicateTypesCode);
        Assert.Equal(AnalysisDiagnosticSeverity.Warning, diagnostic.Severity);
        // Only the event used in a base list counts; the duplicated handler and extension holder do not.
        Assert.StartsWith("1 type(s)", diagnostic.Message);
        Assert.Contains("`Fitnet.Contracts.ContractSigned` in `chapter-1/Fitnet.Contracts/Fitnet.Contracts.csproj` and `chapter-2/Fitnet.Contracts/Fitnet.Contracts.csproj`", diagnostic.Message);
        Assert.Equal("chapter-2/Fitnet.Contracts/ContractSigned.cs", diagnostic.Location?.File);
        // It explains a gap; it does not block strict checks or appear in text mode.
        Assert.True(result.CanRunStrictChecks);
        Assert.DoesNotContain(Analyzer.Analyze(fx.Root, AnalysisMode.Text).Diagnostics, d => d.Code == AnalysisResult.RoslynDuplicateTypesCode);
    }

    [Fact]
    public void ScanningOneChapter_HasNoDuplicates_AndFindsTheHandler()
    {
        using var fx = new HardeningFixture("roslyn-duplicate-scoped");
        Chapter(Chapter(fx, "chapter-1"), "chapter-2");

        var result = Analyzer.Analyze(Path.Combine(fx.Root, "chapter-2"), AnalysisMode.Roslyn);

        Assert.DoesNotContain(result.Diagnostics, d => d.Code == AnalysisResult.RoslynDuplicateTypesCode);
        Assert.Single(result.NotificationHandlers);
    }

    [Fact]
    public void PartialTypesAndProgram_AreNotDuplicates()
    {
        using var fx = new HardeningFixture("roslyn-duplicate-partial");
        fx.Project("Shop", sdk: "Microsoft.NET.Sdk.Web")
          .File("Shop/A.cs", "namespace Shop; public sealed record Placed : MediatR.INotification; public partial class Base { }")
          .File("Shop/B.cs", "namespace Shop; public partial class Base { } public sealed class H : INotificationHandler<Placed> { public Task Handle(Placed n, CancellationToken c) => Task.CompletedTask; }")
          .File("Shop/Program.cs", "public partial class Program { }")
          .Project("Admin", sdk: "Microsoft.NET.Sdk.Web")
          .File("Admin/Program.cs", "public partial class Program { }")
          .File("Admin/Tests.cs", "namespace Admin; public sealed class Factory : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> { }");

        Assert.DoesNotContain(Analyzer.Analyze(fx.Root, AnalysisMode.Roslyn).Diagnostics, d => d.Code == AnalysisResult.RoslynDuplicateTypesCode);
    }
}
