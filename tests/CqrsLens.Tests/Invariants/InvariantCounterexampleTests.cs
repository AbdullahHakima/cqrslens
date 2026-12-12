using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using CqrsLens.Tests.Properties;
using Xunit;

namespace CqrsLens.Tests.Invariants;

/// <summary>
/// Empirical witness tests proving 40 implicit-invariant counterexamples against the codebase.
/// Broken invariants slated for targeted fixes during Phase 3 Waves 1-6 are tracked here and
/// converted into fixed-behavior assertions in Phase 4.
/// </summary>
public sealed class InvariantCounterexampleTests
{
    private static string CreateEmptyWebCsproj(string name = "App")
        => PropertyGenerators.BuildCsproj(isWeb: true);

    // -------------------------------------------------------------------------
    // Category 1: SourceMask & SourceLocation Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE1_1_InterpolationFormatWithEscapedQuoteOrUrlColonMasksTrailingCode()
    {
        var code = PropertyGenerators.CoreContracts + "\nnamespace N\n{\n  public class Demo { public string Fmt(string u, System.DateTime d) {\n    var b = $@\"{u:http://host}\";\n    var c = $\"{d:\\\"yyyy\\\"}\";\n    return b + c;\n  }\n  public sealed record MaskedCmd : MediatR.IRequest<int>;\n}";

        var mask = SourceMask.Build(code);
        Assert.True(mask.ContainsCodeToken("MaskedCmd"),
            "Fixed CE-1.1: interpolation format specifiers preserve trailing code.");
    }

    [Fact]
    public void CE1_2_PreprocessorUppercaseTrueInvertsLiveBranchMasking()
    {
        var code = """
            #if TRUE
            class DeadIfLowercaseCSharp { }
            #else
            class LiveUnderCSharpRules { }
            #endif
            """;

        var mask = SourceMask.Build(code);
        Assert.True(mask.ContainsCodeToken("DeadIfLowercaseCSharp"));
        Assert.False(mask.ContainsCodeToken("LiveUnderCSharpRules"),
            "CE-1.2: OrdinalIgnoreCase '#if TRUE' treats undefined symbol TRUE as enabled.");
    }

    [Fact]
    public void CE1_3_StandaloneCarriageReturnBreaksSingleLineCommentsAndLineNumbers()
    {
        var code = "class A {}\r// comment\rclass B {}";
        var mask = SourceMask.Build(code);
        Assert.False(mask.ContainsCodeToken("B"),
            "CE-1.3: standalone '\\r' fails to terminate // comment.");

        var loc = SourceLocation.Create("/repo/A.cs", "/repo", "a\rb", 2);
        Assert.NotNull(loc);
        Assert.Equal(1, loc!.Line);
        Assert.Equal(3, loc.Column);
    }

    [Fact]
    public void CE1_4_ContainsCodeTokenAcceptsCommentOpeningStraddlingToken()
    {
        var mask = SourceMask.Build("a/*b*/");
        Assert.False(mask.ContainsCodeToken("a/*"),
            "Fixed CE-1.4: ContainsCodeToken verifies the entire token span is code.");
    }

    [Fact]
    public void CE1_5_SourceLocationRetainsWindowsBackslashesOnLinux()
    {
        if (Path.DirectorySeparatorChar != '/')
            return;

        var direct = new SourceLocation("a\\b.cs", 1, 1);
        var created = SourceLocation.Create("/repo/sub\\a.cs", "/repo", "x", 0);
        Assert.Equal("a\\b.cs", direct.File);
        Assert.NotNull(created);
        Assert.Contains("\\", created!.File);
    }

    // -------------------------------------------------------------------------
    // Category 2: Globbing, Path Guards & MCP Framing Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE2_1_GlobDoubleSlashAndTripleStarFailNormalizationInvariants()
    {
        Assert.False(new GlobPattern("src/**/*.cs").IsMatch(".//src/Foo.cs"),
            "CE-2.1a: leading './/' leaves '/' after stripping './'.");
        Assert.False(new GlobPattern("***/foo.cs").IsMatch("foo.cs"),
            "CE-2.1b: '***' consumes '**' + single '*' instead of '**/' directory glob.");
    }

    [Fact]
    public void CE2_2_GlobCaseInsensitivityDivergesFromLinuxPathComparer()
    {
        if (Path.DirectorySeparatorChar != '/')
            return;

        // GlobPattern intentionally stays case-insensitive for user glob ergonomic rules (ConfigurationTests),
        // while ProjectLocator now follows host PathComparer sensitivity.
        Assert.True(new GlobPattern("src/**/*.cs").IsMatch("SRC/Cmd.cs"));
        var projects = new[]
        {
            new ProjectInfo { Name = "App", FilePath = "/repo/app/App.csproj", DirectoryPath = "/repo/app" },
        };
        Assert.Null(ProjectLocator.FindOwningProject(projects, "/REPO/App/Cmd.cs"));
        Assert.NotNull(ProjectLocator.FindOwningProject(projects, "/repo/app/Cmd.cs"));
    }

    [Fact]
    public void CE2_3_McpPathGuardAcceptsDel0x7FAndRejectsWhitespaceDifferentlyFromNull()
    {
        using var scope = new TempSolutionScope("ce23");
        var delDir = Directory.CreateDirectory(Path.Combine(scope.Root, "sub", "\u007fdir")).FullName;
        var acceptedDel = McpPathGuard.TryValidateDirectory(
            "sub/\u007fdir",
            scope.Root,
            [scope.Root],
            allowExternalPaths: false,
            out _,
            out _);

        Assert.True(Directory.Exists(delDir));
        Assert.False(acceptedDel);

        var spacesOk = McpPathGuard.TryResolveTargetDirectory(
            "   ",
            scope.Root,
            [scope.Root],
            allowExternalPaths: false,
            out var resolved,
            out _);
        Assert.True(spacesOk);
        Assert.Equal(scope.Root, resolved);
    }

