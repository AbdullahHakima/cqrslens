using System.Text;
using System.Xml;

namespace CqrsLens.Tests.Properties;

/// <summary>
/// Shared domain builders &amp; reusable property generators for all 108 historical bugs.
/// </summary>
internal static class PropertyGenerators
{
    public const string CoreContracts = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;

        namespace MediatR
        {
            public interface IRequest<out TResponse> { }
            public interface IRequest { }
            public interface IRequestHandler<in TRequest, TResponse> where TRequest : IRequest<TResponse>
            {
                Task<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
            }
            public interface IRequestHandler<in TRequest> where TRequest : IRequest
            {
                Task Handle(TRequest request, CancellationToken cancellationToken);
            }
            public interface INotification { }
            public interface INotificationHandler<in TNotification> where TNotification : INotification
            {
                Task Handle(TNotification notification, CancellationToken cancellationToken);
            }
            public interface IPipelineBehavior<in TRequest, TResponse> where TRequest : notnull { }
            public interface ISender
            {
                Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken ct = default);
                Task Send(IRequest request, CancellationToken ct = default);
            }
            public interface IPublisher
            {
                Task Publish(object notification, CancellationToken ct = default);
            }
            public interface IMediator : ISender, IPublisher { }
        }

        namespace FluentValidation
        {
            public abstract class AbstractValidator<T> { }
            public interface IValidator<in T> { }
        }

        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext { }
            public class DbSet<TEntity> where TEntity : class { }
            public class ModelBuilder
            {
                public EntityTypeBuilder<T> Entity<T>() where T : class => new();
                public ModelBuilder Entity<T>(Action<EntityTypeBuilder<T>> build) where T : class => this;
            }
            public class EntityTypeBuilder<T> where T : class
            {
                public EntityTypeBuilder<T> HasKey(params string[] names) => this;
                public EntityTypeBuilder<T> HasKey(Func<T, object> expr) => this;
                public PropertyBuilder<TProp> Property<TProp>(Func<T, TProp> expr) => new();
                public PropertyBuilder<object> Property(string name) => new();
                public ReferenceBuilder<T, TRel> HasOne<TRel>(Func<T, TRel?>? nav = null) where TRel : class => new();
                public CollectionBuilder<T, TRel> HasMany<TRel>(Func<T, object?>? nav = null) where TRel : class => new();
            }
            public class PropertyBuilder<T>
            {
                public PropertyBuilder<T> IsRequired(bool required = true) => this;
            }
            public class ReferenceBuilder<T, TRel>
            {
                public CollectionReverseBuilder<TRel, T> WithMany(Func<TRel, object?>? nav = null) => new();
                public ReferenceBuilder<T, TRel> WithOne(Func<TRel, object?>? nav = null) => this;
                public ReferenceBuilder<T, TRel> HasForeignKey(Func<T, object?> expr) => this;
                public ReferenceBuilder<T, TRel> HasForeignKey<TDep>(Func<TDep, object?> expr) => this;
                public ReferenceBuilder<T, TRel> HasForeignKey(params string[] names) => this;
            }
            public class CollectionBuilder<T, TRel>
            {
                public ReferenceBuilder<TRel, T> WithOne(Func<TRel, object?>? nav = null) => new();
            }
            public class CollectionReverseBuilder<TRel, T>
            {
                public CollectionReverseBuilder<TRel, T> HasForeignKey(Func<T, object?> expr) => this;
                public CollectionReverseBuilder<TRel, T> HasForeignKey(params string[] names) => this;
            }
        }
        """;

    public static string BuildCsproj(
        IEnumerable<string>? projectRefs = null,
        IEnumerable<string>? packageRefs = null,
        IEnumerable<string>? usings = null,
        IEnumerable<string>? removedUsings = null,
        string? targetFramework = "net8.0",
        bool useLegacyTfm = false,
        bool isWeb = false)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<Project Sdk=\"{(isWeb ? "Microsoft.NET.Sdk.Web" : "Microsoft.NET.Sdk")}\">");
        sb.AppendLine("  <PropertyGroup>");
        if (targetFramework is not null)
        {
            sb.AppendLine(useLegacyTfm
                ? $"    <TargetFrameworkVersion>{targetFramework}</TargetFrameworkVersion>"
                : $"    <TargetFramework>{targetFramework}</TargetFramework>");
        }
        sb.AppendLine("  </PropertyGroup>");
        if (projectRefs?.Any() == true)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var r in projectRefs)
                sb.AppendLine($"    <ProjectReference Include=\"{EscapeXml(r)}\" />");
            sb.AppendLine("  </ItemGroup>");
        }
        if (packageRefs?.Any() == true)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var p in packageRefs)
                sb.AppendLine($"    <PackageReference Include=\"{EscapeXml(p)}\" Version=\"1.0.0\" />");
            sb.AppendLine("  </ItemGroup>");
        }
        if (usings?.Any() == true || removedUsings?.Any() == true)
        {
            sb.AppendLine("  <ItemGroup>");
            if (usings is not null)
                foreach (var u in usings)
                    sb.AppendLine($"    <Using Include=\"{EscapeXml(u)}\" />");
            if (removedUsings is not null)
                foreach (var u in removedUsings)
                    sb.AppendLine($"    <Using Remove=\"{EscapeXml(u)}\" />");
            sb.AppendLine("  </ItemGroup>");
        }
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    public static string EscapeXml(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public static string DecoyBracesCommentOrLiteral(Rng rng, string fakeTypeName = "FakeCmd")
    {
        return rng.Int(0, 6) switch
        {
            0 => $"// {{ class {fakeTypeName} : IRequest {{ }} }}",
            1 => $"/* }} {{ class {fakeTypeName} : IRequestHandler<{fakeTypeName}, int> {{ */",
            2 => $"var decoy{rng.Int(1, 999)} = \"{{\\\"cmd\\\":\\\"class {fakeTypeName} : IRequest {{ }}\\\"}}\";",
            3 => $"var decoy{rng.Int(1, 999)} = @\"{{\n\"\"class {fakeTypeName} : IRequest {{ }}\"\"\n}}\";",
            4 => $"var decoy{rng.Int(1, 999)} = $\"{{1 + 2}} class {fakeTypeName} : IRequest {{ {{ }}}}\";",
            5 => "var braceChar = '{'; var closeBrace = '}';",
            _ => $"var decoy{rng.Int(1, 999)} = \"\"\"\n{{ class {fakeTypeName} : IRequest {{ }}\n\"\"\";",
        };
    }

    public static string RandomClrTypeAlias(Rng rng, string baseKind)
    {
        return baseKind switch
        {
            "int" => rng.Pick(["int", "Int32", "System.Int32"]),
            "string" => rng.Pick(["string", "String", "System.String"]),
            "bool" => rng.Pick(["bool", "Boolean", "System.Boolean"]),
            "guid" => rng.Pick(["Guid", "System.Guid"]),
            _ => rng.Pick(["List<int>", "List<Int32>", "System.Collections.Generic.List<System.Int32>"]),
        };
    }

    public static ProjectInfo MakeProject(string name, string layer, params string[] refs)
    {
        var p = new ProjectInfo
        {
            Name = name,
            FilePath = $"{name}/{name}.csproj",
            DirectoryPath = name,
            Layer = layer,
        };
        foreach (var r in refs)
            p.ReferenceNames.Add(r);
        return p;
    }

    public static AnalysisResult MinimalAnalysisResult(string root = "/tmp/prop")
    {
        return new AnalysisResult
        {
            RootPath = root,
            ScannerName = "text",
            FlowAnalyzed = true,
        };
    }

    public static void AssertXmlValid(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit };
        using var sr = new StringReader(xml);
        using var xr = XmlReader.Create(sr, settings);
        while (xr.Read()) { }
    }
}
