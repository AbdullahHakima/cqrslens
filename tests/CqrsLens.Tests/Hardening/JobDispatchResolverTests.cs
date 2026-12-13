using Xunit;

namespace CqrsLens.Tests.Hardening;

public sealed class JobDispatchResolverTests
{
    private const string Requests = """
        using MediatR;
        namespace Orders;
        public interface IWork : IRequest { }
        public abstract class WorkBase : IWork { }
        public class ProcessQueue : WorkBase { }
        public class ProcessQueueHandler : IRequestHandler<ProcessQueue> { }
        """;
    private const string Job = """
        using Quartz;
        using Orders;
        using Jobs.Helpers;
        namespace Jobs;
        public class Nightly : IJob
        {
            public async Task Execute(IJobExecutionContext context)
            {
                await Relay.Run(new ProcessQueue());
            }
        }
        """;
    private const string Helper = """
        using Autofac;
        using MediatR;
        using Orders;
        namespace Jobs.Helpers;
        internal static class Relay
        {
            internal static async Task Run(IWork work)
            {
                using (var scope = Root.BeginLifetimeScope())
                {
                    var mediator = scope.Resolve<IMediator>();
                    await mediator.Send(work);
                }
            }
        }
        """;

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void StaticForwarder_RecordsOnlyTheConcreteJobSite(AnalysisMode mode)
    {
        using var fx = new HardeningFixture("job-forward");
        fx.Project("Worker")
            .File("Worker/Requests.cs", Requests)
            .File("Worker/Nightly.cs", Job)
            .File("Worker/Relay.cs", Helper)
            .File("Worker/Unrelated.cs", Helper.Replace("Jobs.Helpers", "Unrelated").Replace("await mediator.Send(work);", ""));

        var result = Analyzer.Analyze(fx.Root, mode);
        var site = Assert.Single(result.DispatchCallSites);
        Assert.Equal("Orders.ProcessQueue", site.TargetFullName);
        Assert.Equal("Jobs.Nightly", site.SenderFullName);
        Assert.Equal(DispatchTargetKind.Request, site.TargetKind);
        Assert.False(site.IsTestProject);
        Assert.Equal("Worker/Nightly.cs", site.Location!.File.Replace('\\', '/'));
        Assert.Equal(9, site.Location.Line);
        Assert.DoesNotContain(result.Checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode);
        Assert.Contains(result.UnresolvedDispatches, d => d.Method == "Send" && d.Location!.File.EndsWith("Relay.cs"));
    }

    [Theory]
    [InlineData(AnalysisMode.Text)]
    [InlineData(AnalysisMode.Roslyn)]
    public void AJobMentionOrUnprovenHelper_MustNotHideTheWarning(AnalysisMode mode)
    {
        var cases = new (string Name, string Entry, string Relay)[]
        {
            ("NoSend", Job, Helper.Replace("await mediator.Send(work);", "Log(work); // mediator.Send(work);")),
            ("OtherArgument", Job, Helper.Replace("Send(work)", "Send(other)")),
            ("Reassigned", Job, Helper.Replace("await mediator.Send", "work = next; await mediator.Send")),
            ("Conditional", Job, Helper.Replace("await mediator.Send", "if (enabled) await mediator.Send")),
            ("Nested", Job, Helper.Replace("await mediator.Send", "async Task Later() => await mediator.Send")),
            ("WrongReceiver", Job, Helper.Replace("Resolve<IMediator>", "Resolve<Mailer>")),
            ("WrongScope", Job, Helper.Replace("scope.Resolve", "mailer.Resolve")),
            ("UnrelatedFactory", Job, Helper.Replace("BeginLifetimeScope", "GetCustomer")),
            ("SenderMismatch", Job, Helper.Replace("mediator.Send", "mailer.Send")),
            ("ShadowMediator", Job, Helper + "\ninternal interface IMediator { }"),
            ("ShadowJob", Job + "\ninternal interface IJob { }", Helper),
            ("ShadowContext", Job + "\ninternal interface IJobExecutionContext { }", Helper),
            ("NoImport", Job.Replace("using Jobs.Helpers;", ""), Helper),
            ("Mention", Job.Replace("Relay.Run", "Log.Write"), Helper),
            ("Overload", Job, Helper.Replace("internal static async", "internal static Task Run(ProcessQueue work) => Task.CompletedTask; internal static async")),
            ("Ambiguous", "using Other;\n" + Job, Helper),
        };
        foreach (var (name, entry, relay) in cases)
        {
            using var fx = new HardeningFixture("job-" + name);
            fx.Project("Worker")
              .File("Worker/Request.cs", Requests)
              .File("Worker/Job.cs", entry)
              .File("Worker/Helper.cs", relay);
            if (name == "Ambiguous")
                fx.File("Worker/Other.cs", "namespace Other; public static class Relay { }");

            var result = Analyzer.Analyze(fx.Root, mode);
            Assert.Empty(result.DispatchCallSites);
            Assert.Contains(result.Checks, c => c.Code == ArchitectureChecker.UnreachableRequestCode &&
                                               c.Target == "Orders.ProcessQueue");
        }
    }

    [Theory]
    [InlineData(AnalysisMode.Text, "Worker", false, false)]
    [InlineData(AnalysisMode.Roslyn, "Worker", false, false)]
    [InlineData(AnalysisMode.Text, "Worker", true, true)]
    [InlineData(AnalysisMode.Roslyn, "Worker", true, true)]
    [InlineData(AnalysisMode.Text, "Worker.Tests", true, false)]
    [InlineData(AnalysisMode.Roslyn, "Worker.Tests", true, false)]
    public void CrossProject_RequiresResolvedProductionReference(AnalysisMode mode, string project, bool reference, bool reachable)
    {
        using var fx = new HardeningFixture("job-project");
        fx.Project("Contracts").File("Contracts/Requests.cs", Requests)
          .Project(project, reference ? """<ItemGroup><ProjectReference Include="../Contracts/Contracts.csproj" /></ItemGroup>""" : "")
          .File($"{project}/Job.cs", Job).File($"{project}/Relay.cs", Helper);

        var result = Analyzer.Analyze(fx.Root, mode);
        if (reference)
            Assert.Equal(!reachable, Assert.Single(result.DispatchCallSites).IsTestProject);
        else
            Assert.Empty(result.DispatchCallSites);
        Assert.Equal(!reachable, result.Checks.Any(c => c.Code == ArchitectureChecker.UnreachableRequestCode &&
                                                       c.Target == "Orders.ProcessQueue"));
    }
}
