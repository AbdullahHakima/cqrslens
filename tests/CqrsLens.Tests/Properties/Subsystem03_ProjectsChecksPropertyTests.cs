using System.Diagnostics;
using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem03_ProjectsChecksPropertyTests
{
    [Fact]
    public void Bug37_TestProjectsWithProductionLayerNamesNeverTriggerLayerViolation_Property()
    {
        Prop.Check("BUG-37-TestProjectLayerClassification", rng =>
        {
            var layer = rng.Pick(["Domain", "Application", "Infrastructure", "Web", "Api"]);
            var suffix = rng.Pick(["Tests", "UnitTests", "IntegrationTests", "Specs"]);
            var inTestsFolder = rng.Bool();
            var finalName = inTestsFolder ? rng.Ident($"Shop.{layer}.Verify") : $"Shop.{layer}.{suffix}";
            var relDir = inTestsFolder ? $"tests/{finalName}" : finalName;
            return (finalName, relDir);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug37");
            scope.Write("Shop.Infrastructure/Shop.Infrastructure.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Shop.Infrastructure/Repo.cs", "namespace Shop.Infrastructure; public class Repo { }");
            var relRef = input.relDir.Contains('/') ? "../../Shop.Infrastructure/Shop.Infrastructure.csproj" : "../Shop.Infrastructure/Shop.Infrastructure.csproj";
            scope.Write($"{input.relDir}/{input.finalName}.csproj",
                PropertyGenerators.BuildCsproj([relRef], ["xunit"]));
            scope.Write($"{input.relDir}/Test1.cs", "namespace Shop.Verify; public class Test1 { }");

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.DoesNotContain(result.Checks, c =>
                c.Code is ArchitectureChecker.LayerViolationCode or ArchitectureChecker.ApplicationLayerViolationCode);
        }, trials: 8);
    }

    [Fact]
    public void Bug38_DuplicateProjectNamesAcrossSubdirectoriesAnalyzeSafely_Property()
    {
        Prop.Check("BUG-38-DuplicateProjectNames", rng =>
        {
            var sharedName = rng.Ident("SharedMod");
            var reqA = rng.Ident("ReqA");
            var reqB = rng.Ident("ReqB");
            return (sharedName, reqA, reqB);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug38");
            scope.Write("Contracts/Contracts.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Contracts/C.cs", PropertyGenerators.CoreContracts);
            scope.Write($"GroupA/{input.sharedName}/{input.sharedName}.csproj",
                PropertyGenerators.BuildCsproj(["../../Contracts/Contracts.csproj"]));
            scope.Write($"GroupA/{input.sharedName}/Req.cs",
                $"namespace ModA; public sealed record {input.reqA}() : MediatR.IRequest<int>;");
            scope.Write($"GroupB/{input.sharedName}/{input.sharedName}.csproj",
                PropertyGenerators.BuildCsproj(["../../Contracts/Contracts.csproj"]));
            scope.Write($"GroupB/{input.sharedName}/Req.cs",
                $"namespace ModB; public sealed record {input.reqB}() : MediatR.IRequest<int>;");

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Equal(3, result.Projects.Count);
            Assert.Contains(result.Requests, r => r.Name == input.reqA);
            Assert.Contains(result.Requests, r => r.Name == input.reqB);
        }, trials: 8);
    }

    [Fact]
    public void Bug39_OrphanValidatorSuppressedOnNonCqrsSolutionsWithZeroRequests_Property()
    {
        Prop.Check("BUG-39-NoOrphanValidatorsWithoutRequests", rng =>
        {
            var count = rng.Int(1, 8);
            var names = Enumerable.Range(0, count).Select(i => rng.Ident($"DtoVal{i}_")).ToList();
            return names;
        }, names =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("App.Web", "Api"));
            foreach (var v in names)
                result.Validators.Add(new ValidatorInfo { Name = v, Namespace = "App.Web", TargetType = $"{v}Dto", ProjectName = "App.Web" });

            var checks = ArchitectureChecker.RunChecks(result);
            Assert.DoesNotContain(checks, c => c.Code == ArchitectureChecker.OrphanValidatorCode);
        }, trials: 25);
    }

    [Fact]
    public void Bug40_OrphanValidatorNeverSuppressedByWrongNamespaceOrSameSimpleName_Property()
    {
        Prop.Check("BUG-40-OrphanValidatorNamespaceAndNameScope", rng =>
        {
            var dupCmd = rng.Ident("DupCmd");
            var valSimple = rng.Ident("SharedVal");
            var liveCmd = rng.Ident("LiveCmd");
            return (dupCmd, valSimple, liveCmd);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("App.Core", "Application"));
            var r1 = new CqrsRequest { Name = input.dupCmd, Namespace = "Ns1", ProjectName = "App.Core" };
            var r2 = new CqrsRequest { Name = input.dupCmd, Namespace = "Ns2", ProjectName = "App.Core" };
            var rLive = new CqrsRequest { Name = input.liveCmd, Namespace = "Ns1", ProjectName = "App.Core" };
            rLive.Validators.Add($"Ns1.{input.valSimple}");
            result.Requests.AddRange([r1, r2, rLive]);

            result.Validators.Add(new ValidatorInfo
            {
                Name = input.valSimple,
                Namespace = "Ns1",
                TargetType = input.liveCmd,
                TargetNamespace = "Ns1",
                ProjectName = "App.Core",
            });
            var orphanWrongNs = new ValidatorInfo
            {
                Name = "WrongNsVal",
                Namespace = "Ns3",
                TargetType = input.dupCmd,
                TargetNamespace = "Ns3",
                ProjectName = "App.Core",
            };
            var orphanSameName = new ValidatorInfo
            {
                Name = input.valSimple,
                Namespace = "Ns2",
                TargetType = "MissingCmd",
                TargetNamespace = "Ns2",
                ProjectName = "App.Core",
            };
            result.Validators.AddRange([orphanWrongNs, orphanSameName]);

            var checks = ArchitectureChecker.RunChecks(result);
            var orphans = checks.Where(c => c.Code == ArchitectureChecker.OrphanValidatorCode).ToList();
            Assert.Contains(orphans, o => o.Target == $"Ns3.WrongNsVal");
            Assert.Contains(orphans, o => o.Target == $"Ns2.{input.valSimple}");
        }, trials: 25);
    }

    [Fact]
    public void Bug41_LayerViolationSeverityReflectsLayerModelConfidence_Property()
    {
        Prop.Check("BUG-41-LayerModelConfidenceSeverity", rng =>
        {
            var nonConvCount = rng.Int(3, 8);
            var lowConfidence = rng.Bool();
            var configuredLayers = rng.Bool();
            var convCount = lowConfidence ? 2 : nonConvCount + 2;
            return (convCount, nonConvCount, configuredLayers);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.HasConfiguredLayers = input.configuredLayers;
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Domain", "Domain", "Shop.Infrastructure"));
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Infrastructure", "Infrastructure"));
            for (var i = 2; i < input.convCount; i++)
                result.Projects.Add(PropertyGenerators.MakeProject($"Mod{i}.Application", "Application"));
            for (var i = 0; i < input.nonConvCount; i++)
                result.Projects.Add(PropertyGenerators.MakeProject($"Feature{i}", "Feature" + i));

            var checks = ArchitectureChecker.RunChecks(result);
            var lv = Assert.Single(checks, c => c.Code == ArchitectureChecker.LayerViolationCode);
            var expected = (result.HasConfiguredLayers || LayerModelConfidence.IsAsserted(result.Projects))
                ? CheckSeverity.Error
                : CheckSeverity.Warning;
            Assert.Equal(expected, lv.Severity);
        }, trials: 25);
    }

    [Fact]
    public void Bug42_CycleDetectionTerminatesOnDenseGraphsDeepChainsAndClosedGenericDi_Property()
    {
        Prop.Check("BUG-42-CycleDetectionRobustness", rng =>
        {
            var n = rng.Int(8, 12);
            var isDag = rng.Bool();
            var edges = new List<(int u, int v)>();
            for (var i = 0; i < n; i++)
            {
                for (var j = 0; j < n; j++)
                {
                    if (isDag && i >= j) continue;
                    if (!isDag && i == j && rng.Bool(0.8)) continue;
                    if (rng.Bool(isDag ? 0.65 : 0.7))
                        edges.Add((i, j));
                }
            }
            return (n, isDag, edges);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            for (var i = 0; i < input.n; i++)
            {
                var p = PropertyGenerators.MakeProject($"P{i}", "Other");
                foreach (var (_, v) in input.edges.Where(e => e.u == i))
                    p.ReferenceNames.Add($"P{v}");
                result.Projects.Add(p);
            }

            // Closed generic ambiguity isolation + conflicting closed interface ambiguity
            result.ServiceResolutions.Add(new ServiceResolution
            {
                Interface = "App.IRepo<App.A>",
                InterfaceName = "App.IRepo",
                Identity = "App.IRepo<App.A>",
                Implementation = null,
                IsAmbiguous = true,
                Source = ServiceResolutionSource.Declaration,
            });
            result.ServiceResolutions.Add(new ServiceResolution
            {
                Interface = "App.IRepo<App.B>",
                InterfaceName = "App.IRepo",
                Identity = "App.IRepo<App.B>",
                Implementation = "App.RepoB",
                IsAmbiguous = false,
                Source = ServiceResolutionSource.Declaration,
            });
            result.ServiceCallEdges.Add(new ServiceCallEdge { From = "App.RepoB", Via = "App.ISvc", Method = "Run", To = "App.Svc" });
            result.ServiceCallEdges.Add(new ServiceCallEdge { From = "App.Svc", Via = "App.IRepo<App.B>", Method = "Load", To = "App.RepoB" });

            var sw = Stopwatch.StartNew();
            var checks = ArchitectureChecker.RunChecks(result);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 500, $"Cycle check slow: {sw.ElapsedMilliseconds} ms");
            if (input.isDag)
                Assert.DoesNotContain(checks, c => c.Code == ArchitectureChecker.CircularProjectDependencyCode);
            Assert.Contains(checks, c => c.Code == ArchitectureChecker.CircularServiceDependencyCode);
        }, trials: 15);
    }

    [Fact]
    public void Bug43_FlowReachabilityIgnoresPackageDetectedTestProjectDispatches_Property()
    {
        Prop.Check("BUG-43-FlowReachabilityPackageTestProjects", rng =>
        {
            var testProj = rng.Ident("OrderSpecs") + ".Tests";
            var req = rng.Ident("CreateOrderCommand");
            var otherReq = rng.Ident("DeadCommand");
            return (testProj, req, otherReq);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug43");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Features.cs", $$"""
                namespace App;
                public sealed record {{input.req}}() : MediatR.IRequest<int>;
                public sealed class {{input.req}}Handler : MediatR.IRequestHandler<{{input.req}}, int>
                {
                    public System.Threading.Tasks.Task<int> Handle({{input.req}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(1);
                }
                public sealed record {{input.otherReq}}() : MediatR.IRequest<int>;
                public sealed class {{input.otherReq}}Handler : MediatR.IRequestHandler<{{input.otherReq}}, int>
                {
                    public System.Threading.Tasks.Task<int> Handle({{input.otherReq}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(1);
                }
                """);
            scope.Write($"{input.testProj}/{input.testProj}.csproj",
                PropertyGenerators.BuildCsproj(["../App/App.csproj"], ["xunit"]));
            scope.Write($"{input.testProj}/Spec.cs", $$"""
                namespace Specs;
                public class Spec
                {
                    private readonly MediatR.ISender _sender = null!;
                    public void Run(object dyn)
                    {
                        _ = _sender.Send(new App.{{input.req}}());
                        _ = _sender.Send((dynamic)dyn);
                    }
                }
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.Checks, c =>
                c.Code == ArchitectureChecker.UnreachableRequestCode &&
                c.Target == $"App.{input.req}");
            Assert.Contains(result.Checks, c =>
                c.Code == ArchitectureChecker.UnreachableRequestCode &&
                c.Target == $"App.{input.otherReq}");
        }, trials: 6);
    }

    [Fact]
    public void Bug44_ProjectFileDiscoveryHandlesBinAncestorPrunesDescendantsAndHandlesSymlinks_Property()
    {
        Prop.Check("BUG-44-ProjectDiscoveryBinAncestorAndPrune", rng =>
        {
            var projName = rng.Ident("RealApp");
            var skipDir = rng.Pick(["bin", "obj", ".git", "node_modules"]);
            return (projName, skipDir);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug44");
            // Simulate workspace nested inside a directory named "bin/workspace"
            var nestedRoot = Path.Combine(scope.Root, "bin", "workspace");
            Directory.CreateDirectory(nestedRoot);
            File.WriteAllText(Path.Combine(nestedRoot, $"{input.projName}.csproj"), PropertyGenerators.BuildCsproj());
            File.WriteAllText(Path.Combine(nestedRoot, "Ping.cs"), "namespace Demo; public class Ping { }");

            var decoyDir = Path.Combine(nestedRoot, input.skipDir, "Debug");
            Directory.CreateDirectory(decoyDir);
            File.WriteAllText(Path.Combine(decoyDir, "Fake.csproj"), PropertyGenerators.BuildCsproj());
            File.WriteAllText(Path.Combine(decoyDir, "Fake.cs"), "namespace Fake; public class Decoy { }");

            var symlinkPath = Path.Combine(nestedRoot, "loop-link");
            try { Directory.CreateSymbolicLink(symlinkPath, nestedRoot); } catch { /* ignore if OS blocks */ }

            var projects = CsprojParser.LoadProjects(nestedRoot);
            Assert.Single(projects, p => p.Name == input.projName);
            var files = CsprojParser.FindSourceFiles(nestedRoot);
            Assert.Contains(files, f => f.EndsWith("Ping.cs", StringComparison.Ordinal));
            Assert.DoesNotContain(files, f => Path.GetRelativePath(nestedRoot, f).Contains(input.skipDir, StringComparison.OrdinalIgnoreCase));
        }, trials: 8);
    }

    [Fact]
    public void Bug45_MsBuildLoaderHandlesLegacyTfmPackagesConfigSemicolonRemoveUpdateAndMacros_Property()
    {
        Prop.Check("BUG-45-MsBuildLoaderPropsAndMacros", rng =>
        {
            var pkgKeep = rng.Ident("PkgKeep");
            var pkgDel = rng.Ident("PkgDel");
            var pkgUpd = rng.Ident("PkgUpd");
            var legacyPkg = rng.Ident("LegacyPkg");
            var tfmProp = rng.Pick(["net8.0", "net9.0"]);
            return (pkgKeep, pkgDel, pkgUpd, legacyPkg, tfmProp);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug45");
            scope.Write("Directory.Build.props", $$"""
                <Project>
                  <PropertyGroup>
                    <MyTfm>{{input.tfmProp}}</MyTfm>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="{{input.pkgKeep}};{{input.pkgDel}}" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);
            scope.Write("ModA/ModA.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>$(MyTfm)</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Remove="{{input.pkgDel}}" />
                    <PackageReference Update="{{input.pkgUpd}}" Version="2.0.0" />
                  </ItemGroup>
                </Project>
                """);
            scope.Write("Legacy/Legacy.csproj", PropertyGenerators.BuildCsproj(targetFramework: "v4.8", useLegacyTfm: true));
            scope.Write("Legacy/packages.config", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <packages>
                  <package id="{input.legacyPkg}" version="1.2.3" targetFramework="net48" />
                </packages>
                """);

            var projects = CsprojParser.LoadProjects(scope.Root);
            var modA = Assert.Single(projects, p => p.Name == "ModA");
            Assert.Contains(input.pkgKeep, modA.PackageReferences);
            Assert.DoesNotContain(input.pkgDel, modA.PackageReferences);
            Assert.DoesNotContain(input.pkgUpd, modA.PackageReferences);
            Assert.DoesNotContain(modA.TargetFrameworks, t => t.Contains("$(", StringComparison.Ordinal));

            var leg = Assert.Single(projects, p => p.Name == "Legacy");
            Assert.Contains("net48", leg.TargetFrameworks);
            Assert.Contains(input.legacyPkg, leg.PackageReferences);
        }, trials: 8);
    }
}
