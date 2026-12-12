using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>P6.1: unsaved editor buffers overlaid on disk files. Design: docs/design/unsaved-buffers.md.</summary>
[Collection("CacheEnvTests")]
public sealed class SourceOverlayTests
{
    private const string Original = """
        namespace App;
        public sealed record PlaceOrderCommand(int Id) : IRequest<int>;
        public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int>
        {
            public Task<int> Handle(PlaceOrderCommand request, CancellationToken ct) => Task.FromResult(request.Id);
        }
        """;

    private const string Edited = """
        namespace App;
        public sealed record PlaceOrderCommand(int Id) : IRequest<int>;
        public sealed record DraftOrderCommand(int Id) : IRequest<int>;
        public sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand, int>
        {
            public Task<int> Handle(PlaceOrderCommand request, CancellationToken ct) => Task.FromResult(request.Id + 1);
        }
        """;

    private static HardeningFixture CreateFixture(string name) => new HardeningFixture(name).Project("App")
        .File("App/PlaceOrder.cs", Original)
        .File("App/Notes.txt", "notes")
        .File("App/Ship.cs", "namespace App;\npublic sealed record ShipOrderCommand(int Id) : IRequest<bool>;\n");

    private static string Scan(HardeningFixture fixture, string mode, IReadOnlyDictionary<string, string>? overlays = null, bool cold = false)
    {
        var output = Path.Combine(fixture.Root, $"out-{Guid.NewGuid():N}.json");
        string[] args = [fixture.Root, "--analysis", mode, "--format", "json", "-o", output, "--no-banner", "--generated-at", "2026-12-11T00:00:00Z"];
        var previous = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
        try
        {
            if (cold) Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
            Assert.Equal(0, CliRunner.Run(args, TextWriter.Null, TextWriter.Null, overlays, CancellationToken.None));
        }
        finally { Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", previous); }
        var text = File.ReadAllText(output);
        File.Delete(output);
        return text;
    }

    [Theory]
    [InlineData("text")]
    [InlineData("roslyn")]
    public void OverlayScan_IsByteIdenticalToAColdScanOfTheSavedBuffer_AcrossCacheTransitions(string mode)
    {
        using var fixture = CreateFixture($"overlay-equiv-{mode}");
        var file = Path.Combine(fixture.Root, "App", "PlaceOrder.cs");
        var overlay = new Dictionary<string, string> { [file] = Edited };

        var diskBefore = Scan(fixture, mode);
        var overlaid = Scan(fixture, mode, overlay);
        var overlaidAgain = Scan(fixture, mode, overlay);
        var diskAfter = Scan(fixture, mode);
        Assert.DoesNotContain("DraftOrderCommand", File.ReadAllText(file)); // overlays never touch the disk

        Assert.Contains("DraftOrderCommand", overlaid);
        Assert.DoesNotContain("DraftOrderCommand", diskBefore);
        Assert.Equal(overlaid, overlaidAgain);
        Assert.Equal(diskBefore, diskAfter);
        Assert.Equal(Scan(fixture, mode, cold: true), diskBefore);

        File.WriteAllText(file, Edited);
        Assert.Equal(Scan(fixture, mode, cold: true), overlaid);
        // The cached overlay result is not served for the saved file (different identity), yet the output is the same.
        Assert.Equal(overlaid, Scan(fixture, mode));
    }

    [Fact]
    public void Overlays_IgnoreMissingNonCSharpAndOutOfRootPaths_AndStripABom()
    {
        using var fixture = CreateFixture("overlay-ignored");
        using var outside = new HardeningFixture("overlay-outside").Project("Other").File("Other/X.cs", "namespace Other;");
        var baseline = Scan(fixture, "text", cold: true);
        var ignored = new Dictionary<string, string>
        {
            [Path.Combine(fixture.Root, "App", "Missing.cs")] = "public sealed record GhostCommand : IRequest<int>;",
            [Path.Combine(fixture.Root, "App", "Notes.txt")] = "public sealed record TxtCommand : IRequest<int>;",
            [Path.Combine(outside.Root, "Other", "X.cs")] = "public sealed record OutsideCommand : IRequest<int>;",
        };
        Assert.Equal(baseline, Scan(fixture, "text", ignored));

        var bom = new Dictionary<string, string> { [Path.Combine(fixture.Root, "App", "PlaceOrder.cs")] = "\uFEFF" + Edited };
        File.WriteAllText(Path.Combine(fixture.Root, "App", "PlaceOrder.cs"), Edited);
        Assert.Equal(Scan(fixture, "text", cold: true), Scan(fixture, "text", bom));
    }

    [Fact]
    public void OverlaysFile_IsReadRelativeToTheWorkingDirectory_AndBadFilesAreUsageErrors()
    {
        using var fixture = CreateFixture("overlay-cli");
        var json = Path.Combine(fixture.Root, "buffers.json");
        File.WriteAllText(json, System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(fixture.Root, "App", "PlaceOrder.cs"))] = Edited,
        }));
        var output = Path.Combine(fixture.Root, "r.json");
        string[] Args(string overlays) => [fixture.Root, "--format", "json", "-o", output, "--no-banner", "--overlays", overlays];

        Assert.Equal("buffers.json", CliParser.Parse(Args("buffers.json")).Options!.OverlaysPath);
        Assert.Equal(0, CliRunner.Run(Args(json), TextWriter.Null, TextWriter.Null));
        Assert.Contains("DraftOrderCommand", File.ReadAllText(output));

        foreach (var bad in new[] { "[1]", "{\"a.cs\": 3}", "{not json" })
        {
            File.WriteAllText(json, bad);
            var stderr = new StringWriter();
            Assert.Equal(ExitCodes.Usage, CliRunner.Run(Args(json), TextWriter.Null, stderr));
            Assert.Contains("--overlays", stderr.ToString());
        }
        Assert.Equal(ExitCodes.Usage, CliRunner.Run(Args(Path.Combine(fixture.Root, "missing.json")), TextWriter.Null, TextWriter.Null));
    }
}
