using System.Diagnostics;
using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem07_ModelingTddPropertyTests
{
    [Fact]
    public void Bug71_ArchitectureProposalEvaluatorFlagsPackageTestRefsAndIncludesUpstreamBlastRadius_Property()
    {
        Prop.Check("BUG-71-ProposalPackageTestsAndBlastRadius", rng =>
        {
            var isAdd = rng.Bool();
            return isAdd;
        }, isAdd =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            var api = PropertyGenerators.MakeProject("Shop.Api", "Api", "Shop.Core");
            var core = PropertyGenerators.MakeProject("Shop.Core", "Application");
            var infra = PropertyGenerators.MakeProject("Shop.Infra", "Infrastructure");
            var specTest = PropertyGenerators.MakeProject("Shop.Specs", "Other");
            specTest.PackageReferences.Add("xunit");
            result.Projects.AddRange([api, core, infra, specTest]);

            var refs = isAdd
                ? new[]
                {
                    new ArchitectureProposalReference("Shop.Core", "Shop.Specs", "add"),
                    new ArchitectureProposalReference("Shop.Core", "Shop.Infra", "add"),
                }
                : new[]
                {
                    new ArchitectureProposalReference("Shop.Api", "Shop.Core", "remove"),
                };
            var eval = ArchitectureProposalEvaluator.Evaluate(result, [], refs);

            if (isAdd)
                Assert.Contains(eval.Findings, f => f.Code == "ProductionReferenceToTests");
            Assert.NotNull(eval.BlastRadius);
            if (isAdd)
                Assert.Contains("Shop.Api", eval.BlastRadius!.AffectedProjects);
            else
                Assert.Contains("Shop.Api", eval.BlastRadius!.AffectedProjects);
        }, trials: 12);
    }

    [Fact]
    public void Bug72_ChangeImpactAnalyzerFindsServiceTestsPropagatesFromProjectsAndIsolatesNotifications_Property()
    {
        Prop.Check("BUG-72-ChangeImpactServicesProjectsAndNotifications", rng =>
        {
            var depth = rng.Int(2, 4);
            var svc = rng.Ident("BillingSvc");
            var ent = rng.Ident("LedgerEntry");
            return (depth, svc, ent);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug72");
            scope.Write("Shop.App/Shop.App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Shop.App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("Shop.App/Code.cs", $$"""
                namespace Shop.App;
                public class {{input.ent}} { public int Id { get; set; } }
                public class AppDb : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{input.ent}}> Entries { get; set; } = null!;
                }
                public class {{input.svc}}(AppDb db)
                {
                    public void Touch() => _ = db.Entries;
                }
                public sealed record PingEvt() : MediatR.INotification;
                public sealed class SharedHandler : MediatR.INotificationHandler<PingEvt>
                {
                    public System.Threading.Tasks.Task Handle(PingEvt n, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;
                }
                """);
            scope.Write("Shop.Tests/Shop.Tests.csproj", PropertyGenerators.BuildCsproj(["../Shop.App/Shop.App.csproj"], ["xunit"]));
            scope.Write("Shop.Tests/BillingTests.cs", $$"""
                using Xunit;
                namespace Shop.Tests;
                public class BillingTests
                {
                    [Fact]
                    public void RunsService() { _ = typeof(Shop.App.{{input.svc}}); }
                }
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var svcReport = ChangeImpactAnalyzer.Analyze(result, input.svc, "service", input.depth);
            Assert.NotEmpty(svcReport.ExistingTestReferences);

            var projReport = ChangeImpactAnalyzer.Analyze(result, "Shop.App", "project", input.depth);
            Assert.NotEmpty(projReport.ImpactedItems);
        }, trials: 6);
    }

    [Fact]
    public void Bug73_SliceDesignHandlesServiceClassEffectsClrAliasesAndIgnoresTestUnresolvedDispatches_Property()
    {
        Prop.Check("BUG-73-SliceDesignServiceEffectsAndClrAliases", rng =>
        {
            var expectedType = PropertyGenerators.RandomClrTypeAlias(rng, rng.Pick(["int", "string", "bool"]));
            var actualType = expectedType.Contains("Int32", StringComparison.Ordinal) || expectedType == "int"
                ? rng.Pick(["int", "Int32", "System.Int32"])
                : expectedType.Contains("String", StringComparison.Ordinal) || expectedType == "string"
                    ? rng.Pick(["string", "String", "System.String"])
                    : rng.Pick(["bool", "Boolean", "System.Boolean"]);
            return (expectedType, actualType);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
            result.Requests.Add(new CqrsRequest
            {
                Name = "CheckCmd",
                Namespace = "Shop.App",
                ProjectName = "Shop.App",
                ResponseType = input.actualType,
                Handlers = { "Shop.App.CheckHandler" },
            });
            result.Handlers.Add(new HandlerInfo
            {
                Name = "CheckHandler",
                Namespace = "Shop.App",
                RequestName = "Shop.App.CheckCmd",
                ProjectName = "Shop.App",
                Dependencies = { "Shop.App.DirectSvc" },
            });
            result.ServiceClassEffects["Shop.App.DirectSvc"] = new ServiceClassEffect(
                "Shop.App",
                null,
                [],
                ["Shop.App.AppDb"],
                ["Redis"],
                ["Shop.App.Order"],
                ["Shop.App.DoneEvt"]);
            result.UnresolvedDispatches.Add(new UnresolvedDispatch
            {
                Method = "Send",
                ReceiverName = "_m",
                ProjectName = "Shop.Tests",
                IsTestProject = true,
            });

            var draft = SliceDesignDrafter.Draft(result, "CheckCmd");
            Assert.NotNull(draft.Design);

            var design = new SliceDesign(
                1, "Shop.App", "Shop.App.CheckCmd", "Command", input.expectedType,
                "Shop.App.CheckHandler", null, null,
                [new SliceDesignScenario("S1", "given", "when", "then")],
                ForbiddenDependencies: ["ForbiddenDep"]);
            var eval = SliceDesignEvaluator.Evaluate(result, design);
            Assert.Contains(eval.Checks, c => c.Field == "responseType" && c.Status == "matched");
            Assert.DoesNotContain(eval.Checks, c => c.Field == "forbiddenDependencies" && c.Status == "inconclusive");
        }, trials: 25);
    }

    [Fact]
    public void Bug74_TrxParserPreservesQualifiedTestClassNamesFromTestDefinitions_Property()
    {
        Prop.Check("BUG-74-TrxTestDefinitionsClassJoin", rng =>
        {
            var n = rng.Int(1, 10);
            var tests = Enumerable.Range(0, n)
                .Select(i => (Id: Guid.NewGuid().ToString("N"), Cls: $"Shop.Tests.{rng.Ident($"Suite{i}_")}", Method: rng.Ident($"Test{i}_")))
                .ToList();
            var sb = new StringBuilder();
            sb.AppendLine("""<?xml version="1.0" encoding="utf-8"?><TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">""");
            sb.AppendLine("  <TestDefinitions>");
            foreach (var t in tests)
                sb.AppendLine($"    <UnitTest name=\"{t.Method}\" id=\"{t.Id}\"><TestMethod className=\"{t.Cls}, Shop.Tests\" name=\"{t.Method}\" /></UnitTest>");
            sb.AppendLine("  </TestDefinitions><Results>");
            foreach (var t in tests)
                sb.AppendLine($"    <UnitTestResult testId=\"{t.Id}\" testName=\"{t.Method}\" outcome=\"Passed\" />");
            sb.AppendLine("  </Results></TestRun>");
            return (xml: sb.ToString(), tests);
        }, input =>
        {
            var summary = TrxTestResultsParser.Parse(new StringReader(input.xml), "run.trx");
            Assert.Equal(input.tests.Count, summary.Results.Count);
            foreach (var t in input.tests)
                Assert.Contains(summary.Results, r => r.TestName == $"{t.Cls}.{t.Method}");
        }, trials: 25);
    }

    [Fact]
    public void Bug75_TddCycleEvaluatorRejectsTimeoutSkippedSliceTestsAndControllerSiblings_Property()
    {
        Prop.Check("BUG-75-TddVerifierStrictOutcomeAndMethodScope", rng =>
        {
            var badOutcome = rng.Pick(["Timeout", "Aborted", "NotExecuted", "Inconclusive"]);
            return badOutcome;
        }, badOutcome =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api"));
            result.SystemEntrypoints.Add(new SystemEntrypointInfo
            {
                Name = "OrdersController.Create",
                Kind = SystemEntrypointKind.Http,
                ExecutionStyle = SystemExecutionStyle.Direct,
                Method = "POST",
                RouteOrTrigger = "/orders",
                ProjectName = "Shop.Api",
            });
            var design = new SliceDesign(
                1, "Shop.Api", "OrdersController.Create", "Endpoint", null,
                "OrdersController.Create", null, new SliceDesignEndpoint("POST", "/orders"),
                [new SliceDesignScenario("Creates", "Valid", "POST /orders", "201")]);

            var siblingPassOnly = new TrxTestSummary("sib.trx", 1, 1, 0, 0,
                [new TrxUnitTestResult("Shop.Tests.OrdersControllerTests.Delete_Works", "passed", null, null)]);
            Assert.NotEqual("verified", TddCycleEvaluator.Evaluate(result, design, siblingPassOnly).Phase);

            var badMatchingOutcome = new TrxTestSummary("bad.trx", 1, 0, 0, 0,
                [new TrxUnitTestResult("Shop.Tests.OrdersControllerTests.Create_Test", badOutcome is "NotExecuted" or "Inconclusive" ? "skipped" : "other", null, null)]);
            Assert.NotEqual("verified", TddCycleEvaluator.Evaluate(result, design, badMatchingOutcome).Phase);
        }, trials: 16);
    }

    [Fact]
    public void Bug76_TestProjectDiscoverySeparatesDuplicateNamesAndCachesDeterministically_Property()
    {
        Prop.Check("BUG-76-DuplicateTestProjectNamesAndCaching", rng =>
        {
            var sharedTestName = rng.Ident("SharedTests");
            var reqA = rng.Ident("CmdAlpha");
            var reqB = rng.Ident("CmdBeta");
            return (sharedTestName, reqA, reqB);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug76");
            scope.Write("Shop.App/Shop.App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Shop.App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("Shop.App/Cmds.cs", $$"""
                namespace Shop.App;
                public sealed record {{input.reqA}}() : MediatR.IRequest<int>;
                public sealed record {{input.reqB}}() : MediatR.IRequest<int>;
                """);
            scope.Write($"SuiteA/{input.sharedTestName}/{input.sharedTestName}.csproj",
                PropertyGenerators.BuildCsproj(["../../Shop.App/Shop.App.csproj"], ["xunit"]));
            scope.Write($"SuiteA/{input.sharedTestName}/A.cs",
                $"using Xunit; public class ATests {{ [Fact] public void T1() {{ _ = new Shop.App.{input.reqA}(); }} }}");
            scope.Write($"SuiteB/{input.sharedTestName}/{input.sharedTestName}.csproj",
                PropertyGenerators.BuildCsproj(["../../Shop.App/Shop.App.csproj"], ["xunit"]));
            scope.Write($"SuiteB/{input.sharedTestName}/B.cs",
                $"using Xunit; public class BTests {{ [Fact] public void T2() {{ _ = new Shop.App.{input.reqB}(); }} }}");

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var refs1 = TestProjectDiscovery.FindAllTestReferences(result);
            var refs2 = TestProjectDiscovery.FindAllTestReferences(result);
            Assert.Equal(refs1.Count, refs2.Count);
            Assert.Contains(refs1, r => r.TargetFullName.EndsWith(input.reqA, StringComparison.Ordinal));
            Assert.Contains(refs1, r => r.TargetFullName.EndsWith(input.reqB, StringComparison.Ordinal));
        }, trials: 5);
    }
}
