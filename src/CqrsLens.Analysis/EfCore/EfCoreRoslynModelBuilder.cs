using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CqrsLens;

/// <summary>Builds the EF Core entity model in Roslyn mode using declared symbols and semantic type resolution, sharing key/annotation/relationship rules with <see cref="EfCoreTextModelBuilder"/>.</summary>
internal sealed class EfCoreRoslynModelBuilder {
    private readonly EntityIndex _index; private readonly TypeHierarchy _hierarchy;
    private readonly AnalysisResult _result; private readonly EfCoreTextModelBuilder.KeyIndex _keys;
    private readonly IReadOnlyList<EfCoreTextModelBuilder.RelationshipConfig> _configuredRelationships; private readonly EfCoreTextModelBuilder.FluentConfig _fluent;
    private EfCoreRoslynModelBuilder(Compilation compilation, IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, TypeHierarchy hierarchy,
        IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> textScans, AnalysisResult result, EfCoreTextModelBuilder.FluentConfig fluent) {
        _hierarchy = hierarchy;
        _result = result;
        _index = new EntityIndex(compilation, parsed, textScans, result.RootPath);
        _keys = new EfCoreTextModelBuilder.KeyIndex(fluent);
        _configuredRelationships = fluent.Relationships;
        _fluent = fluent;
    }
    public static void Build(Compilation compilation,
        IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered,
        TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyDictionary<string, SourceMask>? masks = null) {
        if (parsed.Count == 0 || result.DbContexts.Count == 0) return;
        var fluent = EfCoreTextModelBuilder.ParseFluentText(ordered, hierarchy, result, masks);
        var builder = new EfCoreRoslynModelBuilder(compilation, parsed, hierarchy, ordered, result, fluent);
        foreach (var context in result.DbContexts) builder.BuildContext(context);
    }
    private void BuildContext(DbContextInfo context) {
        var contextFullName = TypeFullName.Compose(context.Namespace, context.ContainingTypes, context.Name);
        if (!_index.TryGetClass(contextFullName, out var contextDecl)) return;
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var orderedRoots = new List<EntityDecl>();
        var dbSetProperties = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
        foreach (var prop in contextDecl.Symbol.GetMembers().OfType<IPropertySymbol>()) {
            if (prop.Type is INamedTypeSymbol { Name: "DbSet", TypeArguments.Length: 1 }) dbSetProperties.TryAdd(prop.Name, prop);
        }
        foreach (var dbSet in context.DbSets) {
            ITypeSymbol? dbSetTargetSymbol = null;
            TypeSyntax? dbSetTargetSyntax = null;
            if (dbSetProperties.TryGetValue(dbSet.Property, out var propSymbol) && propSymbol.Type is INamedTypeSymbol { TypeArguments.Length: 1 } namedDbSet) {
                dbSetTargetSymbol = namedDbSet.TypeArguments[0];
                if (propSymbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax propSyntax &&
                    propSyntax.Type is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } genericSyntax) {
                    dbSetTargetSyntax = genericSyntax.TypeArgumentList.Arguments[0];
                }
            }
            if (!TryResolveEntityDecl(dbSet.Entity, dbSetTargetSymbol, dbSetTargetSyntax, contextDecl, recordAmbiguity: true, out var entityDecl)) {
                var stub = EfCoreTextModelBuilder.CreateStubEntity(dbSet.Entity, context);
                if (stub is not null) { context.Entities.Add(stub); context.Entities.Sort(EfCoreTextModelBuilder.CompareEntityByFullName); }
                continue;
            }
            dbSet.EntityFullName = entityDecl.FullName;
            if (roots.Add(entityDecl.FullName)) orderedRoots.Add(entityDecl);
        }
        if (_fluent.ContextEntities.TryGetValue(contextFullName, out var registered)) {
            foreach (var fullName in registered)
                if (!_fluent.IgnoresType(fullName) && _index.TryGetClass(fullName, out var entry) && roots.Add(fullName)) orderedRoots.Add(entry);
        }
        var entityDecls = new Dictionary<string, EntityDecl>(StringComparer.Ordinal);
        var queue = new Queue<EntityDecl>();
        foreach (var root in orderedRoots)
            if (entityDecls.TryAdd(root.FullName, root)) queue.Enqueue(root);
        var owned = new Dictionary<(string Owner, string Navigation), (bool IsMany, bool IsComplex)>();
        while (queue.Count > 0) {
            var declaration = queue.Dequeue();
            foreach (var (property, declaring) in MappedProperties(declaration)) {
                if (!property.IsPublic || property.IsStatic || EfCoreTextModelBuilder.IsIgnoredProperty(property.Attributes)) continue;
                var target = ResolveNavigationTarget(declaring, property);
                if (target is null) continue;
                var isCollection = TryGetCollectionElement(property, out _, out _);
                var ownership = EfOwnership.Classify(declaration.FullName, declaring.FullName, property.Name, target.FullName, isCollection, target.Attributes, _fluent);
                if (ownership is { } ownedKind) owned[(declaration.FullName, property.Name)] = ownedKind;
                else if (!roots.Contains(target.FullName) && GetKeyNames(target, _fluent.Stores.Find(contextFullName, target.FullName)).Count == 0) continue;
                if (entityDecls.TryAdd(target.FullName, target)) queue.Enqueue(target);
            }
        }
        var contextEntityNames = entityDecls.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var declaration in entityDecls.Values.OrderBy(e => e.FullName, StringComparer.Ordinal))
            context.Entities.Add(CreateEntity(declaration, contextEntityNames, _fluent.Stores.Find(contextFullName, declaration.FullName)));
        context.Entities.Sort(EfCoreTextModelBuilder.CompareEntityByFullName);
        var relationshipConfigs = _configuredRelationships
            .Where(r => contextEntityNames.Contains(r.PrincipalEntity) && contextEntityNames.Contains(r.DependentEntity)).ToList();
        relationshipConfigs.InsertRange(0, EfOwnership.Relationships(context, owned));
        EfCoreTextModelBuilder.BuildRelationships(context, relationshipConfigs, _result);
    }
    private EntityInfo CreateEntity(EntityDecl declaration, IReadOnlySet<string> entityNames, EfCoreTextModelBuilder.StoreMappings.Mapping? mapping) {
        var mapped = new List<EfCoreTextModelBuilder.MappedProperty>();
        foreach (var (property, declaring) in MappedProperties(declaration)) {
            if (!property.IsPublic || property.IsStatic || EfCoreTextModelBuilder.IsIgnoredProperty(property.Attributes)) continue;
            var isCollection = TryGetCollectionElement(property, out var elementWritten, out var elementSymbol);
            EntityDecl? target;
            if (isCollection) {
                TryResolveEntityDecl(elementWritten, elementSymbol, null, declaring, recordAmbiguity: false, out target);
                if (target is null || !entityNames.Contains(target.FullName)) continue;
            } else {
                TryResolveEntityDecl(property.Type, property.ResolvedType, property.TypeSyntax, declaring, recordAmbiguity: false, out target);
                if (target is not null && !entityNames.Contains(target.FullName)) target = null;
            }
            mapped.Add(new EfCoreTextModelBuilder.MappedProperty(property.Name, property.Type, property.IsPublic, property.IsStatic,
                isCollection, property.IsNullable, target?.FullName, property.Location, property.Attributes));
        }
        var entity = EfCoreTextModelBuilder.CreateEntityInfo(declaration.Symbol.Name,
            RoslynArchitectureScanner.NamespaceOf(declaration.Symbol), RoslynArchitectureScanner.ContainingTypeNames(declaration.Symbol),
            declaration.File.ProjectName, RoslynArchitectureScanner.LocationOf(declaration.Symbol, _result.RootPath), mapped, GetKeyNames(declaration, mapping));
        EfCoreTextModelBuilder.ApplyEntityConfiguration(entity, declaration.FullName, declaration.Attributes, _fluent, mapping, member => FindFieldType(declaration, member));
        var seen = new HashSet<string>(StringComparer.Ordinal) { declaration.FullName };
        for (var ancestor = FirstBaseClass(declaration); ancestor is not null && seen.Add(ancestor.FullName); ancestor = FirstBaseClass(ancestor)) {
            if (!entityNames.Contains(ancestor.FullName)) continue;
            entity.BaseEntity = ancestor.FullName;
            break;
        }
        return entity;
    }
    private string? FindFieldType(EntityDecl declaration, string member) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = declaration; current is not null && seen.Add(current.FullName); current = FirstBaseClass(current)) {
            foreach (var field in current.Symbol.GetMembers(member).OfType<IFieldSymbol>()) {
                if (field.IsStatic || field.IsConst) continue;
                if (field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declarationSyntax })
                    return EfAnnotations.NormalizeType(declarationSyntax.Type.ToString());
            }
        }
        return null;
    }
    private IReadOnlyList<string> GetKeyNames(EntityDecl declaration, EfCoreTextModelBuilder.StoreMappings.Mapping? mapping) {
        if (mapping?.HasNoKey == true) return [];
        var candidates = MappedProperties(declaration).Select(p => p.Property).Where(p => p.IsPublic && !p.IsStatic)
            .Select(p => new EfCoreTextModelBuilder.KeyCandidate(p.Name, TryGetCollectionElement(p, out _, out _), p.Attributes)).ToList();
        return _keys.Resolve(declaration.FullName, declaration.Symbol.Name, candidates, declaration.Attributes);
    }
    private IEnumerable<(PropertyDecl Property, EntityDecl Declaring)> MappedProperties(EntityDecl declaration) {
        var chain = new List<EntityDecl>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = declaration;
        while (current is not null && seen.Add(current.FullName)) { chain.Insert(0, current); current = FirstBaseClass(current); }
        var properties = new List<(PropertyDecl, EntityDecl)>();
        foreach (var type in chain) {
            foreach (var prop in type.Properties.Concat(type.GetterOnlyProperties)) {
                if (EfMappingRules.IsMapped(prop.Name, prop.IsPublic, prop.IsStatic, prop.HasSetter, prop.Type, prop.Attributes,
                        declaration.FullName, type.FullName, _fluent))
                    properties.Add((prop, type));
            }
        }
        return properties;
    }
    private EntityDecl? ResolveNavigationTarget(EntityDecl declaring, PropertyDecl property)
        => ResolveNavigationTargetCore(declaring, property) is { } target && !_fluent.IgnoresType(target.FullName) ? target : null;
    private EntityDecl? ResolveNavigationTargetCore(EntityDecl declaring, PropertyDecl property)
        => TryGetCollectionElement(property, out var elementWritten, out var elementSymbol)
            ? (TryResolveEntityDecl(elementWritten, elementSymbol, null, declaring, recordAmbiguity: false, out var elTarget) ? elTarget : null)
            : (TryResolveEntityDecl(property.Type, property.ResolvedType, property.TypeSyntax, declaring, recordAmbiguity: false, out var target) ? target : null);
    private static bool TryGetCollectionElement(PropertyDecl property, out string elementWrittenType, out ITypeSymbol? elementSymbol) {
        elementSymbol = null;
        if (!EfAnnotations.TryGetCollectionElementType(property.Type, out elementWrittenType)) return false;
        var unwrapped = UnwrapNullable(property.ResolvedType);
        if (unwrapped is IArrayTypeSymbol arrayType) elementSymbol = arrayType.ElementType;
        else if (unwrapped is INamedTypeSymbol { TypeArguments.Length: 1 } named) elementSymbol = named.TypeArguments[0];
        return true;
    }
    private EntityDecl? FirstBaseClass(EntityDecl declaration) {
        if (declaration.Symbol.BaseType is { TypeKind: not TypeKind.Error } baseSymbol) {
            var baseFullName = RoslynArchitectureScanner.FullName(baseSymbol.OriginalDefinition);
            if (_index.TryGetClass(baseFullName, out var direct)) return direct;
        }
        if (_index.TryGetTextClass(declaration.FullName, out var textDecl)) {
            foreach (var part in CSharpScanner.SplitTopLevel(textDecl.BaseList)) {
                var (name, args) = CSharpScanner.ParseTypeReference(part);
                if (name.Length == 0) continue;
                var resolved = _hierarchy.TryResolveClass(name, textDecl.Namespace, textDecl.Usings, textDecl.ContainingTypes, args.Count, out _);
                if (resolved is not null && _index.TryGetClass(resolved.FullName, out var entry)) return entry;
            }
        }
        return null;
    }
    private bool TryResolveEntityDecl(string writtenType, ITypeSymbol? resolvedSymbol, TypeSyntax? typeSyntax,
        EntityDecl context, bool recordAmbiguity, out EntityDecl resolved) {
        resolved = null!;
        var unwrapped = UnwrapNullable(resolvedSymbol);
        if (unwrapped is INamedTypeSymbol { TypeKind: not TypeKind.Error } named) {
            var fullName = RoslynArchitectureScanner.FullName(named.OriginalDefinition);
            if (_index.TryGetClass(fullName, out var direct)) { resolved = direct; return true; }
        }
        var ambiguousCandidates = new List<string>();
        if (unwrapped is IErrorTypeSymbol { CandidateSymbols.Length: > 1 } errorType)
            CollectCandidateFullNames(errorType.CandidateSymbols, ambiguousCandidates);
        if (ambiguousCandidates.Count == 0 && typeSyntax is not null) {
            var model = ReferenceEquals(typeSyntax.SyntaxTree, context.Model.SyntaxTree) ? context.Model
                : _index.GetSemanticModel(typeSyntax.SyntaxTree) ?? context.Model;
            var info = model.GetSymbolInfo(typeSyntax);
            if (info.CandidateSymbols.Length > 1) CollectCandidateFullNames(info.CandidateSymbols, ambiguousCandidates);
        }
        var normalized = EfAnnotations.NormalizeType(writtenType);
        if (normalized.EndsWith('?')) normalized = normalized[..^1];
        var (name, args) = CSharpScanner.ParseTypeReference(normalized);
        if (name.Length == 0) return false;
        if (_index.TryGetTextClass(context.FullName, out var textContext)) {
            var candidate = _hierarchy.TryResolveClass(
                name, textContext.Namespace, textContext.Usings, textContext.ContainingTypes, args.Count, out var hierarchyAmbiguous);
            if (candidate is not null && _index.TryGetClass(candidate.FullName, out var fallback)) { resolved = fallback; return true; }
            if (ambiguousCandidates.Count == 0 && hierarchyAmbiguous.Count > 0) ambiguousCandidates.AddRange(hierarchyAmbiguous);
        }
        if (recordAmbiguity && ambiguousCandidates.Count > 1) {
            _result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.AmbiguousLinkCode, AnalysisDiagnosticSeverity.Warning,
                $"EF Core type `{name}` matches more than one source class: " + string.Join(", ", ambiguousCandidates.OrderBy(a => a, StringComparer.Ordinal)) + ".",
                RoslynArchitectureScanner.LocationOf(context.Symbol, _result.RootPath), context.File.ProjectName));
        }
        return false;
    }
    private void CollectCandidateFullNames(IReadOnlyList<ISymbol> candidates, List<string> target) {
        foreach (var fn in candidates.OfType<INamedTypeSymbol>().Select(s => RoslynArchitectureScanner.FullName(s.OriginalDefinition))
                     .Where(fullName => _index.TryGetClass(fullName, out _)).Distinct(StringComparer.Ordinal)) { target.Add(fn); }
    }
    private static ITypeSymbol? UnwrapNullable(ITypeSymbol? symbol)
        => symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
            ? nullable.TypeArguments[0]
            : symbol;

    private sealed class EntityDecl {
        public required INamedTypeSymbol Symbol { get; init; } public required SemanticModel Model { get; init; }
        public required SourceFile File { get; init; } public required string FullName { get; init; }
        public List<PropertyDecl> Properties { get; } = new();

        /// <summary>Getter-only properties; see <see cref="CSharpScanner.ClassDecl.GetterOnlyProperties"/>.</summary>
        public List<PropertyDecl> GetterOnlyProperties { get; } = new();

        /// <summary>Attributes on every declaration of the type, one entry per attribute, in declaration order.</summary>
        public List<string> Attributes { get; } = new();
    }

    private sealed class PropertyDecl {
        public required string Name { get; init; } public required string Type { get; init; }
        public required bool IsNullable { get; init; } public required bool IsPublic { get; init; }
        public required bool IsStatic { get; init; } public ITypeSymbol? ResolvedType { get; init; } public bool HasSetter { get; init; } = true;
        public TypeSyntax? TypeSyntax { get; init; } public SourceLocation? Location { get; init; }
        public List<string> Attributes { get; } = new();
    }

    private sealed class EntityIndex {
        private readonly Dictionary<string, EntityDecl> _classes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CSharpScanner.ClassDecl> _textClasses = new(StringComparer.Ordinal);
        private readonly Dictionary<SyntaxTree, SemanticModel> _models = new();
        public EntityIndex(Compilation compilation,
            IReadOnlyList<(SourceFile File, SyntaxTree Tree)> parsed, IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> textScans,
            string rootPath) {
            foreach (var (_, scan) in textScans) {
                foreach (var decl in scan.Classes) {
                    _textClasses[decl.FullName] = _textClasses.TryGetValue(decl.FullName, out var existing) ? TypeHierarchy.MergeClasses(existing, decl) : decl;
                }
            }
            // Binding every class and property is the expensive part (about 2 s on ABP); it is per file and pure, so it runs in
            // parallel (P7.2). The index is then filled in file order, exactly as the sequential loop did.
            var perTree = new (SemanticModel Model, List<(INamedTypeSymbol Symbol, string FullName, List<PropertyDecl> Properties, List<PropertyDecl> RecordParameters, List<PropertyDecl> GetterOnly, List<string> Attributes)> Types)[parsed.Count];
            void Bind(int i) {
                var tree = parsed[i].Tree;
                var model = compilation.GetSemanticModel(tree, ignoreAccessibility: true);
                var types = new List<(INamedTypeSymbol, string, List<PropertyDecl>, List<PropertyDecl>, List<PropertyDecl>, List<string>)>();
                foreach (var syntax in tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>().Where(d => d is not InterfaceDeclarationSyntax)) {
                    if (model.GetDeclaredSymbol(syntax) is not INamedTypeSymbol symbol) continue;
                    var (properties, parameters, getterOnly) = ExtractProperties(syntax, model, rootPath);
                    var attributes = syntax.AttributeLists.Where(al => al.Target is null).SelectMany(al => al.Attributes).Select(a => "[" + a + "]").ToList();
                    types.Add((symbol, RoslynArchitectureScanner.FullName(symbol), properties, parameters, getterOnly, attributes));
                }
                perTree[i] = (model, types);
            }
            if (parsed.Count < 8) for (var i = 0; i < parsed.Count; i++) Bind(i);
            else Parallel.For(0, parsed.Count, Bind);
            for (var i = 0; i < parsed.Count; i++) {
                var (model, types) = perTree[i];
                _models[parsed[i].Tree] = model;
                foreach (var (symbol, fullName, properties, parameters, getterOnly, attributes) in types) {
                    if (!_classes.TryGetValue(fullName, out var entry)) {
                        entry = new EntityDecl { Symbol = symbol, Model = model, File = parsed[i].File, FullName = fullName };
                        _classes[fullName] = entry;
                    }
                    entry.Properties.AddRange(properties);
                    entry.GetterOnlyProperties.AddRange(getterOnly);
                    foreach (var attribute in attributes) if (!entry.Attributes.Contains(attribute, StringComparer.Ordinal)) entry.Attributes.Add(attribute);
                    foreach (var parameter in parameters)
                        if (!entry.Properties.Any(p => p.Name == parameter.Name)) entry.Properties.Add(parameter);
                }
            }
        }
        public bool TryGetClass(string fullName, out EntityDecl declaration) => _classes.TryGetValue(fullName, out declaration!);
        public bool TryGetTextClass(string fullName, out CSharpScanner.ClassDecl declaration) => _textClasses.TryGetValue(fullName, out declaration!);
        public SemanticModel? GetSemanticModel(SyntaxTree tree) => _models.TryGetValue(tree, out var model) ? model : null;
        /// <summary>A declaration's settable properties, then its record parameters (added later only when no property of that name exists).</summary>
        private static (List<PropertyDecl> Properties, List<PropertyDecl> RecordParameters, List<PropertyDecl> GetterOnly) ExtractProperties(TypeDeclarationSyntax syntax, SemanticModel model, string rootPath) {
            var properties = new List<PropertyDecl>();
            var parameters = new List<PropertyDecl>();
            var getterOnly = new List<PropertyDecl>();
            foreach (var propSyntax in syntax.Members.OfType<PropertyDeclarationSyntax>()) {
                if (propSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.ConstKeyword))) continue;
                var settable = propSyntax.AccessorList is not null &&
                               propSyntax.AccessorList.Accessors.Any(a => a.Keyword.IsKind(SyntaxKind.SetKeyword) || a.Keyword.IsKind(SyntaxKind.InitKeyword));
                if (!settable) {
                    // Non-public getter-only properties are never mapped, so they are not bound.
                    var isGetterOnly = propSyntax.ExplicitInterfaceSpecifier is null && propSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)) &&
                                       (propSyntax.ExpressionBody is not null || propSyntax.AccessorList?.Accessors.Any(a => a.Keyword.IsKind(SyntaxKind.GetKeyword)) == true);
                    if (isGetterOnly) getterOnly.Add(CreatePropertyDecl(propSyntax, model, rootPath, hasSetter: false));
                    continue;
                }
                properties.Add(CreatePropertyDecl(propSyntax, model, rootPath, hasSetter: true));
            }
            if (syntax is not RecordDeclarationSyntax || syntax.ParameterList is null) return (properties, parameters, getterOnly);
            foreach (var param in syntax.ParameterList.Parameters) {
                if (param.Type is null) continue;
                var name = param.Identifier.ValueText;
                if (name.Length == 0) continue;
                var rawType = EfAnnotations.NormalizeType(param.Type.ToString());
                var resolvedType = model.GetTypeInfo(param.Type).Type;
                if (model.GetAliasInfo(param.Type) is not null && resolvedType is not null)
                    rawType = EfAnnotations.NormalizeType(RoslynArchitectureScanner.DisplayType(resolvedType));
                var propDecl = new PropertyDecl {
                    Name = name, Type = rawType, IsNullable = EfAnnotations.IsNullable(rawType), IsPublic = true, IsStatic = false, ResolvedType = resolvedType,
                    TypeSyntax = param.Type, Location = RoslynArchitectureScanner.LocationOf(syntax.GetLocation(), rootPath),
                };
                foreach (var attribute in param.AttributeLists.SelectMany(al => al.Attributes)) propDecl.Attributes.Add("[" + attribute + "]");
                parameters.Add(propDecl);
            }
            return (properties, parameters, getterOnly);
        }
        private static PropertyDecl CreatePropertyDecl(PropertyDeclarationSyntax propSyntax, SemanticModel model, string rootPath, bool hasSetter) {
            var isPublic = propSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword));
            var propSymbol = model.GetDeclaredSymbol(propSyntax);
            var rawType = EfAnnotations.NormalizeType(propSyntax.Type.ToString());
            if (model.GetAliasInfo(propSyntax.Type) is not null && propSymbol is not null)
                rawType = EfAnnotations.NormalizeType(RoslynArchitectureScanner.DisplayType(propSymbol.Type));
            var propDecl = new PropertyDecl {
                Name = propSyntax.Identifier.ValueText, Type = rawType, IsNullable = EfAnnotations.IsNullable(rawType), IsPublic = isPublic,
                IsStatic = false, ResolvedType = propSymbol?.Type, HasSetter = hasSetter,
                TypeSyntax = propSyntax.Type, Location = RoslynArchitectureScanner.LocationOf(propSyntax.GetLocation(), rootPath),
            };
            foreach (var attribute in propSyntax.AttributeLists.SelectMany(al => al.Attributes)) propDecl.Attributes.Add("[" + attribute + "]");
            return propDecl;
        }
    }
}
