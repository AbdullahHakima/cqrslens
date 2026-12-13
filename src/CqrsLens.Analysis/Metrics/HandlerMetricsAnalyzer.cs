using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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

    // The same source file may expose different handlers across scans (e.g. a new marker). Cache only
    // the requested declarations, never a syntax tree, unrelated types, or the current scan's fan-out.
    private static readonly ConditionalWeakTable<SourceFile, ConcurrentDictionary<(string Name, int Line),
        HandlerMetricsCalculator.SyntaxMeasure>> Measures = new();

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

        var cache = !Analyzer.AnalysisWorkspaceCache.IsDisabled;
        foreach (var group in targets.GroupBy(t => t.Location!.File, StringComparer.Ordinal)) {
            if (!filesByRelativePath.TryGetValue(group.Key, out var file)) continue;
            var measures = cache ? Measures.GetValue(file, static _ => new(concurrencyLevel: 1, capacity: 1)) : null;
            List<TypeDeclarationSyntax>? declarations = null;
            foreach (var (name, location, set) in group) {
                var key = (name, location!.Line);
                if (measures is null || !measures.TryGetValue(key, out var measure)) {
                    var declaration = FindDeclaration(declarations ??= Declarations(file), name, location.Line);
                    if (declaration is null) continue;
                    // Partial results depend on other files and must be recomputed for this scan.
                    if (HandlerMetricsCalculator.IsPartial(declaration)) measure = PartialMeasure(declaration, file);
                    else {
                        measure = HandlerMetricsCalculator.MeasureSyntax(declaration);
                        measures?.TryAdd(key, measure);
                    }
                }
                set(HandlerMetricsCalculator.Complete(measure, sourceTypeNames));
            }
        }

        // A partial handler is measured over all its declarations in the project, the located one first (see ComponentMetricsAnalyzer).
        HandlerMetricsCalculator.SyntaxMeasure PartialMeasure(TypeDeclarationSyntax located, SourceFile locatedFile) {
            var fullName = ComponentMetricsAnalyzer.FullName(located);
            var parts = new List<HandlerMetricsCalculator.SyntaxMeasure> { HandlerMetricsCalculator.MeasureSyntax(located) };
            var files = parsedFiles.Where(p => HandlerMetricsCalculator.SameProject(result.Projects, p.File, locatedFile) &&
                    (PathComparer.Ordinal.Equals(p.File.Path, locatedFile.Path) || !HandlerMetricsCalculator.IsGeneratedFileName(p.File.Path)) &&
                    p.Scan.Classes.Any(c => c.Name == located.Identifier.Text))
                .Select(p => p.File).DistinctBy(f => f.Path, PathComparer.Ordinal).OrderBy(f => f.Path, StringComparer.Ordinal);
            foreach (var other in files) {
                var otherDeclarations = PathComparer.Ordinal.Equals(other.Path, locatedFile.Path) ? [.. located.SyntaxTree.GetRoot().DescendantNodes()
                    .OfType<TypeDeclarationSyntax>()] : Declarations(other);
                foreach (var declaration in otherDeclarations)
                    if (declaration != located && HandlerMetricsCalculator.IsPartial(declaration) && declaration.Identifier.Text == located.Identifier.Text &&
                        (declaration.TypeParameterList?.Parameters.Count ?? 0) == (located.TypeParameterList?.Parameters.Count ?? 0) &&
                        ComponentMetricsAnalyzer.FullName(declaration) == fullName)
                        parts.Add(HandlerMetricsCalculator.MeasureSyntax(declaration));
            }
            return HandlerMetricsCalculator.Combine(parts);
        }
    }

    private static List<TypeDeclarationSyntax> Declarations(SourceFile file) =>
        CSharpSyntaxTree.ParseText(file.Code, ParseOptions).GetRoot()
            .DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
            .OfType<TypeDeclarationSyntax>().ToList();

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
