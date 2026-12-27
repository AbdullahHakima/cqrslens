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
            var locals = new BuilderLocals();
            string? Resolve(ExpressionSyntax receiver) =>
                EntityFor(receiver, builder, configTarget, declaration, hierarchy, classes, locals);

            // Visit declarations and writes in source order. Local functions are separate code
            // paths, even when declared inside OnModelCreating.
            foreach (var node in method.DescendantNodes(n => n is not LocalFunctionStatementSyntax)) {
                switch (node) {
                    case VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax { Parent: BlockSyntax block },
                        Initializer.Value: { } value } local when !local.ContainsDiagnostics:
                        if (Resolve(value) is { } target) locals.Bind(block, local.Identifier.ValueText, target);
                        continue;
                    case AssignmentExpressionSyntax assignment:
                        locals.Forget(assignment.Left);
                        continue;
                    case RefExpressionSyntax reference:
                        locals.Forget(reference.Expression);
                        continue;
                    case ArgumentSyntax arg when arg.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) ||
                                                 arg.RefKindKeyword.IsKind(SyntaxKind.OutKeyword):
                        locals.Forget(arg.Expression);
                        continue;
                }
                if (node is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call) continue;
                var name = access.Name.Identifier.ValueText;
                if (name is not ("ToTable" or "ToView" or "ToSqlQuery" or "HasNoKey") || call.ContainsDiagnostics) continue;
                var entity = Resolve(access.Expression);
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

        // Only follow unambiguous, initialized entity builders. Sibling blocks can reuse
        // a name. A possible write ends the binding even if it occurs in a conditional.
        private sealed class BuilderLocals {
            private readonly Dictionary<(BlockSyntax, string), string> _entities = new();

            public void Bind(BlockSyntax scope, string name, string entity) => _entities[(scope, name)] = entity;

            public string? Lookup(IdentifierNameSyntax identifier, bool remove = false) {
                if (_entities.Count == 0) return null;
                var name = identifier.Identifier.ValueText;
                for (var node = identifier.Parent; node is not null; node = node.Parent) {
                    if (node is AnonymousFunctionExpressionSyntax or MethodDeclarationSyntax) break;
                    if (node is not BlockSyntax block || !_entities.TryGetValue((block, name), out var entity)) continue;
                    if (remove) _entities.Remove((block, name));
                    return entity;
                }
                return null;
            }

            public void Forget(ExpressionSyntax target) {
                if (_entities.Count == 0) return;
                while (target is ParenthesizedExpressionSyntax parens) target = parens.Expression;
                if (target is IdentifierNameSyntax id) Lookup(id, remove: true);
                if (target is TupleExpressionSyntax tuple)
                    foreach (var element in tuple.Arguments) Forget(element.Expression);
            }
        }

        private static bool IsMethodBuilder(IdentifierNameSyntax identifier, string builder) {
            if (identifier.Identifier.ValueText != builder) return false;
            // A lambda can introduce its own parameter with the same name as the method parameter.
            for (var node = identifier.Parent; node is not null and not MethodDeclarationSyntax; node = node.Parent) {
                if (node is SimpleLambdaExpressionSyntax simple && simple.Parameter.Identifier.ValueText == builder) return false;
                if (node is ParenthesizedLambdaExpressionSyntax lambda &&
                    lambda.ParameterList.Parameters.Any(p => p.Identifier.ValueText == builder)) return false;
            }
            return true;
        }

        private static string? EntityFor(ExpressionSyntax receiver, string builder, string? configTarget,
            CSharpScanner.ClassDecl declaration, TypeHierarchy hierarchy, IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classes,
            BuilderLocals locals, int depth = 0) {
            if (depth > 32) return null;
            // model.Entity<T>().HasNoKey().ToView(...) and Configure(builder) => builder.ToView(...).
            while (receiver is ParenthesizedExpressionSyntax parens) receiver = parens.Expression;
            while (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax link } call) {
                // Entity<T>(configure) returns the model builder. Only Entity<T>() returns an entity builder.
                if (link.Name.Identifier.ValueText == "Entity" && call.ArgumentList.Arguments.Count != 0) return null;
                if (link.Name.Identifier.ValueText is not ("HasNoKey" or "ToTable" or "ToView" or "ToSqlQuery" or "HasAnnotation"))
                    return Target(call, link);
                receiver = link.Expression;
            }
            if (receiver is not IdentifierNameSyntax identifier) return null;
            var name = identifier.Identifier.ValueText;
            if (IsMethodBuilder(identifier, builder)) return configTarget;
            if (locals.Lookup(identifier) is { } local) return local;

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
                    return generic is not null && member.Expression is IdentifierNameSyntax model && IsMethodBuilder(model, builder)
                        ? ResolveFluentType(generic, declaration, hierarchy) : null;
                // Owned mappings belong to the navigation type, including inside nested configuration lambdas.
                if (member.Name.Identifier.ValueText is not ("OwnsOne" or "OwnsMany")) return null;
                var owner = EntityFor(member.Expression, builder, configTarget, declaration, hierarchy, classes, locals, depth + 1);
                if (owner is null) return null;
                if (generic is not null) return ResolveFluentType(generic, declaration, hierarchy);
                if (invocation.ArgumentList.Arguments is not [var navigation, ..]) return null;
                return ParseMembers(navigation.Expression.ToString()) is [var property, ..]
                    ? ResolveFluentNavigationTarget(classes.GetValueOrDefault(owner), property, hierarchy) : null;
            }
        }
    }
}
