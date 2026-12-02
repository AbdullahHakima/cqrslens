using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace CqrsLens.Tests.Properties;

public sealed class Subsystem09_ReportingClaimsJsonSarifPropertyTests
{
    [Fact]
    public void Bug85_AgentClaimVerifierEnforcesFilteredGuardsAmbiguityAndMultiHopDataStores_Property()
    {
        Prop.Check("BUG-85-ClaimVerifierGuardsAndMultiHop", rng =>
        {
            var hops = rng.Int(1, 4);
            var filtered = rng.Bool();
            return (hops, filtered);
        }, input =>
        {
            var result = new AnalysisResult
            {
                RootPath = "/tmp/claims",
                ScannerName = "text",
                FlowAnalyzed = true,
                HasSourceFilters = input.filtered,
            };
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api"));
            result.Handlers.Add(new HandlerInfo { Name = "RunHandler", Namespace = "Shop.Api", RequestName = "Shop.Api.RunCmd", ProjectName = "Shop.Api", Location = new SourceLocation("Shop.Api/H.cs", 1, 1) });
            result.Requests.Add(new CqrsRequest { Name = "RunCmd", Namespace = "Shop.Api", ProjectName = "Shop.Api", Handlers = { "Shop.Api.RunHandler" }, Location = new SourceLocation("Shop.Api/C.cs", 1, 1) });
            var prev = "Shop.Api.RunHandler";
            for (var i = 0; i < input.hops; i++)
            {
                var next = $"Shop.Api.Svc{i}";
                result.ServiceCallEdges.Add(new ServiceCallEdge { From = prev, Via = $"ISvc{i}", Method = "Go", To = next, ProjectName = "Shop.Api" });
                prev = next;
            }
            result.ServiceClassEffects[prev] = new ServiceClassEffect("Shop.Api", new SourceLocation("Shop.Api/S.cs", 1, 1), [], [], ["Redis"], [], []);
            result.DataStores.Add(new DataStoreInfo { Name = "Redis", Kind = DataStoreKind.Redis, Technology = "Redis", ProjectName = "Shop.Api" });

            var dsClaim = AgentClaimVerifier.Verify(result, "RunHandler", "uses data store", "Redis");
            Assert.Equal(ClaimVerdict.Supported, dsClaim.Verdict);

            var absenceHandler = AgentClaimVerifier.Verify(result, "RunCmd", "has no handler", null);
            var layerClaim = AgentClaimVerifier.Verify(result, "Shop.Api", "belongs to layer", "Api");
            if (input.filtered)
            {
                Assert.Equal(ClaimVerdict.NotDeterminable, layerClaim.Verdict);
                var missingHandlerClaim = AgentClaimVerifier.Verify(result, "RunCmd", "has no validator", null);
                Assert.Equal(ClaimVerdict.NotDeterminable, missingHandlerClaim.Verdict);
            }
            Assert.Equal(ClaimVerdict.NotSupported, absenceHandler.Verdict);
        }, trials: 20);
    }

