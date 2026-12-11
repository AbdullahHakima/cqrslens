using Xunit;
using CqrsLens.Tests.Hardening;

namespace CqrsLens.Tests.EfModel;

/// <summary>Shared helpers for the issue #6 EF Core model tests: one project, one DbContext, both scanner modes.</summary>
internal static class EfModelTestSupport
{
    public const string EfStubs = """
        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext { }
            public class DbSet<T> where T : class { }
            public class ModelBuilder { }
        }
        """;

    public static DbContextInfo ScanSingleContext(AnalysisMode mode, string name, string model)
    {
        using var fx = new HardeningFixture(name).Project("App").File("App/Ef.cs", EfStubs).File("App/Model.cs", model);
        var result = Analyzer.Analyze(fx.Root, mode);
        return Assert.Single(result.DbContexts);
    }

    public static EntityInfo Entity(DbContextInfo context, string name) => Assert.Single(context.Entities, e => e.Name == name);

    public static string[] PropertyNames(EntityInfo entity) => entity.Properties.Select(p => p.Name).ToArray();
}
