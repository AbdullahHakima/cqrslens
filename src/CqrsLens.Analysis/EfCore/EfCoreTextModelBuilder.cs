using System.Text;
using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Builds the EF Core entity model in text mode (plus shared Fluent API parser, key resolution, entity assembly and relationship inference used by Roslyn mode).</summary>
internal sealed partial class EfCoreTextModelBuilder {
    private const char KeySeparator = '\u001f';
    private readonly TypeHierarchy _hierarchy; private readonly AnalysisResult _result;
    private readonly Dictionary<string, (CSharpScanner.ClassDecl Decl, SourceFile File)> _classes;
    private readonly Dictionary<(string FullName, string PropertyName, int SourceIndex), SourceFile> _propertyFiles; private readonly KeyIndex _keys;
    private readonly IReadOnlyList<RelationshipConfig> _configuredRelationships; private readonly FluentConfig _fluent;
    private readonly IReadOnlyDictionary<string, SourceMask>? _masks;
    private readonly Dictionary<string, List<(CSharpScanner.ClassDecl Decl, SourceFile File)>> _declarationFiles = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\bOnModelCreating\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex OnModelCreatingRegex();

    [GeneratedRegex(@"\bConfigure\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex ConfigureRegex();

    [GeneratedRegex(@"\bEntity\s*<\s*(?<entity>[^<>]+?)\s*>", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex FluentEntityRegex();

    [GeneratedRegex(@"\.\s*(?<name>[A-Za-z_]\w*)", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)] private static partial Regex MemberAccessRegex();

    [GeneratedRegex(@"""([^""]+)""", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex QuotedStringRegex();

    [GeneratedRegex(@"^@?([A-Za-z_]\w*)$", RegexOptions.None, matchTimeoutMilliseconds: 2000)] private static partial Regex BareIdentifierRegex();
    private EfCoreTextModelBuilder(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> files, TypeHierarchy hierarchy, AnalysisResult result,
        FluentConfig fluent, IReadOnlyDictionary<string, SourceMask>? masks) {
        _hierarchy = hierarchy;
        _masks = masks;
        _result = result;
        _keys = new KeyIndex(fluent);
        _classes = new Dictionary<string, (CSharpScanner.ClassDecl, SourceFile)>(StringComparer.Ordinal);
        _propertyFiles = new Dictionary<(string FullName, string PropertyName, int SourceIndex), SourceFile>();
        foreach (var (file, scan) in files) {
            foreach (var decl in scan.Classes) {
                if (!_declarationFiles.TryGetValue(decl.FullName, out var parts)) _declarationFiles[decl.FullName] = parts = new();
                parts.Add((decl, file));
                foreach (var prop in decl.Properties) _propertyFiles.TryAdd((decl.FullName, prop.Name, prop.SourceIndex), file);
                _classes[decl.FullName] = _classes.TryGetValue(decl.FullName, out var existing)
                    ? (TypeHierarchy.MergeClasses(existing.Decl, decl), existing.File) : (decl, file);
            }
        }
        _configuredRelationships = fluent.Relationships;
        _fluent = fluent;
    }
    public static void Build(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> files, TypeHierarchy hierarchy, AnalysisResult result,
        IReadOnlyDictionary<string, SourceMask>? masks = null) {
        if (files.Count == 0 || result.DbContexts.Count == 0) return;
        var fluent = ParseFluentText(files, hierarchy, result, masks);
        var builder = new EfCoreTextModelBuilder(files, hierarchy, result, fluent, masks);
        foreach (var context in result.DbContexts) builder.BuildContext(context);
    }
    private void BuildContext(DbContextInfo context) {
        var contextFullName = TypeFullName.Compose(context.Namespace, context.ContainingTypes, context.Name);
        var contextDecl = _classes.TryGetValue(contextFullName, out var ctxEntry) ? ctxEntry.Decl : null;
        if (contextDecl is null) return;
        var contextFile = ctxEntry.File;
        var roots = new HashSet<string>(StringComparer.Ordinal);
        var orderedRoots = new List<CSharpScanner.ClassDecl>();
        foreach (var dbSet in context.DbSets) {
            if (!TryResolveClassReference(dbSet.Entity, contextDecl, contextFile, out var entityDecl, out _)) {
                var stub = CreateStubEntity(dbSet.Entity, context);
                if (stub is not null) { context.Entities.Add(stub); context.Entities.Sort(CompareEntityByFullName); }
                continue;
            }
            dbSet.EntityFullName = entityDecl.FullName;
            if (roots.Add(entityDecl.FullName)) orderedRoots.Add(entityDecl);
        }
        if (_fluent.ContextEntities.TryGetValue(contextFullName, out var registered)) {
            foreach (var fullName in registered)
                if (!_fluent.IgnoresType(fullName) && _classes.TryGetValue(fullName, out var entry) && roots.Add(fullName)) orderedRoots.Add(entry.Decl);
        }
        var entityDecls = new Dictionary<string, CSharpScanner.ClassDecl>(StringComparer.Ordinal);
        var queue = new Queue<CSharpScanner.ClassDecl>();
        foreach (var root in orderedRoots) { if (entityDecls.TryAdd(root.FullName, root)) queue.Enqueue(root); }
        var owned = new Dictionary<(string Owner, string Navigation), (bool IsMany, bool IsComplex)>();
        while (queue.Count > 0) {
            var declaration = queue.Dequeue();
            foreach (var (property, declaring) in MappedProperties(declaration)) {
                if (!property.IsPublic || property.IsStatic || IsIgnoredProperty(property.Attributes)) continue;
                var type = property.Type;
                var isCollection = EfAnnotations.TryGetCollectionElementType(type, out var elementType);
                if (isCollection) type = elementType;
                var target = ResolveClassReference(type, declaring);
                if (target is null) continue;
                var ownership = EfOwnership.Classify(declaration.FullName, declaring.FullName, property.Name, target.FullName, isCollection, target.Attributes, _fluent);
                if (ownership is { } ownedKind) owned[(declaration.FullName, property.Name)] = ownedKind;
                else if (!roots.Contains(target.FullName) && GetKeyNames(target).Count == 0) continue;
                if (entityDecls.TryAdd(target.FullName, target)) queue.Enqueue(target);
            }
        }
        var contextEntityNames = entityDecls.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var declaration in entityDecls.Values.OrderBy(e => e.FullName, StringComparer.Ordinal))
            context.Entities.Add(CreateEntity(declaration, contextEntityNames));
        context.Entities.Sort(CompareEntityByFullName);
        var relationshipConfigs = _configuredRelationships
            .Where(r => contextEntityNames.Contains(r.PrincipalEntity) && contextEntityNames.Contains(r.DependentEntity)).ToList();
        relationshipConfigs.InsertRange(0, EfOwnership.Relationships(context, owned));
        BuildRelationships(context, relationshipConfigs, _result);
    }
    private EntityInfo CreateEntity(CSharpScanner.ClassDecl declaration, IReadOnlySet<string> entityNames) {
        var mapped = new List<MappedProperty>();
        foreach (var (property, declaring) in MappedProperties(declaration)) {
            if (!property.IsPublic || property.IsStatic || IsIgnoredProperty(property.Attributes)) continue;
            var isCollection = EfAnnotations.TryGetCollectionElementType(property.Type, out var elementType);
            CSharpScanner.ClassDecl? target;
            if (isCollection) {
                target = ResolveClassReference(elementType, declaring);
                if (target is null || !entityNames.Contains(target.FullName)) continue;
            } else {
                target = ResolveClassReference(property.Type, declaring);
                if (target is not null && !entityNames.Contains(target.FullName)) target = null;
            }
            mapped.Add(new MappedProperty(property.Name, property.Type, property.IsPublic, property.IsStatic,
                isCollection, property.IsNullable, target?.FullName, LocationOf(declaring, property.Name, property.SourceIndex), property.Attributes));
        }
        var entity = CreateEntityInfo(declaration.Name, declaration.Namespace, declaration.ContainingTypes,
            GetFile(declaration)?.ProjectName, LocationOf(declaration, declaration.DeclarationIndex), mapped, GetKeyNames(declaration));
        ApplyEntityConfiguration(entity, declaration.FullName, declaration.Attributes, _fluent, _keys, member => FindFieldType(declaration, member));
        var seen = new HashSet<string>(StringComparer.Ordinal) { declaration.FullName };
        for (var ancestor = FirstBaseClass(declaration); ancestor is not null && seen.Add(ancestor.FullName); ancestor = FirstBaseClass(ancestor)) {
            if (!entityNames.Contains(ancestor.FullName)) continue;
            entity.BaseEntity = ancestor.FullName;
            break;
        }
        return entity;
    }
    private IReadOnlyList<string> GetKeyNames(CSharpScanner.ClassDecl declaration) {
        var candidates = MappedProperties(declaration).Select(p => p.Property)
            .Where(p => p.IsPublic && !p.IsStatic).Select(p => new KeyCandidate(p.Name, EfAnnotations.TryGetCollectionElementType(p.Type, out _), p.Attributes))
            .ToList();
        return _keys.Resolve(declaration.FullName, declaration.Name, candidates, declaration.Attributes);
    }
    private IEnumerable<(CSharpScanner.PropertyDecl Property, CSharpScanner.ClassDecl Declaring)>
        MappedProperties(CSharpScanner.ClassDecl declaration) {
        var chain = new List<CSharpScanner.ClassDecl>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = declaration;
        while (current is not null && seen.Add(current.FullName)) {
            var canonical = _classes.TryGetValue(current.FullName, out var merged) ? merged.Decl : current;
            chain.Insert(0, canonical);
            current = FirstBaseClass(canonical);
        }
        var properties = new List<(CSharpScanner.PropertyDecl, CSharpScanner.ClassDecl)>();
        foreach (var type in chain) {
            foreach (var property in type.Properties.Concat(type.GetterOnlyProperties)) {
                if (EfMappingRules.IsMapped(property.Name, property.IsPublic, property.IsStatic, property.HasSetter, property.Type, property.Attributes,
                        declaration.FullName, type.FullName, _fluent))
                    properties.Add((property, type));
            }
        }
        return properties;
    }
    private CSharpScanner.ClassDecl? FirstBaseClass(CSharpScanner.ClassDecl declaration) {
        foreach (var part in CSharpScanner.SplitTopLevel(declaration.BaseList)) {
            var (name, args) = CSharpScanner.ParseTypeReference(part);
            if (name.Length == 0) continue;
            var resolved = _hierarchy.TryResolveClass(name, declaration.Namespace, declaration.Usings, declaration.ContainingTypes, args.Count, out _);
            if (resolved is not null) return resolved;
        }
        return null;
    }
    private CSharpScanner.ClassDecl? ResolveClassReference(string writtenType, CSharpScanner.ClassDecl context)
        => TryResolveClassReference(writtenType, context, GetFile(context), out var resolved, out _) && !_fluent.IgnoresType(resolved.FullName) ? resolved : null;
    private bool TryResolveClassReference(string writtenType, CSharpScanner.ClassDecl context, SourceFile? contextFile,
        out CSharpScanner.ClassDecl resolved, out IReadOnlyList<string> ambiguous) {
        resolved = null!;
        ambiguous = Array.Empty<string>();
        var normalized = EfAnnotations.NormalizeType(writtenType);
        if (normalized.EndsWith('?')) normalized = normalized[..^1];
        var (name, args) = CSharpScanner.ParseTypeReference(normalized);
        if (name.Length == 0) return false;
        var candidate = _hierarchy.TryResolveClass(name, context.Namespace, context.Usings, context.ContainingTypes, args.Count, out ambiguous);
        if (candidate is not null && _classes.TryGetValue(candidate.FullName, out var mergedCandidate)) candidate = mergedCandidate.Decl;
        if (candidate is null) {
            if (ambiguous.Count > 0) {
                _result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.AmbiguousLinkCode,
                    AnalysisDiagnosticSeverity.Warning, $"EF Core type `{name}` matches more than one source class: " +
                    string.Join(", ", ambiguous.OrderBy(a => a, StringComparer.Ordinal)) + ".",
                    contextFile is null ? null : LocationOf(context, context.DeclarationIndex), contextFile?.ProjectName));
            }
            return false;
        }
        resolved = candidate;
        return true;
    }
    private SourceFile? GetFile(CSharpScanner.ClassDecl declaration) => _classes.TryGetValue(declaration.FullName, out var entry) ? entry.File : null;
    private SourceLocation? LocationOf(CSharpScanner.ClassDecl declaration, int index) {
        var file = GetFile(declaration);
        return file is null ? null : SourceLocation.Create(file.Path, _result.RootPath, file.Code, index);
    }
    private SourceLocation? LocationOf(CSharpScanner.ClassDecl declaration, string propertyName, int index) {
        var file = _propertyFiles.TryGetValue((declaration.FullName, propertyName, index), out var propFile) ? propFile : GetFile(declaration);
        return file is null ? null : SourceLocation.Create(file.Path, _result.RootPath, file.Code, index);
    }
    internal static bool IsIgnoredProperty(IReadOnlyList<string> attributes)
        => EfAnnotations.HasAttribute(attributes, "NotMapped") || EfAnnotations.HasAttribute(attributes, "Ignore");
    internal static int CompareEntityByFullName(EntityInfo left, EntityInfo right) => string.Compare(left.FullName, right.FullName, StringComparison.Ordinal);
    internal static EntityInfo? CreateStubEntity(string writtenType, DbContextInfo context) {
        var (name, args) = CSharpScanner.ParseTypeReference(EfAnnotations.NormalizeType(writtenType));
        if (args.Count > 0) return null;
        var simple = CSharpScanner.SimpleName(name.TrimEnd('?'));
        if (simple.Length == 0) return null;
        return new EntityInfo {
            Name = simple, Namespace = CSharpScanner.NamespaceOfType(name), ProjectName = context.ProjectName, Location = context.Location,
        };
    }
    /// <summary>Adds what Fluent configuration and type attributes say about an entity beyond its CLR properties: table, keyless, and members mapped by name (fields and shadow properties). Shared by both modes.</summary>
    internal static void ApplyEntityConfiguration(EntityInfo entity, string entityFullName, IReadOnlyList<string> classAttributes, FluentConfig fluent,
        KeyIndex keys, Func<string, string?> fieldType) {
        entity.Table = fluent.Tables.TryGetValue(entityFullName, out var table) ? table : EfAnnotations.TableName(classAttributes);
        entity.IsKeyless = keys.IsKeyless(entityFullName, classAttributes);
        if (!fluent.StringMembers.TryGetValue(entityFullName, out var members)) return;
        var added = false;
        foreach (var member in members) {
            if (entity.Properties.Any(p => string.Equals(p.Name, member.Name, StringComparison.Ordinal))) continue;
            var field = fieldType(member.Name);
            var type = field ?? member.Type;
            if (type is null) continue;
            var name = member.Column ?? member.Name;
            if (entity.Properties.Any(p => string.Equals(p.Name, name, StringComparison.Ordinal))) continue;
            entity.Properties.Add(new EntityPropertyInfo {
                Name = name, Type = type, MappedFrom = field is null ? "shadow" : "field",
                IsRequired = !EfAnnotations.IsNullable(type) && EfAnnotations.IsLikelyValueType(type),
            });
            added = true;
        }
        if (!added) return;
        var ordered = entity.Properties.OrderBy(p => p.IsKey ? 0 : 1).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        entity.Properties.Clear();
        entity.Properties.AddRange(ordered);
    }
    private string? FindFieldType(CSharpScanner.ClassDecl declaration, string member) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = declaration; current is not null && seen.Add(current.FullName); current = FirstBaseClass(current)) {
            foreach (var (part, file) in _declarationFiles.TryGetValue(current.FullName, out var parts) ? parts : []) {
                var mask = _masks is not null && _masks.TryGetValue(file.Path, out var shared) ? shared : SourceMask.Build(file.Code);
                if (SourceFileScanner.FindFieldType(file.Code, mask, part, member) is { } type) return EfAnnotations.NormalizeType(type);
            }
        }
        return null;
    }
    internal static EntityInfo CreateEntityInfo(string name, string @namespace, IReadOnlyList<string> containingTypes,
        string? projectName, SourceLocation? location, IReadOnlyList<MappedProperty> properties, IReadOnlyList<string> keyNames) {
        var entity = new EntityInfo { Name = name, Namespace = @namespace, ProjectName = projectName, Location = location, };
        entity.ContainingTypes.AddRange(containingTypes);
        var keys = keyNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties) {
            if (!property.IsPublic || property.IsStatic || IsIgnoredProperty(property.Attributes)) continue;
            var isNavigation = property.TargetEntityFullName is not null;
            var isRequired = EfAnnotations.HasAttribute(property.Attributes, "Required") ||
                             (!isNavigation && !property.IsNullable && EfAnnotations.IsLikelyValueType(property.Type));
            var info = new EntityPropertyInfo {
                Name = property.Name, Type = property.Type, IsNavigation = isNavigation, IsCollection = isNavigation && property.IsCollection,
                TargetEntity = property.TargetEntityFullName, IsRequired = isRequired, Location = property.Location, IsKey = keys.Contains(property.Name),
                IsForeignKey = !isNavigation && EfAnnotations.HasAttribute(property.Attributes, "ForeignKey"),
            };
            info.Attributes.AddRange(property.Attributes);
            entity.Properties.Add(info);
        }
        var deduped = entity.Properties.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Last()).OrderBy(p => p.IsKey ? 0 : 1)
            .ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        entity.Properties.Clear();
        entity.Properties.AddRange(deduped);
        return entity;
    }
    internal static FluentConfig ParseFluentText(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> files,
        TypeHierarchy hierarchy, AnalysisResult result, IReadOnlyDictionary<string, SourceMask>? masks = null) {
        var configuration = new FluentConfig();
        var seenRelationships = new HashSet<string>(StringComparer.Ordinal);
        var classesByFull = new Dictionary<string, CSharpScanner.ClassDecl>(StringComparer.Ordinal);
        foreach (var (_, scan) in files) {
            foreach (var decl in scan.Classes) {
                classesByFull[decl.FullName] = classesByFull.TryGetValue(decl.FullName, out var existing) ? TypeHierarchy.MergeClasses(existing, decl) : decl;
            }
        }
        var knownDbContexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        var configurationClasses = new List<(string FullName, string Target, string? Project)>();
        var interfaceProjects = new Dictionary<string, HashSet<string?>>(StringComparer.Ordinal);
        foreach (var (file, scan) in files) {
            foreach (var decl in scan.Classes) configuration.ClassProjects.TryAdd(decl.FullName, file.ProjectName);
            foreach (var decl in scan.InterfaceDecls) {
                if (!interfaceProjects.TryGetValue(decl.Name, out var set)) interfaceProjects[decl.Name] = set = new HashSet<string?>();
                set.Add(file.ProjectName);
            }
        }
        foreach (var (name, projects) in interfaceProjects) if (projects.Count == 1) configuration.InterfaceProjects[name] = projects.First();
        foreach (var (file, scan) in files) {
            SourceMask? mask = null;
            foreach (var declaration in scan.Classes) {
                var isContext = knownDbContexts.Contains(declaration.FullName) || CSharpScanner.IsDbContextBase(declaration.BaseList) ||
                                IsTransitiveDbContext(declaration, hierarchy);
                var configTarget = ResolveConfigurationTarget(declaration, hierarchy);
                if (configTarget is not null && !declaration.IsAbstract) configurationClasses.Add((declaration.FullName, configTarget, file.ProjectName));
                if (isContext) { configuration.ContextDeclarations.Add(declaration.FullName); configuration.ContextProjects.TryAdd(declaration.FullName, file.ProjectName); }
                if (!isContext && configTarget is null) continue;
                var methodName = isContext ? "OnModelCreating" : "Configure";
                if (!file.Code.Contains(methodName, StringComparison.Ordinal)) continue;
                mask ??= masks is not null && masks.TryGetValue(file.Path, out var shared) ? shared : SourceMask.Build(file.Code);
                var body = FindMethodBody(file.Code, mask, declaration.BodySpan, methodName);
                if (body is null) continue;
                ParseFluentBody(file.Code, mask, body.Value.Start, body.Value.End,
                    declaration, configTarget, hierarchy, classesByFull, configuration, seenRelationships);
            }
        }
        ResolveContextRegistrations(configuration, configurationClasses);
        return configuration;
    }
    private static void ResolveContextRegistrations(FluentConfig configuration, List<(string FullName, string Target, string? Project)> configurationClasses) {
        var targetByClass = configurationClasses.GroupBy(c => c.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Target, StringComparer.Ordinal);
        foreach (var (context, entity, configurationClass, assemblyProject) in configuration.ContextRegistrations) {
            if (entity is not null) configuration.RegisterContextEntity(context, entity);
            else if (configurationClass is not null && targetByClass.TryGetValue(configurationClass, out var target)) configuration.RegisterContextEntity(context, target);
            else if (assemblyProject is not null)
                foreach (var c in configurationClasses.Where(c => string.Equals(c.Project, assemblyProject, StringComparison.Ordinal)).OrderBy(c => c.FullName, StringComparer.Ordinal))
                    configuration.RegisterContextEntity(context, c.Target);
        }
    }
    private static bool IsTransitiveDbContext(CSharpScanner.ClassDecl start, TypeHierarchy hierarchy) {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        return Visit(start, 0);
        bool Visit(CSharpScanner.ClassDecl current, int depth) {
            if (depth > 32 || !visited.Add(CSharpScanner.TypeIdentity(current.FullName, current.TypeParameters.Count))) return false;
            if (CSharpScanner.IsDbContextBase(current.BaseList)) return true;
            foreach (var part in CSharpScanner.SplitTopLevel(current.BaseList)) {
                var (name, args) = CSharpScanner.ParseTypeReference(part);
                if (name.Length == 0) continue;
                var resolved = hierarchy.TryResolveClass(name, current.Namespace, current.Usings, current.ContainingTypes, args.Count, out _);
                if (resolved is not null && Visit(resolved, depth + 1)) return true;
            }
            return false;
        }
    }
    private static (int Start, int End)? FindMethodBody(string code, SourceMask mask, (int Start, int End) classSpan, string methodName) {
        var regex = string.Equals(methodName, "OnModelCreating", StringComparison.Ordinal) ? OnModelCreatingRegex() : ConfigureRegex();
        try {
            foreach (Match match in regex.Matches(code, classSpan.Start)) {
                if (match.Index >= classSpan.End) break;
                if (!mask.IsCode(match.Index)) continue;
                var openParen = code.IndexOf('(', match.Index);
                if (openParen < 0) continue;
                var closeParen = FindMatchingChar(code, mask, openParen, '(', ')');
                if (closeParen < 0) continue;
                var openBrace = -1;
                var limit = Math.Min(classSpan.End, code.Length);
                for (var i = closeParen + 1; i < limit; i++) {
                    if (!mask.IsCode(i)) continue;
                    if (code[i] == ';') break;
                    if (code[i] == '{') { openBrace = i; break; }
                    if (code[i] == '=' && i + 1 < limit && code[i + 1] == '>') {
                        // Expression-bodied: `protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfigurationsFromAssembly(...);`
                        var semicolon = FindExpressionEnd(code, mask, i + 2, limit);
                        if (semicolon > i) return (i + 2, semicolon);
                        break;
                    }
                }
                if (openBrace < 0) continue;
                var closeBrace = mask.FindMatchingBrace(openBrace);
                if (closeBrace >= 0) return (openBrace + 1, closeBrace);
            }
        } catch (RegexMatchTimeoutException) { }
        return null;
    }
    private static int FindExpressionEnd(string code, SourceMask mask, int start, int limit) {
        var depth = 0;
        for (var i = start; i < limit; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(' or '[' or '{': depth++; break;
                case ')' or ']' or '}': depth--; break;
                case ';' when depth == 0: return i;
            }
        }
        return -1;
    }
    private static int FindMatchingChar(string code, SourceMask mask, int start, char open, char close) {
        var depth = 0;
        for (var i = start; i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == open) depth++;
            else if (code[i] == close && --depth == 0) return i;
        }
        return -1;
    }
    private static IEnumerable<(string Text, int Index)> SplitStatements(string code, SourceMask mask, int start, int end) {
        var parens = 0;
        var braces = 0;
        var stmtStart = start;
        for (var i = start; i < end && i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            switch (code[i]) {
                case '(': parens++; break;
                case ')' when parens > 0: parens--; break;
                case '{': braces++; break;
                case '}' when braces > 0: braces--; break;
                case ';' when parens == 0 && braces == 0:
                    yield return (code[stmtStart..i], stmtStart);
                    stmtStart = i + 1;
                    break;
            }
        }
        if (stmtStart < end) yield return (code[stmtStart..end], stmtStart);
    }
    private static void ParseFluentBody(string code, SourceMask mask, int start, int end,
        CSharpScanner.ClassDecl declaration, string? defaultEntity, TypeHierarchy hierarchy, IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classesByFull,
        FluentConfig configuration, HashSet<string> seenRelationships) {
        foreach (var statement in SplitStatements(code, mask, start, end)) {
            var stmtStart = statement.Index;
            var stmtEnd = stmtStart + statement.Text.Length;
            var hasBlock = false;
            var cursor = stmtStart;
            StringBuilder? outerBuilder = null;
            for (var i = stmtStart; i < stmtEnd; i++) {
                if (!mask.IsCode(i) || code[i] != '{') continue;
                var closeBrace = mask.FindMatchingBrace(i);
                if (closeBrace < 0 || closeBrace >= stmtEnd) break;
                if (!IsStatementBlock(code, mask, stmtStart, i, closeBrace)) { i = closeBrace; continue; }
                hasBlock = true;
                outerBuilder ??= new StringBuilder(statement.Text.Length);
                if (i > cursor) outerBuilder.Append(code, cursor, i - cursor);
                outerBuilder.Append(' ');
                var blockEntity = defaultEntity;
                if (ParseFluentEntity(code[stmtStart..i]) is { } written) blockEntity = ResolveFluentType(written, declaration, hierarchy) ?? defaultEntity;
                // `OwnsOne(o => o.Address, a => { ... })`: the block configures the owned type.
                if (OwnedBlockTarget(code[stmtStart..i], blockEntity, declaration, hierarchy, classesByFull) is { } ownedEntity) blockEntity = ownedEntity;
                ParseFluentBody(code, mask, i + 1, closeBrace, declaration, blockEntity, hierarchy, classesByFull, configuration, seenRelationships);
                cursor = closeBrace + 1;
                i = closeBrace;
            }
            var finalStmt = !hasBlock ? statement.Text
                : outerBuilder is not null ? (stmtEnd > cursor ? outerBuilder.Append(code, cursor, stmtEnd - cursor) : outerBuilder).ToString() : null;
            if (finalStmt is null) continue;
            var parsed = ParseFluentStatement(finalStmt, declaration, defaultEntity, hierarchy, classesByFull, configuration);
            configuration.Keys.AddRange(parsed.Keys);
            if (parsed.Relationship is { } rel && seenRelationships.Add(DedupeRelationshipKey(rel))) configuration.Relationships.Add(rel);
        }
    }
    private static bool IsStatementBlock(string code, SourceMask mask, int stmtStart, int openBrace, int closeBrace) {
        var prev = openBrace - 1;
        while (prev >= stmtStart && (!mask.IsCode(prev) || char.IsWhiteSpace(code[prev]))) prev--;
        if (prev >= stmtStart + 1 && code[prev] == '>' && code[prev - 1] == '=') return true;
        if (prev >= stmtStart && code[prev] == ']') return false;
        if (prev >= stmtStart + 2 && code[prev] == 'w' && code[prev - 1] == 'e' && code[prev - 2] == 'n' &&
            (prev - 3 < stmtStart || (!char.IsLetterOrDigit(code[prev - 3]) && code[prev - 3] != '_')))
            return false;
        for (var i = openBrace + 1; i < closeBrace; i++)
            if (mask.IsCode(i) && code[i] == ';') return true;
        return false;
    }
    private static (List<KeyConfig> Keys, RelationshipConfig? Relationship) ParseFluentStatement(
        string statementText, CSharpScanner.ClassDecl declaration, string? defaultEntity,
        TypeHierarchy hierarchy, IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classesByFull, FluentConfig configuration) {
        var calls = ParseFluentCalls(statementText);
        if (calls.Count == 0) return (new List<KeyConfig>(), null);
        var keys = new List<KeyConfig>();
        var entity = defaultEntity;
        if (ParseFluentEntity(statementText) is { } writtenEntity) entity = ResolveFluentType(writtenEntity, declaration, hierarchy);
        string? firstNav = null, inverseNav = null, fk = null, firstGenericTarget = null, fkTarget = null;
        bool? firstIsColl = null, inverseIsColl = null, required = null;
        foreach (var call in calls) {
            switch (call.Name) {
                case "Entity" when call.Generic is not null:
                    entity = ResolveFluentType(call.Generic, declaration, hierarchy);
                    if (entity is not null && configuration.ContextDeclarations.Contains(declaration.FullName))
                        configuration.ContextRegistrations.Add((declaration.FullName, entity, null, null));
                    firstNav = inverseNav = fk = null;
                    firstIsColl = inverseIsColl = required = null;
                    break;
                case "HasKey" when entity is not null:
                    foreach (var p in ParseMembers(call.Args)) { keys.Add(new KeyConfig(entity, [p])); configuration.NameMember(entity, p); }
                    break;
                case "Property" when entity is not null && StringLiteralArgument(call.Args, 0) is { } memberName:
                    configuration.NameMember(entity, memberName);
                    configuration.AddStringMember(entity, new StringMember(memberName, call.Generic is null ? null : EfAnnotations.NormalizeType(call.Generic),
                        ColumnNameAfter(calls, call)));
                    break;
                case "Property" or "Navigation" when entity is not null:
                    if (ParseMembers(call.Args) is { Count: > 0 } named) configuration.NameMember(entity, named[0]);
                    break;
                case "ToTable" when entity is not null && StringLiteralArgument(call.Args, 0) is { } table:
                    var schema = StringLiteralArgument(call.Args, 1) ?? NamedStringArgument(call.Args, "schema");
                    configuration.Tables.TryAdd(entity, schema is null ? table : schema + "." + table);
                    break;
                case "OwnsOne" or "OwnsMany" or "ComplexProperty" when entity is not null:
                    if (ParseMembers(call.Args) is { Count: > 0 } ownedNav) {
                        configuration.NameMember(entity, ownedNav[0]);
                        var ownedTarget = call.Generic is not null ? ResolveFluentType(call.Generic, declaration, hierarchy)
                            : ResolveFluentNavigationTarget(FindFluentClass(hierarchy, entity, declaration, classesByFull), ownedNav[0], hierarchy);
                        if (ownedTarget is not null)
                            configuration.AddOwned(new OwnedNavigation(entity, ownedNav[0], ownedTarget, call.Name == "OwnsMany", call.Name == "ComplexProperty"));
                    }
                    break;
                case "ApplyConfiguration" when configuration.ContextDeclarations.Contains(declaration.FullName):
                    if (NewObjectType(call.Args) is { } configType && ResolveFluentType(configType, declaration, hierarchy) is { } configClass)
                        configuration.ContextRegistrations.Add((declaration.FullName, null, configClass, null));
                    break;
                case "ApplyConfigurationsFromAssembly" when configuration.ContextDeclarations.Contains(declaration.FullName):
                    if (AssemblyProject(call.Args, declaration, hierarchy, configuration) is { } project)
                        configuration.ContextRegistrations.Add((declaration.FullName, null, null, project));
                    break;
                case "Owned" when call.Generic is not null:
                    if (ResolveFluentType(call.Generic, declaration, hierarchy) is { } ownedType) configuration.OwnedTypes.Add(ownedType);
                    break;
                case "HasNoKey" when entity is not null:
                    configuration.Keyless.Add(entity);
                    break;
                case "Ignore" when call.Generic is not null:
                    if (ResolveFluentType(call.Generic, declaration, hierarchy) is { } ignoredType) configuration.IgnoreType(ignoredType);
                    break;
                case "Ignore" when entity is not null:
                    if (ParseMembers(call.Args) is { Count: > 0 } ignored) configuration.IgnoreMember(entity, ignored[0]);
                    break;
                case "HasOne" or "HasMany":
                    firstNav = ParseMembers(call.Args) is { Count: > 0 } hm ? hm[0] : null;
                    if (firstNav is not null && entity is not null) configuration.NameMember(entity, firstNav);
                    firstIsColl = call.Name == "HasMany";
                    firstGenericTarget = call.Generic is null ? null : ResolveFluentType(call.Generic, declaration, hierarchy);
                    inverseNav = fk = null;
                    inverseIsColl = required = null;
                    break;
                case "WithOne" or "WithMany":
                    inverseNav = ParseMembers(call.Args) is { Count: > 0 } wm ? wm[0] : null;
                    inverseIsColl = call.Name == "WithMany";
                    break;
                case "HasForeignKey":
                    fk = ParseMembers(call.Args) is { Count: > 0 } fkm ? fkm[0] : null;
                    fkTarget = call.Generic is null ? null : ResolveFluentType(call.Generic, declaration, hierarchy);
                    break;
                case "IsRequired": required = !string.Equals(call.Args.Trim(), "false", StringComparison.OrdinalIgnoreCase); break;
            }
        }
        if (entity is null || (firstNav is null && firstIsColl is null && firstGenericTarget is null)) return (keys, null);
        var entityDecl = FindFluentClass(hierarchy, entity, declaration, classesByFull);
        var target = firstGenericTarget ?? (firstNav is null ? null : ResolveFluentNavigationTarget(entityDecl, firstNav, hierarchy));
        if (target is null) return (keys, null);
        if (inverseNav is not null) configuration.NameMember(target, inverseNav);
        return (keys, BuildFluentRelationship(entity, target, firstNav, firstIsColl, inverseNav, inverseIsColl, fk, fkTarget, required, entityDecl, hierarchy));
    }
    private static List<(string Name, string? Generic, string Args)> ParseFluentCalls(string statement) {
        var calls = new List<(string, string?, string)>();
        for (var i = 0; i < statement.Length;) {
            if (statement[i] is '"' or '\'') { i = SkipLiteral(statement, i); continue; }
            if (statement[i] != '.') { i++; continue; }
            var j = i + 1;
            while (j < statement.Length && char.IsWhiteSpace(statement[j])) j++;
            if (j >= statement.Length || (!char.IsLetter(statement[j]) && statement[j] != '_')) { i++; continue; }
            var nameStart = j++;
            while (j < statement.Length && (char.IsLetterOrDigit(statement[j]) || statement[j] == '_')) j++;
            var name = statement[nameStart..j];
            while (j < statement.Length && char.IsWhiteSpace(statement[j])) j++;
            string? generic = null;
            if (j < statement.Length && statement[j] == '<') {
                var closeAngle = FindBalancedLiteralAware(statement, j, '<', '>');
                if (closeAngle < 0) { i = nameStart + name.Length; continue; }
                generic = statement[(j + 1)..closeAngle];
                j = closeAngle + 1;
                while (j < statement.Length && char.IsWhiteSpace(statement[j])) j++;
            }
            if (j >= statement.Length || statement[j] != '(') { i = nameStart + name.Length; continue; }
            var closeParen = FindBalancedLiteralAware(statement, j, '(', ')');
            if (closeParen < 0) { i = j + 1; continue; }
            calls.Add((name, generic, statement[(j + 1)..closeParen]));
            i = closeParen + 1;
        }
        return calls;
    }
    private static int SkipLiteral(string text, int start) {
        var quote = text[start];
        for (var i = start + 1; i < text.Length;) {
            if (text[i] == '\\') { i += 2; continue; }
            if (text[i] == quote) return i + 1;
            i++;
        }
        return text.Length;
    }
    private static int FindBalancedLiteralAware(string text, int openIndex, char open, char close) {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++) {
            var c = text[i];
            if (c is '"' or '\'') { i = SkipLiteral(text, i) - 1; continue; }
            if (c == open) depth++;
            else if (c == close && --depth == 0) return i;
        }
        return -1;
    }
    /// <summary>The owned type a lambda block configures when <paramref name="prefix"/> ends inside an unclosed <c>OwnsOne</c>/<c>OwnsMany</c>/<c>ComplexProperty</c> call.</summary>
    private static string? OwnedBlockTarget(string prefix, string? ownerEntity, CSharpScanner.ClassDecl declaration, TypeHierarchy hierarchy,
        IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classesByFull) {
        if (ownerEntity is null) return null;
        var best = -1;
        string? callName = null;
        foreach (var name in (string[])["OwnsOne", "OwnsMany", "ComplexProperty"]) {
            var at = prefix.LastIndexOf("." + name, StringComparison.Ordinal);
            if (at > best) { best = at; callName = name; }
        }
        if (best < 0 || callName is null) return null;
        var afterName = best + 1 + callName.Length;
        string? generic = null;
        var open = afterName;
        while (open < prefix.Length && char.IsWhiteSpace(prefix[open])) open++;
        if (open < prefix.Length && prefix[open] == '<') {
            var closeAngle = prefix.IndexOf('>', open);
            if (closeAngle < 0) return null;
            generic = prefix[(open + 1)..closeAngle];
            open = closeAngle + 1;
            while (open < prefix.Length && char.IsWhiteSpace(prefix[open])) open++;
        }
        if (open >= prefix.Length || prefix[open] != '(' || FindBalancedLiteralAware(prefix, open, '(', ')') >= 0) return null;
        // The lambda is the second argument: there must be a top-level comma (lambda arrows make `<>` depth useless here).
        var comma = -1;
        for (int k = open + 1, depth = 0; k < prefix.Length && comma < 0; k++) {
            switch (prefix[k]) {
                case '"' or '\'': k = SkipLiteral(prefix, k) - 1; break;
                case '(' or '[' or '{': depth++; break;
                case ')' or ']' or '}': depth--; break;
                case ',' when depth == 0: comma = k; break;
            }
        }
        if (comma < 0) return null;
        if (generic is not null) return ResolveFluentType(generic, declaration, hierarchy);
        return ParseMembers(prefix[(open + 1)..comma]) is { Count: > 0 } nav
            ? ResolveFluentNavigationTarget(FindFluentClass(hierarchy, ownerEntity, declaration, classesByFull), nav[0], hierarchy)
            : null;
    }
    private static string? ParseFluentEntity(string statement) {
        try {
            var m = FluentEntityRegex().Match(statement);
            return m.Success ? m.Groups["entity"].Value : null;
        } catch (RegexMatchTimeoutException) { return null; }
    }
    [GeneratedRegex(@"^\s*new\s+(?<type>(?:global::)?[A-Za-z_][\w.]*(?:<[^()]*>)?)\s*\(", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex NewObjectRegex();

    [GeneratedRegex(@"^\s*typeof\s*\(\s*(?<type>[^()]+?)\s*\)\s*\.\s*(?:GetTypeInfo\s*\(\s*\)\s*\.\s*)?Assembly\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TypeofAssemblyRegex();

    [GeneratedRegex(@"^\s*(?:(?:System\.Reflection\.)?Assembly\s*\.\s*GetExecutingAssembly\s*\(\s*\)|(?:this\s*\.\s*)?GetType\s*\(\s*\)\s*\.\s*Assembly)\s*$", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex OwnAssemblyRegex();
    private static string? NewObjectType(string args) {
        var first = CSharpScanner.SplitTopLevel(args) is { Count: > 0 } parts ? parts[0] : "";
        try { return NewObjectRegex().Match(first) is { Success: true } m ? m.Groups["type"].Value : null; } catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>The project whose configurations <c>ApplyConfigurationsFromAssembly(arg)</c> applies: the context's own for <c>GetExecutingAssembly()</c>/<c>GetType().Assembly</c>, the marker type's for <c>typeof(T).Assembly</c>; <see langword="null"/> when it cannot be told.</summary>
    private static string? AssemblyProject(string args, CSharpScanner.ClassDecl context, TypeHierarchy hierarchy, FluentConfig configuration) {
        var first = CSharpScanner.SplitTopLevel(args) is { Count: > 0 } parts ? parts[0].Trim() : "";
        try {
            if (OwnAssemblyRegex().IsMatch(first)) return configuration.ContextProjects.GetValueOrDefault(context.FullName);
            if (TypeofAssemblyRegex().Match(first) is not { Success: true } m) return null;
            var (name, typeArgs) = CSharpScanner.ParseTypeReference(m.Groups["type"].Value.Trim());
            if (hierarchy.TryResolveClass(name, context.Namespace, context.Usings, context.ContainingTypes, typeArgs.Count, out _) is { } marker)
                return string.Equals(marker.FullName, context.FullName, StringComparison.Ordinal)
                    ? configuration.ContextProjects.GetValueOrDefault(context.FullName)
                    : configuration.ClassProjects.GetValueOrDefault(marker.FullName);
            return configuration.InterfaceProjects.TryGetValue(CSharpScanner.SimpleName(name), out var project) ? project : null;
        } catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>The <paramref name="index"/>-th positional argument when it is a plain string literal (no concatenation or interpolation).</summary>
    internal static string? StringLiteralArgument(string args, int index) {
        var parts = CSharpScanner.SplitTopLevel(args);
        if (index >= parts.Count) return null;
        var part = parts[index].Trim();
        if (part.Contains(':') && !part.StartsWith('"') && !part.StartsWith("@\"", StringComparison.Ordinal)) return null;
        return PlainStringLiteral(part);
    }
    private static string? NamedStringArgument(string args, string name) {
        foreach (var raw in CSharpScanner.SplitTopLevel(args)) {
            var part = raw.Trim();
            if (!part.StartsWith(name, StringComparison.Ordinal)) continue;
            var rest = part[name.Length..].TrimStart();
            if (rest.StartsWith(':')) return PlainStringLiteral(rest[1..].Trim());
        }
        return null;
    }
    private static string? PlainStringLiteral(string text) {
        if (text.StartsWith('@')) text = text[1..];
        if (text.Length < 2 || text[0] != '"' || text[^1] != '"') return null;
        var value = text[1..^1];
        return value.Length == 0 || value.Contains('"') ? null : value;
    }
    private static string? ColumnNameAfter(List<(string Name, string? Generic, string Args)> calls, (string Name, string? Generic, string Args) property) {
        for (var i = calls.IndexOf(property) + 1; i < calls.Count; i++) {
            if (calls[i].Name is "Property" or "Entity" or "HasOne" or "HasMany" or "OwnsOne" or "OwnsMany") break;
            if (calls[i].Name == "HasColumnName") return StringLiteralArgument(calls[i].Args, 0);
        }
        return null;
    }
    private static IReadOnlyList<string> ParseMembers(string args) {
        var text = args.Trim();
        if (text.Length == 0) return Array.Empty<string>();
        var arrow = text.IndexOf("=>", StringComparison.Ordinal);
        if (arrow >= 0) text = text[(arrow + 2)..].Trim();
        try {
            var quoted = new List<string>();
            foreach (Match m in QuotedStringRegex().Matches(text)) {
                var v = m.Groups[1].Value;
                if (v.Length > 0 && !quoted.Contains(v, StringComparer.OrdinalIgnoreCase)) quoted.Add(v);
            }
            if (quoted.Count > 0) return quoted;
            var members = MemberAccessRegex().Matches(text).Cast<Match>().Select(m => m.Groups["name"].Value)
                .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (members.Count > 0) return members;
            var bare = BareIdentifierRegex().Match(text);
            return bare.Success ? [bare.Groups[1].Value] : Array.Empty<string>();
        } catch (RegexMatchTimeoutException) { return Array.Empty<string>(); }
    }
    private static string? ResolveConfigurationTarget(CSharpScanner.ClassDecl declaration, TypeHierarchy hierarchy) {
        if (!declaration.BaseList.Contains("IEntityTypeConfiguration", StringComparison.Ordinal)) return null;
        foreach (var args in CSharpScanner.ExtractAllGenericArguments(declaration.BaseList, "IEntityTypeConfiguration"))
            if (args.Count > 0) return ResolveFluentType(args[0], declaration, hierarchy);
        return null;
    }
    private static string? ResolveFluentType(string writtenType, CSharpScanner.ClassDecl context, TypeHierarchy hierarchy) {
        var normalized = EfAnnotations.NormalizeType(writtenType);
        if (normalized.EndsWith('?')) normalized = normalized[..^1];
        var (name, args) = CSharpScanner.ParseTypeReference(normalized);
        if (name.Length == 0) return null;
        return hierarchy.TryResolveClass(name, context.Namespace, context.Usings, context.ContainingTypes, args.Count, out _)?.FullName;
    }
    private static CSharpScanner.ClassDecl? FindFluentClass(TypeHierarchy hierarchy, string fullName, CSharpScanner.ClassDecl context,
        IReadOnlyDictionary<string, CSharpScanner.ClassDecl> classesByFull) => classesByFull.TryGetValue(fullName, out var direct)
            ? direct : hierarchy.TryResolveClass(CSharpScanner.SimpleName(fullName), context.Namespace, context.Usings, context.ContainingTypes, 0, out _);
    private static string? ResolveFluentNavigationTarget(CSharpScanner.ClassDecl? owner, string navigation, TypeHierarchy hierarchy) {
        if (owner is null) return null;
        var property = FindFluentProperty(owner, navigation, hierarchy);
        if (property is null) return null;
        var type = property.Value.Property.Type;
        if (EfAnnotations.TryGetCollectionElementType(type, out var element)) type = element;
        return ResolveFluentType(type, property.Value.Declaring, hierarchy);
    }
    private static (CSharpScanner.PropertyDecl Property, CSharpScanner.ClassDecl Declaring)? FindFluentProperty(
        CSharpScanner.ClassDecl? owner, string name, TypeHierarchy hierarchy) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = owner;
        while (current is not null && seen.Add(current.FullName)) {
            var match = current.Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) ??
                        current.GetterOnlyProperties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return (match, current);
            CSharpScanner.ClassDecl? next = null;
            foreach (var part in CSharpScanner.SplitTopLevel(current.BaseList)) {
                var (bName, bArgs) = CSharpScanner.ParseTypeReference(part);
                if (bName.Length == 0) continue;
                next = hierarchy.TryResolveClass(bName, current.Namespace, current.Usings, current.ContainingTypes, bArgs.Count, out _);
                if (next is not null) break;
            }
            current = next;
        }
        return null;
    }
    private static RelationshipConfig BuildFluentRelationship(string entity, string target, string? firstNav, bool? firstIsColl,
        string? inverseNav, bool? inverseIsColl, string? fk, string? fkTarget, bool? required, CSharpScanner.ClassDecl? entityDecl, TypeHierarchy hierarchy) {
        var hasInverse = inverseIsColl is not null || inverseNav is not null;
        var firstColl = firstIsColl == true;
        EntityRelationshipKind kind;
        string principal, dependent;
        string? principalNav, dependentNav;
        if (hasInverse) {
            if (firstColl && inverseIsColl == true)
                (kind, principal, dependent, principalNav, dependentNav) = (EntityRelationshipKind.ManyToMany, entity, target, firstNav, inverseNav);
            else if (firstColl && inverseIsColl == false)
                (kind, principal, dependent, principalNav, dependentNav) = (EntityRelationshipKind.OneToMany, entity, target, firstNav, inverseNav);
            else if (!firstColl && inverseIsColl == true)
                (kind, principal, dependent, principalNav, dependentNav) = (EntityRelationshipKind.OneToMany, target, entity, inverseNav, firstNav);
            else {
                kind = EntityRelationshipKind.OneToOne;
                var fkOnEntity = fkTarget == entity || (fk is not null && entityDecl is not null && FindFluentProperty(entityDecl, fk, hierarchy) is not null);
                (principal, dependent, principalNav, dependentNav) = fkOnEntity ? (target, entity, inverseNav, firstNav)
                    : (entity, target, firstNav, inverseNav);
            }
        } else if (firstColl)
            (kind, principal, dependent, principalNav, dependentNav) = (EntityRelationshipKind.OneToMany, entity, target, firstNav, null);
        else (kind, principal, dependent, principalNav, dependentNav) = (EntityRelationshipKind.OneToMany, target, entity, null, firstNav);
        return new RelationshipConfig(principal, dependent, principalNav, dependentNav, fk, required, kind);
    }
    private static string DedupeRelationshipKey(RelationshipConfig r) => string.Join(KeySeparator, r.PrincipalEntity, r.DependentEntity,
            r.PrincipalNavigation ?? "", r.DependentNavigation ?? "", r.ForeignKey ?? "", r.Kind.ToString());
    internal static void BuildRelationships(DbContextInfo context, IReadOnlyList<RelationshipConfig> configured, AnalysisResult result) {
        var entities = context.Entities.GroupBy(e => e.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        if (entities.Count == 0) return;
        var navForeignKey = BuildExplicitForeignKeys(entities.Values);
        var handled = new HashSet<string>(StringComparer.Ordinal);
        var relationships = new List<EntityRelationshipInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cfg in configured.OrderBy(c => c.PrincipalEntity, StringComparer.Ordinal)
                     .ThenBy(c => c.DependentEntity, StringComparer.Ordinal).ThenBy(c => c.DependentNavigation, StringComparer.Ordinal)) {
            if (!entities.TryGetValue(cfg.PrincipalEntity, out var principal) || !entities.TryGetValue(cfg.DependentEntity, out var dependent)) continue;
            var rel = CreateRelationship(principal, dependent, cfg.PrincipalNavigation, cfg.DependentNavigation,
                cfg.ForeignKey, cfg.IsRequired, cfg.Kind, cfg.ConfiguredBy ?? "fluent", navForeignKey);
            if (AddRelationship(rel, relationships, seen)) {
                MarkHandled(handled, principal, cfg.PrincipalNavigation);
                MarkHandled(handled, dependent, cfg.DependentNavigation);
            }
        }
        foreach (var entity in entities.Values.OrderBy(e => e.FullName, StringComparer.Ordinal)) {
            foreach (var navigation in entity.Properties.Where(p => p.IsNavigation && p.TargetEntity is not null)
                         .OrderBy(p => p.Name, StringComparer.Ordinal)) {
                if (IsHandled(handled, entity, navigation.Name)) continue;
                if (!entities.TryGetValue(navigation.TargetEntity!, out var target)) continue;
                var (rel, inverse, ambiguous) = ResolveNavigationRelationship(entity, navigation, target, navForeignKey, result, context,
                    (targetEntity, navName) => IsHandled(handled, targetEntity, navName));
                if (ambiguous || rel is null || !AddRelationship(rel, relationships, seen)) continue;
                MarkHandled(handled, entity, navigation.Name);
                if (inverse is not null) MarkHandled(handled, target, inverse.Name);
            }
        }
        context.Relationships.Clear();
        context.Relationships.AddRange(relationships.OrderBy(r => r.PrincipalEntity, StringComparer.Ordinal)
            .ThenBy(r => r.DependentEntity, StringComparer.Ordinal).ThenBy(r => r.PrincipalNavigation, StringComparer.Ordinal)
            .ThenBy(r => r.DependentNavigation, StringComparer.Ordinal));
    }
    private static Dictionary<string, Dictionary<string, string>> BuildExplicitForeignKeys(IEnumerable<EntityInfo> entities) {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var entity in entities) {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var navNames = entity.Properties.Where(p => p.IsNavigation).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in entity.Properties) {
                var arg = EfAnnotations.AttributeArgument(prop.Attributes, "ForeignKey");
                if (arg is null) continue;
                if (prop.IsNavigation && entity.Properties.Any(p => !p.IsNavigation && string.Equals(p.Name, arg, StringComparison.OrdinalIgnoreCase)))
                    map[prop.Name] = arg;
                else if (!prop.IsNavigation && navNames.Contains(arg)) map[arg] = prop.Name;
            }
            if (map.Count > 0) result[entity.FullName] = map;
        }
        return result;
    }
    private static (EntityRelationshipInfo? Rel, EntityPropertyInfo? Inverse, bool Ambiguous) ResolveNavigationRelationship(
        EntityInfo entity, EntityPropertyInfo navigation, EntityInfo target, IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey,
        AnalysisResult result, DbContextInfo context, Func<EntityInfo, string, bool> isHandled) {
        var (inverse, ambiguous, candidates) = FindInverse(entity, navigation, target, navForeignKey, result, context.ProjectName, isHandled);
        if (ambiguous) {
            var list = string.Join(", ", candidates.OrderBy(c => c, StringComparer.Ordinal));
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.EfNavigationUnresolvedCode, AnalysisDiagnosticSeverity.Info,
                $"Navigation `{navigation.Name}` has more than one possible inverse ({list}); no relationship was drawn. Add [InverseProperty] or Fluent API configuration.",
                navigation.Location, context.ProjectName));
            return (null, null, true);
        }
        EntityRelationshipInfo rel;
        if (navigation.IsCollection) {
            rel = inverse switch {
                { IsCollection: false } r => CreateRelationship(entity, target, navigation.Name, r.Name, null, null, EntityRelationshipKind.OneToMany, "navigation", navForeignKey),
                { IsCollection: true } c => CreateRelationship(entity, target, navigation.Name, c.Name, null, null, EntityRelationshipKind.ManyToMany, "navigation", navForeignKey),
                _ => CreateRelationship(entity, target, navigation.Name, null, null, null, EntityRelationshipKind.OneToMany, "navigation", navForeignKey),
            };
        } else if (inverse is { IsCollection: true } principalColl) {
            rel = CreateRelationship(target, entity, principalColl.Name, navigation.Name, null, null, EntityRelationshipKind.OneToMany, "navigation", navForeignKey);
        } else if (inverse is { IsCollection: false } invRef) {
            var dependentIsSelf = FindConventionalForeignKey(entity, target, navigation.Name, navForeignKey) is not null;
            rel = dependentIsSelf
                ? CreateRelationship(target, entity, invRef.Name, navigation.Name, null, null, EntityRelationshipKind.OneToOne, "navigation", navForeignKey)
                : CreateRelationship(entity, target, navigation.Name, invRef.Name, null, null, EntityRelationshipKind.OneToOne, "navigation", navForeignKey);
        } else { rel = CreateRelationship(target, entity, null, navigation.Name, null, null, EntityRelationshipKind.OneToMany, "navigation", navForeignKey); }
        return (rel, inverse, false);
    }
    private static (EntityPropertyInfo? Property, bool Ambiguous, IReadOnlyList<string> Candidates) FindInverse(
        EntityInfo entity, EntityPropertyInfo navigation, EntityInfo target, IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey,
        AnalysisResult result, string? projectName, Func<EntityInfo, string, bool> isHandled) {
        var explicitInverse = EfAnnotations.AttributeArgument(navigation.Attributes, "InverseProperty");
        if (explicitInverse is not null) {
            var specified = FindNavProp(target, explicitInverse);
            if (specified is not null && (string.Equals(specified.TargetEntity, entity.FullName, StringComparison.Ordinal) || ReferenceEquals(target, entity)))
                return isHandled(target, specified.Name) ? (null, false, []) : (specified, false, []);
            result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.EfNavigationUnresolvedCode, AnalysisDiagnosticSeverity.Info,
                $"`{entity.Name}.{navigation.Name}` declares `[InverseProperty(\"{explicitInverse}\")]`, but `{target.Name}.{explicitInverse}` is not a matching navigation.",
                navigation.Location, projectName));
            return (null, false, []);
        }
        var isSelf = ReferenceEquals(entity, target);
        var selfFk = isSelf && !navigation.IsCollection ? FindSpecificForeignKey(entity, navigation, navForeignKey) : null;
        var candidates = target.Properties.Where(p => p.IsNavigation && string.Equals(p.TargetEntity, entity.FullName, StringComparison.Ordinal))
            .Where(p => !isHandled(target, p.Name)).Where(p => !isSelf || !string.Equals(p.Name, navigation.Name, StringComparison.Ordinal))
            .Where(p => !HaveDistinctSelfForeignKeys(entity, navigation, selfFk, isSelf, p, navForeignKey)).ToList();
        if (candidates.Count == 0) return (null, false, []);
        var pointedBack = candidates
            .Where(p => string.Equals(EfAnnotations.AttributeArgument(p.Attributes, "InverseProperty"), navigation.Name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (pointedBack.Count == 1) return (pointedBack[0], false, []);
        if (candidates.Count == 1) return (candidates[0], false, []);
        return (null, true, candidates.Select(p => $"{target.Name}.{p.Name}").ToList());
    }
    private static bool HaveDistinctSelfForeignKeys(EntityInfo entity, EntityPropertyInfo navigation, string? navFk, bool isSelf,
        EntityPropertyInfo candidate, IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey) {
        if (!isSelf || navigation.IsCollection || candidate.IsCollection || navFk is null) return false;
        if (EfAnnotations.AttributeArgument(candidate.Attributes, "InverseProperty") is not null) return false;
        var candFk = FindSpecificForeignKey(entity, candidate, navForeignKey);
        return candFk is not null && !string.Equals(navFk, candFk, StringComparison.OrdinalIgnoreCase);
    }
    private static string? FindSpecificForeignKey(
        EntityInfo entity, EntityPropertyInfo navigation, IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey) {
        if (navForeignKey.TryGetValue(entity.FullName, out var map) && map.TryGetValue(navigation.Name, out var annotated)) return annotated;
        var candidates = new List<string> { navigation.Name + "Id" };
        foreach (var key in entity.Properties.Where(p => p.IsKey).Select(p => p.Name)) candidates.Add(navigation.Name + key);
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
            var prop = FindProp(entity, candidate);
            if (prop is not null && !prop.IsNavigation) return prop.Name;
        }
        return null;
    }
    private static EntityRelationshipInfo CreateRelationship(EntityInfo principal, EntityInfo dependent, string? principalNav, string? dependentNav,
        string? configuredFk, bool? configuredReq, EntityRelationshipKind kind, string configuredBy,
        IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey) {
        if (kind == EntityRelationshipKind.ManyToMany)
            return new EntityRelationshipInfo(principal.FullName, dependent.FullName, principalNav, dependentNav, null, false, kind, configuredBy);
        var fk = configuredFk;
        if (fk is null && dependentNav is not null && navForeignKey.TryGetValue(dependent.FullName, out var entry) && entry.TryGetValue(dependentNav, out var annotated))
            fk = annotated;
        var fkProp = FindProp(dependent, fk);
        if (fk is null) { fk = FindConventionalForeignKey(dependent, principal, dependentNav, navForeignKey); fkProp = FindProp(dependent, fk); }
        if (fkProp is not null) fkProp.IsForeignKey = true;
        var depNav = FindNavProp(dependent, dependentNav);
        var required = configuredReq ?? fkProp?.IsRequired ?? depNav?.IsRequired ?? false;
        if (depNav is not null && configuredReq is not null) depNav.IsRequired = configuredReq.Value;
        return new EntityRelationshipInfo(principal.FullName, dependent.FullName, principalNav, dependentNav, fk, required, kind, configuredBy);
    }
    private static string? FindConventionalForeignKey(EntityInfo dependent, EntityInfo principal, string? dependentNav,
        IReadOnlyDictionary<string, Dictionary<string, string>> navForeignKey) {
        if (dependentNav is not null && navForeignKey.TryGetValue(dependent.FullName, out var map) && map.TryGetValue(dependentNav, out var annotated))
            return annotated;
        var keyNames = principal.Properties.Where(p => p.IsKey).Select(p => p.Name).ToList();
        if (keyNames.Count == 0) keyNames.Add("Id");
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(dependentNav)) {
            candidates.Add(dependentNav + "Id");
            foreach (var k in keyNames) candidates.Add(dependentNav + k);
        }
        candidates.Add(principal.Name + "Id");
        foreach (var k in keyNames) candidates.Add(principal.Name + k);
        foreach (var c in candidates.Distinct(StringComparer.OrdinalIgnoreCase)) {
            var p = FindProp(dependent, c);
            if (p is not null && !p.IsNavigation) return p.Name;
        }
        return null;
    }
    private static EntityPropertyInfo? FindProp(EntityInfo entity, string? name)
        => string.IsNullOrWhiteSpace(name) ? null : entity.Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
    private static EntityPropertyInfo? FindNavProp(EntityInfo entity, string? name) => FindProp(entity, name) is { IsNavigation: true } nav ? nav : null;
    private static bool AddRelationship(EntityRelationshipInfo r, List<EntityRelationshipInfo> rels, HashSet<string> seen) {
        var navs = new[] { r.PrincipalNavigation ?? "", r.DependentNavigation ?? "" };
        Array.Sort(navs, StringComparer.Ordinal);
        var key = string.Join(KeySeparator, r.PrincipalEntity, r.DependentEntity, r.Kind.ToString(), navs[0], navs[1], r.ForeignKey ?? "");
        if (!seen.Add(key)) return false;
        rels.Add(r);
        return true;
    }
    private static void MarkHandled(HashSet<string> handled, EntityInfo entity, string? nav) {
        if (!string.IsNullOrEmpty(nav)) handled.Add(entity.FullName + KeySeparator + nav);
    }
    private static bool IsHandled(HashSet<string> handled, EntityInfo entity, string nav) => handled.Contains(entity.FullName + KeySeparator + nav);

    internal sealed class FluentConfig {
        public List<KeyConfig> Keys { get; } = new(); public List<RelationshipConfig> Relationships { get; } = new();
        private readonly HashSet<string> _namedMembers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ignoredMembers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _ignoredTypes = new(StringComparer.Ordinal);
        private static string MemberKey(string entityFullName, string member) => entityFullName + KeySeparator + member;
        internal void NameMember(string entityFullName, string member) => _namedMembers.Add(MemberKey(entityFullName, member));
        internal void IgnoreMember(string entityFullName, string member) => _ignoredMembers.Add(MemberKey(entityFullName, member));
        internal void IgnoreType(string entityFullName) => _ignoredTypes.Add(entityFullName);

        /// <summary>True when Fluent configuration names the member (<c>Property</c>, <c>HasOne</c>/<c>HasMany</c>, <c>WithOne</c>/<c>WithMany</c>, <c>Navigation</c>, <c>HasKey</c>), which maps it even without a setter.</summary>
        public bool NamesMember(string entityFullName, string member) => _namedMembers.Contains(MemberKey(entityFullName, member));

        /// <summary>True for <c>Ignore(x =&gt; x.Member)</c> on the entity.</summary>
        public bool IgnoresMember(string entityFullName, string member) => _ignoredMembers.Contains(MemberKey(entityFullName, member));

        /// <summary>True for <c>modelBuilder.Ignore&lt;T&gt;()</c>.</summary>
        public bool IgnoresType(string entityFullName) => _ignoredTypes.Contains(entityFullName);

        /// <summary>Fluent <c>ToTable("name"[, "schema"])</c> per entity (first literal registration wins).</summary>
        public Dictionary<string, string> Tables { get; } = new(StringComparer.Ordinal);

        /// <summary>Entity types a DbContext's <c>OnModelCreating</c> registers beyond its DbSets: <c>Entity&lt;T&gt;()</c>, <c>ApplyConfiguration(new XConfiguration())</c> and <c>ApplyConfigurationsFromAssembly(...)</c>, resolved after parsing.</summary>
        public Dictionary<string, List<string>> ContextEntities { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> ContextDeclarations { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string?> ContextProjects { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string?> ClassProjects { get; } = new(StringComparer.Ordinal);

        /// <summary>Interface simple name → project, only for names declared in exactly one project (marker interfaces for <c>typeof(IMarker).Assembly</c>).</summary>
        internal Dictionary<string, string?> InterfaceProjects { get; } = new(StringComparer.Ordinal);
        internal List<(string Context, string? Entity, string? ConfigurationClass, string? AssemblyProject)> ContextRegistrations { get; } = new();
        internal void RegisterContextEntity(string context, string entity) {
            if (!ContextEntities.TryGetValue(context, out var list)) ContextEntities[context] = list = new List<string>();
            if (!list.Contains(entity, StringComparer.Ordinal)) list.Add(entity);
        }

        /// <summary>Owned and complex navigations, keyed by owner and navigation name.</summary>
        public Dictionary<string, OwnedNavigation> OwnedNavigations { get; } = new(StringComparer.Ordinal);
        internal void AddOwned(OwnedNavigation owned) => OwnedNavigations.TryAdd(MemberKey(owned.Owner, owned.Navigation), owned);
        public OwnedNavigation? FindOwned(string ownerFullName, string navigation)
            => OwnedNavigations.TryGetValue(MemberKey(ownerFullName, navigation), out var owned) ? owned : null;

        /// <summary>Types registered with <c>modelBuilder.Owned&lt;T&gt;()</c>.</summary>
        public HashSet<string> OwnedTypes { get; } = new(StringComparer.Ordinal);

        /// <summary>Entities configured with <c>HasNoKey()</c>.</summary>
        public HashSet<string> Keyless { get; } = new(StringComparer.Ordinal);

        /// <summary>Members named by string, <c>Property("_alias")</c> or <c>Property&lt;int&gt;("BuyerId")</c>, per entity in configuration order.</summary>
        public Dictionary<string, List<StringMember>> StringMembers { get; } = new(StringComparer.Ordinal);
        internal void AddStringMember(string entityFullName, StringMember member) {
            if (!StringMembers.TryGetValue(entityFullName, out var list)) StringMembers[entityFullName] = list = new List<StringMember>();
            if (!list.Any(m => string.Equals(m.Name, member.Name, StringComparison.Ordinal))) list.Add(member);
        }
    }

    /// <summary>An owned (<c>OwnsOne</c>/<c>OwnsMany</c>) or complex (<c>ComplexProperty</c>) navigation configured on <paramref name="Owner"/>.</summary>
    internal sealed record OwnedNavigation(string Owner, string Navigation, string Target, bool IsMany, bool IsComplex);

    /// <summary>A member configured by name. <paramref name="Type"/> is the generic argument, when written; <paramref name="Column"/> comes from <c>HasColumnName</c>.</summary>
    internal sealed record StringMember(string Name, string? Type, string? Column);

    internal sealed record KeyConfig(string EntityFullName, IReadOnlyList<string> Properties);

    internal sealed record RelationshipConfig(string PrincipalEntity, string DependentEntity, string? PrincipalNavigation,
        string? DependentNavigation, string? ForeignKey, bool? IsRequired, EntityRelationshipKind Kind, string? ConfiguredBy = "fluent");

    internal sealed record KeyCandidate(string Name, bool IsCollection, IReadOnlyList<string> Attributes);

    internal readonly record struct MappedProperty(string Name, string Type, bool IsPublic,
        bool IsStatic, bool IsCollection, bool IsNullable, string? TargetEntityFullName, SourceLocation? Location, IReadOnlyList<string> Attributes);

    internal sealed class KeyIndex {
        private readonly Dictionary<string, List<string>> _configuredKeys;
        private readonly Dictionary<string, List<string>> _cache = new(StringComparer.Ordinal);
        private readonly HashSet<string> _keyless;
        internal KeyIndex(FluentConfig fluent) {
            _keyless = fluent.Keyless;
            _configuredKeys = fluent.Keys.GroupBy(k => k.EntityFullName, StringComparer.Ordinal).ToDictionary(g => g.Key,
                    g => g.SelectMany(k => k.Properties).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.Ordinal);
        }
        /// <summary>True for <c>[Keyless]</c> or Fluent <c>HasNoKey()</c>.</summary>
        internal bool IsKeyless(string entityFullName, IReadOnlyList<string> classAttributes)
            => _keyless.Contains(entityFullName) || EfAnnotations.HasAttribute(classAttributes, "Keyless");

        /// <summary>Key precedence as EF Core applies it: Fluent <c>HasNoKey</c>/<c>HasKey</c>, then <c>[Keyless]</c>, <c>[PrimaryKey]</c>, <c>[Key]</c>, then the <c>Id</c>/<c>&lt;Entity&gt;Id</c> convention.</summary>
        internal IReadOnlyList<string> Resolve(string entityFullName, string entityName, IReadOnlyList<KeyCandidate> properties, IReadOnlyList<string> classAttributes) {
            if (_cache.TryGetValue(entityFullName, out var cached)) return cached;
            IReadOnlyList<string> selected;
            if (_keyless.Contains(entityFullName)) {
                selected = Array.Empty<string>();
            } else if (_configuredKeys.TryGetValue(entityFullName, out var configured) && configured.Count > 0) {
                selected = configured;
            } else if (EfAnnotations.HasAttribute(classAttributes, "Keyless")) {
                selected = Array.Empty<string>();
            } else if (EfAnnotations.AttributeArguments(classAttributes, "PrimaryKey") is { Count: > 0 } primaryKey) {
                selected = primaryKey;
            } else {
                var annotated = properties.Where(p => EfAnnotations.HasAttribute(p.Attributes, "Key"))
                    .Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (annotated.Count > 0) {
                    selected = annotated;
                } else {
                    var byId = properties.FirstOrDefault(p => string.Equals(p.Name, "Id", StringComparison.OrdinalIgnoreCase) && !p.IsCollection);
                    if (byId is not null) {
                        selected = [byId.Name];
                    } else {
                        var conv = entityName + "Id";
                        var byName = properties.FirstOrDefault(p => string.Equals(p.Name, conv, StringComparison.OrdinalIgnoreCase) && !p.IsCollection);
                        selected = byName is null ? Array.Empty<string>() : [byName.Name];
                    }
                }
            }
            var list = selected.ToList();
            _cache[entityFullName] = list;
            return list;
        }
    }
}
