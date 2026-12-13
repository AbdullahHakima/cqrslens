using System.Collections;
using System.Reflection;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// P6.2: phase-level incremental rescans must give the same bytes as a cold scan after any edit, and the reuse they rely on must
/// actually happen. Design: docs/design/incremental-rescans.md.
/// </summary>
[Collection("CacheEnvTests")]
public sealed class IncrementalRescanTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    private static AnalysisOptions Options(IReadOnlyDictionary<string, string>? overlays = null) =>
        new() { GeneratedAt = FixedTime, SourceOverlays = overlays ?? new Dictionary<string, string>() };

    private static string Render(AnalysisResult result) =>
        JsonReportGenerator.Generate(result) + "\n\u001e\n" + ReportGenerator.Generate(result) + "\n\u001e\n" + AgentReportGenerator.Generate(result);

    private static string Cold(string root, AnalysisMode mode, AnalysisOptions options)
    {
        var previous = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
        try
        {
            Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
            return Render(Analyzer.Analyze(root, mode, options));
        }
        finally { Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", previous); }
    }

    private static string Warm(string root, AnalysisMode mode, AnalysisOptions options) => Render(Analyzer.Analyze(root, mode, options));

    /// <summary>Moves every file and directory under <paramref name="root"/> an hour into the past, so the memos trust their identity.</summary>
    private static void Backdate(string root)
    {
        var past = DateTime.UtcNow.AddHours(-1);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, past);
        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            Directory.SetLastWriteTimeUtc(dir, past);
        Directory.SetLastWriteTimeUtc(root, past);
    }

    private static string CopySampleShop()
    {
        var source = Path.Combine(FindRepositoryRoot(), "samples", "SampleShop");
        var target = Path.Combine(Path.GetTempPath(), $"cqrslens-incremental-{Guid.NewGuid():N}");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(s => s is "bin" or "obj")) continue;
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        Backdate(target);
        return target;
    }

    private const string CreateOrderPath = "SampleShop.Application/Orders/CreateOrder/CreateOrderCommand.cs";

    /// <summary>Each step changes the tree; after it, the warm scan must equal a cold scan of the same tree.</summary>
    private static IEnumerable<(string Name, Action<string> Apply)> DiskEdits() => new (string, Action<string>)[]
    {
        ("comment appended", root => File.AppendAllText(Path.Combine(root, CreateOrderPath), "\n// edited\n")),
        ("member added", root => Rewrite(root, CreateOrderPath, s => s.Replace(
            "=> Task.FromResult(Guid.NewGuid());",
            "=> Task.FromResult(request.CustomerId < 0 ? throw new InvalidOperationException(\"bad\") : Guid.NewGuid());\n    private static int Extra() => 42;"))),
        ("type renamed", root => Rewrite(root, CreateOrderPath, s => s.Replace("CreateOrderCommandValidator", "PlaceOrderCommandValidator"))),
        ("file added", root => File.WriteAllText(Path.Combine(root, "SampleShop.Application/Orders/Archive.cs"), """
            using MediatR;
            namespace SampleShop.Application.Orders;
            public sealed record ArchiveOrderCommand(Guid Id) : IRequest;
            public sealed class ArchiveOrderHandler : IRequestHandler<ArchiveOrderCommand>
            {
                public Task Handle(ArchiveOrderCommand request, CancellationToken ct) => Task.CompletedTask;
            }
            """)),
        ("file emptied", root => File.WriteAllText(Path.Combine(root, "SampleShop.Application/Orders/DeleteOrder/DeleteOrderCommand.cs"), "")),
        ("csproj edited", root => Rewrite(root, "SampleShop.Application/SampleShop.Application.csproj", s => s.Replace(
            "<Nullable>enable</Nullable>", "<Nullable>enable</Nullable><DefineConstants>INCREMENTAL</DefineConstants>"))),
        ("Directory.Build.props added", root => File.WriteAllText(Path.Combine(root, "Directory.Build.props"),
            "<Project><ItemGroup><Using Include=\"System.Text\" /></ItemGroup></Project>")),
        ("packages.config added", root => File.WriteAllText(Path.Combine(root, "SampleShop.Domain/packages.config"),
            "<packages><package id=\"Newtonsoft.Json\" version=\"13.0.3\" /></packages>")),
        ("file deleted", root => File.Delete(Path.Combine(root, "SampleShop.Application/Orders/Archive.cs"))),
    };

    private static void Rewrite(string root, string relative, Func<string, string> change)
    {
        var path = Path.Combine(root, relative);
        File.WriteAllText(path, change(File.ReadAllText(path)));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void WarmRescan_EqualsColdScan_AcrossDiskEdits(AnalysisMode mode)
    {
        var root = CopySampleShop();
        try
        {
            var before = Warm(root, mode, Options());
            Assert.Equal(Cold(root, mode, Options()), before);
            foreach (var (name, apply) in DiskEdits())
            {
                apply(root);
                var warm = Warm(root, mode, Options());
                var cold = Cold(root, mode, Options());
                Assert.True(cold == warm, $"warm != cold after '{name}' ({mode})");
                // Settle the tree so the next step also runs against trusted (old) identities, then rescan warm once more.
                Backdate(root);
                Assert.True(cold == Warm(root, mode, Options()), $"warm != cold after settling '{name}' ({mode})");
            }
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { /* best effort */ } }
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void HandlerMetrics_RejoinUnchangedDeclarationsWithCurrentTypesAndPartialEdits(AnalysisMode mode)
    {
        const string other = "namespace App; public partial class SendHandler { public int Check(int x) => x; }";
        using var fixture = new HardeningFixture("handler-metrics-edit")
            .Project("App")
            .File("App/Handlers.cs", """
                namespace App;
                public record Send : IRequest<int>;
                public record Sent : INotification;
                public partial class SendHandler(IClock clock) : IRequestHandler<Send, int> { }
                public partial class SendHandler { public int Count => 1; }
                public sealed class SentHandler(IClock clock) : INotificationHandler<Sent> { }
                """)
            .File("App/Other.cs", other)
            .File("App/Clock.cs", "namespace App; public interface IClock { }");
        Backdate(fixture.Root);

        void Check(int fanOut, int complexity, string? overlay = null)
        {
            var options = Options(overlay is null ? null : new Dictionary<string, string> {
                [Path.Combine(fixture.Root, "App", "Other.cs")] = overlay,
            });
            var scan = Analyzer.Analyze(fixture.Root, mode, options);
            var handler = Assert.Single(scan.Handlers).Metrics!;
            Assert.Equal((3, fanOut, complexity), (handler.Lines, handler.FanOut, handler.CyclomaticComplexity));
            Assert.Equal(fanOut, Assert.Single(scan.NotificationHandlers).Metrics!.FanOut);
            Assert.Equal(Cold(fixture.Root, mode, options), Render(scan));
        }

        Check(2, 1);
        fixture.File("App/Clock.cs", "namespace App; public interface ITimer { }");
        Check(1, 1);
        Check(1, 2, other.Replace("=> x;", "=> x < 0 ? 0 : x;"));
        Check(1, 1);
    }

    [Fact]
    public void ProjectDiscovery_IsReusedWhenNothingChanged_AndReloadedForEachBuildInputChange()
    {
        var root = CopySampleShop();
        try
        {
            ProjectDiscoveryMemo.Clear();
            Analyzer.Analyze(root, AnalysisMode.Text, Options());
            // An unchanged rescan is a whole-result cache hit, so change one source file to force the phases to run.
            File.AppendAllText(Path.Combine(root, CreateOrderPath), "\n// a\n");
            var reused = ProjectDiscoveryMemo.ReuseCount;
            Analyzer.Analyze(root, AnalysisMode.Text, Options());
            Assert.Equal(reused + 1, ProjectDiscoveryMemo.ReuseCount);

            Rewrite(root, "SampleShop.Application/SampleShop.Application.csproj", s => s.Replace(
                "<Nullable>enable</Nullable>", "<Nullable>enable</Nullable><DefineConstants>INCREMENTAL</DefineConstants>"));
            var app = Analyzer.Analyze(root, AnalysisMode.Text, Options()).Projects.Single(p => p.Name == "SampleShop.Application");
            Assert.Contains("INCREMENTAL", app.DefineConstants);

            Backdate(root);
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"), "<Project><ItemGroup><Using Include=\"System.Text\" /></ItemGroup></Project>");
            var withProps = Analyzer.Analyze(root, AnalysisMode.Text, Options());
            Assert.All(withProps.Projects, p => Assert.Contains(p.ProjectUsings, u => u.Target == "System.Text"));

            // packages.config is not part of the stat walk; only the probe of the project directory can see it appear.
            Backdate(root);
            File.AppendAllText(Path.Combine(root, CreateOrderPath), "\n// b\n");
            Analyzer.Analyze(root, AnalysisMode.Text, Options());
            Backdate(root);
            File.WriteAllText(Path.Combine(root, "SampleShop.Domain/packages.config"),
                "<packages><package id=\"Newtonsoft.Json\" version=\"13.0.3\" /></packages>");
            File.AppendAllText(Path.Combine(root, CreateOrderPath), "\n// c\n");
            var domain = Analyzer.Analyze(root, AnalysisMode.Text, Options()).Projects.Single(p => p.Name == "SampleShop.Domain");
            Assert.Contains("Newtonsoft.Json", domain.PackageReferences);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { /* best effort */ } }
    }

    [Fact]
    public void RoslynFacts_AreReusedForABodyEdit_AndRecomputedWhenADeclarationOtherFilesDependOnChanges()
    {
        using var fixture = new HardeningFixture("roslyn-facts")
            .Project("App")
            .File("App/Contracts.cs", "namespace MediatR { public interface IRequest<T> {} public interface IRequestHandler<TReq, TRes> {} }")
            .File("App/Marker.cs", "namespace App; public interface IAppCommand : MediatR.IRequest<int> {}")
            .File("App/Ship.cs", """
                namespace App;
                public sealed record ShipOrder(int Id) : IAppCommand;
                public sealed class ShipOrderHandler : MediatR.IRequestHandler<ShipOrder, int>
                {
                    public System.Threading.Tasks.Task<int> Handle(ShipOrder r) => System.Threading.Tasks.Task.FromResult(r.Id);
                }
                """);
        Backdate(fixture.Root);
        var initial = Warm(fixture.Root, AnalysisMode.Roslyn, Options());
        Assert.Contains("ShipOrder", initial);

        // A body-only edit: the other files' facts are reused, and the output still equals a cold scan.
        var reused = RoslynArchitectureScanner.ReusedFactFiles;
        fixture.File("App/Ship.cs", File.ReadAllText(Path.Combine(fixture.Root, "App/Ship.cs"))
            .Replace("Task.FromResult(r.Id)", "Task.FromResult(r.Id + 1)"));
        Assert.Equal(Cold(fixture.Root, AnalysisMode.Roslyn, Options()), Warm(fixture.Root, AnalysisMode.Roslyn, Options()));
        Assert.True(RoslynArchitectureScanner.ReusedFactFiles > reused, "expected the unchanged files' facts to be reused");

        // The marker stops being a request: ShipOrder (an unchanged file) must stop being one too.
        Backdate(fixture.Root);
        fixture.File("App/Marker.cs", "namespace App; public interface IAppCommand {}");
        var warm = Warm(fixture.Root, AnalysisMode.Roslyn, Options());
        Assert.Equal(Cold(fixture.Root, AnalysisMode.Roslyn, Options()), warm);
        Assert.DoesNotContain(Analyzer.Analyze(fixture.Root, AnalysisMode.Roslyn, Options()).Requests, r => r.Name == "ShipOrder");
    }

    /// <summary>P7.1: a declaration edit recomputes only the files that name a changed declaration, directly or through other declarations.</summary>
    [Fact]
    public void RoslynFacts_DeclarationEdit_RecomputesOnlyDependents_AndEqualsColdScan()
    {
        using var fixture = new HardeningFixture("roslyn-dependents")
            .Project("App")
            .File("App/Contracts.cs", "namespace MediatR { public interface IRequest<T> {} public interface IRequestHandler<TReq, TRes> {} }")
            .File("App/Marker.cs", "namespace App; public interface IAppCommand : MediatR.IRequest<int> {}")
            .File("App/Base.cs", "namespace App; public abstract record AppCommandBase : IAppCommand;")
            .File("App/Ship.cs", """
                namespace App;
                public sealed record ShipOrder(int Id) : AppCommandBase;
                public sealed class ShipOrderHandler : MediatR.IRequestHandler<ShipOrder, int> { }
                """)
            .File("App/PartA.cs", "namespace App; public partial class Billing { }")
            .File("App/PartB.cs", "namespace App; public partial record Invoice(int Id); public partial class Billing { }")
            .File("App/GlobalUsings.cs", "global using System.Text;")
            .File("App/Other.cs", """
                namespace App.Other;
                public sealed record PingQuery : MediatR.IRequest<string>;
                """)
            .File("App/PingHandler.cs", """
                using App.Other.Inner;
                namespace App.Other;
                public sealed class PingHandler : MediatR.IRequestHandler<PingQuery, string> { }
                """);
        Backdate(fixture.Root);
        Assert.Contains("ShipOrder", Warm(fixture.Root, AnalysisMode.Roslyn, Options()));

        void Step(string name, string path, string text, Action<long, long> check)
        {
            fixture.File(path, text);
            var reused = RoslynArchitectureScanner.ReusedFactFiles;
            var invalidated = RoslynArchitectureScanner.InvalidatedFactFiles;
            var warm = Warm(fixture.Root, AnalysisMode.Roslyn, Options());
            Assert.True(Cold(fixture.Root, AnalysisMode.Roslyn, Options()) == warm, $"warm != cold after '{name}'");
            check(RoslynArchitectureScanner.ReusedFactFiles - reused, RoslynArchitectureScanner.InvalidatedFactFiles - invalidated);
        }

        // A request gains a member: only Ship.cs changed and nothing else names ShipOrder, so every other file is reused.
        Step("member", "App/Ship.cs", """
            namespace App;
            public sealed record ShipOrder(int Id, string Carrier) : AppCommandBase;
            public sealed class ShipOrderHandler : MediatR.IRequestHandler<ShipOrder, int> { }
            """, (reused, invalidated) => { Assert.Equal(0, invalidated); Assert.Equal(8, reused); });

        // The base record gains a member: Ship.cs names it and is recomputed; the other seven files are reused.
        Step("base member", "App/Base.cs", "namespace App; public abstract record AppCommandBase : IAppCommand { public int Tenant { get; init; } }",
            (reused, invalidated) => { Assert.Equal(1, invalidated); Assert.Equal(7, reused); });

        // The query moves to a namespace the handler file imports: the handler's target namespace changes in an unchanged file.
        Step("request moved", "App/Other.cs", "namespace App.Other.Inner; public sealed record PingQuery : MediatR.IRequest<string>;",
            (_, invalidated) => Assert.Equal(1, invalidated));

        // The marker stops being a request (the marker set changes, so everything is bound again): ShipOrder stops being one too.
        Step("marker", "App/Marker.cs", "namespace App; public interface IAppCommand {}", (_, _) => { });
        Assert.DoesNotContain(Analyzer.Analyze(fixture.Root, AnalysisMode.Roslyn, Options()).Requests, r => r.Name == "ShipOrder");
        Step("marker restored", "App/Marker.cs", "namespace App; public interface IAppCommand : MediatR.IRequest<int> {}", (_, _) => { });
        Assert.Contains(Analyzer.Analyze(fixture.Root, AnalysisMode.Roslyn, Options()).Requests, r => r.Name == "ShipOrder");

        // A partial declaration in another file becomes a request handler shape: the other part is recomputed.
        Step("partial", "App/PartA.cs", "namespace App; public partial class Billing : MediatR.IRequestHandler<ShipOrder, int> { }",
            (_, invalidated) => Assert.Equal(1, invalidated));

        // A type moves to a new namespace that Other.cs does not import: Other.cs mentions neither, so it is reused.
        Step("namespace", "App/PartB.cs", "namespace App.Billing2; public partial record Invoice(int Id);", (_, _) => { });

        // A new file that nothing names: every existing file is reused. Deleting it again: the same.
        Step("file added", "App/Audit.cs", "namespace App.Audit; public sealed record AuditEntry(int Id);",
            (reused, invalidated) => { Assert.Equal(0, invalidated); Assert.Equal(9, reused); });
        File.Delete(Path.Combine(fixture.Root, "App/Audit.cs"));
        Step("file deleted", "App/Audit2.cs", "namespace App.Audit; public sealed record AuditEntry2(int Id);",
            (reused, invalidated) => { Assert.Equal(0, invalidated); Assert.Equal(9, reused); });

        // A global using affects every file's lookups: nothing is reused.
        Step("global using", "App/GlobalUsings.cs", "global using System.Text;\nglobal using App.Other;", (reused, _) => Assert.Equal(0, reused));
    }

    /// <summary>P7.1 regression (ABP equivalence run): emptying an entity's file must clear the DbSet's resolved entity in an unchanged DbContext.</summary>
    [Fact]
    public void RoslynFacts_EmptiedEntityFile_RecomputesTheDbContextThatNamesIt()
    {
        using var fixture = new HardeningFixture("roslyn-emptied")
            .Project("App")
            .File("App/Ef.cs", "namespace Microsoft.EntityFrameworkCore { public class DbContext {} public class DbSet<T> {} }")
            .File("App/Entities/Book.cs", "namespace App.Entities { public class Book { public int Id { get; set; } } }")
            .File("App/Data/BookDbContext.cs", """
                using App.Entities;
                using Microsoft.EntityFrameworkCore;
                namespace App.Data
                {
                    public class BookDbContext : DbContext
                    {
                        public DbSet<Book> Books { get; set; }
                    }
                }
                """);
        Backdate(fixture.Root);
        Warm(fixture.Root, AnalysisMode.Roslyn, Options());
        // The ABP sequence: a body edit, a new file (the file list changes), then the entity's file is emptied.
        fixture.File("App/Entities/Book.cs", "namespace App.Entities { public class Book { public int Id { get; set; } } }\n// edited\n");
        Warm(fixture.Root, AnalysisMode.Roslyn, Options());
        fixture.File("App/Probe.cs", "namespace Probe; public sealed class ProbeService { }");
        Warm(fixture.Root, AnalysisMode.Roslyn, Options());
        fixture.File("App/Entities/Book.cs", "");
        Assert.Equal(Cold(fixture.Root, AnalysisMode.Roslyn, Options()), Warm(fixture.Root, AnalysisMode.Roslyn, Options()));
        fixture.File("App/Entities/Book.cs", "namespace App.Entities { public class Book { public int Id { get; set; } } }");
        Assert.Equal(Cold(fixture.Root, AnalysisMode.Roslyn, Options()), Warm(fixture.Root, AnalysisMode.Roslyn, Options()));
    }

    [Fact]
    public void RoslynSkeleton_IgnoresBodiesAndTrivia_ButNotDeclarationsOrDirectives()
    {
        static byte[] Hash(string code) => RoslynArchitectureScanner.SkeletonHash(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code));
        const string Baseline = "class C : I { int M() { return 1; } int P => 2; int Q { get { return 3; } } }";
        Assert.Equal(Hash(Baseline), Hash("class C : I { int M() { return 41; /* x */ } int P => 7; int Q { get { var y = 0; return y; } } }"));
        Assert.Equal(Hash(Baseline), Hash("// header\nclass C : I {\n int M() { return 1; }\n int P => 2; int Q { get { return 3; } } }"));
        Assert.NotEqual(Hash(Baseline), Hash("class C : J { int M() { return 1; } int P => 2; int Q { get { return 3; } } }"));
        Assert.NotEqual(Hash(Baseline), Hash("class C : I { long M() { return 1; } int P => 2; int Q { get { return 3; } } }"));
        Assert.NotEqual(Hash(Baseline), Hash("class C : I { int M() { return 1; } int P => 2; int Q { get { return 3; } } const int K = 1; }"));
        Assert.NotEqual(Hash(Baseline), Hash("class C : I { int M() {\n#nullable enable\n return 1; } int P => 2; int Q { get { return 3; } } }"));
    }

    [Fact]
    public void ProjectDiscoveryClone_CopiesEveryProperty()
    {
        var source = new ProjectInfo { Name = "N", FilePath = "/f.csproj", DirectoryPath = "/d" };
        var properties = typeof(ProjectInfo).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        foreach (var property in properties)
        {
            var type = property.PropertyType;
            if (type == typeof(string) && property.CanWrite && property.Name is not ("Name" or "FilePath" or "DirectoryPath"))
                property.SetValue(source, "value-" + property.Name);
            else if (type == typeof(bool)) property.SetValue(source, !(bool)property.GetValue(source)!);
            else if (property.GetValue(source) is IList list)
            {
                var element = type.GetGenericArguments()[0];
                list.Add(element == typeof(string) ? "item-" + property.Name
                    : element == typeof(UsingDirective) ? new UsingDirective("U." + property.Name)
                    : element == typeof(ConditionalProjectReference) ? new ConditionalProjectReference("i", "c", "r")
                    : element == typeof(ProtobufItem) ? new ProtobufItem("/p.proto", "Server")
                    : throw new InvalidOperationException($"Teach this test how to fill {property.Name} ({element.Name})."));
            }
            else if (type != typeof(string)) throw new InvalidOperationException($"Teach this test how to fill {property.Name} ({type.Name}).");
        }

        var copy = ProjectDiscoveryMemo.Clone(source);
        foreach (var property in properties)
        {
            var expected = property.GetValue(source);
            var actual = property.GetValue(copy);
            if (expected is IList expectedList)
            {
                Assert.NotSame(expectedList, actual);
                Assert.Equal(expectedList.Cast<object>(), ((IList)actual!).Cast<object>());
            }
            else Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void ScanFiles_ListingsFromTheStatWalk_MatchTheWalksTheyReplace()
    {
        using var fixture = new HardeningFixture("scanfiles")
            .Project("App")
            .File("App/b.cs", "namespace App; public class B {}")
            .File("App/A.cs", "namespace App; public class A {}")
            .File("App/Sub/c.CS", "namespace App; public class C {}")
            .File("App/bin/Skipped.cs", "class Skipped {}")
            .File("App/obj/Skipped.razor", "<p/>")
            .File("App/node_modules/x/Skipped.cshtml", "<p/>")
            .File("App/Pages/Index.cshtml", "@page \"/\"")
            .File("App/Pages/counter.razor", "@page \"/counter\"")
            .File("App/Pages/Zed.razor", "<p/>")
            .File("App/notes.txt", "not tracked");
        Backdate(fixture.Root);
        // Change a source so the scan runs its phases (not a whole-result hit) and registers the stat-walk listing.
        Analyzer.Analyze(fixture.Root, AnalysisMode.Text, Options());
        fixture.File("App/A.cs", "namespace App; public class A { int X; }");
        var result = Analyzer.Analyze(fixture.Root, AnalysisMode.Text, Options());

        var fromStats = ScanFiles.For(result);
        Assert.True(fromStats.UsesStatWalk);
        var walked = ScanFiles.For(new AnalysisResult { RootPath = fixture.Root });
        Assert.False(walked.UsesStatWalk);

        Assert.Equal(ProjectFileDiscovery.FindSourceFiles(fixture.Root), fromStats.SourceFiles());
        Assert.Equal(ProjectFileDiscovery.FindRazorFiles(fixture.Root), fromStats.RazorFiles());
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".razor", ".cshtml" };
        Assert.Equal(ProjectFileDiscovery.FindMatchingFiles(fixture.Root, exts, null), fromStats.Matching(exts));
        var untracked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".txt" };
        Assert.Equal(ProjectFileDiscovery.FindMatchingFiles(fixture.Root, untracked, null), fromStats.Matching(untracked));
        var (walkedCshtml, walkedRazor) = walked.EntrypointMarkup();
        var (statCshtml, statRazor) = fromStats.EntrypointMarkup();
        Assert.Equal(walkedCshtml, statCshtml);
        Assert.Equal(walkedRazor, statRazor);
        Assert.Equal(2, statRazor.Count);
        var index = Path.Combine(fixture.Root, "App", "Pages", "Index.cshtml");
        Assert.Equal("@page \"/\"", fromStats.ReadMarkup(index));
        Assert.Equal("@page \"/\"", fromStats.ReadMarkup(index));
    }

    [Fact]
    public void FileMemo_IsBypassedWhenTheCacheIsDisabled()
    {
        var memo = new FileMemo<object, string>();
        var key = new object();
        var computed = 0;
        string Compute(object _) { computed++; return "v"; }
        memo.Get(key, Compute);
        memo.Get(key, Compute);
        Assert.Equal(1, computed);

        var previous = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
        try
        {
            Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
            memo.Get(key, Compute);
            Assert.Equal(2, computed);
        }
        finally { Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", previous); }
    }

    /// <summary>Unsaved-buffer edits on the real testbeds (nothing on disk changes). Skipped when the testbeds are not present.</summary>
    [SkippableTheory]
    [InlineData("jt-clean", AnalysisMode.Text)]
    [InlineData("jt-clean", AnalysisMode.Roslyn)]
    [InlineData("ardalis-clean", AnalysisMode.Text)]
    [InlineData("ardalis-clean", AnalysisMode.Roslyn)]
    [InlineData("eshop", AnalysisMode.Text)]
    public void WarmRescan_EqualsColdScan_ForBufferEditsOnTestbeds(string name, AnalysisMode mode)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("CQRSLENS_TESTBED_ROOT") ?? "/workspace/cqrslens-testbed", name);
        Skip.If(!Directory.Exists(root), $"testbed not found: {root}");
        var sources = ProjectFileDiscovery.FindSourceFiles(root).Select(f => (Path: f, Text: File.ReadAllText(f))).ToList();
        // Prefer a handler, the most connected kind of file; any non-trivial source still exercises the incremental path.
        var handler = (sources.FirstOrDefault(s => s.Text.Contains("IRequestHandler<", StringComparison.Ordinal) && s.Text.Contains(" Handle(", StringComparison.Ordinal)).Path
            ?? sources.FirstOrDefault(s => s.Text.Contains(" Handle(", StringComparison.Ordinal)).Path
            ?? sources.FirstOrDefault(s => s.Text.Contains("class ", StringComparison.Ordinal) && s.Text.Contains('}')).Path);
        Skip.If(handler is null, "no handler file to edit");
        var text = File.ReadAllText(handler!);
        var lastBrace = text.LastIndexOf('}');
        var steps = new (string Name, Dictionary<string, string> Overlays)[]
        {
            ("unchanged", new()),
            ("comment", new() { [handler!] = text + "\n// edited\n" }),
            ("member", new() { [handler!] = text[..lastBrace] + "\n    internal static int IncrementalProbe() => 1;\n" + text[lastBrace..] }),
            ("emptied", new() { [handler!] = "" }),
            ("restored", new()),
        };
        Warm(root, mode, Options());
        foreach (var (step, overlays) in steps)
        {
            var warm = Warm(root, mode, Options(overlays));
            Assert.True(Cold(root, mode, Options(overlays)) == warm, $"warm != cold after '{step}' on {name} ({mode})");
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CqrsLens.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
