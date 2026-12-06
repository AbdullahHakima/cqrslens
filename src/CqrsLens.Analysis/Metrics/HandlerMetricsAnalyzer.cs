using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// Sets <see cref="HandlerInfo.Metrics"/> and <see cref="NotificationHandlerInfo.Metrics"/> from each handler's syntax
/// tree. Only files that declare a handler are parsed, once each. Shared by both analysis modes, so they agree.
/// </summary>
internal static class HandlerMetricsAnalyzer {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);

    public static void Analyze(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result) {
        var targets = result.Handlers.Select(h => (h.Name, h.Location, Set: (Action<HandlerMetrics>)(m => h.Metrics = m)))
            .Concat(result.NotificationHandlers.Select(h => (h.Name, h.Location, Set: (Action<HandlerMetrics>)(m => h.Metrics = m))))
            .Where(t => t.Location is not null).ToList();
        if (targets.Count == 0) return;

        var sourceTypeNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, scan, _) in parsedFiles) {
            foreach (var c in scan.Classes) sourceTypeNames.Add(c.Name);
            foreach (var i in scan.InterfaceDecls) sourceTypeNames.Add(i.Name);
        }
        var filesByRelativePath = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        foreach (var (file, _, _) in parsedFiles)
            if (SourceLocation.Create(file.Path, result.RootPath, file.Code, 0)?.File is { } relative) filesByRelativePath.TryAdd(relative, file);

        foreach (var group in targets.GroupBy(t => t.Location!.File, StringComparer.Ordinal)) {
            if (!filesByRelativePath.TryGetValue(group.Key, out var file)) continue;
            var root = CSharpSyntaxTree.ParseText(file.Code, ParseOptions).GetRoot();
            var declarations = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
                .OfType<TypeDeclarationSyntax>().ToList();
            foreach (var (name, location, set) in group)
                if (FindDeclaration(declarations, name, location!.Line) is { } declaration)
                    set(HandlerMetricsCalculator.Measure(declaration, sourceTypeNames));
        }
    }

    /// <summary>The declaration named <paramref name="name"/> whose lines include the recorded line; the only one with that name otherwise.</summary>
    private static TypeDeclarationSyntax? FindDeclaration(List<TypeDeclarationSyntax> declarations, string name, int line) {
        var named = declarations.Where(d => d.Identifier.Text == name).ToList();
        foreach (var declaration in named) {
            var span = declaration.GetLocation().GetLineSpan();
            if (line >= span.StartLinePosition.Line + 1 && line <= span.EndLinePosition.Line + 1) return declaration;
        }
        return named.Count == 1 ? named[0] : null;
    }
}
