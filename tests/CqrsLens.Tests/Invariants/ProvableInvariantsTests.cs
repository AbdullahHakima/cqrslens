using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using CqrsLens.Tests.Properties;
using Xunit;

namespace CqrsLens.Tests.Invariants;

/// <summary>
/// Property-based and structural verification of the 23 formally provable invariants (INV-1.1 .. INV-7.7)
/// across lexing, security guards, graph algorithms, diff conservation, agent verification, and SVG layout.
/// </summary>
public sealed class ProvableInvariantsTests
{
    private static readonly HashSet<string> ReservedMermaidIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "end", "graph", "subgraph", "style", "class", "classdef", "linkstyle", "flowchart", "click", "call",
    };

    private static string CreateMinimalCqrsSource(string ns = "Shop.App", string suffix = "A")
        => PropertyGenerators.CoreContracts + $$"""

            namespace {{ns}}
            {
                public sealed record PingCmd{{suffix}}(int Id) : MediatR.IRequest<int>;
                public sealed class PingHandler{{suffix}} : MediatR.IRequestHandler<PingCmd{{suffix}}, int>
                {
                    public Task<int> Handle(PingCmd{{suffix}} req, CancellationToken ct) => Task.FromResult(req.Id);
                }
            }
            """;

    private static (double W, double H, XDocument Doc) ParseSvg(string htmlOrSvg)
    {
        var start = htmlOrSvg.IndexOf("<svg ", StringComparison.Ordinal);
        var end = htmlOrSvg.IndexOf("</svg>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"Missing <svg> wrapper in:\n{htmlOrSvg}");
        var svgXml = htmlOrSvg[start..(end + "</svg>".Length)];
        var doc = XDocument.Parse(svgXml, LoadOptions.PreserveWhitespace);
        var root = doc.Root!;
        var vb = (root.Attribute("viewBox")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, vb.Length);
        var w = double.Parse(vb[2], CultureInfo.InvariantCulture);
        var h = double.Parse(vb[3], CultureInfo.InvariantCulture);
        return (w, h, doc);
    }

    private static double AttrDouble(XElement el, string name)
        => double.Parse(el.Attribute(name)!.Value, CultureInfo.InvariantCulture);

    private static bool RectsOverlap((double X, double Y, double W, double H) a, (double X, double Y, double W, double H) b, double eps = 0.01)
        => a.X + a.W - eps > b.X && b.X + b.W - eps > a.X &&
           a.Y + a.H - eps > b.Y && b.Y + b.H - eps > a.Y;

    // -------------------------------------------------------------------------
    // Category 1: SourceMask & SourceLocation
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv1_1_SourceMaskPreservesLengthAndOutOfBoundsAreNonCode()
    {
        Prop.Check("INV-1.1-SourceMaskBounds", rng =>
        {
            var sb = new StringBuilder();
            var lines = rng.Int(2, 10);
            for (var i = 0; i < lines; i++)
            {
                sb.AppendLine(rng.Pick([
                    "public class Foo { }",
                    "// comment \"unclosed",
                    "/* block * / still comment */ int x = 1;",
                    "var s = @\"verbatim \"\"quote\"\"\";",
                    "var r = \"\"\"\n  raw content\n\"\"\";",
                    "var p = $\"{1 + 2}\";",
                    "#if false\nclass Dead { }\n#endif\nclass Live { }",
                    "'\"' + '\\''",
                ]));
            }
            return sb.ToString();
        }, code =>
        {
            var mask = SourceMask.Build(code);
            Assert.False(mask.IsCode(-1));
            Assert.False(mask.IsCode(code.Length));
            Assert.False(mask.IsCode(code.Length + 100));
            Assert.Equal(code.Length, mask.CodeOnly(0, code.Length).Length);
            Assert.Equal("", mask.CodeOnly(code.Length, 0));

            for (var i = 0; i < code.Length; i++)
            {
                var maskedChar = mask.CodeOnly(i, 1)[0];
                if (!mask.IsCode(i))
                {
                    Assert.Equal(' ', maskedChar);
                }
                else
                {
                    Assert.Equal(code[i], maskedChar);
                }
            }
        }, trials: 30, shrink: Prop.ShrinkString);
    }

    [Fact]
    public void Inv1_2_SourceMaskTerminatesOnArbitrarilyDeepInterpolationsAndMalformedInputs()
    {
        Prop.Check("INV-1.2-SourceMaskTermination", rng =>
        {
            var depth = rng.Int(1, 32);
            var sb = new StringBuilder();
            for (var d = 0; d < depth; d++)
            {
                sb.Append(rng.Int(0, 3) switch
                {
                    0 => "$\"pre{",
                    1 => "$@\"pre{",
                    2 => "$\"\"\"{",
                    _ => "({(1 + ",
                });
            }
            sb.Append(rng.Pick(["42", "\"unclosed", "/* unclosed", "\\\\", "#if X\n1", "\"\"\"\"{"]));
            if (rng.Bool())
            {
                for (var d = depth - 1; d >= 0; d--)
                    sb.Append("}\"");
            }
            return sb.ToString();
        }, code =>
        {
            var sw = Stopwatch.StartNew();
            var mask = SourceMask.Build(code);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 250, $"SourceMask took {sw.ElapsedMilliseconds} ms on len={code.Length}");
            Assert.Equal(code.Length, mask.CodeOnly(0, code.Length).Length);
        }, trials: 25);
    }

    [Fact]
    public void Inv1_3_SourceLocationCreateIsLineColBijectionForLfCrLfAndNullOutsideBounds()
    {
        Prop.Check("INV-1.3-SourceLocationBijection", rng =>
        {
            var lines = rng.Int(1, 12);
            var sb = new StringBuilder();
            for (var l = 0; l < lines; l++)
            {
                if (l > 0) sb.Append(rng.Bool() ? "\r\n" : "\n");
                var len = rng.Int(0, 14);
                for (var c = 0; c < len; c++)
                    sb.Append(rng.Pick(["a", "b", " ", "\t", "é", "😀"]));
            }
            return sb.ToString();
        }, content =>
        {
            Assert.Null(SourceLocation.Create("sub/A.cs", "", content, -1));
            Assert.Null(SourceLocation.Create("sub/A.cs", "", content, content.Length + 1));

            var seenPairs = new HashSet<(int Line, int Col)>();
            for (var idx = 0; idx <= content.Length; idx++)
            {
                var loc = SourceLocation.Create("/repo/sub/A.cs", "/repo", content, idx);
                Assert.NotNull(loc);
                Assert.True(loc!.Line >= 1 && loc.Column >= 1);
                Assert.Equal("sub/A.cs", loc.File);
                Assert.True(seenPairs.Add((loc.Line, loc.Column)), $"Duplicate (Line, Col) at idx={idx}");
            }

            var endLoc = SourceLocation.Create("/repo/sub/A.cs", "/repo", content, content.Length)!;
            var expectedLines = 1 + content.Count(c => c == '\n');
            Assert.Equal(expectedLines, endLoc.Line);
        }, trials: 30, shrink: Prop.ShrinkString);
    }

    // -------------------------------------------------------------------------
    // Category 2: Globs, Filters & Security Guards
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv2_1_GlobPatternEvaluatesInLinearTimeWithoutBacktracking()
    {
        Prop.Check("INV-2.1-GlobLinearTime", rng =>
        {
            var segs = rng.Int(6, 18);
            var pat = string.Join("/", Enumerable.Repeat("a*a", segs)) + "*b";
            var path = new string('a', rng.Int(500, 4000));
            return (pat, path);
        }, input =>
        {
            var glob = new GlobPattern(input.pat);
            var sw = Stopwatch.StartNew();
            var matched = glob.IsMatch(input.path);
            sw.Stop();
            Assert.False(matched);
            Assert.True(sw.ElapsedMilliseconds < 100, $"Glob took {sw.ElapsedMilliseconds} ms");
        }, trials: 15);
    }

    [Fact]
    public void Inv2_2_SourcePathFilterExcludesDominateAndEmptyAllowsAll()
    {
        var openFilter = new SourcePathFilter();
        Prop.Check("INV-2.2-PathFilterLaws", rng =>
        {
            var seg1 = rng.Ident("Src");
            var seg2 = rng.Ident("Mod");
            var file = rng.Pick(["Cmd.cs", "Generated.g.cs", "Spec.Tests.cs"]);
            var path = $"{seg1}/{seg2}/{file}";
            string[] includes = rng.Bool() ? [$"{seg1}/**/*.cs"] : [];
            string[] excludes = rng.Bool() ? ["**/*.g.cs", "**/*.Tests.cs"] : ["nope/**"];
            return (path, includes, excludes);
        }, input =>
        {
            Assert.True(openFilter.IsIncluded(input.path));
            var excludeOnly = new SourcePathFilter(null, input.excludes);
            var combined = new SourcePathFilter(input.includes, input.excludes);
            if (!excludeOnly.IsIncluded(input.path))
                Assert.False(combined.IsIncluded(input.path));
        }, trials: 30);
    }

    [Fact]
    public void Inv2_3_BoundedFileReaderEnforcesExactByteBoundaryIncluding81920ChunkSize()
    {
        using var scope = new TempSolutionScope("inv23");
        int[] limits = [0, 1, 1024, 81920];
        foreach (var limit in limits)
        {
            var exactPath = scope.Write($"exact_{limit}.bin", "");
            File.WriteAllBytes(exactPath, Enumerable.Repeat((byte)'A', limit).ToArray());
            using (var ms = BoundedFileReader.ReadAllBytesStream(exactPath, limit))
            {
                Assert.Equal(limit, ms.Length);
            }

            var overPath = scope.Write($"over_{limit}.bin", "");
            File.WriteAllBytes(overPath, Enumerable.Repeat((byte)'B', limit + 1).ToArray());
            Assert.Throws<InvalidDataException>(() => BoundedFileReader.ReadAllBytesStream(overPath, limit));
        }
    }

    [Fact]
    public void Inv2_4_SafeXmlLoaderRejectsAllDtdAndXxeConstructs()
    {
        using var scope = new TempSolutionScope("inv24");
        Prop.Check("INV-2.4-SafeXmlNoDtd", rng =>
        {
            var entity = rng.Ident("xxe");
            var tag = rng.Ident("Root");
            return rng.Int(0, 2) switch
            {
                0 => $"<!DOCTYPE {tag} [<!ENTITY {entity} \"boom\">]><{tag}>&{entity};</{tag}>",
                1 => $"<!DOCTYPE {tag} SYSTEM \"file:///etc/passwd\"><{tag}/>",
                _ => $"<?xml version=\"1.0\"?><!DOCTYPE {tag}><{tag}>ok</{tag}>",
            };
        }, xml =>
        {
            Assert.ThrowsAny<XmlException>(() =>
            {
                using var sr = new StringReader(xml);
                SafeXmlLoader.ParseDocument(sr);
            });
            var p = scope.Write("xxe.xml", xml);
            Assert.ThrowsAny<XmlException>(() => SafeXmlLoader.LoadDocument(p));
        }, trials: 15);
    }

    [Fact]
    public void Inv2_5_McpPathGuardBlocksSiblingPrefixesAndBoundsSymlinkCycles()
    {
        using var scope = new TempSolutionScope("inv25");
        var repo = Directory.CreateDirectory(Path.Combine(scope.Root, "repo")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(scope.Root, "repo-evil")).FullName;
        var secret = Path.Combine(sibling, "secret.cs");
        File.WriteAllText(secret, "class Secret {}");

        Assert.False(McpPathGuard.TryValidatePath("../repo-evil/secret.cs", repo, [repo], allowExternalPaths: false, out _, out _));
        Assert.False(McpPathGuard.TryValidatePath(secret, repo, [repo], allowExternalPaths: false, out _, out _));

        // Symlink cycle inside repo must terminate without hanging and fail closed
        var linkA = Path.Combine(repo, "loopA");
        var linkB = Path.Combine(repo, "loopB");
        try
        {
            File.CreateSymbolicLink(linkA, linkB);
            File.CreateSymbolicLink(linkB, linkA);
            var ok = McpPathGuard.TryValidatePath("loopA/file.cs", repo, [repo], allowExternalPaths: false, out _, out _);
            Assert.False(ok);
        }
        catch (UnauthorizedAccessException) { /* symlink privilege disabled on host */ }
    }

    // -------------------------------------------------------------------------
    // Category 3: Inheritance, Graph Cycles & Architecture Proposal Graph
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv3_1_BothScannersTerminateOnCyclicGenericAndInterfaceInheritance()
    {
        Prop.Check("INV-3.1-CyclicInheritanceTermination", rng =>
        {
            var depth = rng.Int(2, 6);
            var sb = new StringBuilder(PropertyGenerators.CoreContracts);
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("namespace CycApp {");
            for (var i = 0; i < depth; i++)
            {
                var next = (i + 1) % depth;
                sb.AppendLine($"  public class Cyc{i}<T> : Cyc{next}<List<T>> {{ }}");
                sb.AppendLine($"  public interface ICyc{i} : ICyc{next} {{ }}");
            }
            sb.AppendLine("  public sealed record OkCmd : MediatR.IRequest<int>;");
            sb.AppendLine("  public sealed class OkHandler : MediatR.IRequestHandler<OkCmd, int> { public Task<int> Handle(OkCmd r, CancellationToken ct) => Task.FromResult(1); }");
            sb.AppendLine("}");
            return sb.ToString();
        }, code =>
        {
            using var scope = new TempSolutionScope("inv31");
            scope.Write("CycApp.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Cycle.cs", code);

            var textResult = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(textResult.Requests, r => r.Name == "OkCmd");

            var roslynResult = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
            Assert.Contains(roslynResult.Requests, r => r.Name == "OkCmd");
        }, trials: 4);
    }

    [Fact]
    public void Inv3_2_CycleChecksEmitCanonicalDeduplicatedFindingsWithoutCyclesPermsDuplication()
    {
        Prop.Check("INV-3.2-TarjanCanonicalCycleDedup", rng =>
        {
            var len = rng.Int(2, 4);
            var offset = rng.Int(0, len - 1);
            return (len, offset);
        }, input =>
        {
            AnalysisResult Build(int shift)
            {
                var r = PropertyGenerators.MinimalAnalysisResult();
                for (var i = 0; i < input.len; i++)
                {
                    var idx = (i + shift) % input.len;
                    var next = (idx + 1) % input.len;
                    r.Projects.Add(PropertyGenerators.MakeProject($"Proj{idx}", "Core", $"Proj{next}"));
                    r.ServiceCallEdges.Add(new ServiceCallEdge
                    {
                        From = $"App.Svc{idx}",
                        Via = $"App.ISvc{next}",
                        Method = "Go",
                        To = $"App.Svc{next}",
                        ProjectName = "Proj0",
                    });
                }
                return r;
            }

            var findingsA = ArchitectureChecker.RunChecks(Build(0));
            var findingsB = ArchitectureChecker.RunChecks(Build(input.offset));

            var projCycA = findingsA.Where(f => f.Code == ArchitectureChecker.CircularProjectDependencyCode).ToList();
            var projCycB = findingsB.Where(f => f.Code == ArchitectureChecker.CircularProjectDependencyCode).ToList();
            var svcCycA = findingsA.Where(f => f.Code == ArchitectureChecker.CircularServiceDependencyCode).ToList();
            var svcCycB = findingsB.Where(f => f.Code == ArchitectureChecker.CircularServiceDependencyCode).ToList();

            Assert.Single(projCycA);
            Assert.Equal(projCycA.Select(f => f.Message), projCycB.Select(f => f.Message));
            Assert.Single(svcCycA);
            Assert.Equal(svcCycA.Select(f => f.Message), svcCycB.Select(f => f.Message));
        }, trials: 12);
    }

    [Fact]
    public void Inv3_3_ProposalEvaluationTerminatesOnCyclesAndDoesNotMutateInputModel()
    {
        Prop.Check("INV-3.3-ProposalNonMutatingAndCycleSafe", rng =>
        {
            var res = PropertyGenerators.MinimalAnalysisResult();
            res.Projects.Add(PropertyGenerators.MakeProject("Shop.Domain", "Domain", "Shop.Application"));
            res.Projects.Add(PropertyGenerators.MakeProject("Shop.Application", "Application", "Shop.Domain"));
            res.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api", "Shop.Domain"));
            return res;
        }, res =>
        {
            var beforeDomainRefs = res.Projects.Single(p => p.Name == "Shop.Domain").ReferenceNames.ToArray();
            var eval = ArchitectureProposalEvaluator.Evaluate(
                res,
                Array.Empty<ArchitectureProposalProject>(),
                [new ArchitectureProposalReference("Shop.Domain", "Shop.Api", "add")]);
            Assert.Equal(beforeDomainRefs, res.Projects.Single(p => p.Name == "Shop.Domain").ReferenceNames);
            Assert.Contains(eval.Findings, f => f.Code == ArchitectureChecker.CircularProjectDependencyCode);
        }, trials: 8);
    }

    // -------------------------------------------------------------------------
    // Category 5: Diff Conservation & Baseline Closure
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv5_1_ArchitectureDiffConservesCountsAndIsReflexiveOnSameOrder()
    {
        Prop.Check("INV-5.1-DiffConservationAndReflexivity", rng =>
        {
            AnalysisResult MakeSet(int count, int seedOffset)
            {
                var r = PropertyGenerators.MinimalAnalysisResult();
                r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
                for (var i = 0; i < count; i++)
                {
                    if ((i + seedOffset) % 2 == 0)
                    {
                        var cmd = $"Cmd{i}";
                        r.Requests.Add(new CqrsRequest { Name = cmd, Namespace = "Shop.App", ResponseType = "int", ProjectName = "Shop.App" });
                        r.Handlers.Add(new HandlerInfo { Name = $"Handler{i}", Namespace = "Shop.App", RequestName = $"Shop.App.{cmd}", ProjectName = "Shop.App" });
                    }
                }
                r.Checks.AddRange(ArchitectureChecker.RunChecks(r));
                return r;
            }

            return (MakeSet(rng.Int(1, 6), 0), MakeSet(rng.Int(1, 6), 1));
        }, pair =>
        {
            var selfDiff = ArchitectureDiffer.Compare(pair.Item1, pair.Item1);
            Assert.False(selfDiff.HasChanges);

            var diff = ArchitectureDiffer.Compare(pair.Item1, pair.Item2);
            Assert.Equal(pair.Item2.Requests.Count, pair.Item1.Requests.Count - diff.Requests.Removed.Count + diff.Requests.Added.Count);
            Assert.Equal(pair.Item2.Handlers.Count, pair.Item1.Handlers.Count - diff.Handlers.Removed.Count + diff.Handlers.Added.Count);
            Assert.Equal(pair.Item2.Projects.Count, pair.Item1.Projects.Count - diff.Projects.Removed.Count + diff.Projects.Added.Count);
        }, trials: 20);
    }

    [Fact]
    public void Inv5_2_CheckDiffComparerConservesActiveCheckCountsAndIgnoresKnownChecks()
    {
        Prop.Check("INV-5.2-ActiveCheckConservation", rng =>
        {
            List<JsonCheckFinding> GenList(int tag)
            {
                var list = new List<JsonCheckFinding>();
                var count = rng.Int(1, 8);
                for (var i = 0; i < count; i++)
                {
                    list.Add(new JsonCheckFinding
                    {
                        Severity = "warning",
                        Code = i % 2 == 0 ? ArchitectureChecker.CommandWithoutValidatorCode : ArchitectureChecker.MissingHandlerCode,
                        Message = $"msg {i}",
                        Target = $"T{tag}_{i}",
                        Project = "Shop.App",
                        Known = rng.Bool(0.35),
                    });
                }
                return list;
            }
            return (GenList(rng.Int(0, 1)), GenList(rng.Int(0, 1)));
        }, pair =>
        {
            var diff = CheckDiffComparer.Compare(pair.Item1, pair.Item2);
            var activeBase = pair.Item1.Count(c => !c.Known);
            var activeHead = pair.Item2.Count(c => !c.Known);
            Assert.Equal(activeHead, activeBase - diff.ResolvedFindings.Count + diff.NewFindings.Count);
            Assert.All(diff.NewFindings, f => Assert.False(f.Known));
            Assert.All(diff.ResolvedFindings, f => Assert.False(f.Known));
        }, trials: 30);
    }

    [Fact]
    public void Inv5_3_BaselineWriteThenApplyMarksAllValidCodeChecksAsKnown()
    {
        Prop.Check("INV-5.3-BaselineRoundtripClosure", rng =>
        {
            var n = rng.Int(1, 8);
            var list = new List<CheckFinding>(n);
            for (var i = 0; i < n; i++)
            {
                list.Add(new CheckFinding(
                    rng.Bool() ? CheckSeverity.Error : CheckSeverity.Warning,
                    rng.Pick([ArchitectureChecker.MissingHandlerCode, ArchitectureChecker.LayerViolationCode]),
                    $"msg{i}",
                    $"Target{i}",
                    new SourceLocation($"src/F{i}.cs", i + 1, 1),
                    $"Proj{i}"));
            }
            return list;
        }, findings =>
        {
            using var scope = new TempSolutionScope("inv53");
            var path = Path.Combine(scope.Root, "baseline.json");
            BaselineStore.Write(findings, path);
            var loaded = BaselineStore.Read(path);
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Checks.AddRange(findings);
            BaselineMatcher.Apply(result, loaded, path);
            Assert.Equal(findings.Count, result.Checks.Count);
            Assert.All(result.Checks, f => Assert.True(f.IsKnown));
        }, trials: 20);
    }

    // -------------------------------------------------------------------------
    // Category 6: Agent Claim Verification & Sound TDD Gate
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv6_1_ClaimVerifierAndChangeImpactTerminateOnCyclicCallGraphs()
    {
        Prop.Check("INV-6.1-CyclicServiceGraphTermination", rng => rng.Int(2, 7), cycleLen =>
        {
            var r = PropertyGenerators.MinimalAnalysisResult();
            r.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
            r.Requests.Add(new CqrsRequest { Name = "DoWorkCmd", Namespace = "Shop.App", ResponseType = "int", ProjectName = "Shop.App", Handlers = { "Shop.App.DoWorkHandler" }, Location = new SourceLocation("Shop.App/C.cs", 1, 1) });
            r.Handlers.Add(new HandlerInfo { Name = "DoWorkHandler", Namespace = "Shop.App", RequestName = "Shop.App.DoWorkCmd", ProjectName = "Shop.App", Location = new SourceLocation("Shop.App/H.cs", 1, 1) });
            r.ServiceCallEdges.Add(new ServiceCallEdge { From = "Shop.App.DoWorkHandler", Via = "Shop.App.IS0", Method = "Run", To = "Shop.App.S0", ProjectName = "Shop.App" });
            for (var i = 0; i < cycleLen; i++)
            {
                var next = (i + 1) % cycleLen;
                r.ServiceCallEdges.Add(new ServiceCallEdge { From = $"Shop.App.S{i}", Via = $"Shop.App.IS{next}", Method = "Run", To = $"Shop.App.S{next}", ProjectName = "Shop.App" });
            }
            r.ServiceClassEffects[$"Shop.App.S{cycleLen - 1}"] = new ServiceClassEffect("Shop.App", new SourceLocation("Shop.App/S.cs", 1, 1), [], [], ["Redis"], [], []);
            r.DataStores.Add(new DataStoreInfo { Name = "Redis", Kind = DataStoreKind.Redis, Technology = "Redis", ProjectName = "Shop.App" });

            var claim = AgentClaimVerifier.Verify(r, "DoWorkHandler", "uses data store", "Redis");
            Assert.Equal(ClaimVerdict.Supported, claim.Verdict);

            var impact = ChangeImpactAnalyzer.Analyze(r, "DoWorkHandler");
            Assert.NotNull(impact);
        }, trials: 12);
    }

    [Fact]
    public void Inv6_2_TddCycleEvaluatorVerifiedImpliesAllSixGatePredicates()
    {
        using var scope = new TempSolutionScope("inv62");
        scope.Write("Shop.Tests/Shop.Tests.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["xunit"]));
        scope.Write("Shop.Tests/CreateOrderTests.cs", """
            namespace Shop.Tests;
            public class CreateOrderTests
            {
                [Xunit.Fact]
                public void CreateOrderCmd_Works() { var _ = nameof(CreateOrderCmd); }
            }
            """);
        var testDir = Path.Combine(scope.Root, "Shop.Tests");

        Prop.Check("INV-6.2-SoundTddVerifiedGate", rng =>
        {
            var r = new AnalysisResult
            {
                RootPath = scope.Root,
                ScannerName = "text",
                FlowAnalyzed = true,
                HasSourceFilters = rng.Bool(0.2),
            };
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
            r.Requests.Add(new CqrsRequest
            {
                Name = "CreateOrderCmd",
                Namespace = "Shop.App",
                Kind = "Command",
                ResponseType = "int",
                ProjectName = "Shop.App",
                Handlers = { "Shop.App.CreateOrderHandler" },
            });
            r.Handlers.Add(new HandlerInfo
            {
                Name = "CreateOrderHandler",
                Namespace = "Shop.App",
                RequestName = "Shop.App.CreateOrderCmd",
                ProjectName = "Shop.App",
            });

            var design = new SliceDesign(
                SchemaVersion: 1,
                Project: "Shop.App",
                Request: "CreateOrderCmd",
                Kind: "Command",
                ResponseType: "int",
                Handler: "CreateOrderHandler",
                Validator: null,
                Endpoint: null,
                Scenarios: [new SliceDesignScenario("Happy", "Given", "When", "Then")]);

            TrxTestSummary? trx = null;
            if (rng.Bool(0.85))
            {
                var hasOther = rng.Bool(0.25);
                var hasFail = rng.Bool(0.25);
                var hasSkip = rng.Bool(0.25);
                var units = new List<TrxUnitTestResult>
                {
                    new("Shop.Tests.CreateOrderTests.CreateOrderCmd_Works", hasSkip ? "skipped" : (hasFail ? "failed" : "passed"), "00:00:00.01", null),
                };
                if (hasOther) units.Add(new("Shop.Tests.CreateOrderTests.TimedOut", "other", null, "Timeout"));
                var passed = units.Count(u => u.Outcome == "passed");
                var failed = units.Count(u => u.Outcome == "failed");
                var skipped = units.Count(u => u.Outcome == "skipped");
                trx = new TrxTestSummary("test.trx", units.Count, passed, failed, skipped, units);
            }
            return (r, design, trx);
        }, input =>
        {
            var eval = TddCycleEvaluator.Evaluate(input.r, input.design, input.trx);
            if (eval.Phase == "verified")
            {
                Assert.True(input.r.CanRunStrictChecks);
                Assert.Equal("matched", eval.DesignStatus);
                Assert.True(eval.HasDiscoveredTests);
                Assert.True(eval.HasRuntimeResults);
                Assert.True(eval.RuntimePassed > 0 && eval.MatchingPassedTests.Count > 0);
                Assert.Equal(0, eval.RuntimeFailed);
                Assert.Empty(eval.MatchingFailedTests);
                Assert.NotNull(input.trx);
                Assert.Equal(input.trx!.Total, input.trx.Passed + input.trx.Failed + input.trx.Skipped);
                Assert.All(input.trx.Results, u => Assert.NotEqual("other", u.Outcome));
            }
        }, trials: 35);
    }

    // -------------------------------------------------------------------------
    // Category 7: Mermaid Safety & SVG Geometric Layout Invariants
    // -------------------------------------------------------------------------

    [Fact]
    public void Inv7_1_MermaidIdsAlwaysValidNonReservedIdentifiersAndUniqueInDiagrams()
    {
        Prop.Check("INV-7.1-MermaidIdValidity", rng =>
        {
            var samples = new List<string?>
            {
                null, "", "   ", "end", "graph", "subgraph", "9lives", "A.B<T>", "订单Cmd", rng.Ident("S"),
            };
            return samples;
        }, samples =>
        {
            foreach (var s in samples)
            {
                var id = DiagramBuilder.MermaidId(s);
                Assert.Matches(@"^[A-Za-z_][A-Za-z0-9_]*$", id);
                Assert.False(ReservedMermaidIds.Contains(id), $"Reserved ID leaked: {id}");
            }
        }, trials: 15);
    }

    [Fact]
    public void Inv7_2_MermaidLabelRoundtripsThroughSvgRenderingOnNonControlInputsWithoutPreexistingHtmlEntities()
    {
        Prop.Check("INV-7.2-MermaidLabelBijection", rng =>
        {
            var tokens = new[] { "A", " ", "\"", "<", ">", "|", "#", "&", "Order", "123", "'", "/" };
            var sb = new StringBuilder();
            var len = rng.Int(1, 16);
            for (var i = 0; i < len; i++)
                sb.Append(rng.Pick(tokens));
            return sb.ToString();
        }, raw =>
        {
            var label = DiagramBuilder.MermaidLabel(raw);
            Assert.DoesNotContain("\"", label);
            Assert.DoesNotContain("<", label);
            Assert.DoesNotContain(">", label);
            Assert.DoesNotContain("|", label);
            Assert.DoesNotContain("\n", label);

            var mermaid = $"flowchart LR\n  n0[\"{label}\"]";
            var (_, _, doc) = ParseSvg(MermaidSvgRenderer.Render(mermaid));
            var renderedText = doc.Descendants().First(e => e.Attribute("class")?.Value == "svg-node-text").Value;
            Assert.Equal(raw, renderedText);
        }, trials: 30, shrink: Prop.ShrinkString);
    }

    [Fact]
    public void Inv7_3_FlowchartRendererTerminatesOnCyclicFlowcharts()
    {
        Prop.Check("INV-7.3-CyclicFlowchartTermination", rng =>
        {
            var n = rng.Int(2, 7);
            var sb = new StringBuilder("flowchart LR\n");
            for (var i = 0; i < n; i++)
                sb.AppendLine($"  n{i}[\"Node {i}\"] --> n{(i + 1) % n}[\"Node {(i + 1) % n}\"]");
            return sb.ToString();
        }, mermaid =>
        {
            var (w, h, doc) = ParseSvg(MermaidSvgRenderer.Render(mermaid));
            Assert.True(w > 0 && h > 0 && double.IsFinite(w) && double.IsFinite(h));
            Assert.NotNull(doc.Root);
        }, trials: 12);
    }

    [Fact]
    public void Inv7_4_FlowchartNodeBoxesArePairwiseDisjointAndInsideViewBoxAndSubgraphs()
    {
        Prop.Check("INV-7.4-FlowchartDisjointNodes", rng =>
        {
            var sb = new StringBuilder(rng.Bool() ? "flowchart LR\n" : "flowchart TD\n");
            var sgCount = rng.Int(1, 3);
            for (var s = 0; s < sgCount; s++)
            {
                sb.AppendLine($"  subgraph sg{s}[\"Group {s}\"]");
                var k = rng.Int(2, 4);
                for (var i = 0; i < k; i++)
                    sb.AppendLine($"    n{s}_{i}[\"{rng.Ident("Node")}\"]");
                sb.AppendLine("  end");
            }
            for (var s = 0; s + 1 < sgCount; s++)
                sb.AppendLine($"  n{s}_0 --> n{s + 1}_0");
            return sb.ToString();
        }, mermaid =>
        {
            var (vbW, vbH, doc) = ParseSvg(MermaidSvgRenderer.Render(mermaid));
            var boxes = doc.Descendants()
                .Where(e => e.Attribute("class")?.Value == "svg-node-box")
                .Select(e => (AttrDouble(e, "x"), AttrDouble(e, "y"), AttrDouble(e, "width"), AttrDouble(e, "height")))
                .ToList();
            Assert.NotEmpty(boxes);
            for (var i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                Assert.True(b.Item1 >= -0.01 && b.Item2 >= -0.01 && b.Item1 + b.Item3 <= vbW + 0.01 && b.Item2 + b.Item4 <= vbH + 0.01);
                for (var j = i + 1; j < boxes.Count; j++)
                    Assert.False(RectsOverlap(b, boxes[j]), $"Nodes {i} and {j} overlap");
            }
        }, trials: 15);
    }

    [Fact]
    public void Inv7_5_ErEntityBoxesArePairwiseDisjointAndInsideViewBox()
    {
        Prop.Check("INV-7.5-ErDisjointEntities", rng =>
        {
            var count = rng.Int(2, 6);
            var sb = new StringBuilder("erDiagram\n");
            for (var i = 0; i < count; i++)
                sb.AppendLine($"  Ent{i} {{\n    int Id PK\n    string Name\n  }}");
            for (var i = 0; i + 1 < count; i++)
                sb.AppendLine($"  Ent{i} ||--o{{ Ent{i + 1} : rel{i}");
            return sb.ToString();
        }, mermaid =>
        {
            var (vbW, vbH, doc) = ParseSvg(MermaidSvgRenderer.Render(mermaid));
            var boxes = doc.Descendants()
                .Where(e => e.Attribute("class")?.Value == "svg-er-box")
                .Select(e => (AttrDouble(e, "x"), AttrDouble(e, "y"), AttrDouble(e, "width"), AttrDouble(e, "height")))
                .ToList();
            Assert.True(boxes.Count >= 2);
            for (var i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                Assert.True(b.Item1 >= -0.01 && b.Item2 >= -0.01 && b.Item1 + b.Item3 <= vbW + 0.01 && b.Item2 + b.Item4 <= vbH + 0.01);
                for (var j = i + 1; j < boxes.Count; j++)
                    Assert.False(RectsOverlap(b, boxes[j]), $"Entities {i} and {j} overlap");
            }
        }, trials: 12);
    }

    [Fact]
    public void Inv7_6_SequenceNonSelfMessagesHaveMonotonicRowsAndSeparatedLifelines()
    {
        Prop.Check("INV-7.6-SequenceMonotonicGeometry", rng =>
        {
            var n = rng.Int(2, 5);
            var m = rng.Int(2, 6);
            var sb = new StringBuilder("sequenceDiagram\n");
            for (var i = 0; i < n; i++)
                sb.AppendLine($"  participant P{i} as Part{i}");
            for (var i = 0; i < m; i++)
            {
                var a = i % n;
                var b = (i + 1) % n;
                sb.AppendLine($"  P{a}->>P{b}: Step{i}");
            }
            return sb.ToString();
        }, mermaid =>
        {
            var (vbW, vbH, doc) = ParseSvg(MermaidSvgRenderer.Render(mermaid));
            var lifelines = doc.Descendants()
                .Where(e => e.Attribute("class")?.Value == "svg-seq-lifeline")
                .Select(e => AttrDouble(e, "x1"))
                .ToList();
            for (var i = 1; i < lifelines.Count; i++)
                Assert.True(lifelines[i] > lifelines[i - 1], "Lifelines must increase strictly left-to-right");

            var pills = doc.Descendants()
                .Where(e => e.Attribute("class")?.Value == "svg-seq-msg-bg")
                .Select(e => (AttrDouble(e, "x"), AttrDouble(e, "y"), AttrDouble(e, "width"), AttrDouble(e, "height")))
                .ToList();
            for (var i = 0; i < pills.Count; i++)
            {
                Assert.True(pills[i].Item1 >= 0 && pills[i].Item1 + pills[i].Item3 <= vbW + 0.01);
                Assert.True(pills[i].Item2 >= 0 && pills[i].Item2 + pills[i].Item4 <= vbH + 0.01);
                if (i > 0)
                    Assert.True(pills[i].Item2 >= pills[i - 1].Item2 + pills[i - 1].Item4 - 0.01);
            }
        }, trials: 12);
    }

    [Fact]
    public void Inv7_7_MermaidSvgRendererAlwaysEmitsFinitePositiveViewBox()
    {
        string[] inputs =
        [
            "",
            "flowchart LR",
            "flowchart TD\n  A[\"Only\"]",
            "erDiagram",
            "sequenceDiagram\n  participant A as Alpha",
        ];
        foreach (var src in inputs)
        {
            var (vbW, vbH, _) = ParseSvg(MermaidSvgRenderer.Render(src));
            Assert.True(double.IsFinite(vbW) && vbW > 0);
            Assert.True(double.IsFinite(vbH) && vbH > 0);
        }
    }
}
