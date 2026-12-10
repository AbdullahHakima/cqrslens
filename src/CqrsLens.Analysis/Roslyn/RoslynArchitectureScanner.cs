using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>Roslyn backend for shape discovery (orbiting compilation, symbol facts, CQRS/EF shape reading and unbound-contract diagnostics) before handing off to <see cref="EfCoreRoslynModelBuilder"/>.</summary>
internal sealed class RoslynArchitectureScanner : IArchitectureScanner {
    private static readonly ConditionalWeakTable<AnalysisResult, HashSet<string>> SeenBehaviors = new();
    private static readonly HashSet<string> ContractNames = new(StringComparer.Ordinal) {
        "IRequest", "IAsyncRequest", "IRequestHandler", "IAsyncRequestHandler", "RequestHandler", "AsyncRequestHandler",
        "IPipelineBehavior", "AbstractValidator", "IValidator", "Validator", "DbContext", "DbContextOptions", "DbSet", "IdentityDbContext",
    };
    public void Scan(SourceWorkspace workspace, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, AnalysisResult result) {
        var allFiles = workspace.Files.ToList();
        var ordered = workspace.SuccessfullyParsed.OrderBy(f => f.File.Path, StringComparer.OrdinalIgnoreCase)
            .Select(f => (File: f.File, Scan: f.Scan!)).ToList();
        var injectedByPath = TextArchitectureScanner.ApplyGlobalUsings(ordered, result.Projects);
        RoslynDuplicateTypeDetector.Report(ordered, result);
        var hierarchy = new TypeHierarchy(ordered.SelectMany(o => o.Scan.Classes), ordered.SelectMany(o => o.Scan.InterfaceDecls));
        var scansByPath = new Dictionary<string, CSharpScanner.FileScan>(PathComparer.Ordinal);
        foreach (var item in ordered) scansByPath.TryAdd(item.File.Path, item.Scan);
        var handlerRoots = TextArchitectureScanner.BuildHandlerRoots(handlerMarkers);
        List<(SourceFile File, SyntaxTree Tree)>? parsed = null;
        Dictionary<string, List<(SourceFile File, SyntaxTree Tree)>>? parsedByProject = null;
        Compilation? compilation = null;
        foreach (var project in allFiles.GroupBy(f => f.ProjectName ?? "", StringComparer.OrdinalIgnoreCase)) {
            var ownFiles = project.ToList();
            var projectLabel = string.IsNullOrEmpty(project.Key) ? "(no project)" : project.Key;
            try {
                if (parsed is null) {
                    parsed = RoslynCompilationBuilder.ParseSourceFiles(allFiles, injectedByPath);
                    parsedByProject = parsed.GroupBy(p => p.File.ProjectName ?? "", StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
                }
                compilation ??= RoslynCompilationBuilder.CreateCompilation(parsed.Select(p => p.Tree));
                var projectParsed = parsedByProject is not null && parsedByProject.TryGetValue(project.Key, out var list) ? list
                    : new List<(SourceFile File, SyntaxTree Tree)>();
                ScanProject(projectParsed, compilation, scansByPath, hierarchy, markers, handlerMarkers, handlerRoots, result, projectLabel);
            } catch (Exception ex) {
                foreach (var file in ownFiles) result.RecordSkippedFile(file.Path);
                result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynScanFailureCode,
                    AnalysisDiagnosticSeverity.Error, $"Roslyn could not scan project `{projectLabel}`: {ex.Message}",
                    ownFiles.Count > 0 ? SourceLocation.FromLine(ownFiles[0].Path, result.RootPath, 1, 1) : null, projectLabel));
            }
        }
        if (compilation is not null) RoslynSemanticContext.Set(result, compilation);
        if (compilation is not null && parsed is not null && result.DbContexts.Count > 0) {
            var masks = new Dictionary<string, SourceMask>(PathComparer.Ordinal);
            foreach (var pf in workspace.SuccessfullyParsed) masks.TryAdd(pf.File.Path, pf.Mask!);
            EfCoreRoslynModelBuilder.Build(compilation, parsed, ordered, hierarchy, result, masks);
        }
    }
    private static void ScanProject(IReadOnlyList<(SourceFile File, SyntaxTree Tree)> projectParsed,
        Compilation compilation, IReadOnlyDictionary<string, CSharpScanner.FileScan> scansByPath, TypeHierarchy hierarchy, IReadOnlySet<string> markers,
        IReadOnlySet<string> handlerMarkers, IReadOnlySet<string> handlerRoots, AnalysisResult result, string projectLabel) {
        SemanticModel? GetModel(ref SemanticModel? slot, SyntaxTree tree) => slot ??= compilation.GetSemanticModel(tree, ignoreAccessibility: true);
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        SourceLocation? firstUnresolvedLoc = null;
        var projectTrees = new (SourceFile File, SyntaxTree Tree, SemanticModel? Model)[projectParsed.Count];
        for (var i = 0; i < projectParsed.Count; i++) {
            var (file, tree) = projectParsed[i];
            SemanticModel? model = null;
            if (MayContainContractIdentifier(file.Code)) {
                foreach (var name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>()) {
                    var text = name.Identifier.ValueText;
                    if (!ContractNames.Contains(text)) continue;
                    var info = GetModel(ref model, tree).GetSymbolInfo(name);
                    if (info.Symbol is not null || info.CandidateSymbols.Length != 0) continue;
                    unresolved.Add(text);
                    firstUnresolvedLoc ??= LocationOf(name.GetLocation(), result.RootPath);
                }
            }
            projectTrees[i] = (file, tree, model);
        }
        // Loose files outside every project (dotnet-new templates, scripts) are never compiled, so a binding failure there is noise.
        var looseFiles = projectLabel == "(no project)" && result.Projects.Count > 0;
        if (unresolved.Count > 0 && !looseFiles) {
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynUnresolvedContractsCode,
                AnalysisDiagnosticSeverity.Warning, $"Roslyn could not bind {string.Join(", ", unresolved)} in project `{projectLabel}`. " +
                "Add the package/using or use text mode for a fallback scan.", firstUnresolvedLoc, projectLabel));
        }
        for (var i = 0; i < projectTrees.Length; i++) {
            var (file, tree, cachedModel) = projectTrees[i];
            try {
                scansByPath.TryGetValue(file.Path, out var fileScan);
                ProcessTree(compilation, cachedModel, tree, file, fileScan, hierarchy, markers, handlerMarkers, handlerRoots, result);
            } catch (Exception ex) {
                result.RecordSkippedFile(file.Path);
                result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynScanFailureCode,
                    AnalysisDiagnosticSeverity.Error, $"Roslyn could not scan `{file.Path}`: {ex.Message}",
                    SourceLocation.FromLine(file.Path, result.RootPath, 1, 1), file.ProjectName));
            }
        }
    }
    private static bool MayContainContractIdentifier(string code) => code.Contains("Request", StringComparison.Ordinal) ||
           code.Contains("Validator", StringComparison.Ordinal) || code.Contains("Db", StringComparison.Ordinal) ||
           code.Contains("Behavior", StringComparison.Ordinal);
    private static void ProcessTree(Compilation compilation, SemanticModel? model, SyntaxTree tree,
        SourceFile file, CSharpScanner.FileScan? fileScan, TypeHierarchy hierarchy, IReadOnlySet<string> markers,
        IReadOnlySet<string> handlerMarkers, IReadOnlySet<string> handlerRoots, AnalysisResult result) {
        var declarations = tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => d is not InterfaceDeclarationSyntax).ToList();
        if (declarations.Count == 0) return;
        model ??= compilation.GetSemanticModel(tree, ignoreAccessibility: true);
        foreach (var declaration in declarations) {
            if (model.GetDeclaredSymbol(declaration) is not INamedTypeSymbol symbol) continue;
            var ns = NamespaceOf(symbol);
            var containingTypes = ContainingTypeNames(symbol);
            var classDecl = fileScan?.Classes.FirstOrDefault(c => c.Name == symbol.Name &&
                c.Namespace == ns && c.TypeParameters.Count == symbol.TypeParameters.Length && c.ContainingTypes.SequenceEqual(containingTypes));
            var usings = classDecl?.Usings ?? fileScan?.Usings;
            var interfaces = ImplementedInterfaces(symbol, declaration, model).ToList();
            if (!symbol.IsAbstract) {
                AddRequest(symbol, declaration, model, classDecl, file.ProjectName, markers, hierarchy, result, interfaces);
                AddHandlers(symbol, declaration, model, usings, file.ProjectName, handlerMarkers, hierarchy, result, interfaces);
                AddNotification(symbol, declaration, model, classDecl, file.ProjectName, hierarchy, result, interfaces);
                AddNotificationHandlers(symbol, declaration, model, usings, file.ProjectName, hierarchy, result, interfaces);
                AddValidators(symbol, declaration, model, usings, file.ProjectName, result, hierarchy, interfaces);
                AddBehavior(symbol, declaration, model, file.ProjectName, result, hierarchy, interfaces);
                AddDbContext(symbol, declaration, file.ProjectName, result);
            }
            if (!symbol.IsAbstract && classDecl is not null &&
                HasErrorBaseType(symbol, declaration, model) && !HasUnresolvedBuiltInContract(declaration, model)) {
                RecordUnboundContractDiagnostics(file, classDecl, hierarchy, markers, handlerRoots, result);
            }
        }
    }
    private static void AddRequest(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        CSharpScanner.ClassDecl? classDecl, string? projectName, IReadOnlySet<string> markers,
        TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyList<INamedTypeSymbol> interfaces) {
        var reqIface = interfaces.FirstOrDefault(i => i.Name is "IRequest" or "IAsyncRequest" && i.TypeArguments.Length > 0)
                       ?? interfaces.FirstOrDefault(i => i.Name is "IRequest" or "IAsyncRequest");
        var markerIface = interfaces.FirstOrDefault(i => markers.Contains(i.Name));
        var externalMarker = (reqIface is null && markerIface is null) ? FindUnboundMarker(declaration, model, classDecl, hierarchy, n => markers.Contains(n))
            : null;
        if (reqIface is null && markerIface is null && externalMarker is null) return;
        if (symbol.TypeParameters.Length > 0) { result.NonConcreteRequestNames.Add(symbol.Name); return; }
        var ns = NamespaceOf(symbol);
        var containing = ContainingTypeNames(symbol);
        if (result.Requests.Any(r => r.Name == symbol.Name && r.ProjectName == projectName && r.Namespace == ns && r.ContainingTypes.SequenceEqual(containing)))
            return;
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
        var request = new CqrsRequest {
            Name = symbol.Name, Namespace = ns, ResponseType = response is null ? null : DisplayType(response), ProjectName = projectName,
            ViaMarker = viaMarker, Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
        };
        request.ContainingTypes.AddRange(containing);
        if (viaMarker is not null && !request.Name.EndsWith("Command", StringComparison.Ordinal) && !request.Name.EndsWith("Query", StringComparison.Ordinal)) {
            request.Kind = MarkerResolver.ClassifyMarkerRequest(request.Name, interfaces.Select(i => i.Name).Concat(BaseTypes(symbol).Select(b => b.Name))
                    .Concat(effectiveMarker is null ? [] : [effectiveMarker.Name]));
        }
        result.Requests.Add(request);
    }
    private static void AddNotification(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        CSharpScanner.ClassDecl? classDecl, string? projectName, TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyList<INamedTypeSymbol> interfaces) {
        var notifIface = interfaces.FirstOrDefault(i => i.Name is "INotification" or "IAsyncNotification" && i.TypeArguments.Length == 0);
        var domIface = interfaces.FirstOrDefault(i => i.Name == "IDomainEvent" && i.TypeArguments.Length == 0);
        var extNotif = (notifIface is null && domIface is null)
            ? FindUnboundMarker(declaration, model, classDecl, hierarchy, n => n is "INotification" or "IAsyncNotification" or "IDomainEvent") : null;
        if (notifIface is null && domIface is null && extNotif is null) return;
        var ns = NamespaceOf(symbol);
        var containing = ContainingTypeNames(symbol);
        if (result.Notifications.Any(n => n.Name == symbol.Name && n.ProjectName == projectName && n.Namespace == ns && n.ContainingTypes.SequenceEqual(containing)))
            return;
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
        var notification = new CqrsNotification {
            Name = symbol.Name, Namespace = ns, ProjectName = projectName, ViaMarker = viaMarker,
            Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
        };
        notification.ContainingTypes.AddRange(containing);
        result.Notifications.Add(notification);
    }
    private static void AddHandlers(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, IReadOnlySet<string> handlerMarkers,
        TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyList<INamedTypeSymbol> interfaces) {
        var targets = new List<ITypeSymbol>();
        targets.AddRange(interfaces.Where(i => (i.Name is "IRequestHandler" or "IAsyncRequestHandler" || handlerMarkers.Contains(i.Name)) && i.TypeArguments.Length >= 1).Select(i => i.TypeArguments[0]));
        targets.AddRange(BaseTypes(symbol).Where(b => (b.Name is "RequestHandler" or "AsyncRequestHandler" || handlerMarkers.Contains(b.Name)) && b.TypeArguments.Length >= 1).Select(b => b.TypeArguments[0]));
        foreach (var err in ErrorBaseTypes(declaration, model))
            if (handlerMarkers.Contains(err.Name) && err.TypeArguments.Length >= 1 && !hierarchy.HasInterface(err.Name)) targets.Add(err.TypeArguments[0]);
        foreach (var target in targets) {
            if (target.TypeKind == TypeKind.TypeParameter) continue;
            var (tName, tNs, hint, fullName) = TargetFacts(symbol, target);
            if (result.Handlers.Any(h => h.FullName == fullName && h.ProjectName == projectName && h.RequestName == tName && h.RequestNamespace == tNs && h.RequestFullNameHint == hint))
                continue;
            var handler = new HandlerInfo {
                Name = symbol.Name, Namespace = NamespaceOf(symbol), RequestName = tName, RequestNamespace = tNs,
                RequestFullNameHint = hint, ProjectName = projectName, Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
            };
            handler.ContainingTypes.AddRange(ContainingTypeNames(symbol));
            if (usings is not null) CSharpScanner.AddImportedNamespaces(usings, handler.ImportedNamespaces);
            result.Handlers.Add(handler);
        }
    }
    private static void AddNotificationHandlers(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyList<INamedTypeSymbol> interfaces)
    {
        var targets = new List<ITypeSymbol>();
        targets.AddRange(interfaces.Where(i => i.Name is "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" && i.TypeArguments.Length >= 1).Select(i => i.TypeArguments[0]));
        foreach (var err in ErrorBaseTypes(declaration, model))
            if (err.Name is "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" && err.TypeArguments.Length >= 1 && !hierarchy.HasInterface(err.Name))
                targets.Add(err.TypeArguments[0]);
        foreach (var target in targets) {
            if (target.TypeKind == TypeKind.TypeParameter) continue;
            var (tName, tNs, hint, fullName) = TargetFacts(symbol, target);
            if (result.NotificationHandlers.Any(h => h.FullName == fullName && h.ProjectName == projectName && h.NotificationName == tName && h.NotificationNamespace == tNs && h.NotificationFullNameHint == hint))
                continue;
            var handler = new NotificationHandlerInfo {
                Name = symbol.Name, Namespace = NamespaceOf(symbol), NotificationName = tName, NotificationNamespace = tNs,
                NotificationFullNameHint = hint, ProjectName = projectName, Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
            };
            handler.ContainingTypes.AddRange(ContainingTypeNames(symbol));
            if (usings is not null) CSharpScanner.AddImportedNamespaces(usings, handler.ImportedNamespaces);
            result.NotificationHandlers.Add(handler);
        }
    }
    private static void AddValidators(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        IReadOnlyList<UsingDirective>? usings, string? projectName, AnalysisResult result, TypeHierarchy hierarchy, IReadOnlyList<INamedTypeSymbol> interfaces)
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
            if (result.Validators.Any(v => v.FullName == fullName && v.ProjectName == projectName && v.TargetType == tName && v.TargetNamespace == tNs && v.TargetFullNameHint == hint))
                continue;
            var validator = new ValidatorInfo {
                Name = symbol.Name, Namespace = NamespaceOf(symbol), TargetType = tName, TargetNamespace = tNs,
                TargetFullNameHint = hint, ProjectName = projectName, Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
            };
            validator.ContainingTypes.AddRange(ContainingTypeNames(symbol));
            if (usings is not null) CSharpScanner.AddImportedNamespaces(usings, validator.ImportedNamespaces);
            result.Validators.Add(validator);
        }
    }
    private static void AddBehavior(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, SemanticModel model,
        string? projectName, AnalysisResult result, TypeHierarchy hierarchy, IReadOnlyList<INamedTypeSymbol> interfaces) {
        var match = interfaces.Any(i => i.Name == "IPipelineBehavior" && i.TypeArguments.Length == 2) ||
                    ErrorBaseTypes(declaration, model).Any(err => err.Name == "IPipelineBehavior" && err.TypeArguments.Length == 2 && !hierarchy.HasInterface(err.Name));
        if (!match) return;
        var seen = SeenBehaviors.GetOrCreateValue(result);
        if (!seen.Add($"{projectName ?? ""}\u001f{FullName(symbol)}")) return;
        var location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath);
        if (result.Behaviors.Any(b => b.Name == symbol.Name && b.ProjectName == projectName && b.Location?.File == location?.File)) return;
        result.Behaviors.Add(new BehaviorInfo { Name = symbol.Name, ProjectName = projectName, Location = location });
    }
    private static void AddDbContext(INamedTypeSymbol symbol, TypeDeclarationSyntax declaration, string? projectName, AnalysisResult result) {
        var isDbContext = false;
        for (var cur = symbol.BaseType; cur is not null; cur = cur.BaseType) {
            if (cur.Name == "DbContext" || (cur.Name.EndsWith("DbContext", StringComparison.Ordinal) && !(cur.Name.Length > 1 && cur.Name[0] == 'I' && char.IsUpper(cur.Name[1]))))
            {
                isDbContext = true;
                break;
            }
        }
        if (!isDbContext) return;
        var ns = NamespaceOf(symbol);
        var containing = ContainingTypeNames(symbol);
        if (result.DbContexts.Any(c => c.Name == symbol.Name && c.ProjectName == projectName && c.Namespace == ns && c.ContainingTypes.SequenceEqual(containing)))
            return;
        var context = new DbContextInfo {
            Name = symbol.Name, Namespace = ns, ProjectName = projectName, Location = LocationOf(declaration.Identifier.GetLocation(), result.RootPath),
        };
        context.ContainingTypes.AddRange(containing);
        foreach (var prop in symbol.GetMembers().OfType<IPropertySymbol>()) {
            if (prop.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 } pt)
                context.DbSets.Add(new DbSetInfo(DisplayType(pt.TypeArguments[0]), prop.Name));
        }
        result.DbContexts.Add(context);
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
