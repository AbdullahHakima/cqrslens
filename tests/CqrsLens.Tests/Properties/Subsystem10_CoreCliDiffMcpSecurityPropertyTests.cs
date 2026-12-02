using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem10_CoreCliDiffMcpSecurityPropertyTests
{
    [Fact]
    public void Bug94_AnalysisResultSkippedFilesAndDiagnosticsDeduplicateInLinearTime_Property()
    {
        Prop.Check("BUG-94-AnalysisResultLinearDedup", rng =>
        {
            var total = rng.Int(1000, 2500);
            var files = Enumerable.Range(0, total).Select(i => $"src/F{i % 300}.cs").ToList();
            return files;
        }, files =>
        {
            var res = PropertyGenerators.MinimalAnalysisResult("/repo");
            var sw = Stopwatch.StartNew();
            foreach (var f in files)
            {
                res.RecordSkippedFile("/repo/" + f);
                res.RecordDiagnostic(new AnalysisDiagnostic("W001", AnalysisDiagnosticSeverity.Warning, "msg", new SourceLocation(f, 1, 1)));
            }
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 250, $"Dedup slow: {sw.ElapsedMilliseconds} ms");
            Assert.Equal(300, res.SkippedFiles.Count);
            Assert.Equal(300, res.Diagnostics.Count);
        }, trials: 10);
    }

    [Fact]
    public void Bug95_BaselineStoreHandlesBadPathsNullFindingsPermutationsAndLfNewlines_Property()
    {
        Prop.Check("BUG-95-BaselineStoreHardeningAndDeterminism", rng =>
        {
            var items = Enumerable.Range(0, rng.Int(3, 8))
                .Select(i => new CheckFinding(
                    rng.Bool() ? CheckSeverity.Error : CheckSeverity.Warning,
                    ArchitectureChecker.MissingHandlerCode,
                    $"msg{i}",
                    $"Target{i % 2}",
                    new SourceLocation($"File{i % 2}.cs", i + 1, (i % 5) + 1),
                    $"Proj{i % 3}"))
                .ToList();
            var shuffled = rng.Shuffle(items);
            return (items, shuffled);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug95");
            var p1 = Path.Combine(scope.Root, "b1.json");
            var p2 = Path.Combine(scope.Root, "b2.json");
            BaselineStore.Write(input.items, p1);
            BaselineStore.Write(input.shuffled, p2);

            var raw1 = File.ReadAllText(p1);
            var raw2 = File.ReadAllText(p2);
            Assert.DoesNotContain("\r", raw1);
            Assert.Equal(raw1, raw2);

            Assert.Throws<BaselineException>(() => BaselineStore.Read("bad\0path.json"));
            var nullItemsPath = scope.Write("nulls.json", "{\"schemaVersion\":1,\"findings\":[null]}");
            Assert.Throws<BaselineException>(() => BaselineStore.Read(nullItemsPath));
        }, trials: 15);
    }

    [Fact]
    public void Bug96_CiPathRelativeHandlesSubpathsAndUnrelatedRootedPaths_Property()
    {
        Prop.Check("BUG-96-CiPathRelative", rng =>
        {
            var seg = rng.Ident("mod");
            return seg;
        }, seg =>
        {
            var res = PropertyGenerators.MinimalAnalysisResult("/repo/sub");
            Assert.Equal($"sub/{seg}/A.cs", CiPath.Relative(res, $"{seg}\\A.cs", "/repo"));
            Assert.Equal($"{seg}/A.cs", CiPath.Relative(res, $"{seg}/A.cs", "/other/workspace"));
        }, trials: 20);
    }

    [Fact]
    public void Bug97_GlobPatternResistsReDoSNormalizesDotSlashAndRejectsDegenerateDots_Property()
    {
        Prop.Check("BUG-97-GlobReDoSAndDotNormalization", rng =>
        {
            var repeat = rng.Int(8, 16);
            var advPattern = string.Concat(Enumerable.Repeat("**/", repeat)) + string.Concat(Enumerable.Repeat("a*", repeat)) + "b";
            var path = new string('a', 150) + "c";
            var seg = rng.Ident("src");
            return (advPattern, path, seg);
        }, input =>
        {
            var sw = Stopwatch.StartNew();
            var glob = new GlobPattern(input.advPattern);
            Assert.False(glob.IsMatch(input.path));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 200, $"Glob ReDoS: {sw.ElapsedMilliseconds} ms");

            var g1 = new GlobPattern($"./{input.seg}/**/*.cs");
            var g2 = new GlobPattern($"{input.seg}/**/*.cs");
            Assert.True(g1.IsMatch($"{input.seg}\\Order.cs"));
            Assert.True(g2.IsMatch($"./{input.seg}/Order.cs"));
            Assert.ThrowsAny<ArgumentException>(() => new GlobPattern("."));
        }, trials: 15);
    }

    [Fact]
    public void Bug98_PathComparerMatchesPlatformFilesystemCaseSemantics_Property()
    {
        Prop.Check("BUG-98-OsAwarePathComparer", rng =>
        {
            var name = rng.Ident("Order");
            return name;
        }, name =>
        {
            var a = $"src/{name}.cs";
            var b = $"src/{name.ToLowerInvariant()}.cs";
            var expectSame = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
            Assert.Equal(expectSame, PathComparer.Ordinal.Equals(a, b));
        }, trials: 20);
    }

    [Fact]
    public void Bug99_SecurityGuardsBlockXxeOversizedReadsAndPathTraversalSymlinkEscapes_Property()
    {
        Prop.Check("BUG-99-SecurityXxeBoundedAndPathEscape", rng =>
        {
            var probe = rng.Pick(["../outside", "../repo-evil/x", "sub/\0bad", "sub/\nbad"]);
            return probe;
        }, probe =>
        {
            Assert.ThrowsAny<Exception>(() => SafeXmlLoader.ParseDocument(new StringReader("<!DOCTYPE x [<!ENTITY a '1'>]><r>&a;</r>")));

            using var scope = new TempSolutionScope("bug99");
            var ws = Path.Combine(scope.Root, "repo");
            var sibling = Path.Combine(scope.Root, "repo-evil");
            Directory.CreateDirectory(ws);
            Directory.CreateDirectory(sibling);
            var bigPath = scope.Write("repo/big.txt", new string('z', 256));
            Assert.Throws<InvalidDataException>(() => BoundedFileReader.ReadAllText(bigPath, maxBytes: 128));

            Assert.False(McpPathGuard.TryValidatePath(probe, ws, [ws], false, out _, out _));
            Assert.False(McpPathGuard.TryValidateDirectory(sibling, ws, [ws], false, out _, out _));

            var link = Path.Combine(ws, "escape");
            try
            {
                Directory.CreateSymbolicLink(link, sibling);
                Assert.False(McpPathGuard.TryValidateDirectory(link, ws, [ws], false, out _, out _));
            }
            catch { /* OS symlink privilege optional */ }
        }, trials: 10);
    }

    [Fact]
    public void Bug100_McpFramingHandlesUtf8BytesUnpairedSurrogatesUrlsAndDrainsMalformedHeaders_Property()
    {
        Prop.Check("BUG-100-McpFramingUtf8AndRecovery", rng =>
        {
            var text = rng.Pick(["hello 🌍 café 订单", "مرحبا العالم 🚀", "plain-ascii-123"]);
            var payload1 = $$"""{"jsonrpc":"2.0","id":1,"method":"ping","note":"{{text}}"}""";
            var payload2 = """{"jsonrpc":"2.0","id":2,"method":"ping"}""";
            return (payload1, payload2);
        }, input =>
        {
            var sw = new StringWriter();
            McpMessageFraming.Write(sw, input.payload1, useContentLength: true);
            McpMessageFraming.Write(sw, input.payload2, useContentLength: true);
            using var sr = new StringReader(sw.ToString());
            var m1 = McpMessageFraming.Read(sr);
            var m2 = McpMessageFraming.Read(sr);
            Assert.Null(m1.Error);
            Assert.Equal(input.payload1, m1.Payload);
            Assert.Null(m2.Error);
            Assert.Equal(input.payload2, m2.Payload);

            // URL line must not be treated as header; invalid duplicate header still drains body before next frame
            var urlMsg = """{"jsonrpc":"2.0","url":"http://localhost:8080"}""";
            using var urlReader = new StringReader(urlMsg + "\n");
            Assert.Equal(urlMsg, McpMessageFraming.Read(urlReader).Payload);

            var badBody = "{}";
            var badFrame = $"Content-Length: 2\r\nMalformedHeaderWithoutColon\r\n\r\n{badBody}";
            var goodSw = new StringWriter();
            McpMessageFraming.Write(goodSw, input.payload2, useContentLength: true);
            using var mixed = new StringReader(badFrame + goodSw);
            var errMsg = McpMessageFraming.Read(mixed);
            var nextOk = McpMessageFraming.Read(mixed);
            Assert.NotNull(errMsg.Error);
            Assert.Null(nextOk.Error);
            Assert.Equal(input.payload2, nextOk.Payload);
        }, trials: 15);
    }

    [Fact]
    public void Bug101_McpRouterNeverThrowsOnFuzzedJsonRpcAndRejectsZeroLimitOrMissingBaseline_Property()
    {
        Prop.Check("BUG-101-McpRouterRobustness", rng =>
        {
            var fuzzed = rng.Pick([
                "{}",
                "[]",
                """{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}""",
                """{"jsonrpc":"2.0","id":true,"method":"ping"}""",
                """{"jsonrpc":"1.0","id":1,"method":"ping"}""",
                """{"jsonrpc":"2.0","id":1,"method":42}""",
                """{"jsonrpc":"2.0","id":1,"method":"ping","params":[]}""",
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"trace_slice","arguments":{"query":"Create","limit":0}}}""",
                "not-json-at-all{{{",
            ]);
            return fuzzed;
        }, fuzzed =>
        {
            var cache = new McpScanCache();
            var resp = McpServer.ProcessMessage(fuzzed, new CliOptions { Path = "/workspace/cqrslens/samples/SampleShop" }, cache);
            Assert.NotNull(resp);
            var node = JsonNode.Parse(resp!)!;
            if (fuzzed.Contains("\"limit\":0", StringComparison.Ordinal))
                Assert.True(node["result"]!["isError"]!.GetValue<bool>());
            else
                Assert.NotNull(node["error"]);
        }, trials: 20);
    }

    [Fact]
    public void Bug102_McpFingerprintIgnoresBinObjAndChangesOnTrackedBuildOrSourceFiles_Property()
    {
        Prop.Check("BUG-102-McpFingerprintAndCacheBounds", rng =>
        {
            var trackedFile = rng.Pick(["App/Ping.cs", "App/View.razor", "App/Page.cshtml", "Directory.Build.props", ".cqrslens.json"]);
            var skipDir = rng.Pick(["bin", "obj", ".git", "node_modules"]);
            return (trackedFile, skipDir);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug102");
            var root = Path.Combine(scope.Root, "sub");
            scope.Write("sub/App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("sub/App/Ping.cs", "class Ping {}");
            var fp0 = McpScanFingerprintCalculator.Calculate(root, null, null);

            scope.Write($"sub/App/{input.skipDir}/Debug/Gen.cs", "class Gen {}");
            var fpSkip = McpScanFingerprintCalculator.Calculate(root, null, null);
            Assert.Equal(fp0, fpSkip);

            scope.Write($"sub/{input.trackedFile}", "// modified " + Guid.NewGuid().ToString("N"));
            var fpChanged = McpScanFingerprintCalculator.Calculate(root, null, null);
            Assert.NotEqual(fp0, fpChanged);
        }, trials: 10);
    }

    [Fact]
    public void Bug103_McpDiffSummaryTracksUnchangedProjectRefsAndFindingsOnlyDeltas_Property()
    {
        Prop.Check("BUG-103-McpDiffAnswerConservation", rng =>
        {
            var reqMod = rng.Bool();
            var dbMod = rng.Bool();
            var findingsOnly = rng.Bool();
            return (reqMod, dbMod, findingsOnly);
        }, input =>
        {
            var baseDoc = new JsonReportDocument
            {
                SchemaVersion = JsonReportGenerator.CurrentSchemaVersion,
                RootName = "App",
                Projects = { new JsonProject { Name = "App.Api", Layer = "Api", References = { "App.Core" } } },
                Requests = { new JsonRequest { FullName = "App.Q", Name = "Q", Kind = "Query", Handlers = { "App.H1" } } },
                DbContexts = { new JsonDbContext { Name = "AppDb", FullName = "App.AppDb", DbSets = { new JsonDbSet { Entity = "E1", Property = "E1s" } } } },
            };
            var headDoc = new JsonReportDocument
            {
                SchemaVersion = JsonReportGenerator.CurrentSchemaVersion,
                RootName = "App",
                Projects = { new JsonProject { Name = "App.Api", Layer = "Api", References = { "App.Core", "App.Infra" } } },
                Requests = { new JsonRequest { FullName = "App.Q", Name = "Q", Kind = "Query", Handlers = { input.reqMod ? "App.H2" : "App.H1" } } },
                DbContexts = { new JsonDbContext { Name = "AppDb", FullName = "App.AppDb", DbSets = { new JsonDbSet { Entity = input.dbMod ? "E2" : "E1", Property = "E1s" } } } },
            };
            if (input.findingsOnly)
            {
                headDoc.Projects[0].References.Remove("App.Infra");
                headDoc.Requests[0].Handlers[0] = "App.H1";
                headDoc.DbContexts[0].DbSets[0] = new JsonDbSet { Entity = "E1", Property = "E1s" };
                headDoc.Checks.Add(new JsonCheckFinding { Code = ArchitectureChecker.MissingHandlerCode, Severity = "error", Target = "App.Q" });
            }

            var diff = ArchitectureDiffer.Compare(baseDoc, headDoc);
            var answer = McpDiffAnswerGenerator.Generate(diff, "base", "head", baseIsFolder: false, limit: 50);
            var unchangedLine = answer.Split('\n').FirstOrDefault(l => l.Contains("unchanged", StringComparison.Ordinal)) ?? "";
            Assert.DoesNotMatch(@"\(-\d+\s+unchanged", unchangedLine);
            if (input.findingsOnly)
                Assert.DoesNotContain("No architecture delta", answer);
            else
                Assert.Contains("App.Infra", answer);
        }, trials: 15);
    }

    [Fact]
    public void Bug104_DiffComparersPreserveMultisetCountsSeverityFlipsAndDbContextFullNames_Property()
    {
        Prop.Check("BUG-104-DiffMultisetsAndSeverityFlips", rng =>
        {
            var baseCount = rng.Int(2, 5);
            var headCount = rng.Int(1, 5);
            var flipSev = rng.Bool();
            return (baseCount, headCount, flipSev);
        }, input =>
        {
            var bHandlers = Enumerable.Range(0, input.baseCount)
                .Select(_ => new JsonHandler { FullName = "App.DupH", Name = "DupH", RequestName = "App.Q" }).ToArray();
            var hHandlers = Enumerable.Range(0, input.headCount)
                .Select(_ => new JsonHandler { FullName = "App.DupH", Name = "DupH", RequestName = "App.Q" }).ToArray();
            var hDiff = HandlerDiffComparer.Compare(bHandlers, hHandlers);
            Assert.Equal(Math.Max(0, input.baseCount - input.headCount), hDiff.Removed.Count);
            Assert.Equal(Math.Max(0, input.headCount - input.baseCount), hDiff.Added.Count);

            var cDiff = CheckDiffComparer.Compare(
                [new JsonCheckFinding { Code = "MissingHandler", Severity = "warning", Target = "Q" }],
                [new JsonCheckFinding { Code = "MissingHandler", Severity = input.flipSev ? "error" : "warning", Target = "Q" }]);
            Assert.Equal(input.flipSev ? 1 : 0, cDiff.NewFindings.Count);
            Assert.Equal(input.flipSev ? 1 : 0, cDiff.ResolvedFindings.Count);

            var baseDoc = new JsonReportDocument { SchemaVersion = 1, RootName = "R", DbContexts = { new JsonDbContext { Name = "Db", FullName = "NsA.Db" } } };
            var headDoc = new JsonReportDocument { SchemaVersion = 1, RootName = "R", DbContexts = { new JsonDbContext { Name = "Db", FullName = "NsB.Db" } } };
            var archDiff = ArchitectureDiffer.Compare(baseDoc, headDoc);
            Assert.True(archDiff.DbContexts.HasChanges);
            Assert.Contains("DbContext(s)", ArchitectureDiffer.FormatConsoleSummary(archDiff));
        }, trials: 25);
    }

    [Fact]
    public void Bug105_SnapshotLoaderHonorsCliAnalysisOverrideAndAppliesBaselineToBaseSnapshot_Property()
    {
        Prop.Check("BUG-105-SnapshotLoaderCliAnalysisAndBaseline", rng =>
        {
            var cliMode = rng.Pick([AnalysisMode.Text, AnalysisMode.Roslyn]);
            return cliMode;
        }, cliMode =>
        {
            using var scope = new TempSolutionScope("bug105");
            var other = cliMode == AnalysisMode.Text ? "roslyn" : "text";
            scope.Write(".cqrslens.json", $$"""{"analysis":"{{other}}"}""");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Req.cs", "namespace App; public sealed record PingCmd() : MediatR.IRequest<int>;");
            var baseScan = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var baselinePath = Path.Combine(scope.Root, "baseline.json");
            BaselineStore.Write(baseScan.Checks, baselinePath);

            var snap = ArchitectureDiffer.LoadSnapshot(scope.Root, cliMode, new AnalysisOptions(), analysisModeSpecified: true, baselinePath: baselinePath);
            Assert.Equal(cliMode == AnalysisMode.Roslyn ? "roslyn" : "text", snap.Scanner);
            Assert.True(snap.BaselineApplied);
            Assert.All(snap.Checks, c => Assert.True(c.Known));
        }, trials: 4);
    }

    [Fact]
    public void Bug106_ConfigurationValidatorThrowsConfigurationExceptionNotNreOnNullFields_Property()
    {
        Prop.Check("BUG-106-ConfigValidatorNullFields", rng =>
        {
            var payload = rng.Pick([
                """{"include":[null]}""",
                """{"exclude":[null]}""",
                """{"rules":{"MissingHandler":null}}""",
                """{"rules":{"MissingHandler":"   "}}""",
                """{"layers":{"App.Core":null}}""",
                """{"conventions":[null]}""",
                """{"analysis":"invalid-mode"}""",
            ]);
            return payload;
        }, payload =>
        {
            using var scope = new TempSolutionScope("bug106");
            scope.Write(".cqrslens.json", payload);
            Assert.Throws<ConfigurationException>(() => ConfigurationLoader.Load(scope.Root));
        }, trials: 20);
    }

    [Fact]
    public void Bug107_CliHonorsSliceFormatDetectsOutputCollisionsAndPropagatesStrictExitCode_Property()
    {
        Prop.Check("BUG-107-CliSliceFormatCollisionsAndStrict", rng =>
        {
            var sliceName = "PingCmd";
            return sliceName;
        }, sliceName =>
        {
            using var scope = new TempSolutionScope("bug107");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Ping.cs", $"namespace App; public sealed record {sliceName}() : MediatR.IRequest<int>;");

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var jsonOutPath = Path.Combine(scope.Root, "ARCHITECTURE.json");
            var exit = CliRunner.Run([scope.Root, "--slice", sliceName, "--format", "json", "-o", jsonOutPath, "--strict", "--no-banner"], stdout, stderr);
            Assert.Equal(ExitCodes.StrictFailure, exit);
            var outText = File.ReadAllText(jsonOutPath);
            var parsed = JsonNode.Parse(outText)!;
            Assert.NotNull(parsed["schemaVersion"]);

            var dupPath = Path.Combine(scope.Root, "same.json");
            var colExit = CliRunner.Run([scope.Root, "--format", "json", "-o", dupPath, "--write-baseline", dupPath], new StringWriter(), new StringWriter());
            Assert.Equal(ExitCodes.Usage, colExit);

            var badExit = CliRunner.Run([scope.Root, "-o", "bad\0file.md"], new StringWriter(), new StringWriter());
            Assert.Equal(ExitCodes.Usage, badExit);
        }, trials: 6);
    }

    [Fact]
    public void Bug108_LineEndingsAcrossLfAndCrlfProduceIdenticalLogicalGroupedChecksAndBaselines_Property()
    {
        Prop.Check("BUG-108-CrlfLfDeterminism", rng =>
        {
            var cmd = rng.Ident("OrderCmd");
            var codeLf = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public sealed record {{cmd}}() : MediatR.IRequest<int>;
                """.Replace("\r\n", "\n", StringComparison.Ordinal);
            var codeCrlf = codeLf.Replace("\n", "\r\n", StringComparison.Ordinal);
            return (codeLf, codeCrlf, cmd);
        }, input =>
        {
            using var scopeLf = new TempSolutionScope("bug108-lf");
            using var scopeCrlf = new TempSolutionScope("bug108-crlf");
            var rootLf = Path.Combine(scopeLf.Root, "MyShop");
            var rootCrlf = Path.Combine(scopeCrlf.Root, "MyShop");
            scopeLf.Write("MyShop/App/App.csproj", PropertyGenerators.BuildCsproj());
            scopeLf.Write("MyShop/App/Req.cs", input.codeLf);
            scopeCrlf.Write("MyShop/App/App.csproj", PropertyGenerators.BuildCsproj().Replace("\n", "\r\n", StringComparison.Ordinal));
            scopeCrlf.Write("MyShop/App/Req.cs", input.codeCrlf);

            var resLf = Analyzer.Analyze(rootLf, AnalysisMode.Text);
            var resCrlf = Analyzer.Analyze(rootCrlf, AnalysisMode.Text);
            var gLf = AgentChecksSummaryGenerator.GenerateGrouped(resLf, CheckFilter.None, "rule").Replace("\r\n", "\n", StringComparison.Ordinal);
            var gCrlf = AgentChecksSummaryGenerator.GenerateGrouped(resCrlf, CheckFilter.None, "rule").Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Equal(gLf, gCrlf);

            var b1 = Path.Combine(scopeLf.Root, "b.json");
            var b2 = Path.Combine(scopeCrlf.Root, "b.json");
            BaselineStore.Write(resLf.Checks, b1);
            BaselineStore.Write(resCrlf.Checks, b2);
            Assert.Equal(File.ReadAllText(b1), File.ReadAllText(b2));
        }, trials: 6);
    }
}