    [Fact]
    public void CE2_4_McpFramingBypassesHeaderLineLimitWhenHeaderContainsUrlSlashSlash()
    {
        var oversized = "X-Path:/" + "/" + new string('a', 20_000) + "\r\nContent-Length: 2\r\n\r\n{}";
        using var sr = new StringReader(oversized);
        var msg = McpMessageFraming.Read(sr);

        Assert.NotNull(msg.Error);
        Assert.Null(msg.Payload);
    }

    [Fact]
    public void CE2_5_McpFramingOver8KbHeaderDesyncsNextFrameAndSurrogateBytesOverread()
    {
        // Over-8KB first header stops DrainHeadersToBlankLine before body "PING"
        var bad = "X-Big: " + new string('a', 9000) + "\r\nContent-Length: 4\r\n\r\nPING" + "{\"jsonrpc\":\"2.0\"}\n";
        using var sr = new StringReader(bad);
        var first = McpMessageFraming.Read(sr);
        var next = McpMessageFraming.Read(sr);
        Assert.NotNull(first.Error);
        Assert.StartsWith("PING", next.Payload ?? "", StringComparison.Ordinal);

        // Surrogate counting: "ab😀" is 6 UTF-8 bytes; Content-Length: 5 consumes all 6 bytes (leaving next '{' untouched)
        // before throwing length-mismatch error.
        var frame5 = "Content-Length: 5\r\n\r\nab😀{\"next\":1}\n";
        using var sr5 = new StringReader(frame5);
        var m5 = McpMessageFraming.Read(sr5);
        Assert.NotNull(m5.Error);
        Assert.Equal('{', (char)sr5.Peek());
    }

