using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>R9: slice hotspots from git churn and handler size. Design: docs/design/hotspots.md.</summary>
public sealed class HotspotTests
{
    private static HardeningFixture Solution(string name)
    {
        var fx = new HardeningFixture(name);
        fx.Project("App", sdk: "Microsoft.NET.Sdk.Web")
          .File("App/Order.cs", "namespace App; public sealed record PlaceOrderCommand(int Id) : IRequest;\npublic sealed class PlaceOrderValidator : FluentValidation.AbstractValidator<PlaceOrderCommand> { }")
          .File("App/OrderHandler.cs", "namespace App;\npublic sealed class PlaceOrderHandler : IRequestHandler<PlaceOrderCommand>\n{\n    public Task Handle(PlaceOrderCommand request, CancellationToken ct) => Task.CompletedTask;\n}")
          .File("App/Ping.cs", "namespace App; public sealed record PingQuery : IRequest<int>;\npublic sealed class PingHandler : IRequestHandler<PingQuery, int>\n{\n    public Task<int> Handle(PingQuery request, CancellationToken ct)\n    {\n        var x = 1;\n        return Task.FromResult(x);\n    }\n}");
        return fx;
    }

    private static string Git(string dir, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=T", "-c", "commit.gpgsign=false" }.Concat(args)) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, p.StandardError.ReadToEnd());
        return output;
    }

    private static void Commit(string dir, string author, string message, params string[] touch)
    {
        foreach (var file in touch) File.AppendAllText(Path.Combine(dir, file), "\n// " + message);
        Git(dir, "add", "-A");
        Git(dir, "-c", $"user.email={author}", "commit", "-q", "-m", message, "--author", $"{author} <{author}>");
    }

    private static HotspotReport Report(string root, string since = "10 years ago") =>
        HotspotAnalyzer.Analyze(Analyzer.Analyze(root, AnalysisMode.Text), since);

    [Fact]
    public void Churn_CountsDistinctCommitsAndAuthorsAcrossTheSlicesFiles()
    {
        using var fx = Solution("hotspots-git");
        Git(fx.Root, "init", "-q");
        Commit(fx.Root, "a@x.io", "initial", "App/Order.cs", "App/OrderHandler.cs", "App/Ping.cs", "App/App.csproj");
        Commit(fx.Root, "b@x.io", "touches handler and validator together", "App/OrderHandler.cs", "App/Order.cs");
        Commit(fx.Root, "a@x.io", "handler only", "App/OrderHandler.cs");
        Commit(fx.Root, "c@x.io", "unrelated file", "App/App.csproj");

        var report = Report(fx.Root);

        Assert.Equal(HotspotReport.SourceGit, report.ChurnSource);
        Assert.Equal(4, report.CommitsRead);
        var order = report.Hotspots.Single(h => h.Request == "PlaceOrderCommand");
        // The commit touching the handler and the validator counts once.
        Assert.Equal((3, 2), (order.Commits, order.Authors));
        Assert.Equal(["App/Order.cs", "App/OrderHandler.cs"], order.Files);
        var ping = report.Hotspots.Single(h => h.Request == "PingQuery");
        Assert.Equal((1, 1, 8L), (ping.Commits, ping.Authors, ping.Score));
        Assert.Equal(order.HandlerLines * 3L, order.Score);
        Assert.Equal(report.Hotspots.OrderByDescending(h => h.Score).Select(h => h.Request), report.Hotspots.Select(h => h.Request));
    }

