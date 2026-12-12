using System.Text.Json;
using Xunit;

namespace CqrsLens.Tests.Hardening;

public sealed class CliInputProtectionTests
{
    private static HardeningFixture Fixture() => new HardeningFixture("cli-inputs")
        .Project("A").Project("B").File("A/Order.cs", "public class Order { }")
        .File("A.slnx", """<Solution><Project Path="A/A.csproj" /></Solution>""")
        .File("B.slnx", """<Solution><Project Path="B/B.csproj" /></Solution>""")
        .File("overlays.json", "{}").File(".cqrslens.json", "{}");

    private static void Reject(string input, params string[] args)
    {
        var original = File.ReadAllBytes(input);
        using var stderr = new StringWriter();
        var code = CliRunner.Run(args, TextWriter.Null, stderr);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("overwrite input file", stderr.ToString());
        Assert.Equal(original, File.ReadAllBytes(input));
    }

    [Theory]
    [InlineData("A.slnx")]
    [InlineData("B.slnx")]
    [InlineData("overlays.json")]
    [InlineData(".cqrslens.json")]
    public void Workspace_ProtectsEverySolutionAndInput_AcrossRelativeSegments(string file)
    {
        using var fx = Fixture();
        Reject(Path.Combine(fx.Root, file), Path.Combine(fx.Root, "A.slnx"), Path.Combine(fx.Root, "B.slnx"),
            "--workspace", "--format", "json", "--overlays", Path.Combine(fx.Root, "overlays.json"),
            "-o", Path.Combine(fx.Root, "A", "..", file));
    }

    [Theory]
    [InlineData("--summary")]
    [InlineData("--sarif")]
    [InlineData("--write-baseline")]
    public void Scan_RejectsSideFilesOverProject_BeforeWritingAnything(string option)
    {
        using var fx = Fixture();
        var project = Path.Combine(fx.Root, "A", "A.csproj");
        var output = Path.Combine(fx.Root, "out.json");
        Reject(project, project, "-o", output, option, project);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Scan_ProtectsExtraSolution_BeforeBaselineAndReportWrites()
    {
        using var fx = Fixture();
        var second = Path.Combine(fx.Root, "B.slnx");
        var baseline = Path.Combine(fx.Root, "baseline.json");
        var output = Path.Combine(fx.Root, "out.json");
        Reject(second, Path.Combine(fx.Root, "A.slnx"), second, "--write-baseline", baseline, "-o", output, "--summary", second);
        Assert.False(File.Exists(baseline));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void Scan_ProtectsOverlaidSourceAndManifest()
    {
        using var fx = Fixture();
        var source = Path.Combine(fx.Root, "A", "Order.cs");
        var manifest = Path.Combine(fx.Root, "overlays.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new Dictionary<string, string> { [source] = "public class Draft { }" }));
        Reject(manifest, fx.Root, "--overlays", manifest, "-o", manifest);
        Reject(source, fx.Root, "--overlays", manifest, "-o", source);
    }

    [Fact]
    public void Workspace_WritesDistinctOutput_EvenWhenAnIgnoredOverlayMentionsIt()
    {
        using var fx = Fixture();
        var report = Path.Combine(fx.Root, "report.json");
        File.WriteAllText(report, "old report");
        var manifest = Path.Combine(fx.Root, "overlays.json");
        File.WriteAllText(manifest, JsonSerializer.Serialize(new Dictionary<string, string> { [report] = "not C# source" }));
        using var stderr = new StringWriter();
        var code = CliRunner.Run([Path.Combine(fx.Root, "A.slnx"), Path.Combine(fx.Root, "B.slnx"),
            "--workspace", "--overlays", manifest, "-o", report], TextWriter.Null, stderr);
        Assert.True(code == ExitCodes.Success, stderr.ToString());
        using var doc = JsonDocument.Parse(File.ReadAllBytes(report));
        Assert.Equal(2, doc.RootElement.GetProperty("solutions").GetArrayLength());
    }

    [SkippableFact]
    public void Workspace_ResolvesFileAliases()
    {
        using var fx = Fixture();
        var project = Path.Combine(fx.Root, "A", "A.csproj");
        var alias = Path.Combine(fx.Root, "report.json");
        try { File.CreateSymbolicLink(alias, project); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Skip.If(true, $"Filesystem does not support creating a symbolic link: {ex.Message}");
        }
        Reject(project, project, "--workspace", "-o", alias);
    }

    [Fact]
    public void Scan_ProtectsBaselineAndDiffInputs()
    {
        using var fx = Fixture();
        var snapshot = Path.Combine(fx.Root, "snapshot.json");
        var baseline = Path.Combine(fx.Root, "baseline.json");
        var report = Path.Combine(fx.Root, "report.md");
        Assert.Equal(ExitCodes.Success, CliRunner.Run([fx.Root, "-o", snapshot, "--write-baseline", baseline], TextWriter.Null));
        Reject(baseline, fx.Root, "-o", report, "--baseline", baseline, "--summary", baseline);
        Reject(snapshot, fx.Root, "-o", report, "--diff", snapshot, "--diff-output", snapshot);
        Assert.False(File.Exists(report));
    }

    [Theory]
    [InlineData("--slice-design")]
    [InlineData("--tdd-check")]
    public void Modeling_ProtectsDesignFilesReadFromADirectory(string mode)
    {
        using var fx = Fixture();
        fx.File("designs/order.slice.json", """
            {"schemaVersion":1,"project":"A","request":"A.PlaceOrder","kind":"Command","responseType":"int",
             "handler":"A.PlaceOrderHandler","scenarios":[{"name":"Order","given":"Items","when":"Submit","then":"Receipt"}]}
            """);
        var design = Path.Combine(fx.Root, "designs", "order.slice.json");
        Reject(design, fx.Root, mode, Path.Combine(fx.Root, "designs"), "-o", design);
    }

    [Theory]
    [InlineData("--export-svg", "project-graph.svg")]
    [InlineData("--export-mermaid", "project-graph.mmd")]
    public void DiagramPreflight_ProtectsInputs_BeforeWritingReportOrAnyDiagrams(string flag, string name)
    {
        using var fx = Fixture();
        fx.File("diagrams/" + name, "{}");
        var directory = Path.Combine(fx.Root, "diagrams");
        var overlays = Path.Combine(directory, name);
        var report = Path.Combine(fx.Root, "report.md");
        Reject(overlays, fx.Root, "--overlays", overlays, flag, directory, "-o", report);
        Assert.False(File.Exists(report));
        Assert.Single(Directory.EnumerateFiles(directory));
    }
}
