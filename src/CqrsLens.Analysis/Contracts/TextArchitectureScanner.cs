namespace CqrsLens;

/// <summary>Text-mode scanner orchestrating global usings, hierarchy, interface map, direct shapes, transitive DbContexts, indirect contracts and the EF text model.</summary>
internal sealed class TextArchitectureScanner : IArchitectureScanner {
    public static readonly HashSet<string> NotificationMarkerRoots = new(StringComparer.Ordinal)
        { "INotification", "IAsyncNotification", "IDomainEvent" };
    public static readonly HashSet<string> NotificationHandlerRoots = new(StringComparer.Ordinal)
        { "INotificationHandler", "IAsyncNotificationHandler", "IDomainEventHandler" };
    public static readonly HashSet<string> ValidatorRoots = new(StringComparer.Ordinal)
        { "AbstractValidator", "IValidator", "Validator" };
    private static readonly string[] HandlerRootNames = ["IRequestHandler", "IAsyncRequestHandler", "RequestHandler", "AsyncRequestHandler"];
    public void Scan(SourceWorkspace workspace, IReadOnlySet<string> markers, IReadOnlySet<string> handlerMarkers, AnalysisResult result) {
        var ordered = workspace.SuccessfullyParsed.OrderBy(f => f.File.Path, PathComparer.Ordinal).Select(f => (File: f.File, Scan: f.Scan!)).ToList();
        var phases = new Analyzer.PhaseRecorder(result);
        ApplyGlobalUsings(ordered, result.Projects);
        phases.Record("Scan: global usings");
        var hierarchy = new TypeHierarchy(ordered.SelectMany(o => o.Scan.Classes), ordered.SelectMany(o => o.Scan.InterfaceDecls));
        phases.Record("Scan: hierarchy");
        var interfaceMap = BuildInterfaceMap(ordered, hierarchy, result);
        phases.Record("Scan: interface map");
        var handlerRoots = BuildHandlerRoots(handlerMarkers);
        var identities = new SourceFileScanner.ScanIdentityIndex(result);
        var masks = new Dictionary<string, SourceMask>(PathComparer.Ordinal);
        foreach (var parsedFile in workspace.SuccessfullyParsed) masks.TryAdd(parsedFile.File.Path, parsedFile.Mask!);
        phases.Record("Scan: indexes");
        foreach (var (file, scan) in ordered) CSharpScanner.ApplyScan(scan, file.Code, file.ProjectName, result, file.Path, masks[file.Path], identities);
        phases.Record("Scan: ApplyScan");
        DiscoverTransitiveDbContexts(ordered, hierarchy, result, masks, identities);
        phases.Record("Scan: transitive DbContexts");
        DiscoverTransitiveBehaviors(ordered, hierarchy, result, identities);
        phases.Record("Scan: transitive behaviors");
        foreach (var (file, scan) in ordered) DiscoverMarkerRequests(scan, file, hierarchy, interfaceMap, markers, result, identities);
        phases.Record("Scan: marker requests");
        foreach (var (file, scan) in ordered) DiscoverMarkerNotifications(scan, file, hierarchy, interfaceMap, result, identities);
        phases.Record("Scan: marker notifications");
        foreach (var (file, scan) in ordered) DiscoverIndirectShapes(scan, file, hierarchy, handlerRoots, result, identities);
        phases.Record("Scan: indirect shapes");
        ResolveNotificationTargetNamespaces(ordered, hierarchy, result);
        EfCoreTextModelBuilder.Build(ordered, hierarchy, result, masks);
        phases.Record("Scan: EF model");
    }
    /// <summary>
    /// <c>INotificationHandler&lt;ContributorDeletedEvent&gt;</c> names the notification as written; when it is a source class the handler's
    /// usings reach unambiguously, its namespace is the class's, as Roslyn binds it (P7.5: ardalis events deriving from a package base
    /// class were materialised in the handlers' namespace).
    /// </summary>
    private static void ResolveNotificationTargetNamespaces(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered, TypeHierarchy hierarchy,
        AnalysisResult result) {
        if (!result.NotificationHandlers.Any(h => h.NotificationNamespace is null)) return;
        var decls = new Dictionary<string, CSharpScanner.ClassDecl?>(StringComparer.Ordinal);
        foreach (var (_, scan) in ordered)
            foreach (var decl in scan.Classes) decls[decl.FullName] = decls.ContainsKey(decl.FullName) ? null : decl;
        foreach (var h in result.NotificationHandlers) {
            if (h.NotificationNamespace is not null || string.IsNullOrEmpty(h.NotificationName) || !decls.TryGetValue(h.FullName, out var decl) || decl is null) continue;
            var (name, args) = CSharpScanner.ParseTypeReference(h.NotificationName);
            var target = hierarchy.TryResolveClass(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out var ambiguous);
            if (target is not null && ambiguous.Count < 2 && target.ContainingTypes.Count == 0 && !string.IsNullOrEmpty(target.Namespace))
                h.NotificationNamespace = target.Namespace;
        }
    }

