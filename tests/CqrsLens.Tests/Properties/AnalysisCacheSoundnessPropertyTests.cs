using Xunit;

namespace CqrsLens.Tests.Properties;

[CollectionDefinition("CacheEnvTests", DisableParallelization = true)]
public sealed class CacheEnvCollection;

[Collection("CacheEnvTests")]
public sealed class AnalysisCacheSoundnessPropertyTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 01, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WarmHit_ProducesByteIdenticalJsonToColdDisabledScan()
    {
        Prop.Check("CACHE-WarmEqualsCold", rng =>
        {
            var reqName = rng.Ident("OrderCmd");
            var hasHandler = rng.Bool();
            var mode = rng.Pick([AnalysisMode.Text, AnalysisMode.Roslyn]);
            return (reqName, hasHandler, mode);
        }, input =>
        {
            using var scope = new TempSolutionScope("cache-eq");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Contracts.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Slice.cs", $$"""
                namespace App;
                public sealed record {{input.reqName}}() : MediatR.IRequest<int>;
                {{(input.hasHandler ? $"public sealed class {input.reqName}Handler : MediatR.IRequestHandler<{input.reqName}, int> {{ public System.Threading.Tasks.Task<int> Handle({input.reqName} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(1); }}" : "")}}
                """);

            var opts = new AnalysisOptions { GeneratedAt = FixedTime };
            string coldJson;
            var prevEnv = Environment.GetEnvironmentVariable("CQRSLENS_DISABLE_CACHE");
            try
            {
                Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", "1");
                coldJson = JsonReportGenerator.Generate(Analyzer.Analyze(scope.Root, input.mode, opts));
            }
            finally
            {
                Environment.SetEnvironmentVariable("CQRSLENS_DISABLE_CACHE", prevEnv);
            }

            var miss = Analyzer.Analyze(scope.Root, input.mode, opts);
            var warm = Analyzer.Analyze(scope.Root, input.mode, opts);
            Assert.Equal(coldJson, JsonReportGenerator.Generate(miss));
            Assert.Equal(coldJson, JsonReportGenerator.Generate(warm));
            Assert.Equal("Cache hit", warm.PhaseTimings.First().Name);
        }, trials: 8);
    }

    [Fact]
    public void RapidSameLengthEdit_AndFileAddDelete_AndCsprojEdit_InvalidateCache()
    {
        Prop.Check("CACHE-Invalidation", rng =>
        {
            var tag = rng.Pick(["Alpha", "Bravo", "Delta"]);
            return tag;
        }, tag =>
        {
            using var scope = new TempSolutionScope("cache-inv");
            scope.Write("App.Domain/App.Domain.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App.Application/App.Application.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App.Application/Contracts.cs", PropertyGenerators.CoreContracts);
            var reqA = $"Cmd_{tag}_AA";
            var reqB = $"Cmd_{tag}_BB"; // identical byte length!
            Assert.Equal(reqA.Length, reqB.Length);

            scope.Write("App.Application/Slice.cs", $"namespace App.Application;\npublic sealed record {reqA}() : MediatR.IRequest<int>;");
            var first = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = FixedTime });
            Assert.Contains(first.Requests, r => r.Name == reqA);

            // 1. Rapid same-length overwrite (even if filesystem mtime stays in same tick quantum)
            scope.Write("App.Application/Slice.cs", $"namespace App.Application;\npublic sealed record {reqB}() : MediatR.IRequest<int>;");
            var afterOverwrite = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = FixedTime });
            Assert.Contains(afterOverwrite.Requests, r => r.Name == reqB);
            Assert.DoesNotContain(afterOverwrite.Requests, r => r.Name == reqA);

            // 2. Adding a new .cs file invalidates cache
            var extraName = $"AddedQuery_{tag}";
            var extraPath = scope.Write("App.Application/Extra.cs", $"namespace App.Application;\npublic sealed record {extraName}() : MediatR.IRequest<string>;");
            var afterAdd = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = FixedTime });
            Assert.Contains(afterAdd.Requests, r => r.Name == extraName);

            // 3. Deleting a .cs file invalidates cache
            File.Delete(extraPath);
            var afterDelete = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = FixedTime });
            Assert.DoesNotContain(afterDelete.Requests, r => r.Name == extraName);

            // 4. Editing a .csproj file invalidates cache (e.g., forbidden Domain -> Application reference)
            scope.Write("App.Domain/App.Domain.csproj", PropertyGenerators.BuildCsproj(["../App.Application/App.Application.csproj"]));
            var afterCsproj = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions { GeneratedAt = FixedTime });
            Assert.Contains(afterCsproj.Checks, c => c.Code == ArchitectureChecker.LayerViolationCode);
        }, trials: 8);
    }

    [Fact]
    public void WarmHit_IsolatesMutationsAndSeparatesModesAndOptions()
    {
        Prop.Check("CACHE-IsolationAndOptionKeys", rng => rng.Ident("IsoCmd"), cmdName =>
        {
            using var scope = new TempSolutionScope("cache-iso");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Contracts.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Slice.cs", $"namespace App;\npublic sealed record {cmdName}() : MediatR.IRequest<int>;");
            scope.Write("App/Excluded.cs", "namespace App;\npublic sealed record ExcludedCmd() : MediatR.IRequest<int>;");

            var optsText = new AnalysisOptions { GeneratedAt = FixedTime };
            var first = Analyzer.Analyze(scope.Root, AnalysisMode.Text, optsText);
            Assert.Equal(2, first.Requests.Count);

            // Mutate returned result heavily
            first.Requests.Clear();
            first.Checks.Add(new CheckFinding(CheckSeverity.Error, "FAKE", "mutated", "X", null, null));
            first.Projects[0].Layer = "MutatedLayer";
            first.BaselineApplied = true;
            first.BaselinePath = "/fake/baseline.json";

            var second = Analyzer.Analyze(scope.Root, AnalysisMode.Text, optsText);
            Assert.Equal(2, second.Requests.Count);
            Assert.DoesNotContain(second.Checks, c => c.Code == "FAKE");
            Assert.NotEqual("MutatedLayer", second.Projects[0].Layer);
            Assert.False(second.BaselineApplied);
            Assert.Null(second.BaselinePath);

            // Different options (Exclude) must not hit unfiltered entry
            var filtered = Analyzer.Analyze(scope.Root, AnalysisMode.Text, new AnalysisOptions
            {
                GeneratedAt = FixedTime,
                Exclude = ["**/Excluded.cs"],
            });
            Assert.Single(filtered.Requests);
            Assert.Equal(cmdName, filtered.Requests[0].Name);

            // Different mode (Roslyn) must not hit Text entry
            var roslyn = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn, optsText);
            Assert.Equal("roslyn", roslyn.ScannerName);
        }, trials: 6);
    }
}