    // -------------------------------------------------------------------------
    // Category 3: Text Symbol Resolution & Graph Check Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE3_1_GlobalAliasPrefixIsStrippedDuringTypeResolution()
    {
        var (parsedName, _) = CSharpSyntax.ParseTypeReference("global::App.IService");
        Assert.Equal("App.IService", parsedName);

        using var scope = new TempSolutionScope("ce31");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Types.cs", PropertyGenerators.CoreContracts + """

            namespace MyApp.App
            {
                public interface IBase<T> : MediatR.IRequest<int> { }
            }
            namespace App
            {
                public interface IBase<T> { }
            }
            namespace MyApp
            {
                // Under C# rules, global::App.IBase<int> is NOT a MediatR IRequest!
                // Yet Text strips global:: and resolves App.IBase -> MyApp.App.IBase -> false CqrsRequest!
                public sealed record FalseReq : global::App.IBase<int>;
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var roslyn = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
        Assert.Contains(text.Requests, r => r.Name == "FalseReq");
        Assert.DoesNotContain(roslyn.Requests, r => r.Name == "FalseReq");
    }

    [Fact]
    public void CE3_2_NullableAnnotationOnInjectedInterfaceBreaksTextEdgeResolution()
    {
        var (parsedName, _) = CSharpSyntax.ParseTypeReference("IOrderSvc?");
        Assert.Equal("IOrderSvc?", parsedName);

        using var scope = new TempSolutionScope("ce32");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Code.cs", PropertyGenerators.CoreContracts + """

            namespace Shop
            {
                public interface IOrderSvc { void Go(); }
                public class OrderSvc : IOrderSvc { public void Go() { } }
                public sealed record BuyCmd : MediatR.IRequest<int>;
                public sealed class BuyHandler : MediatR.IRequestHandler<BuyCmd, int>
                {
                    private readonly IOrderSvc? _svc;
                    public BuyHandler(IOrderSvc? svc) => _svc = svc;
                    public Task<int> Handle(BuyCmd r, CancellationToken ct) { _svc?.Go(); return Task.FromResult(1); }
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        Assert.Contains(text.Handlers.Single().Dependencies, d => d.EndsWith('?'));
        Assert.Empty(text.ServiceCallEdges);
    }

    [Fact]
    public void CE3_3_InternalTypeNameCollisionsHijackExternalInterfacesInTextMode()
    {
        using var scope = new TempSolutionScope("ce33");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Code.cs", PropertyGenerators.CoreContracts + """

            namespace MyApp
            {
                public interface ILogger { void Log(); }
                public class LocalLogger : ILogger { public void Log() { } }
                public sealed record OpCmd : MediatR.IRequest<int>;
                public sealed class OpHandler : MediatR.IRequestHandler<OpCmd, int>
                {
                    private readonly Microsoft.Extensions.Logging.ILogger _logger;
                    public OpHandler(Microsoft.Extensions.Logging.ILogger logger) => _logger = logger;
                    public Task<int> Handle(OpCmd r, CancellationToken ct) { _logger.Log(); return Task.FromResult(1); }
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        Assert.Contains(text.ServiceCallEdges, e => e.To == "MyApp.LocalLogger" && e.Via == "MyApp.ILogger" || e.To == "MyApp.LocalLogger");
    }

    [Fact]
    public void CE3_4_GenericBindingSubstitutionRewritesMatchingNamespaceSegments()
    {
        using var scope = new TempSolutionScope("ce34");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Code.cs", PropertyGenerators.CoreContracts + """

            namespace MyApp.Result { public class Wrapper<T> { } }
            namespace Shop
            {
                public class OrderDto { }
                public interface IBase<Result> : MediatR.IRequest<MyApp.Result.Wrapper<Result>> { }
                public sealed class GetOrder : IBase<OrderDto> { }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var req = Assert.Single(text.Requests, r => r.Name == "GetOrder");
        Assert.Contains("MyApp.OrderDto.Wrapper", req.ResponseType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void CE3_5_PartialClassSplitAcrossFilesDropsTextDiDbContextEdges()
    {
        using var scope = new TempSolutionScope("ce35");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Contracts.cs", PropertyGenerators.CoreContracts);
        scope.Write("Part1.cs", """
            namespace Shop
            {
                public class AppDb : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<Order> Orders { get; set; } = null!;
                }
                public class Order { public int Id { get; set; } }
                public interface IRepo { void Save(); }
                public sealed record SaveCmd : MediatR.IRequest<int>;
                public partial class SaveHandler : MediatR.IRequestHandler<SaveCmd, int>
                {
                    public Task<int> Handle(SaveCmd r, CancellationToken ct) { _repo.Save(); return Task.FromResult(1); }
                }
            }
            """);
        scope.Write("Part2.cs", """
            namespace Shop
            {
                public partial class SaveHandler
                {
                    private readonly IRepo _repo;
                    public SaveHandler(IRepo repo) => _repo = repo;
                }
                public class Repo(AppDb db) : IRepo { public void Save() { var _ = db.Orders; } }
            }
            """);

        using var mergedScope = new TempSolutionScope("ce35_merged");
        mergedScope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        mergedScope.Write("Contracts.cs", PropertyGenerators.CoreContracts);
        mergedScope.Write("AllInOne.cs", """
            namespace Shop
            {
                public class AppDb : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<Order> Orders { get; set; } = null!;
                }
                public class Order { public int Id { get; set; } }
                public interface IRepo { void Save(); }
                public class Repo(AppDb db) : IRepo { public void Save() { var _ = db.Orders; } }
                public sealed record SaveCmd : MediatR.IRequest<int>;
                public class SaveHandler(IRepo repo) : MediatR.IRequestHandler<SaveCmd, int>
                {
                    public Task<int> Handle(SaveCmd r, CancellationToken ct) { repo.Save(); return Task.FromResult(1); }
                }
            }
            """);

        var split = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var merged = Analyzer.Analyze(mergedScope.Root, AnalysisMode.Text);
        Assert.Contains(merged.ServiceCallEdges, e => e.From == "Shop.SaveHandler" && e.To == "Shop.Repo");
        Assert.DoesNotContain(split.ServiceCallEdges, e => e.From == "Shop.SaveHandler" && e.To == "Shop.Repo");
    }

    [Fact]
    public void CE3_6_ClosedGenericDiRegistrationsWithoutCanonicalTypeCreateFalseAmbiguity()
    {
        using var scope = new TempSolutionScope("ce36");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Di.cs", """
            namespace Microsoft.Extensions.DependencyInjection
            {
                public interface IServiceCollection { }
                public static class Ext { public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) => s; }
            }
            namespace Shop
            {
                using Microsoft.Extensions.DependencyInjection;
                public class Order { }
                public interface IRepo<T> { }
                public class SqlOrderRepo : IRepo<Order> { }
                public class CachedOrderRepo : IRepo<Order> { }
                public static class Reg
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.AddScoped<IRepo<Order>, SqlOrderRepo>();
                        services.AddScoped<Shop.IRepo<Shop.Order>, CachedOrderRepo>();
                    }
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        // Uncanonicalized vs qualified closed generic names produce separate ServiceResolution entries
        var repoEntries = text.ServiceResolutions.Where(r => r.InterfaceName.EndsWith("IRepo", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(repoEntries);
        Assert.Contains(repoEntries, r => r.Interface.Contains("<Order>", StringComparison.Ordinal) || r.Interface.Contains("<Shop.Order>", StringComparison.Ordinal));
    }

    [Fact]
    public void CE3_7_SimpleNameInterfaceFallbackInServiceIndexDiscardsAmbiguityOnMixedSimpleNames()
    {
        using var scope = new TempSolutionScope("ce37");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Code.cs", PropertyGenerators.CoreContracts + """

            namespace A { public interface IRepo { void Go(); } public class RepoA : IRepo { public void Go() { } } }
            namespace B { public interface IRepo { void Go(); } public class RepoB : IRepo { public void Go() { } } }
            namespace Consumer
            {
                public sealed record WorkCmd : MediatR.IRequest<int>;
                public sealed class WorkHandler(A.IRepo r) : MediatR.IRequestHandler<WorkCmd, int>
                {
                    public Task<int> Handle(WorkCmd req, CancellationToken ct) { r.Go(); return Task.FromResult(1); }
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        Assert.Contains(text.ServiceResolutions, s => s.Interface == "A.IRepo");
    }

    [Fact]
    public void CE3_8_DiFactoryLambdaAndKeyedRegistrationPolluteServiceResolution()
    {
        using var scope = new TempSolutionScope("ce38");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Di.cs", """
            namespace Microsoft.Extensions.DependencyInjection
            {
                public interface IServiceCollection { }
                public static class Ext
                {
                    public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) => s;
                    public static IServiceCollection AddScoped<TService>(this IServiceCollection s, System.Func<object, TService> factory) => s;
                    public static IServiceCollection AddKeyedScoped<TService, TImpl>(this IServiceCollection s, object key) => s;
                }
            }
            namespace Shop
            {
                using Microsoft.Extensions.DependencyInjection;
                public interface ISvc { }
                public class NormalSvc : ISvc { }
                public class SpecialSvc : ISvc { }
                public static class Reg
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.AddScoped<ISvc>(sp => Create(new System.Uri("https://x"), sp));
                        services.AddKeyedScoped<ISvc, SpecialSvc>("k");
                    }
                    private static ISvc Create(System.Uri u, object sp) => new NormalSvc();
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var entry = text.ServiceResolutions.First(s => s.Interface.Contains("ISvc", StringComparison.Ordinal));
        Assert.Contains(entry.Candidates, c => c.Type.Contains("SpecialSvc", StringComparison.Ordinal));
    }

    [Fact]
    public void CE3_9_JohnsonBlockedSetNowRecoversShortCycleAfterDepthLimitFix()
    {
        // Build 52-node chain A00 -> B01 -> ... -> B48 -> Z1_U -> Z2_W -> A00 plus short 3-cycle A00 -> Z1_U -> Z2_W -> A00.
        // Fixed ProjectLayerChecks unblocks depth-limited paths (CE-3.9), so the 3-cycle A00 -> Z1_U -> Z2_W -> A00 is detected!
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Projects.Add(PropertyGenerators.MakeProject("A00", "Core", "B01", "Z1_U"));
        for (var i = 1; i <= 48; i++)
        {
            var cur = $"B{i:D2}";
            var next = i == 48 ? "Z1_U" : $"B{i + 1:D2}";
            r.Projects.Add(PropertyGenerators.MakeProject(cur, "Core", next));
        }
        r.Projects.Add(PropertyGenerators.MakeProject("Z1_U", "Core", "Z2_W"));
        r.Projects.Add(PropertyGenerators.MakeProject("Z2_W", "Core", "A00"));

        var findings = ArchitectureChecker.RunChecks(r)
            .Where(f => f.Code == ArchitectureChecker.CircularProjectDependencyCode)
            .ToList();

        Assert.Contains(findings, f => f.Target?.Contains("A00 -> Z1_U -> Z2_W -> A00", StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public void CE3_10_AmbiguousOpenGenericSuppressesUnambiguousClosedServiceCycle()
    {
        using var scope = new TempSolutionScope("ce310");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Code.cs", """
            namespace Microsoft.Extensions.DependencyInjection
            {
                public interface IServiceCollection { }
                public static class Ext { public static IServiceCollection AddScoped(this IServiceCollection s, System.Type a, System.Type b) => s; }
            }
            namespace App
            {
                public class Order { }
                public interface IRepo<T> { void Self(); }
                public class Repo1<T> : IRepo<T> { public void Self() { } }
                public class Repo2<T> : IRepo<T> { public void Self() { } }
                public class ExactOrderRepo(IRepo<Order> inner) : IRepo<Order>
                {
                    public void Self() => inner.Self();
                }
            }
            """);

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var cyc = text.Checks
            .Where(f => f.Code == ArchitectureChecker.CircularServiceDependencyCode)
            .ToList();
        Assert.Empty(cyc);
    }

    [Fact]
    public void CE3_11_PackageOnlyTestProjectNamedDomainVerifyFailsLayerViolation()
    {
        using var scope = new TempSolutionScope("ce311");
        scope.Write("Shop.Domain/Shop.Domain.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Shop.Domain.Verify/Shop.Domain.Verify.csproj",
            PropertyGenerators.BuildCsproj(projectRefs: ["../Shop.Api/Shop.Api.csproj"], packageRefs: ["xunit"]));
        scope.Write("Shop.Api/Shop.Api.csproj", PropertyGenerators.BuildCsproj(isWeb: true));

        var res = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var verifyProj = res.Projects.Single(p => p.Name == "Shop.Domain.Verify");
        Assert.Equal("Domain", verifyProj.Layer);
        var checks = ArchitectureChecker.RunChecks(res);
        Assert.Contains(checks, c => c.Code == ArchitectureChecker.LayerViolationCode && (c.Target?.Contains("Shop.Domain.Verify", StringComparison.Ordinal) ?? false));
    }

    [Fact]
    public void CE3_12_XunitProjectWithoutTestsLayerTriggersFlowReachabilityMismatch()
    {
        using var scope = new TempSolutionScope("ce312");
        scope.Write("Shop.App/Shop.App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Shop.App/Cmd.cs", PropertyGenerators.CoreContracts + """

            namespace Shop.App
            {
                public sealed record HiddenCmd : MediatR.IRequest<int>;
                public sealed class HiddenHandler : MediatR.IRequestHandler<HiddenCmd, int>
                {
                    public Task<int> Handle(HiddenCmd r, CancellationToken ct) => Task.FromResult(1);
                }
            }
            """);
        scope.Write("OrderSpecs/OrderSpecs.csproj",
            PropertyGenerators.BuildCsproj(projectRefs: ["../Shop.App/Shop.App.csproj"], packageRefs: ["xunit"]));
        scope.Write("OrderSpecs/Verify.cs", """
            namespace OrderSpecs
            {
                public class Run { public void Test(MediatR.ISender s) => s.Send(new Shop.App.HiddenCmd()); }
            }
            """);

        var res = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var checks = ArchitectureChecker.RunChecks(res);
        // FlowAnalyzer skips non-Tests-layer exclusion for OrderSpecs (Layer=Other), marking test Send IsTestProject=false,
        // which tricks FlowReachabilityChecks into treating test Sends as production reachability and suppressing UnreachableRequest!
        Assert.Contains(res.DispatchCallSites, d => d.TargetFullName.Contains("HiddenCmd", StringComparison.Ordinal) && !d.IsTestProject);
        Assert.DoesNotContain(checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode);
    }

    // -------------------------------------------------------------------------
    // Category 4: Text vs Roslyn Parity Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE4_1_StrictFailureFixtureDivergesBetweenTextAndRoslyn()
    {
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tests/fixtures/StrictFailure"));
        if (!Directory.Exists(fixture))
            return;

        var text = Analyzer.Analyze(fixture, AnalysisMode.Text);
        var roslyn = Analyzer.Analyze(fixture, AnalysisMode.Roslyn);

        Assert.NotEmpty(text.Requests);
        Assert.Empty(roslyn.Requests);
        Assert.NotEmpty(roslyn.Diagnostics);
    }

    [Fact]
    public void CE4_2_RoslynSharedCompilationLeaksTypesAcrossUnreferencedProjects()
    {
        using var scope = new TempSolutionScope("ce42");
        scope.Write("ProjA/ProjA.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("ProjA/A.cs", PropertyGenerators.CoreContracts + "\nnamespace SharedNs { public class SecretDep { } }");
        // ProjB has NO ProjectReference to ProjA!
        scope.Write("ProjB/ProjB.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("ProjB/B.cs", "namespace ClientNs { public sealed record C : MediatR.IRequest<SharedNs.SecretDep>; }");

        var roslyn = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
        var c = Assert.Single(roslyn.Requests, r => r.Name == "C");
        Assert.Contains("SecretDep", c.ResponseType ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void CE4_3_ClrPrimitiveResponseTypeDivergesBetweenTextAndRoslyn()
    {
        using var scope = new TempSolutionScope("ce43");
        scope.Write("App.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("C.cs", PropertyGenerators.CoreContracts + "\nnamespace N { public sealed record Q : MediatR.IRequest<Int32>; }");

        var text = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
        var roslyn = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
        Assert.Equal("Int32", Assert.Single(text.Requests).ResponseType);
        Assert.Equal("int", Assert.Single(roslyn.Requests).ResponseType);
    }

    // -------------------------------------------------------------------------
    // Category 5: Diff & Baseline Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE5_1_DuplicateProjectNamesPreserveReferenceIdentityUnderPermutation()
    {
        using var scope = new TempSolutionScope("ce51");
        scope.Write("X/X.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Y/Y.csproj", PropertyGenerators.BuildCsproj());
        scope.Write("Billing/Dup.csproj", PropertyGenerators.BuildCsproj(projectRefs: ["../X/X.csproj"]));
        scope.Write("Orders/Dup.csproj", PropertyGenerators.BuildCsproj(projectRefs: ["../Y/Y.csproj"]));

        var scan = Analyzer.Analyze(scope.Root);
        var baseline = JsonReportGenerator.CreateDocument(scan);
        var current = JsonReportGenerator.CreateDocument(scan);
        current.Projects.Reverse(); // Reorder the actual snapshot, after the writer's deterministic sort.
        Assert.False(ArchitectureDiffer.Compare(baseline, current).HasChanges);

        var orders = Assert.Single(current.Projects, project => project.Path == "Orders/Dup.csproj");
        Assert.Equal("Y", Assert.Single(orders.References));
        orders.References[0] = "X";
        var changed = Assert.Single(ArchitectureDiffer.Compare(baseline, current).Projects.Modified);
        Assert.Equal("Orders/Dup.csproj", changed.Path);
        Assert.Equal("Y", Assert.Single(changed.RemovedReferences));
        Assert.Equal("X", Assert.Single(changed.AddedReferences));
    }

    [Fact]
    public void CE5_2_EndpointOnlyChangeIsAnArchitectureChange()
    {
        var a = PropertyGenerators.MinimalAnalysisResult();
        a.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api"));
        var b = PropertyGenerators.MinimalAnalysisResult();
        b.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api"));
        b.Endpoints.Add(new EndpointInfo { Name = "Orders.Get", HttpMethod = "GET", Route = "/orders", TargetRequestName = "Orders", ProjectName = "Shop.Api" });

        var diff = ArchitectureDiffer.Compare(a, b);
        Assert.True(diff.Endpoints.HasChanges);
        Assert.True(diff.HasChanges);
    }

    [Fact]
    public void CE5_3_DiffSummaryCountsKnownChecksDifferentlyFromResolvedFindingsWhenBaselineUnapplied()
    {
        var baseDoc = new JsonReportDocument
        {
            SchemaVersion = 1,
            BaselineApplied = false,
            Checks =
            [
                new JsonCheckFinding { Severity = "error", Code = "MissingHandler", Message = "m", Target = "T", Known = true },
            ],
        };
        var headDoc = new JsonReportDocument { SchemaVersion = 1, BaselineApplied = true };

        var diff = ArchitectureDiffer.Compare(baseDoc, headDoc);
        Assert.Equal(1, diff.Summary.Errors.Base);
        Assert.Empty(diff.Checks.ResolvedFindings);
    }

    [Fact]
    public void CE5_4_BaselineMatcherSuppressesWarningToErrorSeverityEscalation()
    {
        var warn = new CheckFinding(CheckSeverity.Warning, ArchitectureChecker.CommandWithoutValidatorCode, "m", "T", new SourceLocation("a.cs", 1, 1), "P");
        var err = warn with { Severity = CheckSeverity.Error };

        using var scope = new TempSolutionScope("ce54");
        var file = Path.Combine(scope.Root, "b.json");
        BaselineStore.Write([warn], file);
        var entries = BaselineStore.Read(file);
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Checks.Add(err);
        BaselineMatcher.Apply(r, entries, file);
        Assert.True(Assert.Single(r.Checks).IsKnown,
            "CE-5.4: BaselineKeys ignores CheckSeverity so Warning->Error escalations remain suppressed.");
    }

    [Fact]
    public void CE5_5_BaselineStoreWritesEmptyCodeEntryThenReadRejectsOwnOutput()
    {
        var emptyCode = new CheckFinding(CheckSeverity.Warning, "", "custom msg", "T", new SourceLocation("a.cs", 1, 1), "P");
        using var scope = new TempSolutionScope("ce55");
        var file = Path.Combine(scope.Root, "self_corrupt.json");
        BaselineStore.Write([emptyCode], file);
        Assert.Throws<BaselineException>(() => BaselineStore.Read(file));
    }

    // -------------------------------------------------------------------------
    // Category 6: Agent Claim Verifier, TDD Gate & Impact Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE6_1_AgentClaimVerifierReturnsNotSupportedForNegatedAbsentDbContext()
    {
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
        r.Requests.Add(new CqrsRequest { Name = "CreateCmd", Namespace = "Shop.App", ProjectName = "Shop.App", Handlers = { "Shop.App.CreateHandler" } });
        r.Handlers.Add(new HandlerInfo { Name = "CreateHandler", Namespace = "Shop.App", RequestName = "Shop.App.CreateCmd", ProjectName = "Shop.App" });

        var pos = AgentClaimVerifier.Verify(r, "CreateHandler", "uses DbContext", "GhostDbContext");
        var neg = AgentClaimVerifier.Verify(r, "CreateHandler", "does not use DbContext", "GhostDbContext");
        Assert.Equal(ClaimVerdict.NotSupported, pos.Verdict);
        Assert.Equal(ClaimVerdict.NotSupported, neg.Verdict);
    }

    [Fact]
    public void CE6_2_UnresolvedDispatchProducesAsymmetricVerdictForPositiveVsNegativePublishClaim()
    {
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
        r.Requests.Add(new CqrsRequest { Name = "CreateCmd", Namespace = "Shop.App", ProjectName = "Shop.App", Handlers = { "Shop.App.CreateHandler" } });
        r.Handlers.Add(new HandlerInfo { Name = "CreateHandler", Namespace = "Shop.App", RequestName = "Shop.App.CreateCmd", ProjectName = "Shop.App" });
        r.Notifications.Add(new CqrsNotification { Name = "OrderPlaced", Namespace = "Shop.App", ProjectName = "Shop.App" });
        r.UnresolvedDispatches.Add(new UnresolvedDispatch
        {
            Method = "Publish",
            ReceiverName = "_mediator",
            ProjectName = "Shop.App",
        });

        var pos = AgentClaimVerifier.Verify(r, "CreateHandler", "publishes", "OrderPlaced");
        var neg = AgentClaimVerifier.Verify(r, "CreateHandler", "does not publish", "OrderPlaced");
        Assert.Equal(ClaimVerdict.NotSupported, pos.Verdict);
        Assert.Equal(ClaimVerdict.NotDeterminable, neg.Verdict);
    }

    [Fact]
    public void CE6_3_FilteredScanReturnsNotSupportedInsteadOfNotDeterminableForAbsentSubject()
    {
        var r = new AnalysisResult
        {
            RootPath = "/tmp/prop",
            ScannerName = "text",
            FlowAnalyzed = true,
            HasSourceFilters = true,
        };
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));

        var claim = AgentClaimVerifier.Verify(r, "FilteredOutHandler", "uses DbContext", "AppDb");
        Assert.Equal(ClaimVerdict.NotSupported, claim.Verdict);
    }

    [Fact]
    public void CE6_4_DuplicateRequestFullNameThrowsNullReferenceExceptionInClaimVerifier()
    {
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Projects.Add(PropertyGenerators.MakeProject("P1", "Application"));
        r.Projects.Add(PropertyGenerators.MakeProject("P2", "Application"));
        r.Requests.Add(new CqrsRequest { Name = "DupCmd", Namespace = "Shop", ProjectName = "P1" });
        r.Requests.Add(new CqrsRequest { Name = "DupCmd", Namespace = "Shop", ProjectName = "P2" });

        var check = AgentClaimVerifier.Verify(r, "Shop.DupCmd", "has handler", "Anything");
        Assert.Equal(ClaimVerdict.NotDeterminable, check.Verdict);
        Assert.Equal("could not resolve", check.Reason);
    }

    [Fact]
    public void CE6_5_TddEvaluatorReturnsVerifiedWithNonMatchingSkippedInconclusiveTests()
    {
        using var scope = new TempSolutionScope("ce65");
        scope.Write("Shop.Tests/Shop.Tests.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["xunit"]));
        scope.Write("Shop.Tests/PayTests.cs", """
            namespace Shop.Tests;
            public class PayTests
            {
                [Xunit.Fact]
                public void PayCmd_Ok() { var _ = nameof(PayCmd); }
            }
            """);
        var testDir = Path.Combine(scope.Root, "Shop.Tests");

        var r = PropertyGenerators.MinimalAnalysisResult(scope.Root);
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
        r.Projects.Add(new ProjectInfo
        {
            Name = "Shop.Tests",
            FilePath = Path.Combine(testDir, "Shop.Tests.csproj"),
            DirectoryPath = testDir,
            Layer = "Tests",
            ReferenceNames = { "Shop.App" },
            PackageReferences = { "xunit" },
        });
        r.Requests.Add(new CqrsRequest { Name = "PayCmd", Namespace = "Shop.App", Kind = "Command", ResponseType = "int", ProjectName = "Shop.App", Handlers = { "Shop.App.PayHandler" } });
        r.Handlers.Add(new HandlerInfo { Name = "PayHandler", Namespace = "Shop.App", RequestName = "Shop.App.PayCmd", ProjectName = "Shop.App" });
        var design = new SliceDesign(1, "Shop.App", "Shop.App.PayCmd", "Command", "int", "Shop.App.PayHandler", null, null,
            [new SliceDesignScenario("Ok", "g", "w", "t")]);

        var trx = new TrxTestSummary("run.trx", 2, 1, 0, 1,
        [
            new TrxUnitTestResult("Shop.Tests.PayTests.PayCmd_Ok", "passed", "00:00:00.01", null),
            new TrxUnitTestResult("Shop.Tests.UnrelatedTests.NotExecutedTest", "skipped", null, null),
        ]);

        var eval = TddCycleEvaluator.Evaluate(r, design, trx);
        Assert.Equal("verified", eval.Phase);
    }

    [Fact]
    public void CE6_6_TrxParserDropsFailedResultSummaryOnZeroUnitFailures()
    {
        const string trxXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <TestRun id="00000000-0000-0000-0000-000000000000" name="run" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <Results>
                <UnitTestResult executionId="1" testId="1" testName="PayTests.PayCmd_Ok" outcome="Passed" />
              </Results>
              <ResultSummary outcome="Failed">
                <RunInfos><RunInfo text="Test host crashed" outcome="Error" /></RunInfos>
              </ResultSummary>
            </TestRun>
            """;
        using var scope = new TempSolutionScope("ce66");
        var path = scope.Write("crash.trx", trxXml);
        var summary = TrxTestResultsParser.ParseFile(path);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(1, summary.Passed);
    }

    [Fact]
    public void CE6_7_TddEvaluatorRejectsGenericSuffixCollision()
    {
        using var scope = new TempSolutionScope("ce67");
        scope.Write("Shop.Tests/Shop.Tests.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["xunit"]));
        scope.Write("Shop.Tests/CreateOrderTests.cs", """
            namespace Shop.Tests;
            public class CreateOrderTests
            {
                [Xunit.Fact]
                public void CreateOrder_Command_Ok() { var _ = nameof(Shop.App.CreateOrder.Command); }
            }
            """);
        var testDir = Path.Combine(scope.Root, "Shop.Tests");

        var r = PropertyGenerators.MinimalAnalysisResult(scope.Root);
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
        r.Projects.Add(new ProjectInfo
        {
            Name = "Shop.Tests",
            FilePath = Path.Combine(testDir, "Shop.Tests.csproj"),
            DirectoryPath = testDir,
            Layer = "Tests",
            ReferenceNames = { "Shop.App" },
            PackageReferences = { "xunit" },
        });
        r.Requests.Add(new CqrsRequest { Name = "Command", Namespace = "Shop.App.CreateOrder", Kind = "Command", ResponseType = "int", ProjectName = "Shop.App", Handlers = { "Shop.App.CreateOrder.Handler" } });
        r.Handlers.Add(new HandlerInfo { Name = "Handler", Namespace = "Shop.App.CreateOrder", RequestName = "Shop.App.CreateOrder.Command", ProjectName = "Shop.App" });
        var design = new SliceDesign(1, "Shop.App", "Shop.App.CreateOrder.Command", "Command", "int", "Shop.App.CreateOrder.Handler", null, null,
            [new SliceDesignScenario("Ok", "g", "w", "t")]);
        var trx = new TrxTestSummary("run.trx", 1, 1, 0, 0,
        [
            new TrxUnitTestResult("Shop.Tests.CommandTests.DoesSomethingElse", "passed", "00:00:00.01", null),
        ]);

        var eval = TddCycleEvaluator.Evaluate(r, design, trx);
        Assert.Equal("green_incomplete", eval.Phase);
        Assert.Empty(eval.MatchingPassedTests);
    }

    [Fact]
    public void CE6_8_SliceDesignEvaluatorReportsMissingForAbsentProjectOnIncompleteScan()
    {
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.RecordDiagnostic(new AnalysisDiagnostic("ERR1", AnalysisDiagnosticSeverity.Error, "broken", new SourceLocation("a.cs", 1, 1)));
        var design = new SliceDesign(1, "MissingProj", "MissingCmd", "Command", "int", null, null, null,
            [new SliceDesignScenario("Ok", "g", "w", "t")]);
        var eval = SliceDesignEvaluator.Evaluate(r, design);
        Assert.Equal("missing", eval.Status);
    }

    [Fact]
    public void CE6_9_ChangeImpactAnalyzerEmitsProjectAsUpstreamPrefixForIndirectCallers()
    {
        var r = PropertyGenerators.MinimalAnalysisResult();
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.Gateway", "Api", "Shop.Api"));
        r.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Application"));
        r.Endpoints.Add(new EndpointInfo
        {
            Name = "Gw.Ctrl.Post",
            HttpMethod = "POST",
            Route = "/x",
            TargetRequestName = "Cmd",
            TargetRequestNamespace = "Shop.Api",
            TargetRequestFullName = "Shop.Api.Cmd",
            ProjectName = "Shop.Gateway",
        });
        r.Requests.Add(new CqrsRequest { Name = "Cmd", Namespace = "Shop.Api", ProjectName = "Shop.Api", Handlers = { "Shop.Api.H" } });
        r.Handlers.Add(new HandlerInfo { Name = "H", Namespace = "Shop.Api", RequestName = "Shop.Api.Cmd", ProjectName = "Shop.Api" });

        var report = ChangeImpactAnalyzer.Analyze(r, "Shop.Api", targetKind: "project");
        Assert.Contains(report.ImpactedItems, item =>
            item.Direction == "upstream" &&
            item.Path.Count >= 3 &&
            item.Path.Contains("project:Shop.Api"));
    }

    // -------------------------------------------------------------------------
    // Category 7: Mermaid & SVG Counterexamples
    // -------------------------------------------------------------------------

    [Fact]
    public void CE7_1_MermaidIdMapsDistinctNamesToIdenticalIds()
    {
        var id1 = DiagramBuilder.MermaidId("Shop.Order-V1");
        var id2 = DiagramBuilder.MermaidId("Shop_Order.V1");
        Assert.Equal(id1, id2);
    }

    [Fact]
    public void CE7_2_SequenceRendererCorruptsPreexistingHtmlEntitiesAndDoubleDecodesHashEntities()
    {
        const string mermaid = """
            sequenceDiagram
                participant A as A &lt; B
                A->>A: Send #35;quot;hi#35;quot;
            """;
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);

        var participantText = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-seq-text").Value;
        var msgText = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-seq-msg-text").Value;
        Assert.Equal("A < B", participantText);
        Assert.Equal("Send \"hi\"", msgText);
    }

    [Fact]
    public void CE7_3_SvgRendererEmitsInvalidXmlControlCharacterAndFailsXmlParse()
    {
        const string mermaid = "flowchart LR\n  a[\"Bad\x07Label\"]";
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);
        Assert.Equal("svg", doc.Root!.Name.LocalName);
    }

    [Fact]
    public void CE7_4_FlowchartParserSplitsInsideQuotedLabelWithArrowAndDropsOuterSubgraphOnNestedEnd()
    {
        const string mermaid = """
            flowchart LR
              a["a --> b"]
              subgraph outer["Outer"]
                subgraph inner["Inner"]
                  x["InInner"]
                end
                y["StillInOuter"]
              end
            """;
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);
        Assert.Contains(doc.Descendants(), e => e.Attribute("class")?.Value == "edge");
        // Nested subgraph drops outer subgraph when inner 'end' resets CurrentSubgraph and outer had 0 nodes!
        Assert.Equal(1, doc.Descendants().Count(e => e.Attribute("class")?.Value == "subgraph"));
    }

    [Fact]
    public void CE7_5_FlowchartSelfLoopInsideSubgraphClearsTitleDivider()
    {
        const string mermaid = """
            flowchart LR
              subgraph sg["Group Title"]
                a["SelfNode"]
              end
              a -->|"SelfLabel"| a
            """;
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);
        var vb = doc.Root!.Attribute("viewBox")!.Value.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        var divider = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-sg-divider");
        var dividerY = double.Parse(divider.Attribute("y1")!.Value, CultureInfo.InvariantCulture);
        var edgePath = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-edge-path").Attribute("d")!.Value;
        var coords = System.Text.RegularExpressions.Regex.Matches(edgePath, @"-?\d+(?:\.\d+)?")
            .Select(m => double.Parse(m.Value, CultureInfo.InvariantCulture))
            .ToArray();
        // Every odd index is a Y coordinate in "M x y C c1x c1y, c2x c2y, p2x p2y"
        var minCurveY = coords.Where((_, idx) => idx % 2 == 1).Min();
        Assert.True(minCurveY >= dividerY, $"CE-7.5 fixed: expected self-loop curve minY ({minCurveY}) >= subgraph divider ({dividerY}).");
        var pill = doc.Descendants().FirstOrDefault(e => e.Attribute("class")?.Value == "svg-edge-pill");
        Assert.NotNull(pill);
        var px = double.Parse(pill!.Attribute("x")!.Value, CultureInfo.InvariantCulture);
        var py = double.Parse(pill.Attribute("y")!.Value, CultureInfo.InvariantCulture);
        var pw = double.Parse(pill.Attribute("width")!.Value, CultureInfo.InvariantCulture);
        var ph = double.Parse(pill.Attribute("height")!.Value, CultureInfo.InvariantCulture);
        Assert.True(py >= dividerY, $"Expected self-loop pill y ({py}) >= subgraph divider ({dividerY}).");
        Assert.True(px >= 0 && px + pw <= vb[2] + 0.5 && py >= 0 && py + ph <= vb[3] + 0.5);
    }

    [Fact]
    public void CE7_6_ErTwoSelfLoopsDoNotOverlapAndHaveDistinctCoordinates()
    {
        const string mermaid = """
            erDiagram
              Node {
                int Id PK
              }
              Node ||--o{ Node : parent1
              Node ||--o{ Node : parent2
            """;
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);
        var vb = doc.Root!.Attribute("viewBox")!.Value.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        var pills = doc.Descendants()
            .Where(e => e.Attribute("class")?.Value == "svg-er-pill")
            .Select(e => (
                X: double.Parse(e.Attribute("x")!.Value, CultureInfo.InvariantCulture),
                Y: double.Parse(e.Attribute("y")!.Value, CultureInfo.InvariantCulture),
                W: double.Parse(e.Attribute("width")!.Value, CultureInfo.InvariantCulture),
                H: double.Parse(e.Attribute("height")!.Value, CultureInfo.InvariantCulture)))
            .ToList();
        Assert.Equal(2, pills.Count);
        Assert.NotEqual((pills[0].X, pills[0].Y), (pills[1].X, pills[1].Y));
        var overlaps = pills[0].X < pills[1].X + pills[1].W && pills[0].X + pills[0].W > pills[1].X &&
                       pills[0].Y < pills[1].Y + pills[1].H && pills[0].Y + pills[0].H > pills[1].Y;
        Assert.False(overlaps, $"CE-7.6 fixed: expected non-overlapping ER self-loop pills, got {pills[0]} and {pills[1]}.");
        foreach (var p in pills)
            Assert.True(p.X >= 0 && p.X + p.W <= vb[2] + 0.5 && p.Y >= 0 && p.Y + p.H <= vb[3] + 0.5);
    }

    [Fact]
    public void CE7_7_SequenceLongSelfMessageClearsAdjacentLifelineAndLeftNotePreservesWidth()
    {
        const string mermaid = """
            sequenceDiagram
                participant A as Alpha
                participant B as Beta
                A->>A: ValidateRequestAndCheckAllPermissions
                Note over A: VeryWideLeftNoteThatExceedsLeftCanvasMarginHere
            """;
        var html = MermaidSvgRenderer.Render(mermaid);
        var start = html.IndexOf("<svg ", StringComparison.Ordinal);
        var end = html.IndexOf("</svg>", StringComparison.Ordinal) + "</svg>".Length;
        var doc = XDocument.Parse(html[start..end]);
        var vb = doc.Root!.Attribute("viewBox")!.Value.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();

        var lifelines = doc.Descendants().Where(e => e.Attribute("class")?.Value == "svg-seq-lifeline").ToList();
        var xB = double.Parse(lifelines[1].Attribute("x1")!.Value, CultureInfo.InvariantCulture);
        var selfPill = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-seq-msg-bg");
        var pillRight = double.Parse(selfPill.Attribute("x")!.Value, CultureInfo.InvariantCulture) +
                        double.Parse(selfPill.Attribute("width")!.Value, CultureInfo.InvariantCulture);
        Assert.True(pillRight < xB, $"CE-7.7 fixed: self pill right ({pillRight}) must clear adjacent lifeline xB ({xB}).");

        var noteBox = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-seq-note-box");
        var noteX = double.Parse(noteBox.Attribute("x")!.Value, CultureInfo.InvariantCulture);
        var noteW = double.Parse(noteBox.Attribute("width")!.Value, CultureInfo.InvariantCulture);
        Assert.True(noteX >= 8.0, $"Expected left note x ({noteX}) >= 8px.");
        // 47-char note: Math.Ceiling(47 * 6.8 + 24) == 344px unclipped.
        Assert.True(noteW >= 344.0, $"Expected unclipped wide note width >= 344px, got {noteW}.");
        Assert.True(noteX + noteW <= vb[2] + 0.5, $"Expected note right ({noteX + noteW}) <= viewBox width ({vb[2]}).");
    }
}
