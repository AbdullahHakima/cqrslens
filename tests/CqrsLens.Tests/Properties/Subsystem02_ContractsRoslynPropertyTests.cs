using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem02_ContractsRoslynPropertyTests
{
    [Fact]
    public void Bug18_OpenGenericRequestWrappersDoNotCauseFalseMultipleHandlersOrOrphanValidators_Property()
    {
        Prop.Check("BUG-18-OpenGenericWrappers", rng =>
        {
            var k = rng.Int(2, 4);
            var wrap = rng.Ident("IdentifiedCmd");
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App;");
            sb.AppendLine($"public record {wrap}<T, R>(T Inner) : MediatR.IRequest<R> where T : MediatR.IRequest<R>;");
            sb.AppendLine($"public abstract class {wrap}Handler<T, R> : MediatR.IRequestHandler<{wrap}<T, R>, R> where T : MediatR.IRequest<R>");
            sb.AppendLine("{ public virtual System.Threading.Tasks.Task<R> Handle(" + $"{wrap}<T, R> r, System.Threading.CancellationToken ct) => default!; }}");
            sb.AppendLine($"public class {wrap}Validator<T, R> : FluentValidation.AbstractValidator<{wrap}<T, R>> where T : MediatR.IRequest<R> {{ }}");

            var cmds = new List<string>();
            for (var i = 0; i < k; i++)
            {
                var cmd = rng.Ident($"RealCmd{i}_");
                cmds.Add(cmd);
                sb.AppendLine($"public sealed record {cmd}() : MediatR.IRequest<int>;");
                sb.AppendLine($"public sealed class {cmd}Handler : {wrap}Handler<{cmd}, int> {{ }}");
            }
            return (code: sb.ToString(), wrap, cmds);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug18");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.DoesNotContain(result.Requests, r => r.Name == input.wrap);
                Assert.Equal(input.cmds.Count, result.Requests.Count);
                Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.MultipleHandlersCode);
                Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.OrphanValidatorCode && c.Target != null && c.Target.Contains(input.wrap, StringComparison.Ordinal));
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug19_AbstractAndOpenGenericBaseValidatorsAreExcludedWhileConcreteSubclassesLink_Property()
    {
        Prop.Check("BUG-19-AbstractBaseValidator", rng =>
        {
            var baseVal = rng.Ident("AppValidator");
            var concVal = rng.Ident("OrderValidator");
            var cmd = rng.Ident("OrderCmd");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public sealed record {{cmd}}() : MediatR.IRequest<int>;
                public sealed class {{cmd}}Handler : MediatR.IRequestHandler<{{cmd}}, int>
                {
                    public System.Threading.Tasks.Task<int> Handle({{cmd}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(1);
                }
                public abstract class {{baseVal}}<T> : FluentValidation.AbstractValidator<T> { }
                public sealed class {{concVal}} : {{baseVal}}<{{cmd}}> { }
                """;
            return (code, baseVal, concVal, cmd);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug19");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.DoesNotContain(result.Validators, v => v.Name == input.baseVal);
                var val = Assert.Single(result.Validators, v => v.Name == input.concVal);
                Assert.Contains(input.cmd, val.TargetType);
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug20_SameNamedShapesInDistinctNamespacesNeverCrossLink_Property()
    {
        Prop.Check("BUG-20-SameNameDistinctNamespaceIsolation", rng =>
        {
            var k = rng.Int(2, 4);
            var reqName = rng.Ident("DoThingCommand");
            var hName = rng.Ident("DoThingHandler");
            var vName = rng.Ident("DoThingValidator");
            var modules = new List<(string Ns, bool HasHandler, bool HasValidator)>();
            for (var i = 0; i < k; i++)
                modules.Add(($"Shop.Mod{i}", i == 0 || rng.Bool(0.6), i == 0 || rng.Bool(0.6)));
            return (reqName, hName, vName, modules);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug20");
            scope.Write("Shop/Shop.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Shop/Contracts.cs", PropertyGenerators.CoreContracts);
            foreach (var (ns, hasH, hasV) in input.modules)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"namespace {ns};");
                sb.AppendLine($"public sealed record {input.reqName}() : MediatR.IRequest<int>;");
                if (hasH)
                    sb.AppendLine($"public sealed class {input.hName} : MediatR.IRequestHandler<{input.reqName}, int> {{ public System.Threading.Tasks.Task<int> Handle({input.reqName} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(0); }}");
                if (hasV)
                    sb.AppendLine($"public sealed class {input.vName} : FluentValidation.AbstractValidator<{input.reqName}> {{ }}");
                scope.Write($"Shop/{ns.Replace('.', '_')}.cs", sb.ToString());
            }

            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.Equal(input.modules.Count, result.Requests.Count);
                foreach (var (ns, hasH, hasV) in input.modules)
                {
                    var req = Assert.Single(result.Requests, r => r.Namespace == ns);
                    Assert.Equal(hasH ? 1 : 0, req.Handlers.Count);
                    Assert.Equal(hasV ? 1 : 0, req.Validators.Count);
                    if (hasH) Assert.Equal($"{ns}.{input.hName}", req.Handlers[0]);
                    if (hasV) Assert.Equal($"{ns}.{input.vName}", req.Validators[0]);
                }
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug21_PerProjectGlobalUsingsStayScopedToProject_Property()
    {
        Prop.Check("BUG-21-ScopedGlobalUsings", rng =>
        {
            var marker = rng.Ident("ICustomReq");
            var reqA = rng.Ident("ReqA");
            var reqB = rng.Ident("ReqB");
            return (marker, reqA, reqB);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug21");
            scope.Write("Contracts/Contracts.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Contracts/Defs.cs", $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace NsA { public interface {{input.marker}} : MediatR.IRequest<int> { } }
                namespace NsB { public interface {{input.marker}} { } }
                """);
            scope.Write("ProjA/ProjA.csproj", PropertyGenerators.BuildCsproj(["../Contracts/Contracts.csproj"], usings: ["NsA"]));
            scope.Write("ProjA/GlobalUsings.cs", "global using NsA;");
            scope.Write("ProjA/Req.cs", $"namespace ProjA; public sealed record {input.reqA}() : {input.marker};");

            scope.Write("ProjB/ProjB.csproj", PropertyGenerators.BuildCsproj(["../Contracts/Contracts.csproj"]));
            scope.Write("ProjB/Req.cs", $"using NsB;\nnamespace ProjB; public sealed record {input.reqB}() : {input.marker};");

            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                Assert.Contains(result.Requests, r => r.Name == input.reqA);
                Assert.DoesNotContain(result.Requests, r => r.Name == input.reqB);
            }
        }, trials: 4);
    }

    [Fact]
    public void Bug22_IndirectGenericPermutedMarkersAndMultiInterfaceHandlersResolveAllTargets_Property()
    {
        Prop.Check("BUG-22-IndirectPermutedAndMultiInterface", rng =>
        {
            var req1 = rng.Ident("Cmd1_");
            var req2 = rng.Ident("Cmd2_");
            var iface = rng.Ident("ICustomHandler");
            var multiHandler = rng.Ident("DualHandler");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public interface {{iface}}<TResp, TReq> : MediatR.IRequestHandler<TReq, TResp>
                    where TReq : MediatR.IRequest<TResp> { }
                public sealed record {{req1}}() : MediatR.IRequest<string>;
                public sealed record {{req2}}() : MediatR.IRequest<int>;
                public sealed class {{multiHandler}} : {{iface}}<string, {{req1}}>, MediatR.IRequestHandler<{{req2}}, int>
                {
                    public System.Threading.Tasks.Task<string> Handle({{req1}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult("");
                    public System.Threading.Tasks.Task<int> Handle({{req2}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(1);
                }
                """;
            return (code, req1, req2, multiHandler);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug22");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            foreach (var mode in new[] { AnalysisMode.Text, AnalysisMode.Roslyn })
            {
                var result = Analyzer.Analyze(scope.Root, mode);
                var handlers = result.Handlers.Where(h => h.Name == input.multiHandler).ToList();
                Assert.Equal(2, handlers.Count);
                Assert.Contains(handlers, h => h.RequestName.EndsWith(input.req1, StringComparison.Ordinal));
                Assert.Contains(handlers, h => h.RequestName.EndsWith(input.req2, StringComparison.Ordinal));
            }
        }, trials: 5);
    }

    [Fact]
    public void Bug23_IndirectInterfaceExtendingMultipleHandlersEmitsAllBindings_Property()
    {
        Prop.Check("BUG-23-IndirectMultiTargetInterface", rng =>
        {
            var k = rng.Int(2, 4);
            var combined = rng.Ident("ICombinedHandlers");
            var impl = rng.Ident("CombinedHandler");
            var reqs = Enumerable.Range(0, k).Select(i => rng.Ident($"R{i}_")).ToList();
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App;");
            foreach (var r in reqs)
                sb.AppendLine($"public sealed record {r}() : MediatR.IRequest<int>;");
            sb.Append($"public interface {combined} : ");
            sb.AppendLine(string.Join(", ", reqs.Select(r => $"MediatR.IRequestHandler<{r}, int>")) + " { }");
            sb.AppendLine($"public sealed class {impl} : {combined}");
            sb.AppendLine("{");
            foreach (var r in reqs)
                sb.AppendLine($"    public System.Threading.Tasks.Task<int> Handle({r} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(0);");
            sb.AppendLine("}");
            return (code: sb.ToString(), reqs, impl);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug23");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var bound = result.Handlers.Where(h => h.Name == input.impl).Select(h => h.RequestName).ToList();
            Assert.Equal(input.reqs.Count, bound.Count);
            foreach (var r in input.reqs)
                Assert.Contains(bound, x => x.EndsWith(r, StringComparison.Ordinal));
        }, trials: 8);
    }

    [Fact]
    public void Bug24_PartialClassesMergeInterfacesAndPreservePropertyFileLocations_Property()
    {
        Prop.Check("BUG-24-PartialClassMergeAndPermutationInvariance", rng =>
        {
            var ent = rng.Ident("OrderPart");
            var propA = rng.Ident("PropA");
            var propB = rng.Ident("PropB");
            var ctx = rng.Ident("OrderDb");
            var files = rng.Shuffle(new[]
            {
                ("App/Contracts.cs", PropertyGenerators.CoreContracts),
                ("App/Part1.cs", $"namespace App;\npublic partial class {ent} {{ public int {propA} {{ get; set; }} }}"),
                ("App/Part2.cs", $"using MediatR;\nnamespace App;\npublic partial class {ent} : IRequest<int> {{ public string {propB} {{ get; set; }} = \"\"; }}"),
                ("App/Ctx1.cs", $"using Microsoft.EntityFrameworkCore;\nnamespace App;\npublic partial class {ctx} : DbContext {{ public DbSet<{ent}> Items {{ get; set; }} = null!; }}"),
                ("App/Ctx2.cs", $"namespace App;\npublic partial class {ctx} {{ protected void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder mb) {{ mb.Entity<{ent}>().HasKey(x => x.{propA}); }} }}"),
            });
            return (files, ent, propA, propB, ctx);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug24");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            foreach (var (p, c) in input.files)
                scope.Write(p, c);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.Requests, r => r.Name == input.ent);
            var db = Assert.Single(result.DbContexts, c => c.Name == input.ctx);
            var entity = Assert.Single(db.Entities, e => e.Name == input.ent);
            var pa = Assert.Single(entity.Properties, p => p.Name == input.propA);
            var pb = Assert.Single(entity.Properties, p => p.Name == input.propB);
            Assert.EndsWith("Part1.cs", pa.Location?.File ?? "");
            Assert.EndsWith("Part2.cs", pb.Location?.File ?? "");
        }, trials: 8);
    }

    [Fact]
    public void Bug25_CyclicGenericSubstitutionTerminatesWithinBound_Property()
    {
        Prop.Check("BUG-25-CyclicGenericSubstitutionBound", rng =>
        {
            var iface = rng.Ident("IRec");
            var cls = rng.Ident("RecReq");
            var depth = rng.Int(2, 6);
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App;");
            sb.AppendLine($"public interface {iface}<T> : {iface}<System.Collections.Generic.List<T>> {{ }}");
            sb.AppendLine($"public sealed class {cls}<T> : {iface}<{cls}<T>>, MediatR.IRequest<int> {{ }}");
            return (code: sb.ToString(), cls, depth);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug25");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Rec.cs", input.code);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var full = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            sw.Stop();
            Assert.NotNull(full);
            Assert.True(sw.ElapsedMilliseconds < 2000);
        }, trials: 6);
    }

    [Fact]
    public void Bug26_DiamondMarkersAndIAsyncRequestIgnoreUnrelatedInterfaces_Property()
    {
        Prop.Check("BUG-26-DiamondMarkersAndIAsyncRequest", rng =>
        {
            var m1 = rng.Ident("IMarkLeft");
            var m2 = rng.Ident("IMarkRight");
            var mJoin = rng.Ident("ICommandMark");
            var req = rng.Ident("DoWorkCmd");
            var decoyDto = rng.Ident("DecoyPayload");
            var resp = rng.Pick(["string", "int", "Guid"]);
            var rootMarker = rng.Pick(["IAsyncRequest", "IRequest"]);
            var code = $$"""
                using System;
                namespace MediatR
                {
                    public interface IRequest<out TResponse> { }
                    public interface IAsyncRequest<out TResponse> { }
                }
                namespace App
                {
                    public sealed class {{decoyDto}} { }
                    public interface IUnrelated<T> { }
                    public interface {{m1}}<T> : MediatR.{{rootMarker}}<T> { }
                    public interface {{m2}}<T> : MediatR.{{rootMarker}}<T> { }
                    public interface {{mJoin}}<T> : {{m1}}<T>, {{m2}}<T> { }
                    public sealed record {{req}}() : IDisposable, IUnrelated<{{decoyDto}}>, {{mJoin}}<{{resp}}>
                    {
                        public void Dispose() { }
                    }
                }
                """;
            return (code, req, resp, decoyDto);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug26");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var r = Assert.Single(result.Requests, x => x.Name == input.req);
            Assert.Equal(input.resp, r.ResponseType);
            Assert.DoesNotContain(input.decoyDto, r.ResponseType ?? "");
            Assert.DoesNotContain("IUnrelated", r.ViaMarker ?? "");
            Assert.DoesNotContain("IDisposable", r.ViaMarker ?? "");
        }, trials: 10);
    }

    [Fact]
    public void Bug27_LegacyMediatRMultiArityIdentityDbContextAndNonGenericDecoy_Property()
    {
        Prop.Check("BUG-27-LegacyContractsAndIdentityDbContext", rng =>
        {
            var arity = rng.Int(1, 8);
            var args = string.Join(", ", Enumerable.Range(1, arity).Select(i => $"T{i}"));
            var closed = string.Join(", ", Enumerable.Range(1, arity).Select(_ => "string"));
            var ctx = rng.Ident("LegacyIdentityCtx");
            var req = rng.Ident("LegacyReq");
            var decoyH = rng.Ident("DecoyHandler");
            var code = $$"""
                namespace MediatR
                {
                    public interface IAsyncRequest<out TResponse> { }
                    public abstract class AsyncRequestHandler<TRequest> { }
                    public abstract class RequestHandler { }
                }
                namespace Microsoft.AspNetCore.Identity.EntityFrameworkCore
                {
                    public class IdentityDbContext<{{args}}> { }
                }
                namespace System.Data.Entity { public class DbContext { } }
                namespace App
                {
                    public sealed class {{ctx}} : Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext<{{closed}}> { }
                    public sealed class LegacyEf6Ctx : System.Data.Entity.DbContext { }
                    public sealed class {{req}} : MediatR.IAsyncRequest<int> { }
                    public sealed class {{req}}Handler : MediatR.AsyncRequestHandler<{{req}}> { }
                    public sealed class {{decoyH}} : MediatR.RequestHandler { }
                }
                """;
            return (code, ctx, req, decoyH);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug27");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.DbContexts, d => d.Name == input.ctx);
            Assert.Contains(result.DbContexts, d => d.Name == "LegacyEf6Ctx");
            Assert.Contains(result.Requests, r => r.Name == input.req);
            Assert.Contains(result.Handlers, h => h.Name == $"{input.req}Handler");
            Assert.DoesNotContain(result.Handlers, h => h.Name == input.decoyH);
        }, trials: 8);
    }

    [Fact]
    public void Bug28_TransitiveDbContextsKeepProjectScopeAndMixArity_Property()
    {
        Prop.Check("BUG-28-TransitiveDbContextProjectAndArity", rng =>
        {
            var baseCtx = rng.Ident("BaseCtx");
            var subCtx = rng.Ident("SubCtx");
            return (baseCtx, subCtx);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug28");
            scope.Write("Contracts/Contracts.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Contracts/C.cs", PropertyGenerators.CoreContracts);
            foreach (var proj in new[] { "ProjA", "ProjB" })
            {
                scope.Write($"{proj}/{proj}.csproj", PropertyGenerators.BuildCsproj(["../Contracts/Contracts.csproj"]));
                scope.Write($"{proj}/Ctx.cs", $$"""
                    using Microsoft.EntityFrameworkCore;
                    namespace SharedData;
                    public abstract class {{input.baseCtx}}<T> : DbContext { }
                    public abstract class {{input.baseCtx}} : {{input.baseCtx}}<int> { }
                    public sealed class {{input.subCtx}} : {{input.baseCtx}} { }
                    """);
            }
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var subs = result.DbContexts.Where(c => c.Name == input.subCtx).ToList();
            Assert.Equal(2, subs.Count);
            Assert.Contains(subs, s => s.ProjectName == "ProjA");
            Assert.Contains(subs, s => s.ProjectName == "ProjB");
        }, trials: 6);
    }

    [Fact]
    public void Bug29_LinkIndexResolvesEnclosingParentNsAndRejectsExplicitWrongNs_Property()
    {
        Prop.Check("BUG-29-LinkIndexParentAndWrongNs", rng =>
        {
            var reqName = rng.Ident("PingCmd");
            var rightH = rng.Ident("RightHandler");
            var wrongH = rng.Ident("WrongHandler");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace Root.Sub
                {
                    public sealed record {{reqName}}() : MediatR.IRequest<int>;
                }
                namespace Root.Area.Handlers
                {
                    public sealed class {{rightH}} : MediatR.IRequestHandler<Sub.{{reqName}}, int>
                    {
                        public System.Threading.Tasks.Task<int> Handle(Sub.{{reqName}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(0);
                    }
                    public sealed class {{wrongH}} : MediatR.IRequestHandler<WrongNs.{{reqName}}, int>
                    {
                        public System.Threading.Tasks.Task<int> Handle(WrongNs.{{reqName}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(0);
                    }
                }
                """;
            return (code, reqName, rightH, wrongH);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug29");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var req = Assert.Single(result.Requests, r => r.Name == input.reqName);
            Assert.Contains($"Root.Area.Handlers.{input.rightH}", req.Handlers);
            Assert.DoesNotContain($"Root.Area.Handlers.{input.wrongH}", req.Handlers);
            var rh = Assert.Single(result.Handlers, h => h.Name == input.rightH);
            Assert.Equal("Root.Sub", rh.RequestNamespace);
        }, trials: 8);
    }

    [Fact]
    public void Bug30_UnmarkedHandledNotificationsAreInventoriedWithoutDuplicates_Property()
    {
        Prop.Check("BUG-30-UnmarkedNotificationsNoDuplicates", rng =>
        {
            var m = rng.Int(1, 3);
            var u = rng.Int(1, 3);
            var marked = Enumerable.Range(0, m).Select(i => rng.Ident($"MarkedEvt{i}_")).ToList();
            var unmarked = Enumerable.Range(0, u).Select(i => rng.Ident($"PlainEvt{i}_")).ToList();
            var sb = new StringBuilder();
            sb.AppendLine(PropertyGenerators.CoreContracts);
            sb.AppendLine("namespace App;");
            foreach (var ev in marked)
            {
                sb.AppendLine($"public sealed record {ev}() : MediatR.INotification;");
                sb.AppendLine($"public sealed class {ev}H1 : MediatR.INotificationHandler<{ev}> {{ public System.Threading.Tasks.Task Handle({ev} n, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask; }}");
                sb.AppendLine($"public sealed class {ev}H2 : MediatR.INotificationHandler<{ev}> {{ public System.Threading.Tasks.Task Handle({ev} n, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask; }}");
            }
            foreach (var ev in unmarked)
            {
                sb.AppendLine($"public sealed record {ev}();");
                sb.AppendLine($"public sealed class {ev}H1 : MediatR.INotificationHandler<{ev}> {{ public System.Threading.Tasks.Task Handle({ev} n, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask; }}");
            }
            return (code: sb.ToString(), marked, unmarked);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug30");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Events.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var total = input.marked.Count + input.unmarked.Count;
            Assert.Equal(total, result.Notifications.Count);
            Assert.Equal(total, result.Notifications.Select(n => n.FullName).Distinct(StringComparer.Ordinal).Count());
            foreach (var ev in input.marked.Concat(input.unmarked))
                Assert.Contains(result.Notifications, n => n.Name == ev);
        }, trials: 8);
    }

    [Fact]
    public void Bug31_MediatorLibraryDetectorAndWolverineIgnoreCommentsAndNotificationHandlers_Property()
    {
        Prop.Check("BUG-31-WolverineAndLibraryDetector", rng =>
        {
            var realH = rng.Ident("RealWolv") + "Handler";
            var fakeH = rng.Ident("FakeComment") + "Handler";
            var notifH = rng.Ident("Notif") + "Handler";
            var cmd = rng.Ident("WolvCmd");
            var evt = rng.Ident("WolvEvt");
            var code = $$"""
                // using Mediator;
                using Wolverine;
                namespace App
                {
                    public sealed record {{cmd}}(int Id);
                    public sealed record {{evt}}(int Id) : MediatR.INotification;
                    public sealed class {{realH}}
                    {
                        public void Handle({{cmd}} command) { }
                    }
                    public sealed class {{notifH}} : MediatR.INotificationHandler<{{evt}}>
                    {
                        public System.Threading.Tasks.Task Handle({{evt}} notification, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;
                    }
                    /*
                    public sealed class {{fakeH}}
                    {
                        public void Handle({{cmd}} c) { }
                    }
                    */
                }
                """;
            return (code, realH, fakeH, notifH, cmd);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug31");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Contracts.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/WolverineStub.cs", "namespace Wolverine { }");
            scope.Write("App/Handlers.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(MediatorConventions.WolverineName, result.Conventions);
            Assert.DoesNotContain("Mediator", result.Conventions);
            Assert.Contains(result.Handlers, h => h.Name == input.realH);
            Assert.DoesNotContain(result.Handlers, h => h.Name == input.fakeH);
            Assert.DoesNotContain(result.Handlers, h => h.Name == input.notifH);
        }, trials: 8);
    }

    [Fact]
    public void Bug32_BehaviorRegistrationsResolveQualifiedTwoArgAndOpenFormsInOrder_Property()
    {
        Prop.Check("BUG-32-BehaviorRegistrationResolution", rng =>
        {
            var beh1 = rng.Ident("BehA");
            var beh2 = rng.Ident("BehB");
            var beh3 = rng.Ident("OpenBehC");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App.Behaviors
                {
                    public sealed class {{beh1}}<TReq, TRes> : MediatR.IPipelineBehavior<TReq, TRes> where TReq : notnull { }
                    public sealed class {{beh2}}<TReq, TRes> : MediatR.IPipelineBehavior<TReq, TRes> where TReq : notnull { }
                    public sealed class {{beh3}}<TReq, TRes> : MediatR.IPipelineBehavior<TReq, TRes> where TReq : notnull { }
                    public sealed record Ping() : MediatR.IRequest<int>;
                    public static class Setup
                    {
                        public static void Register(dynamic cfg)
                        {
                            // cfg.AddOpenBehavior(typeof(App.Behaviors.FakeBeh<,>));
                            cfg.AddBehavior<App.Behaviors.{{beh1}}<Ping, int>>();
                            cfg.AddBehavior<MediatR.IPipelineBehavior<Ping, int>, App.Behaviors.{{beh2}}<Ping, int>>();
                            cfg.AddOpenBehavior(typeof(MediatR.IPipelineBehavior<,>), typeof(App.Behaviors.{{beh3}}<,>));
                        }
                    }
                }
                """;
            return (code, beh1, beh2, beh3);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug32");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Beh.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var b1 = Assert.Single(result.Behaviors, b => b.Name == input.beh1);
            var b2 = Assert.Single(result.Behaviors, b => b.Name == input.beh2);
            var b3 = Assert.Single(result.Behaviors, b => b.Name == input.beh3);
            Assert.True(b1.RegistrationOrder.HasValue && b2.RegistrationOrder.HasValue && b3.RegistrationOrder.HasValue);
            Assert.True(b1.RegistrationOrder < b2.RegistrationOrder && b2.RegistrationOrder < b3.RegistrationOrder);
            Assert.DoesNotContain(result.Behaviors, b => b.Name is "IPipelineBehavior" or "FakeBeh");
        }, trials: 8);
    }

    [Fact]
    public void Bug33_RoslynMultiFilePartialEntityHierarchyDoesNotThrowSyntaxTreeMismatch_Property()
    {
        Prop.Check("BUG-33-RoslynPartialEntityNoCrash", rng =>
        {
            var ent = rng.Ident("Invoice");
            var child = rng.Ident("LineItem");
            var ctx = rng.Ident("BillingCtx");
            var pCount = rng.Int(2, 4);
            var files = new List<(string, string)>
            {
                ("App/Contracts.cs", PropertyGenerators.CoreContracts),
                ("App/Ctx.cs", $"using Microsoft.EntityFrameworkCore;\nnamespace App;\npublic class {ctx} : DbContext {{ public DbSet<{ent}> Invoices {{ get; set; }} = null!; }}"),
                ("App/Line.cs", $"namespace App;\npublic class {child} {{ public int Id {{ get; set; }} }}"),
            };
            for (var i = 0; i < pCount; i++)
            {
                var prop = i == 0
                    ? "public int Id { get; set; }"
                    : $"public System.Collections.Generic.List<{child}> Lines{i} {{ get; set; }} = new();";
                files.Add(($"App/EntityPart{i}.cs", $"namespace App;\npublic partial class {ent} {{ {prop} }}"));
            }
            return (files, ctx, ent);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug33");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            foreach (var (p, c) in input.files)
                scope.Write(p, c);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
            var db = Assert.Single(result.DbContexts, c => c.Name == input.ctx);
            Assert.Contains(db.Entities, e => e.Name == input.ent);
        }, trials: 4);
    }

    [Fact]
    public void Bug34_RoslynShadowedNewDbSetPropertiesDoNotCrash_Property()
    {
        Prop.Check("BUG-34-RoslynShadowedDbSetNoCrash", rng =>
        {
            var baseCtx = rng.Ident("BaseDb");
            var subCtx = rng.Ident("SubDb");
            var propName = rng.Ident("Records");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class BaseRow { public int Id { get; set; } }
                public class SubRow : BaseRow { public string Code { get; set; } = ""; }
                public class {{baseCtx}} : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<BaseRow> {{propName}} { get; set; } = null!;
                }
                public class {{subCtx}} : {{baseCtx}}
                {
                    public new Microsoft.EntityFrameworkCore.DbSet<SubRow> {{propName}} { get; set; } = null!;
                }
                """;
            return (code, subCtx);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug34");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Db.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
            Assert.Contains(result.DbContexts, c => c.Name == input.subCtx);
        }, trials: 4);
    }

    [Fact]
    public void Bug35_RoslynKeepsDistinctAritiesAndHonorsLineDirectives_Property()
    {
        Prop.Check("BUG-35-RoslynArityAndLineDirective", rng =>
        {
            var typeName = rng.Ident("Box");
            var mappedLine = rng.Int(100, 500);
            var code = $$$"""
                {{{PropertyGenerators.CoreContracts}}}
                namespace App;
                public class {{{typeName}}} : MediatR.IRequest<int> { }
                #line {{{mappedLine}}} "VirtualFile.cs"
                public class {{{typeName}}}<T> : MediatR.IRequest<int> { }
                public class CqrsLens { }
                """;
            return (code, typeName, mappedLine);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug35");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
            Assert.Contains(result.Requests, r => r.Name == input.typeName);
        }, trials: 4);
    }

    [Fact]
    public void Bug36_RoslynDiscoversILowercaseDbContextsAndExternalErrorBaseShapes_Property()
    {
        Prop.Check("BUG-36-RoslynILowercaseDbContextAndExternalBases", rng =>
        {
            var ctx = "Inventory" + rng.Ident("Db");
            var val = rng.Ident("ExtVal");
            var req = rng.Ident("ExtCmd");
            var beh = rng.Ident("ExtBeh");
            var code = $$"""
                namespace App;
                public class {{ctx}} : MissingExt.DbContext { }
                public sealed record {{req}}();
                public sealed class {{val}} : FluentValidation.AbstractValidator<{{req}}> { }
                public sealed class {{beh}}<TReq, TRes> : MissingPkg.IPipelineBehavior<TReq, TRes> { }
                public abstract class Abs{{beh}}<TReq, TRes> : MissingPkg.IPipelineBehavior<TReq, TRes> { }
                """;
            return (code, ctx, val, beh);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug36");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Roslyn);
            Assert.Contains(result.DbContexts, d => d.Name == input.ctx);
            Assert.Contains(result.Validators, v => v.Name == input.val);
            Assert.Contains(result.Behaviors, b => b.Name == input.beh);
            Assert.DoesNotContain(result.Behaviors, b => b.Name == $"Abs{input.beh}");
        }, trials: 4);
    }
}