    internal static Dictionary<string, List<UsingDirective>> ApplyGlobalUsings(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered,
        IReadOnlyList<ProjectInfo> projects) {
        var globalsByProject = new Dictionary<string, List<UsingDirective>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
            if (p.ProjectUsings.Count > 0) globalsByProject[p.Name] = p.ProjectUsings.Distinct().ToList();
        foreach (var (file, scan) in ordered) {
            var key = file.ProjectName ?? "";
            foreach (var d in scan.Usings.Where(u => u.IsGlobal)) {
                if (!globalsByProject.TryGetValue(key, out var list)) globalsByProject[key] = list = [];
                if (!list.Contains(d)) list.Add(d);
            }
        }
        var injectedByPath = new Dictionary<string, List<UsingDirective>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, scan) in ordered) {
            if (!globalsByProject.TryGetValue(file.ProjectName ?? "", out var globals)) continue;
            List<UsingDirective>? injected = null;
            foreach (var g in globals) {
                if (scan.Usings.Contains(g)) continue;
                scan.Usings.Add(g);
                (injected ??= []).Add(g);
            }
            if (injected is { Count: > 0 }) injectedByPath[file.Path] = injected;
        }
        return injectedByPath;
    }
    internal static HashSet<string> BuildHandlerRoots(IReadOnlySet<string> handlerMarkers) {
        var roots = new HashSet<string>(HandlerRootNames, StringComparer.Ordinal);
        foreach (var m in handlerMarkers) roots.Add(CSharpScanner.SimpleName(m));
        return roots;
    }
    internal static bool IsDirectShapeRoot(string simple)
        => simple is "IRequest" or "IAsyncRequest" or "INotification" or "IAsyncNotification" or "IDomainEvent" or
            "IRequestHandler" or "IAsyncRequestHandler" or "RequestHandler" or "AsyncRequestHandler" or
            "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" or
            "AbstractValidator" or "IValidator" or "IPipelineBehavior" or "DbContext" or "IdentityDbContext";
    internal static bool LooksLikeHandlerContract(string simple) => simple.Contains("CommandHandler", StringComparison.Ordinal) ||
           simple.Contains("QueryHandler", StringComparison.Ordinal) || simple.Contains("RequestHandler", StringComparison.Ordinal);
    internal static bool LooksLikeValidatorContract(string simple) => simple is "Validator" or "AbstractValidator" or "IValidator" ||
           simple.EndsWith("CommandValidator", StringComparison.Ordinal) || simple.EndsWith("QueryValidator", StringComparison.Ordinal);
    internal static void DiscoverTransitiveDbContexts(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered,
        TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyDictionary<string, SourceMask>? masks = null,
        SourceFileScanner.ScanIdentityIndex? identities = null) {
        identities ??= new SourceFileScanner.ScanIdentityIndex(result);
        foreach (var (file, scan) in ordered) {
            var addedInFile = new List<(CSharpScanner.ClassDecl Decl, DbContextInfo Info)>();
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BaseRawNames.Count == 0 || identities.ContainsDbContext(decl, file.ProjectName) ||
                    !DerivesFromDbContext(decl, hierarchy) || !identities.TryAddDbContext(decl, file.ProjectName))
                    continue;
                var ctx = new DbContextInfo {
                    Name = decl.Name, Namespace = decl.Namespace,
                    ProjectName = file.ProjectName, Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex),
                };
                ctx.ContainingTypes.AddRange(decl.ContainingTypes);
                result.DbContexts.Add(ctx);
                addedInFile.Add((decl, ctx));
            }
            if (addedInFile.Count > 0) {
                var mask = masks is not null && masks.TryGetValue(file.Path, out var cached) ? cached : null;
                SourceFileScanner.PopulateDbSets(file.Code, mask, addedInFile);
            }
        }
    }
    /// <summary>
    /// Pipeline behaviors that reach <c>IPipelineBehavior&lt;,&gt;</c> through a base class or interface declared in source
    /// (martinothamar/Mediator's <c>MessagePreProcessor</c>, <c>MessageExceptionHandler</c>), matching Roslyn's AllInterfaces.
    /// </summary>
    internal static void DiscoverTransitiveBehaviors(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered,
        TypeHierarchy hierarchy, AnalysisResult result, SourceFileScanner.ScanIdentityIndex? identities = null) {
        identities ??= new SourceFileScanner.ScanIdentityIndex(result);
        var interfacesByIdentity = new Dictionary<string, CSharpScanner.InterfaceDecl>(StringComparer.Ordinal);
        foreach (var (_, scan) in ordered)
            foreach (var iface in scan.InterfaceDecls) interfacesByIdentity.TryAdd(CSharpScanner.TypeIdentity(iface.FullName, iface.TypeParameters.Count), iface);
        var implemented = new List<TypeHierarchy.ImplementedInterface>();
        foreach (var (file, scan) in ordered) {
            foreach (var decl in scan.Classes) {
                if (decl.IsAbstract || decl.BaseRawNames.Count == 0 || decl.BaseRawNames.Contains("IPipelineBehavior") ||
                    !DerivesFromPipelineBehavior(decl) || !identities.TryAddBehavior(decl, file.ProjectName))
                    continue;
                result.Behaviors.Add(new BehaviorInfo {
                    Name = decl.Name, ProjectName = file.ProjectName, Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex),
                });
            }
        }
        bool DerivesFromPipelineBehavior(CSharpScanner.ClassDecl start) {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            return Visit(start, 0);
            bool Visit(CSharpScanner.ClassDecl current, int depth) {
                if (depth > 32 || !visited.Add(CSharpScanner.TypeIdentity(current.FullName, current.TypeParameters.Count))) return false;
                if (IsPipelineBehaviorBase(current.BaseList)) return true;
                implemented.Clear();
                hierarchy.CollectImplementedInterfaces(current, implemented);
                if (implemented.Any(i => (CSharpScanner.SimpleNameFromIdentity(i.Identity) == "IPipelineBehavior" && i.Arity == 2) ||
                                         (interfacesByIdentity.TryGetValue(i.Identity, out var decl) && IsPipelineBehaviorBase(decl.BaseList))))
                    return true;
                foreach (var part in CSharpScanner.SplitTopLevel(current.BaseList)) {
                    var (name, args) = CSharpScanner.ParseTypeReference(part);
                    var resolved = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
                    if (resolved is not null && Visit(resolved, depth + 1)) return true;
                }
                return false;
            }
        }
        static bool IsPipelineBehaviorBase(string baseList) => CSharpScanner.SplitTopLevel(baseList).Any(part => {
            var (name, args) = CSharpScanner.ParseTypeReference(part);
            return CSharpScanner.SimpleName(name) == "IPipelineBehavior" && args.Count == 2;
        });
    }
    private static bool DerivesFromDbContext(CSharpScanner.ClassDecl start, TypeHierarchy hierarchy) {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        return Visit(start, 0);
        bool Visit(CSharpScanner.ClassDecl current, int depth) {
            if (depth > 32 || !visited.Add(CSharpScanner.TypeIdentity(current.FullName, current.TypeParameters.Count))) return false;
            if (CSharpSyntax.IsDbContextBase(current.BaseList)) return true;
            foreach (var part in CSharpScanner.SplitTopLevel(current.BaseList)) {
                var (name, args) = CSharpScanner.ParseTypeReference(part);
                var resolved = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
                if (resolved is not null && Visit(resolved, depth + 1)) return true;
            }
            return false;
        }
    }
    private static Dictionary<string, List<string>> BuildInterfaceMap(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered,
        TypeHierarchy hierarchy, AnalysisResult result) {
        var interfaceMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (file, scan) in ordered) {
            foreach (var decl in scan.InterfaceDecls) {
                var fullName = CSharpScanner.TypeIdentity(decl.FullName, decl.TypeParameters.Count);
                if (!interfaceMap.TryGetValue(fullName, out var list)) interfaceMap[fullName] = list = [];
                foreach (var part in CSharpScanner.SplitTopLevel(decl.BaseList)) {
                    var (baseName, baseArgs) = CSharpScanner.ParseTypeReference(part);
                    var resolved = hierarchy.ResolveInterfaceReference(
                        baseName, decl.Namespace, decl.Usings, decl.ContainingTypes, baseArgs.Count, out var ambiguous);
                    if (resolved is null) RecordAmbiguous(result, file, decl.BodySpan.Start, decl.Name, baseName, ambiguous, "interface");
                    else if (!list.Contains(resolved)) list.Add(resolved);
                }
            }
        }
        return interfaceMap;
    }
    private static void DiscoverMarkerRequests(CSharpScanner.FileScan scan, SourceFile file, TypeHierarchy hierarchy,
        IReadOnlyDictionary<string, List<string>> interfaceMap, IReadOnlySet<string> markers,
        AnalysisResult result, SourceFileScanner.ScanIdentityIndex identities) {
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BaseRawNames.Count == 0 ||
                decl.BaseRawNames.Any(b => b is "IRequest" or "IAsyncRequest" or "IRequestHandler" or "IAsyncRequestHandler" or
                    "RequestHandler" or "AsyncRequestHandler" or "DbContext" or "IdentityDbContext" or
                    "AbstractValidator" or "IValidator" or "Validator" or "IPipelineBehavior" or
                    "INotification" or "IAsyncNotification" or "IDomainEvent" or
                    "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler"))
                continue;
            var directInterfaces = new List<string>();
            var directAmbiguity = false;
            foreach (var part in CSharpScanner.SplitTopLevel(decl.BaseList)) {
                var (name, args) = CSharpScanner.ParseTypeReference(part);
                var resolved = hierarchy.ResolveInterfaceReference(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out var ambiguous);
                if (resolved is not null) { directInterfaces.Add(resolved); continue; }
                var simple = CSharpScanner.SimpleName(name);
                if (markers.Contains(simple) || simple is "IRequest" or "IAsyncRequest") {
                    directAmbiguity = true;
                    RecordAmbiguous(result, file, decl.NameIndex, decl.Name, name, ambiguous, "request marker");
                }
            }
            var reached = MarkerResolver.ReachableMarkers(directInterfaces, interfaceMap, markers);
            var shape = hierarchy.ResolveRequestShape(decl, markers);
            if (reached.Count == 0) {
                if (shape.Roots.Count == 0) {
                    if (!directAmbiguity) RecordRequestResolutionGap(result, file, decl.NameIndex, decl.Name, shape);
                    continue;
                }
                reached = shape.Roots;
            }
            if (!reached.Contains("IRequest") && !reached.Contains("IAsyncRequest") && !reached.Any(markers.Contains)) continue;
            if (decl.TypeParameters.Count > 0) { result.NonConcreteRequestNames.Add(decl.Name); continue; }
            if (!identities.TryAddRequest(decl, file.ProjectName)) continue;
            var via = reached.FirstOrDefault(m => m is not ("IRequest" or "IAsyncRequest"))
                      ?? shape.ReachableDirectBases.Select(b => b.Name).FirstOrDefault(b => b is not ("IRequest" or "IAsyncRequest"));
            var request = new CqrsRequest {
                Name = decl.Name, Namespace = decl.Namespace, ProjectName = file.ProjectName, ViaMarker = via,
                Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex), ResponseType = shape.ResponseType
                               ?? MarkerResolver.TryExtractMarkerResponse(decl, reached)
                               ?? shape.ReachableDirectBases.Select(b => b.FirstTypeArg).FirstOrDefault(a => a is not null),
            };
            request.ContainingTypes.AddRange(decl.ContainingTypes);
            if (!request.Name.EndsWith("Command", StringComparison.Ordinal) && !request.Name.EndsWith("Query", StringComparison.Ordinal)) {
                var kindCands = shape.ReachableDirectBases.Count > 0 ? shape.ReachableDirectBases.Select(b => b.Name).Concat(reached)
                    : decl.BaseRawNames.Concat(reached);
                request.Kind = MarkerResolver.ClassifyMarkerRequest(request.Name, kindCands);
            }
            result.Requests.Add(request);
        }
    }
    private static void DiscoverMarkerNotifications(CSharpScanner.FileScan scan, SourceFile file, TypeHierarchy hierarchy,
        IReadOnlyDictionary<string, List<string>> interfaceMap, AnalysisResult result, SourceFileScanner.ScanIdentityIndex identities) {
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract || decl.BaseRawNames.Count == 0 || decl.BaseRawNames.Any(b => b is "INotification" or "IAsyncNotification" or "IDomainEvent" or
                    "INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler" or
                    "DbContext" or "IdentityDbContext" or "AbstractValidator" or "IValidator" or
                    "Validator" or "IPipelineBehavior" or "IRequest" or "IAsyncRequest" or
                    "IRequestHandler" or "IAsyncRequestHandler" or "RequestHandler" or "AsyncRequestHandler"))
                continue;
            var directInterfaces = new List<string>();
            foreach (var part in CSharpScanner.SplitTopLevel(decl.BaseList)) {
                var (name, args) = CSharpScanner.ParseTypeReference(part);
                if (hierarchy.ResolveInterfaceReference(name, decl.Namespace, decl.Usings, decl.ContainingTypes, args.Count, out _) is { } resolved)
                    directInterfaces.Add(resolved);
            }
            var reached = MarkerResolver.ReachableMarkers(directInterfaces, interfaceMap, NotificationMarkerRoots)
                .Where(NotificationMarkerRoots.Contains).ToList();
            if (reached.Count == 0)
                reached = hierarchy.ResolveRequestShape(decl, NotificationMarkerRoots).Roots.Where(NotificationMarkerRoots.Contains).ToList();
            if (reached.Count == 0 || !identities.TryAddNotification(decl, file.ProjectName)) continue;
            var via = decl.BaseRawNames.FirstOrDefault(b => b is not ("INotification" or "IAsyncNotification"))
                      ?? reached.FirstOrDefault(m => m is not ("INotification" or "IAsyncNotification"));
            var notification = new CqrsNotification {
                Name = decl.Name, Namespace = decl.Namespace, ProjectName = file.ProjectName, ViaMarker = via,
                Location = SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex),
            };
            notification.ContainingTypes.AddRange(decl.ContainingTypes);
            result.Notifications.Add(notification);
        }
    }
    private static void DiscoverIndirectShapes(CSharpScanner.FileScan scan, SourceFile file, TypeHierarchy hierarchy,
        IReadOnlySet<string> handlerRoots, AnalysisResult result, SourceFileScanner.ScanIdentityIndex identities) {
        foreach (var decl in scan.Classes) {
            if (decl.IsAbstract) continue;
            var baseParts = CSharpScanner.SplitTopLevel(decl.BaseList);
            if (baseParts.Count == 0) continue;
            var hasIndirect = false;
            foreach (var part in baseParts) {
                if (!IsDirectShapeRoot(CSharpScanner.SimpleName(CSharpScanner.ParseTypeReference(part).Name))) { hasIndirect = true; break; }
            }
            if (!hasIndirect) continue;
            var typeParameters = decl.TypeParameters.ToHashSet(StringComparer.Ordinal);
            SourceLocation? cachedLocation = null;
            SourceLocation? Loc() => cachedLocation ??= SourceLocation.Create(file.Path, result.RootPath, file.Code, decl.NameIndex);
            foreach (var part in baseParts) {
                var simple = CSharpScanner.SimpleName(CSharpScanner.ParseTypeReference(part).Name);
                if (simple is "DbContext" or "IdentityDbContext") continue;
                if (simple is not ("IRequestHandler" or "IAsyncRequestHandler" or "RequestHandler" or "AsyncRequestHandler")) {
                    if (hierarchy.TryResolveShapeTargets(decl.Namespace, part, handlerRoots, decl.Usings, decl.ContainingTypes, out var reqTypes, out var amb))
                    {
                        foreach (var rt in reqTypes) {
                            var rn = CSharpScanner.UnqualifiedTypeName(rt);
                            if (rn.Length == 0 || typeParameters.Contains(rn) || !identities.TryAddHandler(decl, file.ProjectName, rn)) continue;
                            var h = new HandlerInfo {
                                Name = decl.Name, Namespace = decl.Namespace, RequestName = rn,
                                RequestNamespace = CSharpScanner.NamespaceOfType(rt) is { Length: > 0 } ns ? ns : null,
                                ProjectName = file.ProjectName, Location = Loc(),
                            };
                            h.ContainingTypes.AddRange(decl.ContainingTypes);
                            CSharpScanner.AddImportedNamespaces(decl.Usings, h.ImportedNamespaces);
                            result.Handlers.Add(h);
                        }
                    } else if (handlerRoots.Contains(simple) || LooksLikeHandlerContract(simple)) {
                        RecordShapeResolutionGap(result, file, decl.NameIndex, decl.Name, simple, hierarchy, amb, "handler");
                    }
                }
                if (simple is not ("AbstractValidator" or "IValidator")) {
                    if (hierarchy.TryResolveShapeTargets(decl.Namespace, part, ValidatorRoots, decl.Usings, decl.ContainingTypes, out var valTargets, out var amb))
                    {
                        foreach (var vt in valTargets) {
                            var vn = CSharpScanner.UnqualifiedTypeName(vt);
                            if (vn.Length == 0 || typeParameters.Contains(vn) || !identities.TryAddValidator(decl, file.ProjectName, vn)) continue;
                            var v = new ValidatorInfo {
                                Name = decl.Name, Namespace = decl.Namespace, TargetType = vn,
                                TargetNamespace = CSharpScanner.NamespaceOfType(vt) is { Length: > 0 } ns ? ns : null,
                                ProjectName = file.ProjectName, Location = Loc(),
                            };
                            v.ContainingTypes.AddRange(decl.ContainingTypes);
                            CSharpScanner.AddImportedNamespaces(decl.Usings, v.ImportedNamespaces);
                            result.Validators.Add(v);
                        }
                    } else if (LooksLikeValidatorContract(simple)) {
                        RecordShapeResolutionGap(result, file, decl.NameIndex, decl.Name, simple, hierarchy, amb, "validator");
                    }
                }
                if (simple is not ("INotificationHandler" or "IAsyncNotificationHandler" or "IDomainEventHandler") &&
                    hierarchy.TryResolveShapeTargets(decl.Namespace, part, NotificationHandlerRoots, decl.Usings, decl.ContainingTypes, out var nhTargets, out _))
                {
                    foreach (var nt in nhTargets) {
                        var nn = CSharpScanner.UnqualifiedTypeName(nt);
                        if (nn.Length == 0 || typeParameters.Contains(nn) || !identities.TryAddNotificationHandler(decl, file.ProjectName, nn)) continue;
                        var nh = new NotificationHandlerInfo {
                            Name = decl.Name, Namespace = decl.Namespace, NotificationName = nn,
                            NotificationNamespace = CSharpScanner.NamespaceOfType(nt) is { Length: > 0 } ns ? ns : null,
                            ProjectName = file.ProjectName, Location = Loc(),
                        };
                        nh.ContainingTypes.AddRange(decl.ContainingTypes);
                        CSharpScanner.AddImportedNamespaces(decl.Usings, nh.ImportedNamespaces);
                        result.NotificationHandlers.Add(nh);
                    }
                }
            }
        }
    }
    internal static void RecordRequestResolutionGap(
        AnalysisResult result, SourceFile file, int sourceIndex, string owner, TypeHierarchy.RequestShapeResolution shape) {
        // Only request-shaped names are worth a diagnostic: every class with an ambiguous base would
        // otherwise be reported (e.g. `App`, `FakeBusinessRule`, DbContexts on abp and evolutionary-architecture).
        if (!LooksLikeRequestName(owner)) return;
        if (shape.AmbiguousCandidates.Count > 0) {
            RecordAmbiguous(result, file, sourceIndex, owner, shape.AmbiguousCandidates[0], shape.AmbiguousCandidates, "request base");
            return;
        }
        var unresolved = shape.UnresolvedBases.Where(n => n.EndsWith("Base", StringComparison.Ordinal) || n.Contains("Command", StringComparison.Ordinal) ||
                        n.Contains("Query", StringComparison.Ordinal) || n.Contains("Request", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (unresolved.Count == 0) return;
        result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.UnresolvedContractCode, AnalysisDiagnosticSeverity.Info,
            $"`{owner}` looks like a request, but its base chain references {string.Join(", ", unresolved.Select(n => $"`{n}`"))}, " +
            "which has no source declaration. Request discovery stopped at that base type.",
            SourceLocation.Create(file.Path, result.RootPath, file.Code, sourceIndex), file.ProjectName));
    }
    private static bool LooksLikeRequestName(string owner) =>
        owner.EndsWith("Command", StringComparison.Ordinal) || owner.EndsWith("Query", StringComparison.Ordinal);
    internal static void RecordShapeResolutionGap(AnalysisResult result, SourceFile file, int sourceIndex, string owner, string reference,
        TypeHierarchy hierarchy, IReadOnlyList<string> ambiguousCandidates, string role) {
        if (ambiguousCandidates.Count > 0) { RecordAmbiguous(result, file, sourceIndex, owner, reference, ambiguousCandidates, role); return; }
        // A source-declared base (interface or class) was resolved and simply does not reach a shape root: not a gap.
        if (hierarchy.HasInterface(reference) || hierarchy.HasClass(reference)) return;
        var hint = role == "handler" ? "Name an external handler wrapper with --handler-markers / handlerMarkers to link it."
            : "FastEndpoints `Validator<T>` is recognized; other external validator wrappers are not linked yet.";
        result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.UnresolvedContractCode, AnalysisDiagnosticSeverity.Info,
            $"`{owner}` looks like a {role} through `{reference}`, but that contract has no source declaration. " + hint,
            SourceLocation.Create(file.Path, result.RootPath, file.Code, sourceIndex), file.ProjectName));
    }
    internal static void RecordAmbiguous(AnalysisResult result, SourceFile file, int sourceIndex, string owner, string reference,
        IReadOnlyList<string> candidates, string role) {
        if (candidates.Count < 2) return;
        result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.AmbiguousContractCode, AnalysisDiagnosticSeverity.Info,
            $"`{owner}` references `{CSharpScanner.SimpleName(reference)}` as a {role}, " +
            $"but it matches {candidates.Count} source types ({string.Join(", ", candidates)}); the reference was not resolved.",
            SourceLocation.Create(file.Path, result.RootPath, file.Code, sourceIndex), file.ProjectName));
    }
}
