using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>Roslyn backend for shape discovery (orbiting compilation, symbol facts, CQRS/EF shape reading and unbound-contract diagnostics) before handing off to <see cref="EfCoreRoslynModelBuilder"/>.</summary>
internal sealed partial class RoslynArchitectureScanner : IArchitectureScanner {
    private static readonly ConditionalWeakTable<AnalysisResult, HashSet<string>> SeenBehaviors = new();
    private static readonly HashSet<string> ContractNames = new(StringComparer.Ordinal) {
        "IRequest", "IAsyncRequest", "IRequestHandler", "IAsyncRequestHandler", "RequestHandler", "AsyncRequestHandler",
        "IPipelineBehavior", "AbstractValidator", "IValidator", "Validator", "DbContext", "DbContextOptions", "DbSet", "IdentityDbContext",
    };
    public void Scan(SourceWorkspace workspace, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, AnalysisResult result) {
        var allFiles = workspace.Files;
        var ordered = workspace.SuccessfullyParsed.OrderBy(f => f.File.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => (File: f.File, Scan: f.Scan!)).ToList();
        var injectedByPath = TextArchitectureScanner.ApplyGlobalUsings(ordered, result.Projects);
        RoslynDuplicateTypeDetector.Report(ordered, result);
        var phases = new Analyzer.PhaseRecorder(result);
        phases.Record("Roslyn: setup");
        var hierarchy = new TypeHierarchy(ordered.SelectMany(o => o.Scan.Classes), ordered.SelectMany(o => o.Scan.InterfaceDecls));
        var scansByPath = new Dictionary<string, CSharpScanner.FileScan>(PathComparer.Ordinal);
        foreach (var item in ordered) scansByPath.TryAdd(item.File.Path, item.Scan);
        var handlerRoots = TextArchitectureScanner.BuildHandlerRoots(handlerMarkers);
        List<(SourceFile File, SyntaxTree Tree)>? parsed = null;
        Dictionary<string, List<(SourceFile File, SyntaxTree Tree)>>? parsedByProject = null;
        Compilation? compilation = null;
        FactSession? facts = null;
        Dictionary<SyntaxTree, ComputedFacts>? computed = null;
        var seen = new FactIndex(result);
        foreach (var project in allFiles.GroupBy(f => f.ProjectName ?? "", StringComparer.OrdinalIgnoreCase)) {
            var ownFiles = project.ToList();
            var projectLabel = string.IsNullOrEmpty(project.Key) ? "(no project)" : project.Key;
            try {
                if (parsed is null) {
                    parsed = RoslynCompilationBuilder.ParseSourceFiles(allFiles, injectedByPath);
                    parsedByProject = parsed.GroupBy(p => p.File.ProjectName ?? "", StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
                    phases.Record("Roslyn: parse");
                }
                if (compilation is null) {
                    compilation = RoslynCompilationBuilder.CreateCompilation(parsed.Select(p => p.Tree));
                    facts = FactSession.Begin(result.RootPath, parsed, compilation, scansByPath, markers, handlerMarkers, handlerRoots);
                    phases.Record("Roslyn: compilation");
                }
                facts ??= FactSession.Begin(result.RootPath, parsed, compilation, scansByPath, markers, handlerMarkers, handlerRoots);
                if (computed is null) {
                    computed = ComputeAllFacts(parsed, compilation, facts, scansByPath, hierarchy, markers, handlerMarkers, result.RootPath);
                    phases.Record("Roslyn: bind facts");
                }
                var projectParsed = parsedByProject is not null && parsedByProject.TryGetValue(project.Key, out var list) ? list
                    : new List<(SourceFile File, SyntaxTree Tree)>();
                ScanProject(projectParsed, computed, scansByPath, hierarchy, markers, handlerRoots, result, seen, projectLabel);
            } catch (Exception ex) {
                foreach (var file in ownFiles) result.RecordSkippedFile(file.Path);
                result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynScanFailureCode,
                    AnalysisDiagnosticSeverity.Error, $"Roslyn could not scan project `{projectLabel}`: {ex.Message}",
                    ownFiles.Count > 0 ? SourceLocation.FromLine(ownFiles[0].Path, result.RootPath, 1, 1) : null, projectLabel));
            }
        }
        phases.Record("Roslyn: apply facts");
        facts?.Commit();
        phases.Record("Roslyn: keep facts");
        if (compilation is not null) RoslynSemanticContext.Set(result, compilation);
        if (compilation is not null && parsed is not null && result.DbContexts.Count > 0) {
            var masks = new Dictionary<string, SourceMask>(PathComparer.Ordinal);
            foreach (var pf in workspace.SuccessfullyParsed) masks.TryAdd(pf.File.Path, pf.Mask!);
            EfCoreRoslynModelBuilder.Build(compilation, parsed, ordered, hierarchy, result, masks);
        }
        phases.Record("Roslyn: EF model");
    }

    /// <summary>
    /// Scans one project: every file's facts are computed (or reused, see <see cref="FactSession"/>) before anything is added, then the
    /// project's unbound-contract warning is recorded and each file's facts are applied in order. That is the order the scan always
    /// used, so de-duplication against shapes already in the result sees the same state.
    /// </summary>
    private static void ScanProject(IReadOnlyList<(SourceFile File, SyntaxTree Tree)> projectParsed,
        IReadOnlyDictionary<SyntaxTree, ComputedFacts> computed, IReadOnlyDictionary<string, CSharpScanner.FileScan> scansByPath, TypeHierarchy hierarchy,
        IReadOnlySet<string> markers, IReadOnlySet<string> handlerRoots, AnalysisResult result, FactIndex seen, string projectLabel) {
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        SourceLocation? firstUnresolvedLoc = null;
        var fileFacts = new FileFacts[projectParsed.Count];
        for (var i = 0; i < projectParsed.Count; i++) {
            var entry = computed[projectParsed[i].Tree];
            entry.Failure?.Throw(); // the binding pass failed: the project fails, as when files were bound one by one
            fileFacts[i] = entry.Facts!;
            unresolved.UnionWith(fileFacts[i].Unresolved);
            firstUnresolvedLoc ??= fileFacts[i].FirstUnresolved;
        }
        // Loose files outside every project (dotnet-new templates, scripts) are never compiled, so a binding failure there is noise.
        var looseFiles = projectLabel == "(no project)" && result.Projects.Count > 0;
        if (unresolved.Count > 0 && !looseFiles) {
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynUnresolvedContractsCode,
                AnalysisDiagnosticSeverity.Warning, $"Roslyn could not bind {string.Join(", ", unresolved)} in project `{projectLabel}`. " +
                "Add the package/using or use text mode for a fallback scan.", firstUnresolvedLoc, projectLabel));
        }
        for (var i = 0; i < projectParsed.Count; i++) {
            var file = projectParsed[i].File;
            scansByPath.TryGetValue(file.Path, out var fileScan);
            var current = fileFacts[i];
            foreach (var fact in current.Facts) ApplyFact(fact, file, fileScan, hierarchy, markers, handlerRoots, result, seen);
            if (current.Error is not null) {
                result.RecordSkippedFile(file.Path);
                result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynScanFailureCode,
                    AnalysisDiagnosticSeverity.Error, $"Roslyn could not scan `{file.Path}`: {current.Error}",
                    SourceLocation.FromLine(file.Path, result.RootPath, 1, 1), file.ProjectName));
            }
        }
    }

    private readonly record struct ComputedFacts(FileFacts? Facts, System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure);

    /// <summary>
    /// Binds every file (or reuses its facts) in parallel before any project is applied (P7.2). Facts are plain data computed from the
    /// file's own tree against the shared, thread-safe compilation and never touch the result, so the order they are computed in does
    /// not matter; they are still applied project by project and file by file in the original order.
    /// </summary>
    private static Dictionary<SyntaxTree, ComputedFacts> ComputeAllFacts(IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, Compilation compilation,
        FactSession facts, IReadOnlyDictionary<string, CSharpScanner.FileScan> scansByPath, TypeHierarchy hierarchy, IReadOnlySet<string> markers,
        IReadOnlySet<string> handlerMarkers, string rootPath) {
        var results = new ComputedFacts[parsed.Count];
        void Compute(int i) {
            var (file, tree) = parsed[i];
            scansByPath.TryGetValue(file.Path, out var fileScan);
            try { results[i] = new ComputedFacts(facts.Get(tree, () => ComputeFileFacts(compilation, tree, file, fileScan, hierarchy, markers, handlerMarkers, rootPath)), null); }
            catch (Exception ex) { results[i] = new ComputedFacts(null, System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex)); }
        }
        if (parsed.Count < 8) for (var i = 0; i < parsed.Count; i++) Compute(i);
        else Parallel.For(0, parsed.Count, Compute);
        var byTree = new Dictionary<SyntaxTree, ComputedFacts>(parsed.Count);
        for (var i = 0; i < parsed.Count; i++) byTree[parsed[i].Tree] = results[i];
        return byTree;
    }

    /// <summary>
    /// Everything the scan reads from one file through the semantic model, as plain data and without touching the result: the contract
    /// names that do not bind, and the shapes its type declarations would add. An exception in the binding pass propagates (the
    /// project fails, as before); one while reading shapes keeps the facts found so far and records the error.
    /// </summary>
    private static FileFacts ComputeFileFacts(Compilation compilation, SyntaxTree tree, SourceFile file, CSharpScanner.FileScan? fileScan,
        TypeHierarchy hierarchy, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, string rootPath) {
        SemanticModel? model = null;
        SemanticModel Model() => model ??= compilation.GetSemanticModel(tree, ignoreAccessibility: true);
        var unresolved = new List<string>();
        SourceLocation? firstUnresolved = null;
        if (MayContainContractIdentifier(file.Code)) {
            foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()) {
                var text = name.Identifier.ValueText;
                if (!ContractNames.Contains(text)) continue;
                var info = Model().GetSymbolInfo(name);
                if (info.Symbol is not null || info.CandidateSymbols.Length != 0) continue;
                unresolved.Add(text);
                firstUnresolved ??= LocationOf(name.GetLocation(), rootPath);
            }
        }
        var facts = new List<ShapeFact>();
        string? error = null;
        try {
            CollectShapeFacts(tree, Model, file, fileScan, hierarchy, markers, handlerMarkers, rootPath, facts);
        } catch (Exception ex) {
            error = ex.Message;
        }
        return new FileFacts(unresolved.ToArray(), firstUnresolved, facts.ToArray(), error);
    }
    private static bool MayContainContractIdentifier(string code) => code.Contains("Request", StringComparison.Ordinal) ||
           code.Contains("Validator", StringComparison.Ordinal) || code.Contains("Db", StringComparison.Ordinal) ||
           code.Contains("Behavior", StringComparison.Ordinal);
    private static void CollectShapeFacts(SyntaxTree tree, Func<SemanticModel> getModel, SourceFile file, CSharpScanner.FileScan? fileScan,
        TypeHierarchy hierarchy, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, string rootPath, List<ShapeFact> facts) {
        var declarations = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => d is not InterfaceDeclarationSyntax).ToList();
        if (declarations.Count == 0) return;
        var model = getModel();
        foreach (var declaration in declarations) {
            if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol) continue;
            var ns = NamespaceOf(symbol);
            var containingTypes = ContainingTypeNames(symbol);
            var classDecl = FindClassDecl(fileScan, symbol.Name, ns, symbol.TypeParameters.Length, containingTypes);
            var usings = classDecl?.Usings ?? fileScan?.Usings;
            var interfaces = ImplementedInterfaces(symbol, declaration, model).ToList();
            if (!symbol.IsAbstract) {
                AddRequest(symbol, declaration, model, classDecl, file.ProjectName, markers, hierarchy, rootPath, interfaces, facts);
                AddHandlers(symbol, declaration, model, usings, file.ProjectName, handlerMarkers, hierarchy, rootPath, interfaces, facts);
                AddNotification(symbol, declaration, model, classDecl, file.ProjectName, hierarchy, rootPath, interfaces, facts);
                AddNotificationHandlers(symbol, declaration, model, usings, file.ProjectName, hierarchy, rootPath, interfaces, facts);
                AddValidators(symbol, declaration, model, usings, file.ProjectName, rootPath, hierarchy, interfaces, facts);
                AddBehavior(symbol, declaration, model, file.ProjectName, rootPath, hierarchy, interfaces, facts);
                AddDbContext(symbol, declaration, file.ProjectName, rootPath, facts);
            }
            if (!symbol.IsAbstract && classDecl is not null &&
                HasErrorBaseType(symbol, declaration, model) && !HasUnresolvedBuiltInContract(declaration, model)) {
                facts.Add(new UnboundCheckFact(symbol.Name, ns, symbol.TypeParameters.Length, containingTypes.ToArray()));
            }
        }
    }
    private static CSharpScanner.ClassDecl? FindClassDecl(CSharpScanner.FileScan? fileScan, string name, string ns, int typeParameters,
        IReadOnlyList<string> containingTypes) =>
        fileScan?.Classes.FirstOrDefault(c => c.Name == name && c.Namespace == ns && c.TypeParameters.Count == typeParameters &&
                                              c.ContainingTypes.SequenceEqual(containingTypes));
    private static void AddRequest(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        CSharpScanner.ClassDecl? classDecl, string? projectName, IReadOnlySet<string> markers,
        TypeHierarchy hierarchy, string rootPath, IReadOnlyList<INamedTypeSymbol> interfaces, List<ShapeFact> facts) {
        var reqIface = interfaces.FirstOrDefault(i => i.Name is "IRequest" or "IAsyncRequest" && i.TypeArguments.Length > 0)
                       ?? interfaces.FirstOrDefault(i => i.Name is "IRequest" or "IAsyncRequest");
        var markerIface = interfaces.FirstOrDefault(i => markers.Contains(i.Name));
        var externalMarker = (reqIface is null && markerIface is null) ? FindUnboundMarker(declaration, model, classDecl, hierarchy, n => markers.Contains(n))
            : null;
        if (reqIface is null && markerIface is null && externalMarker is null) return;
        if (symbol.TypeParameters.Length > 0) { facts.Add(new NonConcreteRequestFact(symbol.Name)); return; }
        var ns = NamespaceOf(symbol);
        var containing = ContainingTypeNames(symbol);
        var effectiveMarker = markerIface ?? externalMarker;
        var viaMarker = effectiveMarker?.Name;
        if (viaMarker is null && reqIface is not null) {
            viaMarker = interfaces.FirstOrDefault(i => i.Name is not ("IRequest" or "IAsyncRequest") &&
                                                       AllBaseInterfaces(i).Any(x => x.Name is "IRequest" or "IAsyncRequest"))?.Name
                        ?? BaseTypes(symbol).FirstOrDefault(b => b.Name != "Object" &&
                                                                  AllBaseInterfaces(b).Any(x => x.Name is "IRequest" or "IAsyncRequest"))?.Name;
        }
        var response = reqIface?.TypeArguments.FirstOrDefault() ?? (effectiveMarker is { TypeArguments.Length: > 0 } ? effectiveMarker.TypeArguments[0] : null)
                       ?? interfaces.FirstOrDefault(i => i.TypeArguments.Length > 0 &&
                                                         (markers.Contains(i.Name) || AllBaseInterfaces(i).Any(x => markers.Contains(x.Name))))?.TypeArguments[0];
        string? kind = null;
        if (viaMarker is not null && !symbol.Name.EndsWith("Command", StringComparison.Ordinal) && !symbol.Name.EndsWith("Query", StringComparison.Ordinal)) {
            kind = MarkerResolver.ClassifyMarkerRequest(symbol.Name, interfaces.Select(i => i.Name).Concat(BaseTypes(symbol).Select(b => b.Name))
                    .Concat(effectiveMarker is null ? [] : [effectiveMarker.Name]));
        }
        facts.Add(new RequestFact(symbol.Name, ns, containing.ToArray(), response is null ? null : DisplayType(response), projectName, viaMarker,
            LocationOf(declaration.Identifier.GetLocation(), rootPath), kind));
    }
    private static void AddNotification(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        CSharpScanner.ClassDecl? classDecl, string? projectName, TypeHierarchy hierarchy, string rootPath, IReadOnlyList<INamedTypeSymbol> interfaces,
        List<ShapeFact> facts) {
        var notifIface = interfaces.FirstOrDefault(i => i.Name is "INotification" or "IAsyncNotification" && i.TypeArguments.Length == 0);
        var domIface = interfaces.FirstOrDefault(i => i.Name == "IDomainEvent" && i.TypeArguments.Length == 0);
        var extNotif = (notifIface is null && domIface is null)
            ? FindUnboundMarker(declaration, model, classDecl, hierarchy, n => n is "INotification" or "IAsyncNotification" or "IDomainEvent") : null;
        if (notifIface is null && domIface is null && extNotif is null) return;
        var ns = NamespaceOf(symbol);
        var containing = ContainingTypeNames(symbol);
        string? viaMarker = null;
        if (domIface is not null) {
            viaMarker = interfaces.FirstOrDefault(i => i.Name is not ("INotification" or "IAsyncNotification") &&
                                                       (i.Name == "IDomainEvent" || AllBaseInterfaces(i).Any(x => x.Name is "INotification" or "IAsyncNotification" or "IDomainEvent")))
                ?.Name ?? "IDomainEvent";
        } else if (extNotif is not null && extNotif.Name is not ("INotification" or "IAsyncNotification")) {
            viaMarker = extNotif.Name;
        } else if (notifIface is not null) {
            viaMarker = interfaces.FirstOrDefault(i => i.Name is not ("INotification" or "IAsyncNotification") &&
                                                       AllBaseInterfaces(i).Any(x => x.Name is "INotification" or "IAsyncNotification"))?.Name
                        ?? BaseTypes(symbol).FirstOrDefault(b => b.Name != "Object" &&
                                                                  AllBaseInterfaces(b).Any(x => x.Name is "INotification" or "IAsyncNotification"))?.Name;
        }
        facts.Add(new NotificationFact(symbol.Name, ns, containing.ToArray(), projectName, viaMarker, LocationOf(declaration.Identifier.GetLocation(), rootPath)));
    }
    private static void AddHandlers(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, IReadOnlySet<string> handlerMarkers,
        TypeHierarchy hierarchy, string rootPath, IReadOnlyList<INamedTypeSymbol> interfaces, List<ShapeFact> facts) {
        var targets = new List<ITypeSymbol>();
        targets.AddRange(interfaces.Where(i => (i.Name is "IRequestHandler" or "IAsyncRequestHandler" || handlerMarkers.Contains(i.Name)) && i.TypeArguments.Length >= 1).Select(i => i.TypeArguments[0]));
        targets.AddRange(BaseTypes(symbol).Where(b => (b.Name is "RequestHandler" or "AsyncRequestHandler" || handlerMarkers.Contains(b.Name)) && b.TypeArguments.Length >= 1).Select(b => b.TypeArguments[0]));
        foreach (var err in ErrorBaseTypes(declaration, model))
            if (handlerMarkers.Contains(err.Name) && err.TypeArguments.Length >= 1 && !hierarchy.HasInterface(err.Name)) targets.Add(err.TypeArguments[0]);
        foreach (var target in targets) {
            if (target.TypeKind == TypeKind.TypeParameter) continue;
            var (tName, tNs, hint, fullName) = TargetFacts(symbol, target);
            facts.Add(new HandlerFact(TargetedFacts(symbol, declaration, usings, projectName, rootPath, fullName), tName, tNs, hint));
        }
    }
    private static void AddNotificationHandlers(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, TypeHierarchy hierarchy, string rootPath, IReadOnlyList<INamedTypeSymbol> interfaces,
        List<ShapeFact> facts)
    {
        var targets = new List<ITypeSymbol>();
        targets.AddRange(interfaces.Where(i => i.Name is "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" && i.TypeArguments.Length >= 1).Select(i => i.TypeArguments[0]));
        foreach (var err in ErrorBaseTypes(declaration, model))
            if (err.Name is "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" && err.TypeArguments.Length >= 1 && !hierarchy.HasInterface(err.Name))
                targets.Add(err.TypeArguments[0]);
        foreach (var target in targets) {
            if (target.TypeKind == TypeKind.TypeParameter) continue;
            var (tName, tNs, hint, fullName) = TargetFacts(symbol, target);
            facts.Add(new NotificationHandlerFact(TargetedFacts(symbol, declaration, usings, projectName, rootPath, fullName), tName, tNs, hint));
        }
    }
    private static void AddValidators(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, string rootPath, TypeHierarchy hierarchy, IReadOnlyList<INamedTypeSymbol> interfaces,
        List<ShapeFact> facts)
    {
        var targets = new List<ITypeSymbol>();
        if (FindBaseType(symbol, "AbstractValidator") is { TypeArguments.Length: >= 1 } vBase) targets.Add(vBase.TypeArguments[0]);
        targets.AddRange(interfaces.Where(i => i.Name == "IValidator" && i.TypeArguments.Length >= 1).Select(i => i.TypeArguments[0]));
        foreach (var err in ErrorBaseTypes(declaration, model))
            if (err.Name is "AbstractValidator" or "IValidator" && err.TypeArguments.Length >= 1 && !hierarchy.HasInterface(err.Name))
                targets.Add(err.TypeArguments[0]);
        foreach (var target in targets.Where(t => t.TypeKind != TypeKind.TypeParameter)
                     .GroupBy(t => t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Select(g => g.First())) {
            var (tName, tNs, hint, fullName) = TargetFacts(symbol, target);
            facts.Add(new ValidatorFact(TargetedFacts(symbol, declaration, usings, projectName, rootPath, fullName), tName, tNs, hint));
        }
    }
    private static OwnerFacts TargetedFacts(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, IReadOnlyList<UsingDirective>? usings,
        string? projectName, string rootPath, string fullName) {
        var imported = new List<string>();
        if (usings is not null) CSharpScanner.AddImportedNamespaces(usings, imported);
        return new OwnerFacts(symbol.Name, NamespaceOf(symbol), ContainingTypeNames(symbol).ToArray(), fullName, projectName,
            LocationOf(declaration.Identifier.GetLocation(), rootPath), imported.ToArray());
    }
    private static void AddBehavior(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        string? projectName, string rootPath, TypeHierarchy hierarchy, IReadOnlyList<INamedTypeSymbol> interfaces, List<ShapeFact> facts) {
        var match = interfaces.Any(i => i.Name == "IPipelineBehavior" && i.TypeArguments.Length == 2) ||
                    ErrorBaseTypes(declaration, model).Any(err => err.Name == "IPipelineBehavior" && err.TypeArguments.Length == 2 && !hierarchy.HasInterface(err.Name));
        if (!match) return;
        facts.Add(new BehaviorFact($"{projectName ?? ""}\u001f{FullName(symbol)}", symbol.Name, projectName, LocationOf(declaration.Identifier.GetLocation(), rootPath)));
    }
    private static void AddDbContext(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, string? projectName, string rootPath, List<ShapeFact> facts) {
        var isDbContext = false;
        for (var cur = symbol.BaseType; cur is not null; cur = cur.BaseType) {
            if (cur.Name == "DbContext" || (cur.Name.EndsWith("DbContext", StringComparison.Ordinal) && !(cur.Name.Length > 1 && cur.Name[0] == 'I' && char.IsUpper(cur.Name[1]))))
            {
                isDbContext = true;
                break;
            }
        }
        if (!isDbContext) return;
        var dbSets = new List<DbSetInfo>();
        foreach (var prop in symbol.GetMembers().OfType<IPropertySymbol>()) {
            if (prop.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } pt)
                dbSets.Add(new DbSetInfo(DisplayType(pt.TypeArguments[0]), prop.Name));
        }
        facts.Add(new DbContextFact(symbol.Name, NamespaceOf(symbol), ContainingTypeNames(symbol).ToArray(), projectName,
            LocationOf(declaration.Identifier.GetLocation(), rootPath), dbSets.ToArray()));
    }

    // Facts are applied serially, across projects, in source order. Keep the declaration parts separate:
    // a nested type and a namespace can have the same dotted name. Targets also need the semantic hint.
    private readonly record struct TypeKey(string? Project, string Namespace, string Name, IReadOnlyList<string> Containers) {
        public bool Equals(TypeKey other) => Project == other.Project && Namespace == other.Namespace &&
            Name == other.Name && Containers.SequenceEqual(other.Containers);
        public override int GetHashCode() {
            var hash = new HashCode();
            hash.Add(Project);
            hash.Add(Namespace);
            hash.Add(Name);
            foreach (var container in Containers) hash.Add(container);
            return hash.ToHashCode();
        }
    }
    private readonly record struct TargetKey(string Owner, string? Project, string Name, string? Namespace, string? Hint);

    private sealed class FactIndex(AnalysisResult result) {
        public readonly HashSet<TypeKey> Requests = result.Requests.Select(r => new TypeKey(r.ProjectName, r.Namespace, r.Name, r.ContainingTypes)).ToHashSet();
        public readonly HashSet<TypeKey> Notifications = result.Notifications.Select(n => new TypeKey(n.ProjectName, n.Namespace, n.Name, n.ContainingTypes)).ToHashSet();
        public readonly HashSet<TypeKey> Contexts = result.DbContexts.Select(c => new TypeKey(c.ProjectName, c.Namespace, c.Name, c.ContainingTypes)).ToHashSet();
        public readonly HashSet<TargetKey> Handlers = result.Handlers.Select(h =>
            new TargetKey(h.FullName, h.ProjectName, h.RequestName, h.RequestNamespace, h.RequestFullNameHint)).ToHashSet();
        public readonly HashSet<TargetKey> NotificationHandlers = result.NotificationHandlers.Select(h =>
            new TargetKey(h.FullName, h.ProjectName, h.NotificationName, h.NotificationNamespace, h.NotificationFullNameHint)).ToHashSet();
        public readonly HashSet<TargetKey> Validators = result.Validators.Select(v =>
            new TargetKey(v.FullName, v.ProjectName, v.TargetType, v.TargetNamespace, v.TargetFullNameHint)).ToHashSet();
        public readonly HashSet<(string Name, string? Project, string? File)> Behaviors =
            result.Behaviors.Select(b => (b.Name, b.ProjectName, b.Location?.File)).ToHashSet();
    }

    private static void ApplyFact(ShapeFact fact, SourceFile file, CSharpScanner.FileScan? fileScan, TypeHierarchy hierarchy,
        IReadOnlySet<string> markers, IReadOnlySet<string> handlerRoots, AnalysisResult result, FactIndex seen) {
        switch (fact) {
            case NonConcreteRequestFact f:
                result.NonConcreteRequestNames.Add(f.Name);
                break;
            case RequestFact f: {
                if (!seen.Requests.Add(new TypeKey(f.ProjectName, f.Namespace, f.Name, f.ContainingTypes))) break;
                var request = new CqrsRequest {
                    Name = f.Name, Namespace = f.Namespace, ResponseType = f.ResponseType, ProjectName = f.ProjectName, ViaMarker = f.ViaMarker, Location = f.Location,
                };
                request.ContainingTypes.AddRange(f.ContainingTypes);
                if (f.Kind is not null) request.Kind = f.Kind;
                result.Requests.Add(request);
                break;
            }
            case NotificationFact f: {
                if (!seen.Notifications.Add(new TypeKey(f.ProjectName, f.Namespace, f.Name, f.ContainingTypes))) break;
                var notification = new CqrsNotification { Name = f.Name, Namespace = f.Namespace, ProjectName = f.ProjectName, ViaMarker = f.ViaMarker, Location = f.Location };
                notification.ContainingTypes.AddRange(f.ContainingTypes);
                result.Notifications.Add(notification);
                break;
            }
            case HandlerFact f: {
                var o = f.Owner;
                if (!seen.Handlers.Add(new TargetKey(o.FullName, o.ProjectName, f.TargetName, f.TargetNamespace, f.TargetHint))) break;
                var handler = new HandlerInfo {
                    Name = o.Name, Namespace = o.Namespace, RequestName = f.TargetName, RequestNamespace = f.TargetNamespace,
                    RequestFullNameHint = f.TargetHint, ProjectName = o.ProjectName, Location = o.Location,
                };
                handler.ContainingTypes.AddRange(o.ContainingTypes);
                handler.ImportedNamespaces.AddRange(o.ImportedNamespaces);
                result.Handlers.Add(handler);
                break;
            }
            case NotificationHandlerFact f: {
                var o = f.Owner;
                if (!seen.NotificationHandlers.Add(new TargetKey(o.FullName, o.ProjectName, f.TargetName, f.TargetNamespace, f.TargetHint))) break;
                var handler = new NotificationHandlerInfo {
                    Name = o.Name, Namespace = o.Namespace, NotificationName = f.TargetName, NotificationNamespace = f.TargetNamespace,
                    NotificationFullNameHint = f.TargetHint, ProjectName = o.ProjectName, Location = o.Location,
                };
                handler.ContainingTypes.AddRange(o.ContainingTypes);
                handler.ImportedNamespaces.AddRange(o.ImportedNamespaces);
                result.NotificationHandlers.Add(handler);
                break;
            }
            case ValidatorFact f: {
                var o = f.Owner;
                if (!seen.Validators.Add(new TargetKey(o.FullName, o.ProjectName, f.TargetName, f.TargetNamespace, f.TargetHint))) break;
                var validator = new ValidatorInfo {
                    Name = o.Name, Namespace = o.Namespace, TargetType = f.TargetName, TargetNamespace = f.TargetNamespace,
                    TargetFullNameHint = f.TargetHint, ProjectName = o.ProjectName, Location = o.Location,
                };
                validator.ContainingTypes.AddRange(o.ContainingTypes);
                validator.ImportedNamespaces.AddRange(o.ImportedNamespaces);
                result.Validators.Add(validator);
                break;
            }
            case BehaviorFact f: {
                if (!SeenBehaviors.GetOrCreateValue(result).Add(f.Key) || !seen.Behaviors.Add((f.Name, f.ProjectName, f.Location?.File))) break;
                result.Behaviors.Add(new BehaviorInfo { Name = f.Name, ProjectName = f.ProjectName, Location = f.Location });
                break;
            }
            case DbContextFact f: {
                if (!seen.Contexts.Add(new TypeKey(f.ProjectName, f.Namespace, f.Name, f.ContainingTypes))) break;
                var context = new DbContextInfo { Name = f.Name, Namespace = f.Namespace, ProjectName = f.ProjectName, Location = f.Location };
                context.ContainingTypes.AddRange(f.ContainingTypes);
                // Copies: the EF model builder fills EntityFullName in place, and a reused fact must not carry the previous scan's value.
                context.DbSets.AddRange(f.DbSets.Select(s => s with { EntityFullName = null }));
                result.DbContexts.Add(context);
                break;
            }
            case UnboundCheckFact f:
                if (FindClassDecl(fileScan, f.Name, f.Namespace, f.TypeParameters, f.ContainingTypes) is { } classDecl)
                    RecordUnboundContractDiagnostics(file, classDecl, hierarchy, markers, handlerRoots, result);
                break;
            default:
                throw new InvalidOperationException($"Unknown shape fact {fact.GetType().Name}.");
        }
    }
    private static INamedTypeSymbol? FindUnboundMarker(TypeDeclarationSyntax declaration, SemanticModel model, CSharpScanner.ClassDecl? classDecl,
        TypeHierarchy hierarchy, Func<string, bool> predicate) {
        foreach (var err in ErrorBaseTypes(declaration, model)) {
            if (!predicate(err.Name) || hierarchy.HasInterface(err.Name)) continue;
            if (classDecl is not null) {
                hierarchy.ResolveInterfaceReference(err.Name, classDecl.Namespace, classDecl.Usings, classDecl.ContainingTypes, err.TypeArguments.Length, out var ambiguous);
                if (ambiguous.Count >= 2) continue;
            }
            return err;
        }
        return null;
    }
    private static (string TargetName, string? TargetNs, string? TargetHint, string OwnerFullName) TargetFacts(INamedTypeSymbol owner, ITypeSymbol target) {
        var ns = target is INamedTypeSymbol n ? NamespaceOf(n) : "";
        return (target is INamedTypeSymbol nt ? nt.Name : DisplayType(target), string.IsNullOrEmpty(ns) ? null : ns,
            target is INamedTypeSymbol { TypeKind: not TypeKind.Error, ContainingType: not null } nested ? FullName(nested) : null, FullName(owner));
    }
    private static bool HasUnresolvedBuiltInContract(TypeDeclarationSyntax declaration, SemanticModel model) {
        if (declaration.BaseList is null) return false;
        foreach (var name in declaration.BaseList.DescendantNodes().OfType<SimpleNameSyntax>()) {
            if (!ContractNames.Contains(name.Identifier.ValueText)) continue;
            var info = model.GetSymbolInfo(name);
            if (info.Symbol is null && info.CandidateSymbols.Length == 0) return true;
        }
        return false;
    }
    private static void RecordUnboundContractDiagnostics(SourceFile file, CSharpScanner.ClassDecl decl, TypeHierarchy hierarchy,
        IReadOnlySet<string> markers, IReadOnlySet<string> handlerRoots, AnalysisResult result) {
        var isRequest = result.Requests.Any(r => r.Name == decl.Name && r.Namespace == decl.Namespace && r.ContainingTypes.SequenceEqual(decl.ContainingTypes));
        var isHandler = result.Handlers.Any(h => h.Name == decl.Name && h.Namespace == decl.Namespace && h.ContainingTypes.SequenceEqual(decl.ContainingTypes));
        var isValidator = result.Validators.Any(v => v.Name == decl.Name && v.Namespace == decl.Namespace && v.ContainingTypes.SequenceEqual(decl.ContainingTypes));
        var directAmbiguity = false;
        foreach (var part in CSharpScanner.SplitTopLevel(decl.BaseList)) {
            var (name, args) = CSharpScanner.ParseTypeReference(part);
            var simple = CSharpScanner.SimpleName(name);
            if (simple is "DbContext" or "IdentityDbContext" or "IPipelineBehavior" or "INotification" or "IAsyncNotification" or "IDomainEvent" or "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler")
                continue;
            if (!isHandler && simple is not ("IRequestHandler" or "IAsyncRequestHandler" or "RequestHandler" or "AsyncRequestHandler")) {
                if (!hierarchy.TryResolveShapeTarget(decl.Namespace, part, handlerRoots, decl.Usings, decl.ContainingTypes, out _, out var handlerAmbiguity) &&
                    (handlerRoots.Contains(simple) || TextArchitectureScanner.LooksLikeHandlerContract(simple))) {
                    TextArchitectureScanner.RecordShapeResolutionGap(result, file, decl.BodySpan.Start, decl.Name, simple, hierarchy, handlerAmbiguity, "handler");
                }
            }
            if (!isValidator && simple is not ("AbstractValidator" or "IValidator")) {
                if (!hierarchy.TryResolveShapeTarget(decl.Namespace, part, TextArchitectureScanner.ValidatorRoots, decl.Usings, decl.ContainingTypes, out _, out var validatorAmbiguity) &&
                    TextArchitectureScanner.LooksLikeValidatorContract(simple)) {
                    TextArchitectureScanner.RecordShapeResolutionGap(result, file, decl.BodySpan.Start, decl.Name, simple, hierarchy, validatorAmbiguity, "validator");
                }
            }
            if (!isRequest) {
                var resolved = hierarchy.ResolveInterfaceReference(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out var ambiguous);
                if (resolved is null && (markers.Contains(simple) || simple is "IRequest" or "IAsyncRequest")) {
                    directAmbiguity = true;
                    TextArchitectureScanner.RecordAmbiguous(result, file, decl.BodySpan.Start, decl.Name, name, ambiguous, "request marker");
                }
            }
        }
        if (!isRequest && !directAmbiguity) {
            var shape = hierarchy.ResolveRequestShape(decl, markers);
            if (shape.Roots.Count == 0) TextArchitectureScanner.RecordRequestResolutionGap(result, file, decl.BodySpan.Start, decl.Name, shape);
        }
    }
    private static IEnumerable<INamedTypeSymbol> ImplementedInterfaces(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<INamedTypeSymbol> candidates = symbol.DeclaringSyntaxReferences.Length > 1 && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)
            ? DeclarationInterfaces(declaration, model) : AllBaseInterfaces(symbol);
        foreach (var type in candidates)
            if (seen.Add(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))) yield return type;
    }
    private static IEnumerable<INamedTypeSymbol> AllBaseInterfaces(INamedTypeSymbol symbol) => symbol.Interfaces.Concat(symbol.AllInterfaces);
    private static IEnumerable<INamedTypeSymbol> DeclarationInterfaces(TypeDeclarationSyntax declaration, SemanticModel model) {
        if (declaration.BaseList is null) yield break;
        foreach (var baseSyntax in declaration.BaseList.Types) {
            if (model.GetTypeInfo(baseSyntax.Type).Type is not INamedTypeSymbol baseSymbol) continue;
            if (baseSymbol.TypeKind is TypeKind.Interface or TypeKind.Error) yield return baseSymbol;
            foreach (var transitive in AllBaseInterfaces(baseSymbol)) yield return transitive;
        }
    }
    private static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol symbol) {
        for (var cur = symbol.BaseType; cur is not null; cur = cur.BaseType) yield return cur;
    }
    private static IEnumerable<INamedTypeSymbol> ErrorBaseTypes(TypeDeclarationSyntax declaration, SemanticModel model) {
        if (declaration.BaseList is null) yield break;
        foreach (var baseType in declaration.BaseList.Types)
            if (model.GetTypeInfo(baseType.Type).Type is INamedTypeSymbol { TypeKind: TypeKind.Error } err) yield return err;
    }
    private static bool HasErrorBaseType(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model) {
        if (ErrorBaseTypes(declaration, model).Any()) return true;
        for (var cur = symbol.BaseType; cur is not null; cur = cur.BaseType)
            if (cur.TypeKind == TypeKind.Error) return true;
        return false;
    }
    private static INamedTypeSymbol? FindBaseType(INamedTypeSymbol symbol, string name) {
        for (var cur = symbol.BaseType; cur is not null; cur = cur.BaseType)
            if (cur.Name == name) return cur;
        return null;
    }
    internal static string NamespaceOf(INamedTypeSymbol symbol) => symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : "";
    internal static SourceLocation? LocationOf(ISymbol symbol, string rootPath) {
        var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
        return location is null ? null : LocationOf(location, rootPath);
    }
    internal static SourceLocation? LocationOf(Location location, string rootPath) {
        var lineSpan = location.GetMappedLineSpan();
        return SourceLocation.FromLine(location.SourceTree?.FilePath, rootPath, lineSpan.StartLinePosition.Line + 1, lineSpan.StartLinePosition.Character + 1);
    }
    internal static string FullName(INamedTypeSymbol symbol) {
        var path = string.Join(".", ContainingTypeNames(symbol).Concat([symbol.Name]));
        var ns = NamespaceOf(symbol);
        return string.IsNullOrEmpty(ns) ? path : $"{ns}.{path}";
    }
    internal static List<string> ContainingTypeNames(INamedTypeSymbol symbol) {
        var names = new List<string>();
        for (var cur = symbol.ContainingType; cur is not null; cur = cur.ContainingType) names.Insert(0, cur.Name);
        return names;
    }
    internal static string DisplayType(ITypeSymbol symbol) => symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
}
