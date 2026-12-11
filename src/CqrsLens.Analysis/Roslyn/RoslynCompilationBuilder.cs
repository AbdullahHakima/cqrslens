using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CqrsLens;

/// <summary>Creates Roslyn syntax trees and compilations for a scan, adding minimal contract shims only for MediatR/Mediator/FluentValidation/EF types absent from source.</summary>
internal static class RoslynCompilationBuilder {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);
    private static readonly Lazy<IReadOnlyList<MetadataReference>> RuntimeReferences = new(CreateRuntimeReferences);

    private const string GlobalUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    private static readonly (string Ns, string Metadata, string Decl)[] ContractStubs = [
        ("MediatR", "MediatR.IRequest", "public interface IRequest { }"), ("MediatR", "MediatR.IRequest`1", "public interface IRequest<out TResponse> { }"),
        ("MediatR", "MediatR.IAsyncRequest", "public interface IAsyncRequest { }"),
        ("MediatR", "MediatR.IAsyncRequest`1", "public interface IAsyncRequest<out TResponse> { }"),
        ("MediatR", "MediatR.IRequestHandler`1", "public interface IRequestHandler<in TRequest> where TRequest : IRequest { }"),
        ("MediatR", "MediatR.IRequestHandler`2", "public interface IRequestHandler<in TRequest, TResponse> where TRequest : IRequest<TResponse> { }"),
        ("MediatR", "MediatR.IAsyncRequestHandler`1", "public interface IAsyncRequestHandler<in TRequest> { }"),
        ("MediatR", "MediatR.IAsyncRequestHandler`2", "public interface IAsyncRequestHandler<in TRequest, TResponse> { }"),
        ("MediatR", "MediatR.RequestHandler`1", "public abstract class RequestHandler<TRequest> { }"),
        ("MediatR", "MediatR.RequestHandler`2", "public abstract class RequestHandler<TRequest, TResponse> { }"),
        ("MediatR", "MediatR.AsyncRequestHandler`1", "public abstract class AsyncRequestHandler<TRequest> { }"),
        ("MediatR", "MediatR.AsyncRequestHandler`2", "public abstract class AsyncRequestHandler<TRequest, TResponse> { }"),
        ("MediatR", "MediatR.IPipelineBehavior`2", "public interface IPipelineBehavior<in TRequest, TResponse> where TRequest : notnull { }"),
        ("MediatR", "MediatR.RequestHandlerDelegate`1", "public delegate System.Threading.Tasks.Task<TResponse> RequestHandlerDelegate<TResponse>();"),
        ("MediatR", "MediatR.INotification", "public interface INotification { }"),
        ("MediatR", "MediatR.INotificationHandler`1", "public interface INotificationHandler<in TNotification> where TNotification : INotification { }"),
        ("MediatR", "MediatR.IAsyncNotification", "public interface IAsyncNotification { }"),
        ("MediatR", "MediatR.IAsyncNotificationHandler`1", "public interface IAsyncNotificationHandler<in TNotification> { }"),
        ("Mediator", "Mediator.IMessage", "public interface IMessage { }"), ("Mediator", "Mediator.IStreamMessage", "public interface IStreamMessage { }"),
        ("Mediator", "Mediator.IBaseRequest", "public interface IBaseRequest : IMessage { }"),
        ("Mediator", "Mediator.IRequest", "public interface IRequest : IBaseRequest { }"),
        ("Mediator", "Mediator.IRequest`1", "public interface IRequest<out TResponse> : IBaseRequest { }"),
        ("Mediator", "Mediator.IBaseCommand", "public interface IBaseCommand : IMessage { }"),
        ("Mediator", "Mediator.ICommand", "public interface ICommand : IBaseCommand { }"),
        ("Mediator", "Mediator.ICommand`1", "public interface ICommand<out TResponse> : IBaseCommand { }"),
        ("Mediator", "Mediator.IBaseQuery", "public interface IBaseQuery : IMessage { }"),
        ("Mediator", "Mediator.IQuery`1", "public interface IQuery<out TResponse> : IBaseQuery { }"),
        ("Mediator", "Mediator.IStreamRequest`1", "public interface IStreamRequest<out TResponse> : IStreamMessage { }"),
        ("Mediator", "Mediator.IStreamCommand`1", "public interface IStreamCommand<out TResponse> : IStreamMessage { }"),
        ("Mediator", "Mediator.IStreamQuery`1", "public interface IStreamQuery<out TResponse> : IStreamMessage { }"),
        ("Mediator", "Mediator.IRequestHandler`1", "public interface IRequestHandler<in TRequest> where TRequest : IRequest { }"),
        ("Mediator", "Mediator.IRequestHandler`2", "public interface IRequestHandler<in TRequest, TResponse> where TRequest : IRequest<TResponse> { }"),
        ("Mediator", "Mediator.ICommandHandler`1", "public interface ICommandHandler<in TCommand> where TCommand : ICommand { }"),
        ("Mediator", "Mediator.ICommandHandler`2", "public interface ICommandHandler<in TCommand, TResponse> where TCommand : ICommand<TResponse> { }"),
        ("Mediator", "Mediator.IQueryHandler`2", "public interface IQueryHandler<in TQuery, TResponse> where TQuery : IQuery<TResponse> { }"),
        ("Mediator", "Mediator.IStreamRequestHandler`2", "public interface IStreamRequestHandler<in TRequest, TResponse> where TRequest : IStreamRequest<TResponse> { }"),
        ("Mediator", "Mediator.IStreamCommandHandler`2", "public interface IStreamCommandHandler<in TCommand, TResponse> where TCommand : IStreamCommand<TResponse> { }"),
        ("Mediator", "Mediator.IStreamQueryHandler`2", "public interface IStreamQueryHandler<in TQuery, TResponse> where TQuery : IStreamQuery<TResponse> { }"),
        ("Mediator", "Mediator.IPipelineBehavior`2", "public interface IPipelineBehavior<TMessage, TResponse> where TMessage : notnull { }"),
        ("Mediator", "Mediator.IStreamPipelineBehavior`2", "public interface IStreamPipelineBehavior<TMessage, TResponse> where TMessage : notnull { }"),
        ("Mediator", "Mediator.MessageHandlerDelegate`2", "public delegate System.Threading.Tasks.ValueTask<TResponse> MessageHandlerDelegate<TMessage, TResponse>(TMessage message, System.Threading.CancellationToken cancellationToken);"),
        ("Mediator", "Mediator.INotification", "public interface INotification : IMessage { }"),
        ("Mediator", "Mediator.INotificationHandler`1", "public interface INotificationHandler<in TNotification> where TNotification : INotification { }"),
        ("FluentValidation", "FluentValidation.IValidator", "public interface IValidator { }"),
        ("FluentValidation", "FluentValidation.IValidator`1", "public interface IValidator<in T> : IValidator { }"),
        ("FluentValidation", "FluentValidation.AbstractValidator`1", "public abstract class AbstractValidator<T> : IValidator<T> { protected AbstractValidator() { } }"),
        ("FastEndpoints", "FastEndpoints.Validator`1", "public abstract class Validator<T> : FluentValidation.AbstractValidator<T> { protected Validator() { } }"),
        ("Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.DbContext", "public class DbContext { protected DbContext() { } protected DbContext(object? options) { } protected virtual void OnModelCreating(ModelBuilder modelBuilder) { } }"),
        ("Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.DbSet`1", "public abstract class DbSet<TEntity> where TEntity : class { }"),
        ("Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.DbContextOptions`1", "public class DbContextOptions<TContext> where TContext : DbContext { }"),
        ("Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.ModelBuilder", "public class ModelBuilder { }"),
        ("Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration`1", "public interface IEntityTypeConfiguration<TEntity> where TEntity : class { void Configure(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder<TEntity> builder); }"),
        ("Microsoft.EntityFrameworkCore.Metadata.Builders", "Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder`1", "public class EntityTypeBuilder<TEntity> where TEntity : class { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext", "public class IdentityDbContext : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`1", "public class IdentityDbContext<TUser> : Microsoft.EntityFrameworkCore.DbContext where TUser : class { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`3", "public class IdentityDbContext<TUser, TRole, TKey> : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityDbContext`8", "public class IdentityDbContext<TUser, TRole, TKey, TUserClaim, TUserRole, TUserLogin, TRoleClaim, TUserToken> : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityUserContext`1", "public class IdentityUserContext<TUser> : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityUserContext`2", "public class IdentityUserContext<TUser, TKey> : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("Microsoft.AspNetCore.Identity.EntityFrameworkCore", "Microsoft.AspNetCore.Identity.EntityFrameworkCore.IdentityUserContext`5", "public class IdentityUserContext<TUser, TKey, TUserClaim, TUserLogin, TUserToken> : Microsoft.EntityFrameworkCore.DbContext { }"),
        ("System.Data.Entity", "System.Data.Entity.DbContext", "public class DbContext { protected DbContext() { } protected DbContext(string nameOrConnectionString) { } }"),
        ("System.Data.Entity", "System.Data.Entity.DbSet`1", "public class DbSet<TEntity> { }"),
        ("System.Data.Entity", "System.Data.Entity.IDbSet`1", "public interface IDbSet<TEntity> { }"),
        ("System.Data.Entity", "System.Data.Entity.DbModelBuilder", "public class DbModelBuilder { }"),];
    internal static List<(SourceFile File, SyntaxTree Tree)> ParseSourceFiles(IReadOnlyList<SourceFile> files,
        IReadOnlyDictionary<string, List<UsingDirective>> injectedByPath) {
        if (files.Count == 0) return new List<(SourceFile File, SyntaxTree Tree)>();
        var result = new (SourceFile File, SyntaxTree Tree)[files.Count];
        if (files.Count < 8) {
            for (var i = 0; i < files.Count; i++) result[i] = (files[i], ParseSourceFile(files[i], injectedByPath));
        } else { Parallel.For(0, files.Count, i => result[i] = (files[i], ParseSourceFile(files[i], injectedByPath))); }
        return result.ToList();
    }
    private sealed record ParsedTree(string Preamble, SyntaxTree Tree);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SourceFile, ParsedTree> TreesByFile = new();

    /// <summary>
    /// The file's syntax tree. An unchanged file (the analysis cache hands back the same <see cref="SourceFile"/>) with the same injected
    /// usings gets the same tree object as the previous scan, which is what lets per-tree results be reused (P6.2).
    /// </summary>
    internal static SyntaxTree ParseSourceFile(SourceFile file, IReadOnlyDictionary<string, List<UsingDirective>> injectedByPath) {
        var preamble = injectedByPath.TryGetValue(file.Path, out var injected) && injected.Count > 0
            ? string.Join("\n", injected.Select(u => u.ToUsingDeclaration())) + "\n#line 1\n" : "";
        if (Analyzer.AnalysisWorkspaceCache.IsDisabled) return Parse(file, preamble);
        if (TreesByFile.TryGetValue(file, out var cached) && string.Equals(cached.Preamble, preamble, StringComparison.Ordinal)) return cached.Tree;
        var tree = Parse(file, preamble);
        TreesByFile.AddOrUpdate(file, new ParsedTree(preamble, tree));
        return tree;
    }
    private static SyntaxTree Parse(SourceFile file, string preamble) {
        var code = SourceFileScanner.StripGlobalUsingKeywords(file.Code);
        if (preamble.Length > 0) {
            if (code.Length > 0 && code[0] == '\uFEFF') code = code[1..];
            code = preamble + code;
        }
        return CSharpSyntaxTree.ParseText(code, ParseOptions, file.Path);
    }
    internal static Compilation CreateCompilation(IEnumerable<SyntaxTree> sourceTrees) {
        var probe = CSharpCompilation.Create("CqrsLens.RoslynScan", sourceTrees, RuntimeReferences.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var extraTrees = new List<SyntaxTree>(2);
        var stubs = BuildStubSource(probe);
        if (stubs.Length > 0) extraTrees.Add(CSharpSyntaxTree.ParseText(stubs, ParseOptions, "CqrsLens.RoslynContracts.g.cs"));
        extraTrees.Add(CSharpSyntaxTree.ParseText(GlobalUsings, ParseOptions, "CqrsLens.GlobalUsings.g.cs"));
        return probe.AddSyntaxTrees(extraTrees);
    }
    private static string BuildStubSource(Compilation probe) {
        var sb = new StringBuilder();
        string? currentNs = null;
        var members = new List<string>();
        void Flush() {
            if (currentNs is null || members.Count == 0) return;
            sb.AppendLine($"namespace {currentNs}");
            sb.AppendLine("{");
            foreach (var m in members) sb.AppendLine("    " + m);
            sb.AppendLine("}");
            members.Clear();
        }
        foreach (var (ns, meta, decl) in ContractStubs) {
            if (!string.Equals(ns, currentNs, StringComparison.Ordinal)) { Flush(); currentNs = ns; }
            if (probe.GetTypeByMetadataName(meta) is null) members.Add(decl);
        }
        Flush();
        return sb.ToString();
    }
    private static IReadOnlyList<MetadataReference> CreateRuntimeReferences() {
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            ?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? [];
        return paths.Where(path => {
                var name = Path.GetFileNameWithoutExtension(path);
                return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "System", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(name, "Microsoft.CSharp", StringComparison.OrdinalIgnoreCase);
            }).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();
    }
}
