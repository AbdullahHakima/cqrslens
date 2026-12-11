using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// Roslyn mode only: sets <see cref="HandlerMetrics.FrameworkFanOut"/> on handler and component metrics from the scanner's semantic
/// model. Counts distinct referenced named types (by original definition) that are not declared in scanned source, without C# keyword
/// types. Package types the compilation does not reference stay unbound and are not counted. See docs/design/component-metrics.md.
/// </summary>
internal static class FrameworkFanOutAnalyzer {
    public static void Apply(AnalysisResult result) {
        if (RoslynSemanticContext.Take(result) is not { } compilation) return;
        var targets = result.Handlers.Select(h => (h.Name, h.Location, Get: (Func<HandlerMetrics?>)(() => h.Metrics), Set: (Action<HandlerMetrics>)(m => h.Metrics = m)))
            .Concat(result.NotificationHandlers.Select(h => (h.Name, h.Location, Get: (Func<HandlerMetrics?>)(() => h.Metrics), Set: (Action<HandlerMetrics>)(m => h.Metrics = m))))
            .Concat(result.ComponentMetrics.Select(c => (c.Name, c.Location, Get: (Func<HandlerMetrics?>)(() => c.Metrics), Set: (Action<HandlerMetrics>)(m => c.Metrics = m))))
            .Where(t => t.Location is not null && t.Get() is not null).ToList();
        if (targets.Count == 0) return;

        var treesByRelativePath = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
            if (Path.IsPathRooted(tree.FilePath))
                treesByRelativePath.TryAdd(Path.GetRelativePath(result.RootPath, tree.FilePath).Replace(Path.DirectorySeparatorChar, '/'), tree);

        var groups = targets.GroupBy(t => t.Location!.File, StringComparer.Ordinal).ToList();
        var counts = new int?[groups.Count][];
        Parallel.For(0, groups.Count, g => {
            var group = groups[g].ToList();
            counts[g] = new int?[group.Count];
            if (!treesByRelativePath.TryGetValue(groups[g].Key, out var tree)) return;
            var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
            var declarations = tree.GetRoot().DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
                .OfType<TypeDeclarationSyntax>().ToList();
            for (var i = 0; i < group.Count; i++)
                if (Find(declarations, group[i].Name, group[i].Location!.Line) is { } declaration) counts[g][i] = Count(declaration, model, compilation);
        });
        for (var g = 0; g < groups.Count; g++) {
            var group = groups[g].ToList();
            for (var i = 0; i < group.Count; i++)
                if (counts[g][i] is { } count) group[i].Set(group[i].Get()! with { FrameworkFanOut = count });
        }
    }

    /// <summary>Distinct framework types the type references; a partial type counts all its declarations in scanned files.</summary>
    internal static int Count(TypeDeclarationSyntax declaration, SemanticModel model, Compilation compilation) {
        var types = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        Collect(declaration, model, types);
        if (HandlerMetricsCalculator.IsPartial(declaration) && model.GetDeclaredSymbol(declaration) is { } symbol)
            foreach (var reference in symbol.DeclaringSyntaxReferences)
                if (reference.SyntaxTree != declaration.SyntaxTree || reference.Span != declaration.Span)
                    if (Path.IsPathRooted(reference.SyntaxTree.FilePath) && !HandlerMetricsCalculator.IsGeneratedFileName(reference.SyntaxTree.FilePath) &&
                        reference.GetSyntax() is TypeDeclarationSyntax part)
                        Collect(part, compilation.GetSemanticModel(part.SyntaxTree, ignoreAccessibility: true), types);
        return types.Count;
    }

    private static void Collect(TypeDeclarationSyntax declaration, SemanticModel model, HashSet<ITypeSymbol> types) {
        foreach (var name in declaration.DescendantNodes().OfType<SimpleNameSyntax>()) {
            if (name is IdentifierNameSyntax { IsVar: true } || IsMemberName(name)) continue;
            if (model.GetSymbolInfo(name).Symbol is not INamedTypeSymbol type) continue;
            var definition = type.OriginalDefinition;
            if (definition.TypeKind == TypeKind.Error || definition.SpecialType != SpecialType.None || IsScannedSource(definition)) continue;
            types.Add(definition);
        }
    }

    /// <summary>
    /// Names that are never types, skipped so they are not bound: a called method (<c>Foo()</c>), the last name of a member access
    /// (<c>x.Count</c>, <c>Task.FromResult</c>) and a conditional member (<c>x?.Name</c>). Binding them costs most (overload resolution) and
    /// cannot add a type; a type inside a chain (<c>System.Guid.NewGuid()</c>) is not the last name and is still bound.
    /// </summary>
    private static bool IsMemberName(SimpleNameSyntax name) => name.Parent switch {
        InvocationExpressionSyntax invocation => invocation.Expression == name,
        MemberAccessExpressionSyntax access => access.Name == name && !(access.Parent is MemberAccessExpressionSyntax outer && outer.Expression == access),
        MemberBindingExpressionSyntax => true,
        _ => false,
    };

    /// <summary>Declared in a scanned file. The generated shim and global-using trees have relative names, so their types count as framework types.</summary>
    private static bool IsScannedSource(INamedTypeSymbol type) =>
        type.Locations.Any(l => l.IsInSource && l.SourceTree is { } tree && Path.IsPathRooted(tree.FilePath));

    /// <summary>The declaration with the name whose mapped lines (the scanner prepends injected usings under <c>#line 1</c>) cover the line.</summary>
    private static TypeDeclarationSyntax? Find(List<TypeDeclarationSyntax> declarations, string name, int line) {
        var named = declarations.Where(d => d.Identifier.Text == name).ToList();
        foreach (var declaration in named) {
            var span = declaration.GetLocation().GetMappedLineSpan();
            if (line >= span.StartLinePosition.Line + 1 && line <= span.EndLinePosition.Line + 1) return declaration;
        }
        return named.Count == 1 ? named[0] : null;
    }
}