    [Fact]
    public void Churn_IsLimitedToTheScannedFolderAndTheWindow()
    {
        using var fx = new HardeningFixture("hotspots-subfolder");
        Git(fx.Root, "init", "-q");
        var scanned = Path.Combine(fx.Root, "services", "orders");
        Directory.CreateDirectory(scanned);
        using var inner = Solution("hotspots-subfolder-inner");
        foreach (var file in Directory.GetFiles(inner.Root, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(scanned, Path.GetRelativePath(inner.Root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        File.WriteAllText(Path.Combine(fx.Root, "README.md"), "x");
        Git(fx.Root, "add", "-A");
        Git(fx.Root, "-c", "user.email=a@x.io", "commit", "-q", "-m", "init");
        File.AppendAllText(Path.Combine(scanned, "App", "Ping.cs"), "\n// edit");
        Commit(fx.Root, "a@x.io", "second", "README.md");

        var report = Report(scanned);

        // The README-only commit is outside the scanned folder: 2 commits (init, Ping edit), not 3. Paths are relative to the folder.
        Assert.Equal(2, report.CommitsRead);
        Assert.Equal(2, report.Hotspots.Single(h => h.Request == "PingQuery").Commits);
        Assert.Equal(1, report.Hotspots.Single(h => h.Request == "PlaceOrderCommand").Commits);
        Assert.Equal(0, Report(scanned, "2099-01-01").CommitsRead);
    }

    [Fact]
    public void NoGit_RanksBySizeWithAReason()
    {
        using var fx = Solution("hotspots-nogit");

        var report = Report(fx.Root);

        Assert.Equal(HotspotReport.SourceUnavailable, report.ChurnSource);
        Assert.Contains("not inside a git repository", report.Reason);
        Assert.All(report.Hotspots, h => Assert.Null(h.Commits));
        Assert.Equal(["PingQuery", "PlaceOrderCommand"], report.Hotspots.Select(h => h.Request));
        Assert.Contains("Git history is unavailable", HotspotReportGenerator.GenerateMarkdown(report));
        var json = JsonNode.Parse(HotspotReportGenerator.GenerateJson(report))!;
        Assert.Equal("unavailable", json["churnSource"]!.GetValue<string>());
        Assert.Null(json["hotspots"]![0]!["commits"]);
    }

    [Fact]
    public void GitThatCannotRun_IsReportedNotThrown()
    {
        using var fx = Solution("hotspots-broken");
        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        var report = HotspotAnalyzer.Analyze(result, "1 year ago", (_, _) => new GitChurnResult(null, "git is not installed or not on PATH"));

        Assert.Equal("git is not installed or not on PATH", report.Reason);
        Assert.Equal(2, report.Hotspots.Count);
    }

    [Fact]
    public void ShallowClone_UsesFetchedHistoryAndSaysSo()
    {
        using var fx = Solution("hotspots-shallow-source");
        Git(fx.Root, "init", "-q");
        Commit(fx.Root, "a@x.io", "one", "App/Ping.cs", "App/Order.cs", "App/OrderHandler.cs", "App/App.csproj");
        Commit(fx.Root, "a@x.io", "two", "App/Ping.cs");
        Commit(fx.Root, "b@x.io", "three", "App/Ping.cs");
        var clone = Path.Combine(Path.GetTempPath(), $"cqrslens-hardening-hotspots-clone-{Guid.NewGuid():N}");
        try
        {
            Git(Path.GetTempPath(), "clone", "-q", "--depth", "2", "file://" + fx.Root, clone);

            var report = Report(clone);

            Assert.True(report.Shallow);
            Assert.Equal(HotspotReport.SourceGit, report.ChurnSource);
            Assert.Equal(2, report.Hotspots.Single(h => h.Request == "PingQuery").Commits);
            Assert.Contains("shallow clone", HotspotReportGenerator.GenerateMarkdown(report));
            Assert.True(JsonNode.Parse(HotspotReportGenerator.GenerateJson(report))!["shallow"]!.GetValue<bool>());
        }
        finally { try { ForceDelete(clone); } catch { /* best effort */ } }
    }

    private static void ForceDelete(string dir)
    {
        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(dir, recursive: true);
    }

    [Theory]
    [InlineData("6 months ago", true)]
    [InlineData("2026-01-01", true)]
    [InlineData("--output=/tmp/x", false)]
    [InlineData("1 week ago; rm -rf /", false)]
    [InlineData("", false)]
    public void SinceValues_AreValidated(string since, bool valid) => Assert.Equal(valid, HotspotAnalyzer.IsValidSince(since));

    [Fact]
    public void Cli_RunsHotspotsAndRejectsBadCombinations()
    {
        using var fx = Solution("hotspots-cli");
        Git(fx.Root, "init", "-q");
        Commit(fx.Root, "a@x.io", "init", "App/Ping.cs", "App/Order.cs", "App/OrderHandler.cs", "App/App.csproj");

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = CliRunner.Run(["--hotspots", fx.Root, "--since", "10 years ago", "--format", "md", "--no-banner"], stdout, stderr);

        Assert.Equal(0, exit);
        Assert.Contains("| PingQuery | 8 | 1 | 1 | 8 |", stdout.ToString());

        Assert.Equal(ExitCodes.Usage, CliRunner.Run([fx.Root, "--since", "1 year ago"], new StringWriter(), new StringWriter()));
        Assert.Equal(ExitCodes.Usage, CliRunner.Run([fx.Root, "--hotspots", "--since", "--output=x"], new StringWriter(), new StringWriter()));
        Assert.Equal(ExitCodes.Usage, CliRunner.Run([fx.Root, "--hotspots", "--impact", "X"], new StringWriter(), new StringWriter()));
        Assert.Equal(ExitCodes.Usage, CliRunner.Run([fx.Root, "--hotspots", "--format", "html"], new StringWriter(), new StringWriter()));
    }
}
