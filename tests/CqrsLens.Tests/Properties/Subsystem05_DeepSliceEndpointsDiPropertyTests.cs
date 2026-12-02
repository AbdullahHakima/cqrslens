using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem05_DeepSliceEndpointsDiPropertyTests
{
    [Fact]
    public void Bug53_DeepSliceMultilineNewDtoIsolationAndSiblingScopes_Property()
    {
        Prop.Check("BUG-53-DeepSlicePrecision", rng =>
        {
            var ent = rng.Ident("Order");
            var evt = rng.Ident("OrderPlaced");
            var handler = rng.Ident("CreateOrderHandler");
            var cmd = rng.Ident("CreateOrderCommand");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class {{ent}}
                {
                    public int Id { get; set; }
                    public void Stamp() { var unused = new DecoyEntityEvent(); }
                }
                public class DecoyEntityEvent : MediatR.INotification { }
                public class {{evt}} : MediatR.INotification { }
                public class AppDb : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{ent}}> {{ent}}s { get; set; } = null!;
                }
                public sealed record {{cmd}}() : MediatR.IRequest<int>
                {
                    public object[] {{ent}}s { get; init; } = System.Array.Empty<object>();
                }
                public sealed class {{handler}}(AppDb db, MediatR.IPublisher pub) : MediatR.IRequestHandler<{{cmd}}, int>
                {
                    public async System.Threading.Tasks.Task<int> Handle({{cmd}} request, System.Threading.CancellationToken ct)
                    {
                        var x = request.{{ent}}s.Length;
                        {
                            AppDb shadow = db;
                            _ = shadow.{{ent}}s.Add(new {{ent}}());
                        }
                        {
                            {{cmd}} shadow = request;
                            _ = shadow.{{ent}}s;
                        }
                        _ = db.{{ent}}s.Add(new {{ent}}());
                        await pub.Publish(new
                            {{evt}}(), ct);
                        return x;
                    }
                }
                """;
            return (code, handler, ent, evt);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug53");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Slice.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var h = Assert.Single(result.Handlers, x => x.Name == input.handler);
            Assert.Contains(h.TouchedEntities, e => e.Contains($"({input.ent})", StringComparison.Ordinal));
            Assert.Contains(h.PublishedNotifications, n => n.EndsWith(input.evt, StringComparison.Ordinal));
            Assert.DoesNotContain(h.PublishedNotifications, n => n.Contains("DecoyEntityEvent", StringComparison.Ordinal));
        }, trials: 8);
    }

    [Fact]
    public void Bug54_DeepSliceEndpointsIsolateSameNamedRequestsAcrossModules_Property()
    {
        Prop.Check("BUG-54-CrossModuleEndpointIsolation", rng =>
        {
            var route = $"/api/{rng.Ident("mod")}/run";
            var cmd = rng.Ident("RunCmd");
            return (route, cmd);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug54");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/ModA.cs", $$"""
                using Microsoft.AspNetCore.Mvc;
                namespace ModA;
                public sealed record {{input.cmd}}() : MediatR.IRequest<int>;
                public sealed class ModAController : ControllerBase
                {
                    [HttpPost("{{input.route}}")]
                    public object Run({{input.cmd}} cmd) => cmd;
                }
                """);
            scope.Write("App/ModB.cs", $$"""
                namespace ModB;
                public sealed record {{input.cmd}}() : MediatR.IRequest<int>;
                """);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var reqA = Assert.Single(result.Requests, r => r.Namespace == "ModA");
            var reqB = Assert.Single(result.Requests, r => r.Namespace == "ModB");
            Assert.NotEmpty(reqA.Entrypoints);
            Assert.Empty(reqB.Entrypoints);
        }, trials: 8);
    }

    [Fact]
    public void Bug55_FlowAnalyzerResolvesNestedGenericSendAndIgnoresDeclarations_Property()
    {
        Prop.Check("BUG-55-NestedGenericSendCallSite", rng =>
        {
            var cmd = rng.Ident("NestedSendCmd");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public sealed record {{cmd}}() : MediatR.IRequest<System.Collections.Generic.List<string>>;
                public class Caller
                {
                    private readonly MediatR.ISender _sender = null!;
                    // _sender.Send(new FakeCommentCmd());
                    public System.Threading.Tasks.Task<T> Send<T>(T req) => System.Threading.Tasks.Task.FromResult(req);
                    public System.Threading.Tasks.Task Go()
                        => _sender.Send<System.Collections.Generic.List<string>>(new {{cmd}}());
                }
                """;
            return (code, cmd);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug55");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Flow.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.DispatchCallSites, d => d.TargetFullName.EndsWith(input.cmd, StringComparison.Ordinal));
            Assert.DoesNotContain(result.DispatchCallSites, d => d.TargetFullName.Contains("FakeCommentCmd", StringComparison.Ordinal));
        }, trials: 8);
    }

    [Fact]
    public void Bug56_MultiHandlerClassesAndSendAsyncPublishAsyncAreEnriched_Property()
    {
        Prop.Check("BUG-56-MultiHandlerAndAsyncDispatch", rng =>
        {
            var multi = rng.Ident("MultiH");
            var cmd1 = rng.Ident("CmdOne");
            var cmd2 = rng.Ident("CmdTwo");
            var ping = rng.Ident("PingCmd");
            var evt = rng.Ident("DoneEvt");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace ModA { public sealed record {{ping}}() : MediatR.IRequest<int>; }
                namespace ModB
                {
                    using ModA;
                    public sealed record {{cmd1}}() : MediatR.IRequest<int>;
                    public sealed record {{cmd2}}() : MediatR.IRequest<int>;
                    public sealed record {{ping}}() : MediatR.IRequest<int>;
                    public sealed record {{evt}}() : MediatR.INotification;
                    public sealed class {{multi}}(MediatR.IMediator mediator)
                        : MediatR.IRequestHandler<{{cmd1}}, int>,
                          MediatR.IRequestHandler<{{cmd2}}, int>,
                          MediatR.IRequestHandler<{{ping}}, int>
                    {
                        public async System.Threading.Tasks.Task<int> Handle({{cmd1}} r, System.Threading.CancellationToken ct)
                        {
                            await mediator.SendAsync(new {{ping}}(), ct);
                            await mediator.PublishAsync(new {{evt}}(), ct);
                            return 1;
                        }
                        public System.Threading.Tasks.Task<int> Handle({{cmd2}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(2);
                        public System.Threading.Tasks.Task<int> Handle({{ping}} r, System.Threading.CancellationToken ct) => System.Threading.Tasks.Task.FromResult(3);
                    }
                }
                """;
            return (code, multi, cmd1, cmd2, ping, evt);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug56");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var hs = result.Handlers.Where(h => h.Name == input.multi).ToList();
            Assert.Equal(3, hs.Count);
            var h1 = Assert.Single(hs, h => h.RequestName.EndsWith(input.cmd1, StringComparison.Ordinal));
            Assert.Contains(h1.DispatchedRequests, d => d == $"ModA.{input.ping}");
            Assert.Contains(h1.PublishedNotifications, p => p.EndsWith(input.evt, StringComparison.Ordinal));
        }, trials: 6);
    }

    [Fact]
    public void Bug57_CtorNestedAttributesDefaultParensAndFollowingSiblingClassesIsolateCleanly_Property()
    {
        Prop.Check("BUG-57-CtorNestedAttributesAndClassIsolation", rng =>
        {
            var svc1 = rng.Ident("ISvcOne");
            var svc2 = rng.Ident("ISvcTwo");
            var h1 = rng.Ident("FirstHandler");
            var sib = rng.Ident("SiblingSvc");
            var cmd = rng.Ident("WorkCmd");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public interface {{svc1}} { void Run(); }
                public interface {{svc2}} { void Run(); }
                public class {{svc1}}Impl : {{svc1}} { public void Run() { } }
                public class {{svc2}}Impl : {{svc2}} { public void Run() { } }
                public sealed record {{cmd}}() : MediatR.IRequest<int>;
                public sealed class {{h1}} : MediatR.IRequestHandler<{{cmd}}, int>
                {
                    private readonly {{svc1}} _svc;
                    public {{h1}}([Custom(arr[0], Key = "a=b")] {{svc1}} svc, int flag = (1 + 2))
                    {
                        _svc = svc;
                    }
                    public System.Threading.Tasks.Task<int> Handle({{cmd}} r, System.Threading.CancellationToken ct)
                    {
                        System.Func<int, bool> fn = x => x == 1;
                        _svc.Run();
                        return System.Threading.Tasks.Task.FromResult(fn(1) ? 1 : 0);
                    }
                }
                public class {{sib}}
                {
                    private readonly {{svc2}} _other;
                    public {{sib}}({{svc2}} other) => _other = other;
                    public void Go() => _other.Run();
                }
                """;
            return (code, h1, svc1, svc2);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug57");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/All.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var h = Assert.Single(result.Handlers, x => x.Name == input.h1);
            Assert.Contains(h.Dependencies, d => d.Contains(input.svc1, StringComparison.Ordinal));
            Assert.DoesNotContain(h.Dependencies, d => d.Contains(input.svc2, StringComparison.Ordinal));
        }, trials: 8);
    }

    [Fact]
    public void Bug58_ControllersInheritedAreaRouteActionNameAndMultiVerbFastEndpoints_Property()
    {
        Prop.Check("BUG-58-ControllersAndFastEndpoints", rng =>
        {
            var area = rng.Ident("billing").ToLowerInvariant();
            var action = rng.Ident("Submit").ToLowerInvariant();
            var cmd = rng.Ident("SubmitOrderCommand");
            var fe = rng.Ident("MultiVerbEndpoint");
            var feCmd = rng.Ident("FeCmd");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                using Microsoft.AspNetCore.Mvc;
                namespace App.Api;
                public sealed record {{cmd}}() : MediatR.IRequest<int>;
                public sealed record {{feCmd}}() : MediatR.IRequest<int>;
                // [ApiController] fake commented controller
                [Area("{{area}}")]
                [Route(template: "[area]/[controller]")]
                public abstract class AreaBaseController : ControllerBase { }
                public class OrdersController(MediatR.ISender sender) : AreaBaseController
                {
                    [HttpPost(Name = "PostOrder")]
                    [ActionName("{{action}}")]
                    public System.Threading.Tasks.Task Create({{cmd}} cmd) => sender.Send(cmd);
                }
                public class {{fe}}(MediatR.ISender sender)
                {
                    public void Configure() { Post("/fe/{{action}}"); Put("/fe/{{action}}-put"); }
                    public System.Threading.Tasks.Task HandleAsync({{feCmd}} req) => sender.Send(req);
                }
                """;
            return (code, area, action, cmd);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug58");
            scope.Write("App.Api/App.Api.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write("App.Api/Api.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.SystemEntrypoints, e =>
                e.RouteOrTrigger.Contains(input.area, StringComparison.OrdinalIgnoreCase) &&
                e.RouteOrTrigger.Contains("orders", StringComparison.OrdinalIgnoreCase));
        }, trials: 8);
    }

    [Fact]
    public void Bug59_MinimalApiChainedMapGroupScopesAcrossClassesAndIgnoresStringDecoys_Property()
    {
        Prop.Check("BUG-59-MinimalApiChainedMapGroup", rng =>
        {
            var p1 = "/" + rng.Ident("api").ToLowerInvariant();
            var p2 = "/" + rng.Ident("grp").ToLowerInvariant();
            var p3 = "/" + rng.Ident("act").ToLowerInvariant();
            var verb = rng.Pick(["Get", "Post", "Put", "Delete", "Patch"]);
            var expectedRoute = $"{p1}{p2}{p3}";
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App.Api;
                public sealed record PingCmd() : MediatR.IRequest<int>;
                public static class Ep1
                {
                    public static void Map(dynamic app)
                    {
                        var g = app.MapGroup("{{p1}}").MapGroup("{{p2}}");
                        g.Map{{verb}}("{{p3}}", (PingCmd cmd, MediatR.ISender s) => s.Send(cmd));
                        var fake = "app.MapGet(\"/fake-in-string\", () => 1);";
                    }
                }
                public static class Ep2
                {
                    public static void Map(dynamic app)
                    {
                        var g = app.MapGroup("/other");
                        g.MapGet("/z", () => 1);
                    }
                }
                """;
            return (code, verb: verb.ToUpperInvariant(), expectedRoute);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug59");
            scope.Write("App.Api/App.Api.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write("App.Api/Endpoints.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Single(result.SystemEntrypoints, e =>
                e.Kind == SystemEntrypointKind.Http &&
                e.Method == input.verb &&
                e.RouteOrTrigger == input.expectedRoute);
            Assert.DoesNotContain(result.SystemEntrypoints, e => e.RouteOrTrigger.Contains("fake-in-string", StringComparison.Ordinal));
        }, trials: 10);
    }

    [Fact]
    public void Bug60_RazorAndBlazorIgnoreHandlerCallSitesAndUnmaskedComments_Property()
    {
        Prop.Check("BUG-60-RazorAndBlazorPrecision", rng =>
        {
            var svc = rng.Ident("ICatalogSvc");
            var impl = rng.Ident("CatalogSvc");
            var route = "/" + rng.Ident("page").ToLowerInvariant();
            return (svc, impl, route);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug60");
            scope.Write("App.Web/App.Web.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write("App.Web/Svc.cs", $$"""
                namespace App.Web;
                public interface {{input.svc}} { void Load(); }
                public class {{input.impl}} : {{input.svc}} { public void Load() { } }
                """);
            scope.Write("App.Web/Pages/Index.cshtml", $"@page \"{input.route}\"\n@model App.Web.Pages.IndexModel\n");
            scope.Write("App.Web/Pages/Index.cshtml.cs", $$"""
                namespace App.Web.Pages;
                public class IndexModel({{input.svc}} svc) : Microsoft.AspNetCore.Mvc.RazorPages.PageModel
                {
                    public void OnGetAsync()
                    {
                        svc.Load();
                        OnPostAsync();
                    }
                    public void OnPostAsync() { }
                }
                """);
            scope.Write("App.Web/Components/Dash.razor", $$"""
                @page "/dash"
                @code {
                    private {{input.svc}} _svc = null!;
                    void Init() {
                        // _svc.FakeCommentCall();
                        _svc.Load();
                    }
                }
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var razorEps = result.SystemEntrypoints.Where(e => e.Kind == SystemEntrypointKind.RazorPage).ToList();
            Assert.Contains(razorEps, e => e.RouteOrTrigger == input.route && e.Method == "GET");
            Assert.Contains(razorEps, e => e.RouteOrTrigger == input.route && e.Method == "POST");
            // Calling OnPostAsync() inside OnGetAsync() must not create duplicate POST entrypoints
            Assert.Single(razorEps, e => e.Method == "POST");
            Assert.Contains(result.SystemEntrypoints, e => e.Kind == SystemEntrypointKind.Blazor && e.RouteOrTrigger == "/dash");
        }, trials: 8);
    }

    [Fact]
    public void Bug61_ServiceRegistrationParserHandlesLambdasTryAddKeyedDbContextAndNullable_Property()
    {
        Prop.Check("BUG-61-DiRegistrationParser", rng =>
        {
            var svc1 = rng.Ident("ISvcOne");
            var impl1 = rng.Ident("SvcOne");
            var svc2 = rng.Ident("ISvcTwo");
            var impl2 = rng.Ident("SvcTwo");
            var svc3 = rng.Ident("ISvcThree");
            var impl3 = rng.Ident("SvcThree");
            var count = rng.Int(10, 30);
            var extraRegs = new StringBuilder();
            for (var i = 0; i < count; i++)
                extraRegs.AppendLine($"        services.AddScoped<App.IExtra{i}, App.Extra{i}>();");
            var extraTypes = new StringBuilder();
            for (var i = 0; i < count; i++)
                extraTypes.AppendLine($"public interface IExtra{i} {{ }} public class Extra{i} : IExtra{i} {{ }}");

            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public interface {{svc1}} { } public class {{impl1}} : {{svc1}} { }
                public interface {{svc2}} { } public class {{impl2}} : {{svc2}} { }
                public interface {{svc3}} { } public class {{impl3}} : {{svc3}} { }
                public class DecoyHelper { }
                {{extraTypes}}
                public static class Reg
                {
                    public static void Configure(dynamic services)
                    {
                        services.TryAddScoped<{{svc1}}, {{impl1}}>();
                        services.AddSingleton<{{svc2}}>(sp => { _ = typeof(DecoyHelper); return new {{impl2}}(); });
                        services.AddScoped(typeof({{svc3}}), typeof({{impl3}}));
                {{extraRegs}}
                    }
                }
                """;
            return (code, svc1, impl1, svc2, impl2, svc3, impl3);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug61");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Reg.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.ServiceResolutions, r => r.Interface == $"App.{input.svc1}" && r.Implementation == $"App.{input.impl1}");
            Assert.Contains(result.ServiceResolutions, r => r.Interface == $"App.{input.svc2}" && r.Implementation == $"App.{input.impl2}");
            Assert.Contains(result.ServiceResolutions, r => r.Interface == $"App.{input.svc3}" && r.Implementation == $"App.{input.impl3}");
            Assert.DoesNotContain(result.ServiceResolutions, r => r.Implementation?.EndsWith("DecoyHelper", StringComparison.Ordinal) == true);
        }, trials: 8);
    }

    [Fact]
    public void Bug62_ServiceCallEdgeResolverHandlesThisPrefixOpenGenericsAndStopsAtClassEnd_Property()
    {
        Prop.Check("BUG-62-ServiceCallEdgesAndOpenGenerics", rng =>
        {
            var repoIface = rng.Ident("IRepository");
            var repoImpl = rng.Ident("EfRepository");
            var svcIface = rng.Ident("IAudit");
            var svcImpl = rng.Ident("AuditSvc");
            var handler = rng.Ident("OrderHandler");
            var cmd = rng.Ident("OrderCmd");
            var ent = rng.Ident("OrderEntity");
            var code = $$"""
                {{PropertyGenerators.CoreContracts}}
                namespace App;
                public class {{ent}} { public int Id { get; set; } }
                public interface {{repoIface}}<T> { void Save(T item); }
                public class {{repoImpl}}<T> : {{repoIface}}<T> { public void Save(T item) { } }
                public interface {{svcIface}} { void Log(); }
                public class {{svcImpl}} : {{svcIface}} { public void Log() { } }
                public class OtherSvc : {{svcIface}} { public void Log() { } }
                public sealed record {{cmd}}() : MediatR.IRequest<int>;
                public static class Setup
                {
                    public static void Add(dynamic services)
                    {
                        services.AddScoped(typeof({{repoIface}}<>), typeof({{repoImpl}}<>));
                        services.AddScoped<{{svcIface}}, {{svcImpl}}>();
                    }
                }
                public sealed class {{handler}}({{repoIface}}<{{ent}}> repo, {{svcIface}} audit) : MediatR.IRequestHandler<{{cmd}}, int>
                {
                    public System.Threading.Tasks.Task<int> Handle({{cmd}} r, System.Threading.CancellationToken ct)
                    {
                        this.audit.Log();
                        repo.Save(new {{ent}}());
                        return System.Threading.Tasks.Task.FromResult(1);
                    }
                }
                public class UnrelatedFollowingClass
                {
                    public void Fake(dynamic repo) => repo.ShouldNotLeak();
                }
                """;
            return (code, handler, svcImpl, repoImpl);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug62");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Calls.cs", input.code);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var fromH = result.ServiceCallEdges.Where(e => e.From == $"App.{input.handler}").ToList();
            Assert.Contains(fromH, e => e.To == $"App.{input.svcImpl}" && e.Method == "Log");
            Assert.Contains(fromH, e => e.To.Contains(input.repoImpl, StringComparison.Ordinal) && e.Method == "Save");
            Assert.DoesNotContain(fromH, e => e.Method == "ShouldNotLeak");
        }, trials: 8);
    }
}
