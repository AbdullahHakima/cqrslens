using Xunit;

namespace CqrsLens.Tests.Hardening;

/// <summary>
/// Regression: a class library containing a BackgroundService (an Infrastructure project, or each module of a
/// modular monolith) was profiled as a Worker host, so one API plus one Infrastructure library was labelled
/// "Microservices / Distributed" (amantinband/clean-architecture) and kgrzybek/modular-monolith-with-ddd lost
/// its "Modular Monolith" style.
/// </summary>
public sealed class WorkerRoleClassificationTests
{
    private static string Worker(string ns) => $$"""
        namespace {{ns}};
        public sealed class OutboxProcessor : Microsoft.Extensions.Hosting.BackgroundService
        {
            protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
        }
        """;

    [Fact]
    public void LibraryWithBackgroundService_IsNotAWorkerHost()
    {
        using var fx = new HardeningFixture("worker-library");
        fx.Project("Shop.Api", sdk: "Microsoft.NET.Sdk.Web")
          .File("Shop.Api/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.MapGet(\"/\", () => \"ok\"); app.Run();")
          .Project("Shop.Infrastructure")
          .File("Shop.Infrastructure/OutboxProcessor.cs", Worker("Shop.Infrastructure"));

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(ServiceRuntimeRole.Library, Assert.Single(result.ServiceProfiles, p => p.ProjectName == "Shop.Infrastructure").RuntimeRole);
        Assert.DoesNotContain("Microservices / Distributed", result.ArchitectureStyles);
        Assert.Contains("Background Workers", result.ArchitectureStyles);
    }

    [Theory]
    [InlineData("<OutputType>Exe</OutputType>", "")]
    [InlineData("", "public static class Program { public static Task Main(string[] args) => Host.CreateDefaultBuilder(args).Build().RunAsync(); }")]
    public void ExecutableProjectWithBackgroundService_IsAWorkerHost(string property, string program)
    {
        using var fx = new HardeningFixture("worker-exe");
        fx.File("Shop.Worker/Shop.Worker.csproj", $"""
              <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>{property}</PropertyGroup></Project>
              """)
          .File("Shop.Worker/OutboxProcessor.cs", Worker("Shop.Worker"))
          .File("Shop.Worker/Program.cs", "namespace Shop.Worker; " + program);

        var result = Analyzer.Analyze(fx.Root, AnalysisMode.Text);

        Assert.Equal(ServiceRuntimeRole.Worker, Assert.Single(result.ServiceProfiles).RuntimeRole);
    }
}