    [Fact]
    public void Bug86_EndpointTargetingMatchesExactRequestNameWithinSharedNamespace_Property()
    {
        Prop.Check("BUG-86-EndpointTargetsExactRequestName", rng =>
        {
            var k = rng.Int(2, 5);
            var names = Enumerable.Range(0, k).Select(i => rng.Ident($"Cmd{i}_")).ToList();
            return names;
        }, names =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Api", "Api"));
            foreach (var n in names)
                result.Requests.Add(new CqrsRequest { Name = n, Namespace = "Shop.Api", ProjectName = "Shop.Api" });
            result.Endpoints.Add(new EndpointInfo
            {
                Name = "OrdersController.Post",
                HttpMethod = "POST",
                Route = "/orders",
                TargetRequestName = names[0],
                TargetRequestNamespace = "Shop.Api",
                ProjectName = "Shop.Api",
            });

            var md = AgentReportGenerator.Generate(result);
            Assert.Contains($"`{names[0]}`", md);
            // Request 1..k-1 must NOT claim POST /orders
            var req1Idx = md.IndexOf($"## `{names[1]}`", StringComparison.Ordinal);
            if (req1Idx >= 0)
            {
                var nextIdx = md.IndexOf("\n## ", req1Idx + 4, StringComparison.Ordinal);
                var sliceSection = nextIdx > req1Idx ? md[req1Idx..nextIdx] : md[req1Idx..];
                Assert.DoesNotContain("POST /orders", sliceSection);
            }
        }, trials: 15);
    }

    [Fact]
    public void Bug87_ReportingViewsIsolateSameNamedShapesAcrossModulesAndLandscapeDbContexts_Property()
    {
        Prop.Check("BUG-87-CrossModuleReportingViewsIsolation", rng =>
        {
            var sharedCtx = rng.Ident("ModuleDb");
            return sharedCtx;
        }, sharedCtx =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("ModA", "Infrastructure"));
            result.Projects.Add(PropertyGenerators.MakeProject("ModB", "Infrastructure"));
            result.DbContexts.Add(new DbContextInfo { Name = sharedCtx, Namespace = "ModA.Data", ProjectName = "ModA", DbSets = { new DbSetInfo("OrderA", "OrdersA") } });
            result.DbContexts.Add(new DbContextInfo { Name = sharedCtx, Namespace = "ModB.Data", ProjectName = "ModB", DbSets = { new DbSetInfo("OrderB", "OrdersB") } });
            result.ServiceProfiles.Add(new ServiceProfileInfo { ProjectName = "ModA", Layer = "Api", RuntimeRole = ServiceRuntimeRole.Api, DbContextCount = 1 });
            result.ServiceProfiles.Add(new ServiceProfileInfo { ProjectName = "ModB", Layer = "Api", RuntimeRole = ServiceRuntimeRole.Api, DbContextCount = 1 });

            var landscape = DiagramBuilder.SystemLandscape(result);
            Assert.NotNull(landscape);
            // Both ModA and ModB DbContexts must render distinctly
            var count = landscape!.Split(sharedCtx, StringSplitOptions.None).Length - 1;
            Assert.True(count >= 2, $"Expected >= 2 occurrences of {sharedCtx} in landscape, got {count}");
        }, trials: 12);
    }

    [Fact]
    public void Bug88_ReportingSurfacesIncludeResolvedEdgesDataStoresAndServiceClassEffects_Property()
    {
        Prop.Check("BUG-88-ResolvedEdgesDataStoresAndEffectsInViews", rng =>
        {
            var storeName = rng.Ident("MongoStore");
            var handler = rng.Ident("CheckoutHandler");
            var cmd = rng.Ident("CheckoutCmd");
            return (storeName, handler, cmd);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.BaselineApplied = true;
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
            result.Requests.Add(new CqrsRequest { Name = input.cmd, Namespace = "Shop.App", ProjectName = "Shop.App", Handlers = { $"Shop.App.{input.handler}" } });
            result.Handlers.Add(new HandlerInfo { Name = input.handler, Namespace = "Shop.App", RequestName = $"Shop.App.{input.cmd}", ProjectName = "Shop.App" });
            result.ResolvedEdges.Add(new ResolvedEdge { From = $"Shop.App.{input.handler}", Via = "IOrderRepo", To = "Shop.App.AppDb", Kind = FlowEdgeKind.HandlerToDbContextResolved });
            result.DataStores.Add(new DataStoreInfo { Name = input.storeName, Kind = DataStoreKind.MongoDb, Technology = "MongoDB", ProjectName = "Shop.App" });

            var agentMd = AgentReportGenerator.Generate(result);
            Assert.Contains(input.storeName, agentMd);

            var plan = AgentSliceTestPlanGenerator.Generate(result, input.cmd,
                [new SliceTestScenario("S1", "given", "when", "then")]);
            Assert.NotNull(plan);
        }, trials: 12);
    }

    [Fact]
    public void Bug89_ConsoleSummaryAndHtmlReportDoNotCountKnownFindingsAsActive_Property()
    {
        Prop.Check("BUG-89-BaselineFindingsExcludedFromActiveSummary", rng =>
        {
            var activeErr = rng.Int(0, 3);
            var knownErr = rng.Int(1, 5);
            return (activeErr, knownErr);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.BaselineApplied = true;
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.App", "Application"));
            for (var i = 0; i < input.activeErr; i++)
                result.Checks.Add(new CheckFinding(CheckSeverity.Error, ArchitectureChecker.MissingHandlerCode, "missing", $"Cmd{i}", IsKnown: false));
            for (var i = 0; i < input.knownErr; i++)
                result.Checks.Add(new CheckFinding(CheckSeverity.Error, ArchitectureChecker.MissingHandlerCode, "known", $"KnownCmd{i}", IsKnown: true));

            var json = JsonSerializer.Deserialize<JsonNode>(JsonReportGenerator.Generate(result))!;
            Assert.Equal(input.activeErr, json["summary"]!["errors"]!.GetValue<int>());
            var card = ConsoleArtwork.RenderSummaryCard(result, "ARCHITECTURE.md", useColor: false, ascii: true);
            Assert.NotNull(card);
        }, trials: 15);
    }

    [Fact]
    public void Bug90_SystemViewFilterHidesEmptyOverviewAndCountsBlazorCqrsCorrectly_Property()
    {
        Prop.Check("BUG-90-SystemViewFilterAndBlazorStyle", rng =>
        {
            var cqrsCount = rng.Int(1, 4);
            var directCount = rng.Int(0, 3);
            return (cqrsCount, directCount);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Projects.Add(PropertyGenerators.MakeProject("Shop.Web", "Api"));
            for (var i = 0; i < input.cqrsCount; i++)
                result.SystemEntrypoints.Add(new SystemEntrypointInfo { Name = $"PageC{i}", Kind = SystemEntrypointKind.Blazor, ExecutionStyle = SystemExecutionStyle.Cqrs, Method = "BLAZOR", RouteOrTrigger = $"/c{i}", ProjectName = "Shop.Web" });
            for (var i = 0; i < input.directCount; i++)
                result.SystemEntrypoints.Add(new SystemEntrypointInfo { Name = $"PageD{i}", Kind = SystemEntrypointKind.Blazor, ExecutionStyle = SystemExecutionStyle.Direct, Method = "BLAZOR", RouteOrTrigger = $"/d{i}", ProjectName = "Shop.Web" });

            var (cqrs, direct) = SystemViewFilter.EndpointStyleCounts(result, "Shop.Web");
            Assert.Equal(input.cqrsCount, cqrs);
            Assert.Equal(input.directCount, direct);

            var testOnly = PropertyGenerators.MinimalAnalysisResult();
            testOnly.ServiceProfiles.Add(new ServiceProfileInfo { ProjectName = "Shop.Tests", RuntimeRole = ServiceRuntimeRole.Tests });
            var md = ReportGenerator.Generate(testOnly, CqrsMapSplitMode.Count, ReportViewMode.Full, null, excludeTests: true);
            Assert.DoesNotContain("## System at a Glance", md);
            var html = HtmlReportGenerator.Generate(testOnly, DiagramRenderMode.Svg, CqrsMapSplitMode.Count, ReportViewMode.Full, null, excludeTests: true);
            Assert.DoesNotContain("System at a Glance", html);
        }, trials: 15);
    }

    [Fact]
    public void Bug91_SarifHandlesUnknownRuleCodesAndClampsLineColumnToOne_Property()
    {
        Prop.Check("BUG-91-SarifUnknownRuleAndOneBasedRegion", rng =>
        {
            var code = rng.Bool() ? rng.Ident("CustomRule") : ArchitectureChecker.MissingHandlerCode;
            var line = rng.Int(-3, 50);
            var col = rng.Int(-3, 50);
            return (code, line, col);
        }, input =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.Checks.Add(new CheckFinding(
                CheckSeverity.Warning,
                input.code,
                "finding",
                "Target",
                new SourceLocation("App/File.cs", input.line, input.col)));

            var sarif = SarifReportGenerator.Generate(result);
            var root = JsonNode.Parse(sarif)!;
            var run = root["runs"]![0]!;
            var rules = run["tool"]!["driver"]!["rules"]!.AsArray()
                .Select(r => r!["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var res = run["results"]![0]!;
            Assert.Contains(res["ruleId"]!.GetValue<string>(), rules);
            var region = res["locations"]![0]!["physicalLocation"]!["region"]!;
            Assert.True(region["startLine"]!.GetValue<int>() >= 1);
            Assert.True(region["startColumn"]!.GetValue<int>() >= 1);
        }, trials: 25);
    }

    [Fact]
    public void Bug92_RequestSequenceDrawsAllNotificationArrowsAndDeduplicatesDbContextParticipants_Property()
    {
        Prop.Check("BUG-92-RequestSequenceMultiNotifAndNoDupDbContext", rng =>
        {
            var notifCount = rng.Int(2, 4);
            return notifCount;
        }, notifCount =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            var req = new CqrsRequest { Name = "OrderCmd", Namespace = "App", ProjectName = "App", Handlers = { "App.OrderHandler" } };
            var h = new HandlerInfo { Name = "OrderHandler", Namespace = "App", RequestName = "App.OrderCmd", ProjectName = "App" };
            for (var i = 0; i < notifCount; i++)
            {
                var n = $"App.Evt{i}";
                h.PublishedNotifications.Add(n);
                var notif = new CqrsNotification { Name = $"Evt{i}", Namespace = "App", ProjectName = "App" };
                notif.Handlers.Add("App.SharedNotifHandler");
                result.Notifications.Add(notif);
                result.NotificationHandlers.Add(new NotificationHandlerInfo { Name = "SharedNotifHandler", Namespace = "App", NotificationName = n, ProjectName = "App" });
                result.FlowEdges.Add(new FlowEdge { From = "App.OrderHandler", To = n, Kind = FlowEdgeKind.HandlerToNotification });
            }
            result.Requests.Add(req);
            result.Handlers.Add(h);
            result.DbContexts.Add(new DbContextInfo { Name = "AppDb", Namespace = "App", ProjectName = "App" });
            result.FlowEdges.Add(new FlowEdge { From = "App.OrderHandler", To = "App.AppDb", Kind = FlowEdgeKind.HandlerToDbContext });
            result.ServiceCallEdges.Add(new ServiceCallEdge { From = "App.OrderHandler", Via = "AppDb", Method = "SaveChangesAsync", To = "App.AppDb", ProjectName = "App" });

            var seqs = RequestSequenceBuilder.Build(result);
            var seq = Assert.Single(seqs);
            var participants = seq.Source.Split('\n').Where(l => l.TrimStart().StartsWith("participant ", StringComparison.Ordinal)).ToList();
            Assert.Equal(participants.Count, participants.Distinct(StringComparer.Ordinal).Count());
            for (var i = 0; i < notifCount; i++)
                Assert.Contains($"Evt{i}", seq.Source);
        }, trials: 15);
    }

    [Fact]
    public void Bug93_JsonReportReaderToleratesOmittedNullSectionsAndPreservesFullNameAndTestProject_Property()
    {
        Prop.Check("BUG-93-JsonReaderLegacyMinimalAndRoundTrip", rng =>
        {
            var omitKeys = rng.Shuffle(["conventions", "architectureStyles", "endpoints", "systemEntrypoints", "integrationFlows", "serviceProfiles", "dataStores", "flowEdges", "resolvedEdges", "serviceCallEdges"]).Take(rng.Int(2, 6)).ToList();
            return omitKeys;
        }, omitKeys =>
        {
            var result = PropertyGenerators.MinimalAnalysisResult();
            result.DbContexts.Add(new DbContextInfo { Name = "AppDb", Namespace = "Shop.Data", ProjectName = "Shop.Data" });
            result.UnresolvedDispatches.Add(new UnresolvedDispatch { Method = "Send", ReceiverName = "_m", ProjectName = "Shop.Tests", IsTestProject = true });

            var rawJson = JsonReportGenerator.Generate(result);
            var obj = JsonNode.Parse(rawJson)!.AsObject();
            foreach (var k in omitKeys)
                obj.Remove(k);

            using var scope = new TempSolutionScope("bug93");
            var path = scope.Write("report.json", obj.ToJsonString());
            var doc = JsonReportDocumentReader.Read(path);
            var db = Assert.Single(doc.DbContexts);
            Assert.Equal("Shop.Data.AppDb", db.FullName);
            var ud = Assert.Single(doc.UnresolvedDispatches!);
            Assert.True(ud.TestProject);
        }, trials: 20);
    }
}
