using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>
/// Fills <see cref="AnalysisResult.ComponentMetrics"/>: services, entities, aggregate roots, endpoint classes, controllers and
/// DbContexts, measured with the handler calculator from each file's syntax tree. Each type is listed once, with the most specific
/// kind; handlers, validators and behaviors are never listed. The rules are in docs/design/component-metrics.md.
/// </summary>
internal static class ComponentMetricsAnalyzer {
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, DocumentationMode.None);
    private static readonly HashSet<string> ControllerBases = new(StringComparer.Ordinal) { "Controller", "ControllerBase", "ApiController" };
    private const int MaxBaseDepth = 10;

    private sealed record Candidate(ComponentKind Kind, string File, int Line, string? Name);

    /// <summary>A type declaration of a file, reduced to what the analyzer reads, so it can be kept between scans without the tree.</summary>
    private sealed record Declaration(string Identifier, int SpanStart, int FirstLine, int LastLine, string FullName, string[] DirectBases,
        int IdentifierLine, int IdentifierColumn, HandlerMetricsCalculator.SyntaxMeasure Measure, bool IsPartial, int Arity);

    /// <summary>Per-file declarations: a pure function of the file's text, reused for unchanged files (docs/design/incremental-rescans.md).</summary>
    private static readonly FileMemo<SourceFile, List<Declaration>> DeclarationsByFile = new();

    private static List<Declaration> ParseDeclarations(SourceFile file) {
        var root = CSharpSyntaxTree.ParseText(file.Code, ParseOptions).GetRoot();
        return root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax)
            .OfType<TypeDeclarationSyntax>().Where(d => d is not InterfaceDeclarationSyntax).Select(d => {
                var span = d.GetLocation().GetLineSpan();
                var identifier = d.Identifier.GetLocation().GetLineSpan().StartLinePosition;
                return new Declaration(d.Identifier.Text, d.SpanStart, span.StartLinePosition.Line + 1, span.EndLinePosition.Line + 1, FullName(d),
                    DirectBases(d).ToArray(), identifier.Line + 1, identifier.Character + 1, HandlerMetricsCalculator.MeasureSyntax(d),
                    HandlerMetricsCalculator.IsPartial(d), d.TypeParameterList?.Parameters.Count ?? 0);
            }).ToList();
    }

    public static void Analyze(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result) {
        var filesByRelativePath = new Dictionary<string, SourceFile>(StringComparer.Ordinal);
        var sourceTypeNames = new HashSet<string>(StringComparer.Ordinal);
        var classesBySimpleName = new Dictionary<string, List<CSharpScanner.ClassDecl>>(StringComparer.Ordinal);
        var classFiles = new Dictionary<CSharpScanner.ClassDecl, SourceFile>(ReferenceEqualityComparer.Instance);
        foreach (var (file, scan, _) in parsedFiles) {
            if (SourceLocation.Create(file.Path, result.RootPath, file.Code, 0)?.File is { } relative) filesByRelativePath.TryAdd(relative, file);
            foreach (var c in scan.Classes) {
                sourceTypeNames.Add(c.Name);
                if (!classesBySimpleName.TryGetValue(c.Name, out var list)) classesBySimpleName[c.Name] = list = new();
                list.Add(c);
                classFiles[c] = file;
            }
            foreach (var i in scan.InterfaceDecls) sourceTypeNames.Add(i.Name);
        }

        var excluded = result.Handlers.Select(h => (h.Location, (string?)h.Name))
            .Concat(result.NotificationHandlers.Select(h => (h.Location, (string?)h.Name)))
            .Concat(result.Validators.Select(v => (v.Location, (string?)v.Name)))
            .Concat(result.Behaviors.Select(b => (b.Location, (string?)b.Name)));

        var candidates = new List<Candidate>();
        foreach (var context in result.DbContexts)
            if (context.Location is { } at) candidates.Add(new Candidate(ComponentKind.DbContext, at.File, at.Line, context.Name));
        var entrypointLines = result.Endpoints.Select(e => e.Location)
            .Concat(result.SystemEntrypoints.Where(e => e.Kind is SystemEntrypointKind.Http or SystemEntrypointKind.Grpc).Select(e => e.Location));
        foreach (var at in entrypointLines)
            if (at is not null) candidates.Add(new Candidate(ComponentKind.Endpoint, at.File, at.Line, null));
        var efEntities = result.DbContexts.SelectMany(c => c.Entities).Where(e => e.Location is not null).ToList();
        foreach (var entity in efEntities) candidates.Add(new Candidate(ComponentKind.Entity, entity.Location!.File, entity.Location.Line, entity.Name));
        foreach (var (decl, file) in classFiles) {
            if (decl.IsAbstract || !IsDomainType(decl, classesBySimpleName)) continue;
            if (SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex) is { } at)
                candidates.Add(new Candidate(ComponentKind.Entity, at.File, at.Line, decl.Name));
        }
        foreach (var resolution in result.ServiceResolutions) {
            if (resolution.IsAmbiguous || resolution.Implementation is not { } implementation) continue;
            var candidate = resolution.Candidates.FirstOrDefault(c => c.DeclaredInScan && c.Location is not null && string.Equals(c.Type, implementation, StringComparison.Ordinal));
            if (candidate?.Location is { } at) candidates.Add(new Candidate(ComponentKind.Service, at.File, at.Line, SimpleName(implementation)));
        }

        // Parse and measure each file that holds a candidate once, in parallel; files without candidates are never parsed, and an
        // unchanged file's declarations come from the previous scan.
        var trees = new System.Collections.Concurrent.ConcurrentDictionary<string, List<Declaration>>(StringComparer.Ordinal);
        Parallel.ForEach(candidates.Select(c => c.File).Distinct(StringComparer.Ordinal), relative => {
            if (!filesByRelativePath.TryGetValue(relative, out var file)) return;
            trees[relative] = DeclarationsByFile.Get(file, ParseDeclarations);
        });
        List<Declaration>? DeclarationsIn(string relative) => trees.TryGetValue(relative, out var found) ? found : null;

        // A partial type is one component however many declarations it has, so its parts are claimed together (project + full name).
        var claimed = new HashSet<(string File, int Start)>();
        var claimedPartials = new HashSet<(string? Project, string FullName, int Arity)>();
        foreach (var (location, name) in excluded)
            if (location is not null && DeclarationsIn(location.File) is { } declarations && Find(declarations, name, location.Line) is { } found) {
                claimed.Add((location.File, found.SpanStart));
                if (found.IsPartial && filesByRelativePath.TryGetValue(location.File, out var owner)) claimedPartials.Add((owner.ProjectName, found.FullName, found.Arity));
            }

        // Kind order decides which kind a type gets when several apply; the stable sort keeps discovery order within a kind.
        var chosen = new List<(Declaration Declaration, ComponentKind Kind, SourceFile File)>();
        foreach (var candidate in candidates.OrderBy(c => c.Kind)) {
            if (DeclarationsIn(candidate.File) is not { } declarations || Find(declarations, candidate.Name, candidate.Line) is not { } declaration) continue;
            if (!claimed.Add((candidate.File, declaration.SpanStart))) continue;
            if (declaration.IsPartial && !claimedPartials.Add((filesByRelativePath[candidate.File].ProjectName, declaration.FullName, declaration.Arity))) continue;
            var kind = candidate.Kind switch {
                ComponentKind.Endpoint when IsController(declaration, classesBySimpleName) => ComponentKind.Controller,
                ComponentKind.Entity when IsAggregateRoot(declaration, classesBySimpleName) => ComponentKind.AggregateRoot,
                var k => k,
            };
            chosen.Add((declaration, kind, filesByRelativePath[candidate.File]));
        }
        foreach (var (declaration, kind, file) in chosen) {
            result.ComponentMetrics.Add(new ComponentMetricsInfo {
                Name = declaration.Identifier, FullName = declaration.FullName, Kind = kind, ProjectName = file.ProjectName,
                Location = SourceLocation.FromLine(file.Path, result.RootPath, declaration.IdentifierLine, declaration.IdentifierColumn),
                Metrics = HandlerMetricsCalculator.Complete(declaration.IsPartial ? PartialMeasure(declaration, file) : declaration.Measure, sourceTypeNames),
            });
        }
        result.ComponentMetrics.Sort((a, b) => {
            var byName = string.CompareOrdinal(a.FullName, b.FullName);
            return byName != 0 ? byName : string.CompareOrdinal(a.Location?.File, b.Location?.File);
        });

        // The listed declaration first, then the type's other declarations in the same project (a partial type cannot span
        // assemblies), by path and position. Same project means the same owning project, not the same name: eshop-modernizing has
        // two eShopWCFService projects with the same partial models.
        HandlerMetricsCalculator.SyntaxMeasure PartialMeasure(Declaration listed, SourceFile listedFile) {
            var parts = new List<HandlerMetricsCalculator.SyntaxMeasure> { listed.Measure };
            if (!classesBySimpleName.TryGetValue(listed.Identifier, out var sameName)) return listed.Measure;
            var files = sameName.Select(c => classFiles[c]).Append(listedFile)
                .Where(f => HandlerMetricsCalculator.SameProject(result.Projects, f, listedFile) &&
                    (PathComparer.Ordinal.Equals(f.Path, listedFile.Path) || !HandlerMetricsCalculator.IsGeneratedFileName(f.Path)))
                .DistinctBy(f => f.Path, PathComparer.Ordinal).OrderBy(f => f.Path, StringComparer.Ordinal);
            foreach (var file in files)
                foreach (var other in DeclarationsByFile.Get(file, ParseDeclarations))
                    if (other.IsPartial && other.FullName == listed.FullName && other.Arity == listed.Arity && !(PathComparer.Ordinal.Equals(file.Path, listedFile.Path) && other.SpanStart == listed.SpanStart))
                        parts.Add(other.Measure);
            return HandlerMetricsCalculator.Combine(parts);
        }
    }

    /// <summary>The named declaration covering the line, or for an unnamed candidate (an entrypoint) the innermost type covering it.</summary>
    private static Declaration? Find(List<Declaration> declarations, string? name, int line) {
        bool Covers(Declaration d) => line >= d.FirstLine && line <= d.LastLine;
        if (name is null) return declarations.Where(Covers).OrderByDescending(d => d.SpanStart).FirstOrDefault();
        var named = declarations.Where(d => d.Identifier == name).ToList();
        return named.FirstOrDefault(Covers) ?? (named.Count == 1 ? named[0] : null);
    }

    /// <summary>Simple base names along the class's base chain, following scanned classes whose simple name is unique.</summary>
    private static IEnumerable<string> BaseChain(IEnumerable<string> directBases, Dictionary<string, List<CSharpScanner.ClassDecl>> classes) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var frontier = directBases.ToList();
        for (var depth = 0; depth < MaxBaseDepth && frontier.Count > 0; depth++) {
            var next = new List<string>();
            foreach (var name in frontier) {
                if (!seen.Add(name)) continue;
                yield return name;
                if (classes.TryGetValue(name, out var found) && found.Count == 1) next.AddRange(found[0].BaseRawNames);
            }
            frontier = next;
        }
    }

    private static IEnumerable<string> DirectBases(TypeDeclarationSyntax declaration) =>
        declaration.BaseList?.Types.Select(t => t.Type switch {
            GenericNameSyntax g => g.Identifier.Text,
            QualifiedNameSyntax { Right: var right } => right.Identifier.Text,
            SimpleNameSyntax s => s.Identifier.Text,
            var other => other.ToString(),
        }) ?? [];

    private static bool IsAggregateMarker(string name) => name == "IAggregateRoot" || name.EndsWith("AggregateRoot", StringComparison.Ordinal);
    private static bool IsEntityMarker(string name) => IsAggregateMarker(name) || name == "EntityBase" || name.EndsWith("Entity", StringComparison.Ordinal);

    private static bool IsDomainType(CSharpScanner.ClassDecl decl, Dictionary<string, List<CSharpScanner.ClassDecl>> classes) =>
        BaseChain(decl.BaseRawNames, classes).Any(IsEntityMarker);

    private static bool IsAggregateRoot(Declaration declaration, Dictionary<string, List<CSharpScanner.ClassDecl>> classes) =>
        BaseChain(declaration.DirectBases, classes).Any(IsAggregateMarker);

    private static bool IsController(Declaration declaration, Dictionary<string, List<CSharpScanner.ClassDecl>> classes) =>
        declaration.Identifier.EndsWith("Controller", StringComparison.Ordinal) || BaseChain(declaration.DirectBases, classes).Any(ControllerBases.Contains);

    internal static string FullName(TypeDeclarationSyntax declaration) {
        var parts = new List<string>();
        for (SyntaxNode? node = declaration; node is not null; node = node.Parent) {
            switch (node) {
                case BaseTypeDeclarationSyntax type: parts.Add(type.Identifier.Text); break;
                case BaseNamespaceDeclarationSyntax ns: parts.Add(ns.Name.ToString()); break;
            }
        }
        parts.Reverse();
        return string.Join(".", parts);
    }

    private static string SimpleName(string fullName) {
        var generic = fullName.IndexOf('<');
        var bare = generic < 0 ? fullName : fullName[..generic];
        var dot = bare.LastIndexOf('.');
        return dot < 0 ? bare : bare[(dot + 1)..];
    }
}
