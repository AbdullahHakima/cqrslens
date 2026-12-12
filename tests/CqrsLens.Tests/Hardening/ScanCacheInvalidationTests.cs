using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// P5.1: a warm rescan (the in-process cache that <c>cqrslens --serve</c> keeps alive) must equal a cache-disabled cold scan after every
/// kind of input change. Each case scans once to populate the cache, changes the inputs, and compares the warm JSON with a cold scan
/// byte for byte. Design: docs/design/serve-mode.md.
/// </summary>
[Collection("CacheEnvTests")]
public sealed class ScanCacheInvalidationTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

    private const string Handler = """
        namespace App;
        public sealed record PlaceOrderCommand(int Id) : IRequest<int>;
        public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int>
        {
            public Task<int> Handle(PlaceOrderCommand request, CancellationToken ct) => Task.FromResult(request.Id);
        }
        """;

    private static HardeningFixture NewSolution(string name, string? csprojExtra = null) =>
        new HardeningFixture(name).Project("App", csprojExtra).File("App/PlaceOrder.cs", Handler);

    private static string Cold(string root, AnalysisOptions options)
    {
        var previous = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
        try
        {
            Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
            return JsonReportGenerator.Generate(Analyzer.Analyze(root, AnalysisMode.Text, options));
        }
        finally { Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", previous); }
    }

    private static string Warm(string root, AnalysisOptions options) => JsonReportGenerator.Generate(Analyzer.Analyze(root, AnalysisMode.Text, options));

    private static AnalysisOptions Options() => new() { GeneratedAt = FixedTime };

    /// <summary>Scans to fill the cache, applies <paramref name="change"/>, and asserts warm == cold and that the change was visible.</summary>
    private static string AssertWarmEqualsColdAfter(HardeningFixture fixture, Action change, Func<AnalysisOptions>? options = null)
    {
        options ??= Options;
        var before = Warm(fixture.Root, options());
        Assert.Equal(before, Warm(fixture.Root, options()));
        change();
        var warm = Warm(fixture.Root, options());
        Assert.Equal(Cold(fixture.Root, options()), warm);
        Assert.NotEqual(before, warm);
        return warm;
    }

    [Fact]
    public void EditedHandler_IsRescanned()
    {
        using var fixture = NewSolution("cache-edit");
        var warm = AssertWarmEqualsColdAfter(fixture, () => fixture.File("App/PlaceOrder.cs", Handler.Replace("Task.FromResult(request.Id)",
            "request.Id < 0 ? throw new InvalidOperationException() : Task.FromResult(request.Id)")));
        Assert.Contains("InvalidOperationException", warm);
    }

    [Fact]
    public void SameSizeEdit_WithWriteTimeRestored_IsRescanned()
    {
        using var fixture = NewSolution("cache-racy");
        var path = Path.Combine(fixture.Root, "App", "PlaceOrder.cs");
        var warm = AssertWarmEqualsColdAfter(fixture, () =>
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            var edited = Handler.Replace("PlaceOrderCommand", "PlaceOrderCommanX");
            Assert.Equal(Handler.Length, edited.Length);
            File.WriteAllText(path, edited);
            File.SetLastWriteTimeUtc(path, stamp);
        });
        Assert.Contains("PlaceOrderCommanX", warm);
    }

    [Fact]
    public void AddedFile_IsScanned()
    {
        using var fixture = NewSolution("cache-add");
        var warm = AssertWarmEqualsColdAfter(fixture, () => fixture.File("App/CancelOrder.cs", """
            namespace App;
            public sealed record CancelOrderCommand(int Id) : IRequest<bool>;
            """));
        Assert.Contains("CancelOrderCommand", warm);
    }

    [Fact]
    public void DeletedFile_IsDropped()
    {
        using var fixture = NewSolution("cache-delete").File("App/CancelOrder.cs", """
            namespace App;
            public sealed record CancelOrderCommand(int Id) : IRequest<bool>;
            """);
        var warm = AssertWarmEqualsColdAfter(fixture, () => File.Delete(Path.Combine(fixture.Root, "App", "CancelOrder.cs")));
        Assert.DoesNotContain("CancelOrderCommand", warm);
    }

    [Fact]
    public void CsprojDefineConstantsChange_ReparsesUnchangedFiles()
    {
        // The .cs file does not change, but its #if block does: its earlier parse must not be reused.
        using var fixture = NewSolution("cache-csproj").File("App/Flagged.cs", """
            namespace App;
            #if FEATURE_REFUNDS
            public sealed record RefundOrderCommand(int Id) : IRequest<bool>;
            #endif
            """);
        var warm = AssertWarmEqualsColdAfter(fixture, () => fixture.Project("App",
            "<PropertyGroup><DefineConstants>$(DefineConstants);FEATURE_REFUNDS</DefineConstants></PropertyGroup>"));
        Assert.Contains("RefundOrderCommand", warm);
    }

    [Fact]
    public void ConfigChange_RuleSeverityAndThreshold_AreApplied()
    {
        using var fixture = NewSolution("cache-config");
        // Like the CLI, options are re-read from .cqrslens.json on every scan.
        AnalysisOptions FromConfig()
        {
            var settings = ConfigurationLoader.Load(fixture.Root, null);
            return new AnalysisOptions
            {
                GeneratedAt = FixedTime, RuleSeverities = settings.RuleSeverities, MetricThresholds = settings.MetricThresholds,
                Include = settings.Include, Exclude = settings.Exclude,
            };
        }
        var warm = AssertWarmEqualsColdAfter(fixture, () => fixture.File(".cqrslens.json", """
            { "rules": { "CommandWithoutValidator": "error" }, "metrics": { "maxHandlerLines": 1 } }
            """), FromConfig);
        Assert.Contains("HandlerTooLong", warm);
        Assert.Contains("\"severity\": \"error\"", warm);
    }

    [Theory]
    [InlineData(".cqrslens.json", "{ }")]
    [InlineData("App.slnx", "<Solution><Project Path=\"App/App.csproj\" /></Solution>")]
    public void ConfigAndSolutionFileEdits_NeverServeACachedResult(string file, string contents)
    {
        // Their effect normally reaches the cache key through options; tracking the files themselves closes any gap the key misses.
        using var fixture = NewSolution("cache-tracked").File(file, contents);
        Analyzer.Analyze(fixture.Root, AnalysisMode.Text, Options());
        Assert.Equal("Cache hit", Analyzer.Analyze(fixture.Root, AnalysisMode.Text, Options()).PhaseTimings.First().Name);
        fixture.File(file, contents + "\n");
        Assert.NotEqual("Cache hit", Analyzer.Analyze(fixture.Root, AnalysisMode.Text, Options()).PhaseTimings.First().Name);
    }
}
