using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

internal sealed partial class EfCoreTextModelBuilder {
    /// <summary>A CLR type can map to different stores in different DbContexts. Keep configuration
    /// classes separate until ApplyConfiguration or ApplyConfigurationsFromAssembly binds them.</summary>
    internal sealed class StoreMappings {
        internal sealed class Mapping {
            internal string? Table { get; set; }
            internal string? View { get; set; }
            internal bool HasSqlQuery { get; set; }
            internal bool HasNoKey { get; set; }
        }

        private readonly Dictionary<string, Dictionary<string, Mapping>> _byOwner = new(StringComparer.Ordinal);

        internal Mapping? Find(string context, string entity) => _byOwner.GetValueOrDefault(context)?.GetValueOrDefault(entity);

        private Mapping For(string owner, string entity) {
            if (!_byOwner.TryGetValue(owner, out var entries)) _byOwner[owner] = entries = new(StringComparer.Ordinal);
            if (!entries.TryGetValue(entity, out var mapping)) entries[entity] = mapping = new();
            return mapping;
        }

        internal void Include(string context, string configuration) {
            if (!_byOwner.TryGetValue(configuration, out var entries)) return;
            foreach (var (entity, source) in entries) {
                var target = For(context, entity);
                target.Table ??= source.Table;
                target.View ??= source.View;
                target.HasSqlQuery |= source.HasSqlQuery;
                target.HasNoKey |= source.HasNoKey;
            }
        }

        // Inspect syntax only in candidate methods. This keeps comments, nested SQL literals and
        // calls on unrelated receivers out of the model without compiling the scanned project.
        internal void Read(SyntaxNode root, int bodyStart, CSharpScanner.ClassDecl declaration, string? configTarget,
            TypeHierarchy hierarchy, IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classes) {
            if (!root.FullSpan.Contains(declaration.NameIndex)) return;
            if (root.FindToken(declaration.NameIndex).Parent is not TypeDeclarationSyntax type) return;
            var method = type.Members.OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Span.Contains(bodyStart));
            if (method?.ParameterList.Parameters is not [var parameter]) return;
            var builder = parameter.Identifier.ValueText;
            foreach (var call in method.DescendantNodes().OfType<InvocationExpressionSyntax>()) {
                if (call.Expression is not MemberAccessExpressionSyntax access) continue;
                var name = access.Name.Identifier.ValueText;
                if (name is not ("ToTable" or "ToView" or "ToSqlQuery" or "HasNoKey") || call.ContainsDiagnostics) continue;
                var entity = EntityFor(access.Expression, builder, configTarget, declaration, hierarchy, classes);
                if (entity is null) continue;
                var args = call.ArgumentList.Arguments;
                var mapping = For(declaration.FullName, entity);
                switch (name) {
                    case "HasNoKey" when args.Count == 0:
                        mapping.HasNoKey = true;
                        break;
                    case "ToTable" or "ToView" when Literal(args, "name", 0) is { } store:
                        var schema = Literal(args, "schema", 1);
                        var qualified = schema is null ? store : schema + "." + store;
                        if (name == "ToView") mapping.View ??= qualified;
                        else mapping.Table ??= qualified;
                        break;
                    case "ToSqlQuery" when args is [var sql] && HasQuery(sql.Expression):
                        mapping.HasSqlQuery = true;
                        break;
                }
            }
        }

        private static bool HasQuery(ExpressionSyntax expression) => expression switch {
            LiteralExpressionSyntax literal => literal.IsKind(SyntaxKind.StringLiteralExpression) &&
                !string.IsNullOrWhiteSpace(literal.Token.ValueText),
            DefaultExpressionSyntax => false,
            _ => true,
        };

        private static string? Literal(SeparatedSyntaxList<ArgumentSyntax> args, string name, int position) {
            for (var i = 0; i < args.Count; i++) {
                var arg = args[i];
                if (arg.NameColon is { } named ? named.Name.Identifier.ValueText != name : i != position) continue;
                return arg.Expression is LiteralExpressionSyntax value && value.IsKind(SyntaxKind.StringLiteralExpression) &&
                    !string.IsNullOrWhiteSpace(value.Token.ValueText) ? value.Token.ValueText : null;
            }
            return null;
        }

        private static string? EntityFor(ExpressionSyntax receiver, string builder, string? configTarget,
            CSharpScanner.ClassDecl declaration, TypeHierarchy hierarchy, IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classes,
            int depth = 0) {
            if (depth > 32) return null;
            // model.Entity<T>().HasNoKey().ToView(...) and Configure(builder) => builder.ToView(...).
            while (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax link } call) {
                if (link.Name.Identifier.ValueText is not ("HasNoKey" or "ToTable" or "ToView" or "ToSqlQuery" or "HasAnnotation"))
                    return Target(call, link);
                receiver = link.Expression;
            }
            if (receiver is not IdentifierNameSyntax identifier) return null;
            var name = identifier.Identifier.ValueText;
            if (name == builder) return configTarget;

            // model.Entity<T>(b => b.ToView(...)) and the equivalent block lambda.
            var lambda = identifier.FirstAncestorOrSelf<LambdaExpressionSyntax>();
            var parameter = lambda switch {
                SimpleLambdaExpressionSyntax simple => simple.Parameter,
                ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var single] } => single,
                _ => null,
            };
            if (parameter?.Identifier.ValueText != name || lambda?.Parent is not ArgumentSyntax argument) return null;
            return argument.Parent?.Parent is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } invocation
                ? Target(invocation, access) : null;

            string? Target(InvocationExpressionSyntax invocation, MemberAccessExpressionSyntax member) {
                var generic = member.Name is GenericNameSyntax { TypeArgumentList.Arguments: [var type] } ? type.ToString() : null;
                if (member.Name.Identifier.ValueText == "Entity")
                    return generic is not null && member.Expression is IdentifierNameSyntax model && model.Identifier.ValueText == builder
                        ? ResolveFluentType(generic, declaration, hierarchy) : null;
                // Owned mappings belong to the navigation type, including inside nested configuration lambdas.
                if (member.Name.Identifier.ValueText is not ("OwnsOne" or "OwnsMany")) return null;
                var owner = EntityFor(member.Expression, builder, configTarget, declaration, hierarchy, classes, depth + 1);
                if (owner is null) return null;
                if (generic is not null) return ResolveFluentType(generic, declaration, hierarchy);
                if (invocation.ArgumentList.Arguments is not [var navigation, ..]) return null;
                return ParseMembers(navigation.Expression.ToString()) is [var property, ..]
                    ? ResolveFluentNavigationTarget(classes.GetValueOrDefault(owner), property, hierarchy) : null;
            }
        }
    }
}
