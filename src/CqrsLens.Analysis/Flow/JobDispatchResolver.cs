using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// A worker's TargetRequests can be a mere mention. Count a one-hop Quartz dispatch only when
/// the job constructs a request and a static helper forwards its parameter unchanged to Send.
/// This is build-free source evidence, not proof of scheduler registration or runtime execution.
/// </summary>
internal static class JobDispatchResolver {
    private sealed record JobCall(string Helper, string Method, string Request, int Offset);

    public static void AddSites(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> files,
        AnalysisResult result, TypeHierarchy hierarchy, IReadOnlySet<string> testProjects) {
        if (result.Requests.Count == 0 || !files.Any(f => f.Scan.Classes.Any(IsJob))) return;

        // The hierarchy coalesces partial types and accepts solution-wide simple-name fallbacks.
        // Neither is sufficient proof of a unique, visible static helper or concrete request.
        var owners = new Dictionary<string, SourceFile?>(StringComparer.Ordinal);
        var jobs = new List<(SourceFile File, CSharpScanner.ClassDecl Decl)>();
        foreach (var (file, scan, _) in files) {
            foreach (var decl in scan.Classes) {
                if (!owners.TryAdd(decl.FullName, file)) owners[decl.FullName] = null;
                if (IsJob(decl)) jobs.Add((file, decl));
            }
        }
        var projects = result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
        var requests = result.Requests.Select(r => r.FullName).ToHashSet(StringComparer.Ordinal);
        // Parse only candidate jobs and their helpers. Never compile the scanned project.
        var roots = new Dictionary<SourceFile, SyntaxNode>(ReferenceEqualityComparer.Instance);
        ClassDeclarationSyntax? Declaration(CSharpScanner.ClassDecl decl) {
            if (owners[decl.FullName] is not { } file) return null;
            if (!roots.TryGetValue(file, out var root))
                roots[file] = root = CSharpSyntaxTree.ParseText(file.Code).GetRoot();
            return root.FindToken(decl.NameIndex).Parent is ClassDeclarationSyntax syntax &&
                !syntax.ContainsDiagnostics && !syntax.Modifiers.Any(SyntaxKind.PartialKeyword) ? syntax : null;
        }

        foreach (var (file, job) in jobs) {
            if (file.ProjectName is not { } name || !projects.TryGetValue(name, out var project) ||
                !FrameworkType(hierarchy, job, "Quartz", "IJob") || !FrameworkType(hierarchy, job, "Quartz", "IJobExecutionContext") ||
                ReadCall(Declaration(job)) is not { } call) continue;

            var request = Resolve(hierarchy, job, call.Request);
            if (request is null || !requests.Contains(request.FullName) ||
                owners[request.FullName]?.ProjectName is not { } target || !projects.ContainsKey(target)) continue;
            // A namespace import is not a dependency. Conditional/unresolved references do not qualify.
            if (target != name && (!project.ReferenceNames.Contains(target) || testProjects.Contains(target))) continue;
            var helper = Resolve(hierarchy, job, call.Helper);
            if (helper is null || owners[helper.FullName]?.ProjectName != name ||
                Declaration(helper) is not { } type || !type.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                !Forwards(hierarchy, helper, type, call.Method, request)) continue;

            // Keep the open-ended Send(parameter) unresolved: other callers may pass different
            // requests. Only this concrete call to the helper has been accounted for.
            result.DispatchCallSites.Add(new DispatchCallSite {
                TargetKind = DispatchTargetKind.Request, TargetFullName = request.FullName,
                ProjectName = name, IsTestProject = testProjects.Contains(name), SenderFullName = job.FullName,
                Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, call.Offset),
            });
        }
    }

    private static bool IsJob(CSharpScanner.ClassDecl decl) =>
        decl.BaseRawNames is ["IJob"] && !decl.IsAbstract && decl.ContainingTypes.Count == 0 && decl.TypeParameters.Count == 0;

    private static JobCall? ReadCall(ClassDeclarationSyntax? job) {
        // A lone entry method excludes fields, constructors and locals shadowing the static receiver.
        if (job is not { Members: [MethodDeclarationSyntax execute], ParameterList: null } ||
            execute.Identifier.ValueText != "Execute" || execute.TypeParameterList is not null ||
            execute.Modifiers.Any(SyntaxKind.StaticKeyword) || !execute.Modifiers.Any(SyntaxKind.PublicKeyword) ||
            execute.ReturnType is not IdentifierNameSyntax { Identifier.ValueText: "Task" or "ValueTask" } ||
            execute.ParameterList.Parameters is not [{ Type: IdentifierNameSyntax { Identifier.ValueText: "IJobExecutionContext" } } parameter])
            return null;
        var expression = execute.Body?.Statements is [var statement] ? ExpressionOf(statement) : execute.ExpressionBody?.Expression;
        if (Unwrap(expression) is not {
            Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver, Name: IdentifierNameSyntax method } access,
            ArgumentList.Arguments: [{ Expression: ObjectCreationExpressionSyntax { Type: IdentifierNameSyntax created }, NameColon: null }]
        } || parameter.Identifier.ValueText == receiver.Identifier.ValueText) return null;
        return new JobCall(receiver.Identifier.ValueText, method.Identifier.ValueText, created.Identifier.ValueText, access.OperatorToken.SpanStart);
    }

    private static bool Imports(CSharpScanner.ClassDecl decl, string ns) =>
        decl.Usings.Any(u => u.Alias is null && !u.IsStatic && u.Target == ns);

    private static bool FrameworkType(TypeHierarchy hierarchy, CSharpScanner.ClassDecl scope, string ns, string name) {
        if (!Imports(scope, ns) || scope.Usings.Any(u => u.Alias == name) || hierarchy.HasClass(name)) return false;
        var source = hierarchy.TryResolveInterface(name, scope.Namespace, scope.Usings, scope.ContainingTypes, 0, out var ambiguous);
        return ambiguous.Count == 0 && (source is null || source.FullName == ns + "." + name);
    }

    private static bool Visible(CSharpScanner.ClassDecl scope, string ns) =>
        ns == scope.Namespace || scope.Namespace.StartsWith(ns + ".", StringComparison.Ordinal) || Imports(scope, ns);

    private static CSharpScanner.ClassDecl? Resolve(TypeHierarchy hierarchy, CSharpScanner.ClassDecl job, string name) {
        var decl = hierarchy.TryResolveClass(name, job.Namespace, job.Usings, job.ContainingTypes, 0, out _);
        return decl is not null && decl.ContainingTypes.Count == 0 && !job.Usings.Any(u => u.Alias == name) &&
               Visible(job, decl.Namespace) ? decl : null;
    }

    private static bool Forwards(TypeHierarchy hierarchy, CSharpScanner.ClassDecl helper, ClassDeclarationSyntax type,
        string name, CSharpScanner.ClassDecl request) {
        if (!Imports(helper, "Autofac") || helper.Usings.Any(u => u.Alias is not null)) return false;
        var interfaces = new List<TypeHierarchy.ImplementedInterface>();
        hierarchy.CollectImplementedInterfaces(request, interfaces);
        var applicable = false;
        // No overload guessing: all same-name overloads must forward, and at least one
        // non-generic overload must take a source interface implemented by this request.
        foreach (var method in type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.ValueText == name)) {
            if (!method.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                !(method.Modifiers.Any(SyntaxKind.PublicKeyword) || method.Modifiers.Any(SyntaxKind.InternalKeyword)) ||
                method.ParameterList.Parameters is not [{ Modifiers.Count: 0 } parameter] ||
                SenderType(method, parameter.Identifier.ValueText) is not { } sender ||
                !FrameworkType(hierarchy, helper, "MediatR", sender)) return false;
            if (method.TypeParameterList is null && parameter.Type is IdentifierNameSyntax contract &&
                hierarchy.TryResolveInterface(contract.Identifier.ValueText, helper.Namespace, helper.Usings,
                    helper.ContainingTypes, 0, out _) is { } implemented && Visible(helper, implemented.Namespace) &&
                interfaces.Any(i => i.Identity == implemented.FullName)) applicable = true;
        }
        return applicable;
    }

    private static string? SenderType(MethodDeclarationSyntax method, string parameter) {
        // Follow the exact using-local through Resolve<T> to Send. A similarly named
        // method on a different receiver, a branch, a lambda or a reassignment is not evidence.
        if (method.Body?.Statements is not [UsingStatementSyntax {
            Declaration.Type.IsVar: true,
            Declaration.Variables: [{ Initializer.Value: InvocationExpressionSyntax begin } scope],
            Statement: BlockSyntax body
        }] || begin.ArgumentList.Arguments.Count != 0 ||
            begin.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax,
                Name: IdentifierNameSyntax { Identifier.ValueText: "BeginLifetimeScope" } }) return null;
        if (body.Statements is not [LocalDeclarationStatementSyntax local, var call] ||
            !local.Declaration.Type.IsVar ||
            local.Declaration.Variables is not [{ Initializer.Value: InvocationExpressionSyntax resolve } variable] ||
            resolve.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver, Name: GenericNameSyntax factory } ||
            receiver.Identifier.ValueText != scope.Identifier.ValueText ||
            factory.Identifier.ValueText != "Resolve" || resolve.ArgumentList.Arguments.Count != 0 ||
            factory.TypeArgumentList.Arguments is not [IdentifierNameSyntax { Identifier.ValueText: "IMediator" or "ISender" } contract])
            return null;
        if (Unwrap(ExpressionOf(call)) is not {
            Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax sender, Name: IdentifierNameSyntax { Identifier.ValueText: "Send" } },
            ArgumentList.Arguments: [{ Expression: IdentifierNameSyntax argument, NameColon: null }]
        } || sender.Identifier.ValueText != variable.Identifier.ValueText || argument.Identifier.ValueText != parameter) return null;
        return contract.Identifier.ValueText;
    }

    private static ExpressionSyntax? ExpressionOf(StatementSyntax statement) => statement switch {
        ExpressionStatementSyntax expression => expression.Expression, ReturnStatementSyntax ret => ret.Expression, _ => null
    };

    private static InvocationExpressionSyntax? Unwrap(ExpressionSyntax? expression) =>
        (expression is AwaitExpressionSyntax awaited ? awaited.Expression : expression) as InvocationExpressionSyntax;
}
