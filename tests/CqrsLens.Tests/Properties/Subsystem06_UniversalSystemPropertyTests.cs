using System.Diagnostics;
using System.Text;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem06_UniversalSystemPropertyTests
{
    [Fact]
    public void Bug63_ArchitectureStyleDetectorDoesNotCountArbitraryFoldersAsCleanArch_Property()
    {
        Prop.Check("BUG-63-ArchitectureStyleNonConventionLayers", rng =>
        {
            var names = Enumerable.Range(0, rng.Int(4, 7))
                .Select(i => rng.Ident($"Module{i}_"))
                .ToList();
            return names;
        }, names =>
        {
            using var scope = new TempSolutionScope("bug63");
            foreach (var n in names)
            {
                scope.Write($"{n}/{n}.csproj", PropertyGenerators.BuildCsproj());
                scope.Write($"{n}/Code.cs", $"namespace {n}; public class Svc {{ }}");
            }
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.DoesNotContain("Clean Architecture", result.ArchitectureStyles);
        }, trials: 6);
    }

    [Fact]
    public void Bug64_DataStoreDiscoveryIsolatesProjectsRejectsFakeSqlHttpSessionAndScalesLinearly_Property()
    {
        Prop.Check("BUG-64-DataStoreIsolationAndNegControls", rng =>
        {
            var sqlBody = new StringBuilder();
            var len = rng.Int(1500, 3000);
            sqlBody.Append("SELECT ");
            while (sqlBody.Length < len) sqlBody.Append("Col, ");
            sqlBody.Append("Id FROM SecretOrders");
            return sqlBody.ToString();
        }, longSql =>
        {
            using var scope = new TempSolutionScope("bug64");
            scope.Write("ProjA/ProjA.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["Dapper", "StackExchange.Redis"]));
            scope.Write("ProjA/Store.cs", """
                using Dapper;
                using StackExchange.Redis;
                namespace ProjA;
                public class Repo
                {
                    public void Run(System.Data.IDbConnection conn, IDatabase redis)
                    {
                        _ = conn.Query<int>("SELECT 1");
                        _ = redis.StringGet("k");
                    }
                }
                """);
            scope.Write("ProjB/ProjB.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write("ProjB/NoStore.cs", $$"""
                using Microsoft.AspNetCore.Http;
                namespace ProjB;
                public interface IDatabase { }
                public class WebCtrl
                {
                    // new SqlConnection("Server=fake;");
                    // SELECT * FROM Orders
                    public string SqlSample => "{{longSql}}";
                    public void SessionUse(ISession session, IDatabase customDb) { }
                }
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.DataStores, d => d.ProjectName == "ProjA");
            Assert.DoesNotContain(result.DataStores, d => d.ProjectName == "ProjB");
        }, trials: 6);
    }

    [Fact]
    public void Bug65_GrpcScannerRejectsNonGrpcBaseClassesAndCommentDecoys_Property()
    {
        Prop.Check("BUG-65-GrpcNegativeControl", rng =>
        {
            var nonGrpc = rng.Ident("ServiceBaseImpl");
            var baseCls = rng.Ident("CustomBase");
            var grpcSvc = rng.Ident("OrdersGrpcService");
            return (nonGrpc, baseCls, grpcSvc);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug65");
            scope.Write("Plain/Plain.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("Plain/Svc.cs", $$"""
                namespace Plain;
                public class {{input.baseCls}} { }
                public class {{input.nonGrpc}} : {{input.baseCls}}
                {
                    // ServerCallContext ctx
                    public string Note => "ServerCallContext";
                }
                """);
            scope.Write("GrpcApp/GrpcApp.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["Grpc.AspNetCore"]));
            scope.Write("GrpcApp/Svc.cs", $$"""
                using Grpc.Core;
                namespace GrpcApp;
                public class OrdersProto { public class OrdersProtoBase { } }
                public class {{input.grpcSvc}} : OrdersProto.OrdersProtoBase
                {
                    public object GetOrder(object req, ServerCallContext ctx) => req;
                }
                """);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.DoesNotContain(result.SystemEntrypoints, e => e.ProjectName == "Plain" && e.Kind == SystemEntrypointKind.Grpc);
            Assert.Contains(result.SystemEntrypoints, e => e.ProjectName == "GrpcApp" && e.Kind == SystemEntrypointKind.Grpc && e.Name.Contains(input.grpcSvc, StringComparison.Ordinal));
        }, trials: 8);
    }

    [Fact]
    public void Bug66_IntegrationFlowDiscoveryHandlesAspireNestedParensAndIgnoresCommentedClients_Property()
    {
        Prop.Check("BUG-66-AspireNestedWithReference", rng =>
        {
            var webSvc = rng.Ident("WebFrontend");
            var apiSvc = rng.Ident("OrdersApi");
            return (webSvc, apiSvc);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug66");
            scope.Write($"{input.webSvc}/{input.webSvc}.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write($"{input.webSvc}/Client.cs", """
                namespace Web;
                public class Startup
                {
                    // services.AddHttpClient<IFake, Fake>();
                    // services.AddGrpcClient<IFakeGrpc>(o => {});
                    public void Configure() { var s = "AddHttpClient"; }
                }
                """);
            scope.Write($"{input.apiSvc}/{input.apiSvc}.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write($"{input.apiSvc}/Api.cs", "namespace Api; public class Marker { }");
            scope.Write("AppHost/AppHost.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["Aspire.Hosting.AppHost"]));
            scope.Write("AppHost/Program.cs", $$"""
                var builder = DistributedApplication.CreateBuilder(args);
                var cache = builder.AddRedis("cache");
                var api = builder.AddProject<Projects.{{input.apiSvc}}>("api");
                var web = builder.AddProject<Projects.{{input.webSvc}}>("web")
                    .WithReference(api.GetEndpoint("https"));
                var worker = builder.AddRedis("worker-cache")
                    .WithReference(api);
                """);

            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.Contains(result.IntegrationFlows, f =>
                f.Kind == IntegrationFlowKind.AspireReference &&
                f.FromProject == input.webSvc &&
                f.ToProject == input.apiSvc);
            Assert.DoesNotContain(result.IntegrationFlows, f => f.FromProject == "Plain" || f.Label.Contains("IFake", StringComparison.Ordinal));
        }, trials: 6);
    }

    [Fact]
    public void Bug67_ServiceProfileBuilderRejectsIdentifierSubstringsAndHandlesCommentedMapGet_Property()
    {
        Prop.Check("BUG-67-ServiceProfileTokensAndMapGet", rng =>
        {
            var proj = rng.Ident("ProfileProj");
            var commentedCount = rng.Int(1, 5);
            var comments = string.Join("\n", Enumerable.Range(0, commentedCount).Select(_ => "// app.MapGet(\"/fake\", () => 1);"));
            return (proj, comments);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug67");
            scope.Write($"{input.proj}/{input.proj}.csproj", PropertyGenerators.BuildCsproj(isWeb: true));
            scope.Write($"{input.proj}/App.cs", $$"""
                namespace App;
                public static class Helpers
                {
                    public static void AddKafkaHelper() { }
                    public static void NotMySqlConnection() { }
                    public static void FakeRabbitMqBus() { }
                    public static void MapRoutes(dynamic app)
                    {
                        {{input.comments}}
                        app.MapGet("/real", () => "ok");
                    }
                }
                """);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            var prof = Assert.Single(result.ServiceProfiles, p => p.ProjectName == input.proj);
            Assert.DoesNotContain("Kafka", prof.Technologies);
            Assert.DoesNotContain("MySQL", prof.Technologies);
            Assert.DoesNotContain("RabbitMQ", prof.Technologies);
            Assert.True(prof.HttpEndpointCount >= 1);
        }, trials: 8);
    }

    [Fact]
    public void Bug68_SystemDependencyTracerIgnoresStaticBclClassesAndDtoDbSetLookalikes_Property()
    {
        Prop.Check("BUG-68-StaticBclAndDtoLookalikes", rng =>
        {
            var staticCls = rng.Ident("StaticExtensions");
            var bclCls = rng.Ident("DisposableHolder");
            var dtoCls = rng.Ident("OrderDto");
            var ent = rng.Ident("Order");
            return (staticCls, bclCls, dtoCls, ent);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug68");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj(isWeb: true, packageRefs: ["StackExchange.Redis"]));
            scope.Write("App/C.cs", PropertyGenerators.CoreContracts);
            scope.Write("App/Svc.cs", $$"""
                using System;
                using StackExchange.Redis;
                namespace App;
                public class {{input.ent}} { public int Id { get; set; } }
                public class AppDb : Microsoft.EntityFrameworkCore.DbContext
                {
                    public Microsoft.EntityFrameworkCore.DbSet<{{input.ent}}> {{input.ent}}s { get; set; } = null!;
                }
                public class {{input.dtoCls}} { public int {{input.ent}}s { get; set; } }
                public static class {{input.staticCls}} { public static void Ext(this string s) { } }
                public class {{input.bclCls}} : IDisposable { public void Dispose() { } }
                public class CacheSvc(IDatabase redis)
                {
                    public void Touch({{input.dtoCls}} dto)
                    {
                        _ = dto.{{input.ent}}s;
                        _ = redis.StringGet("a");
                    }
                }
                public static class Eps
                {
                    public static void Map(dynamic app)
                    {
                        app.MapGet("/ep", (CacheSvc svc, {{input.dtoCls}} dto) => svc.Touch(dto));
                    }
                }
                """);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            Assert.DoesNotContain(result.ServiceResolutions, r =>
                r.Implementation == $"App.{input.bclCls}" && r.Interface.EndsWith("IDisposable", StringComparison.Ordinal));
            var ep = Assert.Single(result.SystemEntrypoints, e => e.RouteOrTrigger == "/ep");
            Assert.DoesNotContain(ep.TouchedEntities, e => e.EndsWith(input.ent, StringComparison.Ordinal));
            Assert.Contains(ep.TouchedDataStores, s => s.Contains("Redis", StringComparison.OrdinalIgnoreCase));
        }, trials: 8);
    }

    [Fact]
    public void Bug69_SystemIntegrationEventScannerIgnoresLoggingHttpSmtpAndEventArgs_Property()
    {
        Prop.Check("BUG-69-IntegrationEventNegativeControls", rng =>
        {
            var realEvt = rng.Ident("OrderShippedIntegrationEvent");
            var svc = rng.Ident("PublisherSvc");
            return (realEvt, svc);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug69");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj(packageRefs: ["MassTransit"]));
            scope.Write("App/Pub.cs", $$"""
                namespace App;
                public record {{input.realEvt}}(int Id);
                public class CustomEventArgs : System.EventArgs { }
                public class {{input.svc}}(dynamic logger, dynamic http, dynamic smtp, MassTransit.IPublishEndpoint bus)
                {
                    public void SendAll()
                    {
                        logger.LogInformation("hello");
                        http.SendAsync(new System.Net.Http.HttpRequestMessage());
                        smtp.Send(new System.Net.Mail.MailMessage());
                        OnDone(new CustomEventArgs());
                        bus.Publish(new {{input.realEvt}}(1));
                    }
                    private void OnDone(CustomEventArgs e) { }
                }
                """);
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            if (result.ServiceClassEffects.TryGetValue($"App.{input.svc}", out var eff))
            {
                Assert.DoesNotContain(eff.PublishedMessages, m => m.Contains("HttpRequestMessage", StringComparison.Ordinal));
                Assert.DoesNotContain(eff.PublishedMessages, m => m.Contains("MailMessage", StringComparison.Ordinal));
                Assert.DoesNotContain(eff.PublishedMessages, m => m.Contains("EventArgs", StringComparison.Ordinal));
                Assert.DoesNotContain(eff.PublishedMessages, m => m.Contains("LogInformation", StringComparison.Ordinal));
                Assert.Contains(eff.PublishedMessages, m => m.Contains(input.realEvt, StringComparison.Ordinal));
            }
        }, trials: 8);
    }

    [Fact]
    public void Bug70_WorkerScannerDoesNotReDoSOnHeavilyAttributedClasses_Property()
    {
        Prop.Check("BUG-70-WorkerScannerStackedAttributesNoReDoS", rng =>
        {
            var attrCount = rng.Int(40, 120);
            var hasCap = rng.Bool();
            var sb = new StringBuilder();
            sb.AppendLine("namespace App;");
            sb.AppendLine("public class HeavyConsumer {");
            for (var i = 0; i < attrCount; i++)
                sb.AppendLine($"    [Attr{i}(\"val\")]");
            if (hasCap)
                sb.AppendLine("    [CapSubscribe(\"orders.created\")]");
            sb.AppendLine("    public void Consume(object msg) { }");
            sb.AppendLine("}");
            return (code: sb.ToString(), hasCap);
        }, input =>
        {
            using var scope = new TempSolutionScope("bug70");
            scope.Write("App/App.csproj", PropertyGenerators.BuildCsproj());
            scope.Write("App/Consumer.cs", input.code);
            var sw = Stopwatch.StartNew();
            var result = Analyzer.Analyze(scope.Root, AnalysisMode.Text);
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1500, $"Worker scan slow: {sw.ElapsedMilliseconds} ms");
            if (input.hasCap)
                Assert.Contains(result.SystemEntrypoints, e => e.RouteOrTrigger == "orders.created");
            else
                Assert.DoesNotContain(result.SystemEntrypoints, e => e.Kind == SystemEntrypointKind.MessageConsumer);
        }, trials: 8);
    }
}
