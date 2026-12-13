using System.Xml.Linq;

namespace CqrsLens;

/// <summary>Loads every project under a root and evaluates the .csproj plus ancestor Directory.Build.props/targets files into <see cref="ProjectInfo"/> values.</summary>
internal static class MsBuildProjectLoader {
    private static readonly char[] ItemSeparators = [';'];
    private static readonly char[] ConstantSeparators = [';', ','];
    internal static List<ProjectInfo> Load(string root) => Load(root, inputs: null);

    /// <summary>What an evaluation read: every MSBuild file, and every build-file probe with its outcome.</summary>
    internal sealed class EvaluationInputs {
        public HashSet<string> Files { get; } = new(PathComparer.Ordinal);
        public HashSet<(string Directory, string FileName, string? Found)> Probes { get; } = new();
    }

    /// <param name="inputs">When set, receives every file the evaluation reads and every build-file probe, so a later scan can tell
    /// whether the evaluation is still current (<see cref="ProjectDiscoveryMemo"/>).</param>
    internal static List<ProjectInfo> Load(string root, EvaluationInputs? inputs) {
        var files = ProjectFileDiscovery.FindProjectFiles(root);
        var fullRoot = Directory.Exists(root) ? Path.GetFullPath(root) : root;
        var byFullPath = new Dictionary<string, ProjectInfo>(PathComparer.Ordinal);
        var buildFileCache = new Dictionary<(string Dir, string FileName), string?>(BuildFileKeyComparer.Instance);
        var docCache = new Dictionary<string, XDocument?>(PathComparer.Ordinal);
        foreach (var file in files) {
            var projectDir = Path.GetDirectoryName(file) ?? fullRoot;
            var info = new ProjectInfo { Name = Path.GetFileNameWithoutExtension(file), FilePath = file, DirectoryPath = projectDir, };
            var hierarchyDirs = GetHierarchyDirectories(fullRoot, projectDir);
            foreach (var dir in hierarchyDirs) {
                if (FindBuildFileCached(dir, "Directory.Build.props", buildFileCache, inputs) is { } propsPath)
                    EvaluateMsBuildFile(propsPath, info, isCsproj: false, docCache, inputs);
            }
            EvaluateMsBuildFile(file, info, isCsproj: true, docCache, inputs);
            foreach (var dir in hierarchyDirs) {
                if (FindBuildFileCached(dir, "Directory.Build.targets", buildFileCache, inputs) is { } targetsPath)
                    EvaluateMsBuildFile(targetsPath, info, isCsproj: false, docCache, inputs);
            }
            if (FindBuildFileCached(projectDir, "packages.config", buildFileCache, inputs) is { } packagesConfigPath)
                EvaluatePackagesConfig(packagesConfigPath, info, docCache, inputs);
            info.PackageReferences.Sort(StringComparer.OrdinalIgnoreCase);
            byFullPath[Path.GetFullPath(file)] = info;
        }
        ResolveReferences(byFullPath);
        return byFullPath.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }
    private static List<string> GetHierarchyDirectories(string fullRoot, string projectDir) {
        var dirs = new List<string>();
        try {
            var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullRoot));
            var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir));
            while (!string.IsNullOrEmpty(current)) {
                dirs.Add(current);
                if (string.Equals(current, rootPath, StringComparison.OrdinalIgnoreCase)) break;
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase) ||
                    !parent.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
        } catch { if (dirs.Count == 0) dirs.Add(projectDir); }
        dirs.Reverse();
        return dirs;
    }
    private static string? FindBuildFileCached(string directory, string fileName, Dictionary<(string Dir, string FileName), string?> cache,
        EvaluationInputs? inputs) {
        var key = (directory, fileName);
        if (cache.TryGetValue(key, out var cached)) return cached;
        var resolved = FindBuildFile(directory, fileName);
        cache[key] = resolved;
        inputs?.Probes.Add((directory, fileName, resolved));
        return resolved;
    }
    internal static string? FindBuildFile(string directory, string fileName) {
        try {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate)) return candidate;
            return Directory.EnumerateFiles(directory).FirstOrDefault(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
        } catch { return null; }
    }
    private static XDocument? LoadDocumentCached(string xmlPath, Dictionary<string, XDocument?>? docCache, EvaluationInputs? inputs) {
        inputs?.Files.Add(xmlPath);
        if (docCache is not null && docCache.TryGetValue(xmlPath, out var cached)) return cached;
        XDocument? loaded = null;
        try {
            loaded = SafeXmlLoader.LoadDocument(xmlPath);
        } catch { loaded = null; }
        if (docCache is not null) docCache[xmlPath] = loaded;
        return loaded;
    }
    private static void EvaluateMsBuildFile(string xmlPath, ProjectInfo info, bool isCsproj, Dictionary<string, XDocument?>? docCache,
        EvaluationInputs? inputs) {
        try {
            var doc = LoadDocumentCached(xmlPath, docCache, inputs);
            if (doc is null) return;
            var xmlDir = Path.GetDirectoryName(xmlPath) ?? info.DirectoryPath;
            if (isCsproj && doc.Root is { } rootEl) {
                AppendSdk(info, rootEl.Attribute("Sdk")?.Value?.Trim());
                info.IsLegacyFormat = rootEl.Name.NamespaceName.EndsWith("/developer/msbuild/2003", StringComparison.OrdinalIgnoreCase) &&
                                      rootEl.Attribute("Sdk") is null;
            }
            foreach (var el in doc.Descendants()) {
                switch (el.Name.LocalName) {
                    case "Sdk": {
                        if (isCsproj) AppendSdk(info, el.Attribute("Name")?.Value?.Trim());
                        break;
                    }
                    case "Import": {
                        if (isCsproj) AppendSdk(info, el.Attribute("Sdk")?.Value?.Trim());
                        break;
                    }
                    case "OutputType": {
                        var val = el.Value.Trim();
                        if (!string.IsNullOrWhiteSpace(val) && !val.Contains('$', StringComparison.Ordinal)) info.OutputType = val;
                        break;
                    }
                    case "TargetFramework":
                    case "TargetFrameworks": {
                        foreach (var tfm in el.Value.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                            if (!string.IsNullOrWhiteSpace(tfm) && !tfm.Contains('$', StringComparison.Ordinal) &&
                                !info.TargetFrameworks.Contains(tfm, StringComparer.OrdinalIgnoreCase)) { info.TargetFrameworks.Add(tfm); }
                        }
                        break;
                    }
                    case "TargetFrameworkVersion": {
                        if (NormalizeTargetFrameworkVersion(el.Value) is { } tfm && !info.TargetFrameworks.Contains(tfm, StringComparer.OrdinalIgnoreCase)) {
                            info.TargetFrameworks.Add(tfm);
                        }
                        break;
                    }
                    case "ImplicitUsings": {
                        var val = el.Value.Trim();
                        if (string.Equals(val, "enable", StringComparison.OrdinalIgnoreCase) || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase))
                        {
                            info.ImplicitUsings = true;
                        } else if (string.Equals(val, "disable", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) { info.ImplicitUsings = false; }
                        break;
                    }
                    case "ProjectReference": {
                        var rawAttr = el.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(rawAttr)) break;
                        var condition = CombineConditions(el);
                        foreach (var raw in rawAttr.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                            if (string.IsNullOrWhiteSpace(raw)) continue;
                            var effectiveInclude = isCsproj || SolutionDirectoryReferences.UsesProperty(raw)
                                ? raw : ResolveRelativeInclude(xmlDir, raw, info.DirectoryPath);
                            if (condition is not null) {
                                var conditional = new ConditionalProjectReference(effectiveInclude, condition);
                                if (!info.ConditionalReferences.Contains(conditional)) info.ConditionalReferences.Add(conditional);
                            } else { info.ReferenceIncludes.Add(effectiveInclude); }
                        }
                        break;
                    }
                    case "DefineConstants": {
                        // CqrsLens models the default Debug build, so Release-only groups do not contribute symbols.
                        var condition = string.Join(" ", el.AncestorsAndSelf().Select(a => a.Attribute("Condition")?.Value ?? ""));
                        if (condition.Contains("Release", StringComparison.OrdinalIgnoreCase)) break;
                        foreach (var constant in el.Value.Split(ConstantSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                            if (constant.Contains('$', StringComparison.Ordinal) || constant.Contains('(', StringComparison.Ordinal)) continue;
                            if (!info.DefineConstants.Contains(constant, StringComparer.Ordinal)) info.DefineConstants.Add(constant);
                        }
                        break;
                    }
                    case "AssemblyName": {
                        if (el.Parent?.Name.LocalName == "PropertyGroup" && SubstituteNameProperties(el.Value, info, xmlDir) is { } name) info.AssemblyName = name;
                        break;
                    }
                    case "PackageId": {
                        if (el.Parent?.Name.LocalName == "PropertyGroup" && SubstituteNameProperties(el.Value, info, xmlDir) is { } id) info.PackageId = id;
                        break;
                    }
                    case "Protobuf": {
                        AddProtobufItems(info, el, xmlDir);
                        break;
                    }
                    case "EnableDefaultCompileItems": {
                        if (string.Equals(el.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase)) info.EnableDefaultCompileItems = false;
                        else if (string.Equals(el.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase)) info.EnableDefaultCompileItems = true;
                        break;
                    }
                    case "Compile": {
                        // Relative item paths resolve against the project directory, also when written in Directory.Build.props.
                        AddCompileItems(info, el.Attribute("Include")?.Value, info.CompileIncludes);
                        AddCompileItems(info, el.Attribute("Remove")?.Value, info.CompileRemoves);
                        break;
                    }
                    case "PackageReference": {
                        var removedAttr = el.Attribute("Remove")?.Value;
                        if (!string.IsNullOrWhiteSpace(removedAttr)) {
                            foreach (var removed in removedAttr.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                                if (!string.IsNullOrWhiteSpace(removed)) {
                                    info.PackageReferences.RemoveAll(p => string.Equals(p, removed, StringComparison.OrdinalIgnoreCase));
                                }
                            }
                        }
                        var pkgAttr = el.Attribute("Include")?.Value;
                        if (!string.IsNullOrWhiteSpace(pkgAttr)) {
                            foreach (var pkg in pkgAttr.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                                if (!string.IsNullOrWhiteSpace(pkg) && !info.PackageReferences.Contains(pkg, StringComparer.OrdinalIgnoreCase)) {
                                    info.PackageReferences.Add(pkg);
                                }
                            }
                        }
                        break;
                    }
                    case "Using": {
                        var removedAttr = el.Attribute("Remove")?.Value;
                        if (!string.IsNullOrWhiteSpace(removedAttr)) {
                            foreach (var removed in removedAttr.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                                var normalizedRemove = StripGlobalPrefix(removed);
                                if (normalizedRemove.Length > 0 && !normalizedRemove.Contains('$', StringComparison.Ordinal)) {
                                    info.ProjectUsings.RemoveAll(u => string.Equals(u.Target, normalizedRemove, StringComparison.Ordinal));
                                }
                            }
                        }
                        var rawInclude = el.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(rawInclude)) break;
                        var rawAlias = (el.Attribute("Alias")?.Value ?? el.Elements().FirstOrDefault(e => e.Name.LocalName == "Alias")?.Value)
                            ?.Trim();
                        var alias = string.IsNullOrEmpty(rawAlias) ? null : rawAlias;
                        var rawStatic = (el.Attribute("Static")?.Value ?? el.Elements().FirstOrDefault(e => e.Name.LocalName == "Static")?.Value)
                            ?.Trim();
                        var isStatic = string.Equals(rawStatic, "true", StringComparison.OrdinalIgnoreCase);
                        foreach (var rawTarget in rawInclude.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                            var target = StripGlobalPrefix(rawTarget);
                            if (target.Length == 0 || target.Contains('$', StringComparison.Ordinal)) continue;
                            var directive = new UsingDirective(target, alias, IsStatic: isStatic, IsGlobal: true);
                            if (alias is not null) { info.ProjectUsings.RemoveAll(u => string.Equals(u.Alias, alias, StringComparison.Ordinal)); }
                            if (!info.ProjectUsings.Contains(directive)) info.ProjectUsings.Add(directive);
                        }
                        break;
                    }
                }
            }
        } catch {
            // A malformed MSBuild file should not abort the scan.
        }
    }
    private static void EvaluatePackagesConfig(string xmlPath, ProjectInfo info, Dictionary<string, XDocument?>? docCache, EvaluationInputs? inputs) {
        try {
            var doc = LoadDocumentCached(xmlPath, docCache, inputs);
            if (doc is null) return;
            foreach (var el in doc.Descendants()) {
                if (!string.Equals(el.Name.LocalName, "package", StringComparison.Ordinal)) continue;
                var pkg = el.Attribute("id")?.Value?.Trim();
                if (!string.IsNullOrWhiteSpace(pkg) && !info.PackageReferences.Contains(pkg, StringComparer.OrdinalIgnoreCase)) {
                    info.PackageReferences.Add(pkg);
                }
            }
        } catch {
            // A malformed packages.config should not abort the scan.
        }
    }
    private static string? NormalizeTargetFrameworkVersion(string raw) {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Contains('$', StringComparison.Ordinal)) return null;
        if (trimmed.Length >= 2 && (trimmed[0] is 'v' or 'V') && char.IsDigit(trimmed[1])) {
            var numeric = trimmed[1..];
            var valid = true;
            foreach (var ch in numeric) {
                if (!char.IsDigit(ch) && ch != '.') { valid = false; break; }
            }
            if (valid) return "net" + numeric.Replace(".", string.Empty, StringComparison.Ordinal);
        }
        return trimmed;
    }
    private static void AddCompileItems(ProjectInfo info, string? rawItems, List<string> target) {
        if (string.IsNullOrWhiteSpace(rawItems) || rawItems.Contains('$', StringComparison.Ordinal)) return;
        foreach (var raw in rawItems.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (!raw.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !raw.EndsWith('*')) continue;
            var absolute = CompileItemOwnership.NormalizeAbsolute(info.DirectoryPath, raw);
            if (absolute is not null && !target.Contains(absolute, StringComparer.OrdinalIgnoreCase)) target.Add(absolute);
        }
    }
    /// <summary>
    /// The literal value of a name-like property after substituting <c>$(MSBuildProjectName)</c>, <c>$(AssemblyName)</c> and
    /// <c>$(MSBuildThisFileDirectory)</c>; null when anything else is still unevaluated, so a guess is never stored.
    /// </summary>
    internal static string? SubstituteNameProperties(string raw, ProjectInfo info, string xmlDir) {
        var projectName = Path.GetFileNameWithoutExtension(info.FilePath);
        var value = raw.Trim()
            .Replace("$(MSBuildProjectName)", projectName, StringComparison.OrdinalIgnoreCase)
            .Replace("$(AssemblyName)", info.AssemblyName ?? projectName, StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildThisFileDirectory)", xmlDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        return value.Length == 0 || value.Contains('$', StringComparison.Ordinal) ? null : value;
    }
    private static void AddProtobufItems(ProjectInfo info, XElement el, string xmlDir) {
        var rawItems = el.Attribute("Include")?.Value;
        if (string.IsNullOrWhiteSpace(rawItems)) return;
        var services = (el.Attribute("GrpcServices")?.Value ?? el.Elements().FirstOrDefault(e => e.Name.LocalName == "GrpcServices")?.Value)?.Trim();
        services = services switch {
            null or "" => "Both",
            _ when services.Equals("Server", StringComparison.OrdinalIgnoreCase) => "Server",
            _ when services.Equals("Client", StringComparison.OrdinalIgnoreCase) => "Client",
            _ when services.Equals("None", StringComparison.OrdinalIgnoreCase) => "None",
            _ when services.Equals("Both", StringComparison.OrdinalIgnoreCase) => "Both",
            _ => null, // an MSBuild expression: no claim either way
        };
        if (services is null) return;
        foreach (var raw in rawItems.Split(ItemSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            // Item paths are relative to the project directory, also when the item is written in an imported file.
            if (SubstituteNameProperties(raw, info, xmlDir) is not { } path || path.Contains('*', StringComparison.Ordinal) ||
                !path.EndsWith(".proto", StringComparison.OrdinalIgnoreCase)) continue;
            string full;
            try { full = Path.GetFullPath(Path.Combine(info.DirectoryPath, path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar))); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            var item = new ProtobufItem(full.Replace('\\', '/'), services);
            info.ProtobufItems.RemoveAll(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase));
            info.ProtobufItems.Add(item);
        }
    }
    private static string StripGlobalPrefix(string value) => value.StartsWith("global::", StringComparison.Ordinal) ? value[8..].Trim() : value;
    private static string ResolveRelativeInclude(string xmlDir, string rawInclude, string projectDir) {
        try {
            var normalized = rawInclude.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var fullTarget = Path.GetFullPath(Path.Combine(xmlDir, normalized));
            return Path.GetRelativePath(projectDir, fullTarget);
        } catch { return rawInclude; }
    }
    private static string? CombineConditions(XElement el) {
        var parts = new List<string>();
        foreach (var ancestor in el.Ancestors().Where(a => a.Name.LocalName is "ItemGroup" or "When").Reverse()) {
            var condition = ancestor.Attribute("Condition")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(condition)) parts.Add(condition);
        }
        var selfCondition = el.Attribute("Condition")?.Value?.Trim();
        if (!string.IsNullOrWhiteSpace(selfCondition)) parts.Add(selfCondition);
        return parts.Count == 0 ? null : string.Join(" && ", parts);
    }
    private static void AppendSdk(ProjectInfo info, string? rawSdk) {
        if (string.IsNullOrWhiteSpace(rawSdk)) return;
        foreach (var part in rawSdk.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (part.Contains('$', StringComparison.Ordinal)) continue;
            if (string.IsNullOrEmpty(info.Sdk)) { info.Sdk = part; continue; }
            var existing = info.Sdk.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!existing.Contains(part, StringComparer.OrdinalIgnoreCase))
                info.Sdk = $"{info.Sdk};{part}";
        }
    }

    private sealed class BuildFileKeyComparer : IEqualityComparer<(string Dir, string FileName)> {
        public static readonly BuildFileKeyComparer Instance = new();
        public bool Equals((string Dir, string FileName) x, (string Dir, string FileName) y) => PathComparer.Ordinal.Equals(x.Dir, y.Dir) &&
               string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode((string Dir, string FileName) obj) => HashCode.Combine(
                PathComparer.Ordinal.GetHashCode(obj.Dir), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName));
    }
    internal static void ResolveReferences(IReadOnlyDictionary<string, ProjectInfo> projectsByFullPath) {
        foreach (var info in projectsByFullPath.Values) {
            foreach (var include in info.ReferenceIncludes) {
                if (ResolveProjectReference(info, include) is { } targetPath && projectsByFullPath.TryGetValue(targetPath, out var target) &&
                    !info.ReferenceNames.Contains(target.Name)) { info.ReferenceNames.Add(target.Name); }
            }
            info.ReferenceNames.Sort(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < info.ConditionalReferences.Count; i++) {
                var conditional = info.ConditionalReferences[i];
                if (ResolveProjectReference(info, conditional.Include) is { } targetPath && projectsByFullPath.TryGetValue(targetPath, out var target)) {
                    info.ConditionalReferences[i] = conditional with { ResolvedProjectName = target.Name };
                }
            }
        }
    }
    internal static string? ResolveProjectReference(ProjectInfo project, string include) =>
        SolutionDirectoryReferences.UsesProperty(include) ? project.SolutionReferencePaths?.GetValueOrDefault(include)
            : ResolvePath(project.DirectoryPath, include);

    internal static string? ResolvePath(string projectDirectory, string include) {
        try {
            var normalized = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            return Path.GetFullPath(Path.Combine(projectDirectory, normalized));
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }
    internal static List<string> ReadIncludes(string csprojPath) {
        var includes = new List<string>();
        try {
            var doc = SafeXmlLoader.LoadDocument(csprojPath);
            foreach (var el in doc.Descendants().Where(e => e.Name.LocalName == "ProjectReference")) {
                var value = el.Attribute("Include")?.Value ?? el.Attribute("Update")?.Value;
                if (!string.IsNullOrWhiteSpace(value)) includes.Add(value.Trim());
            }
        } catch {
            // A malformed .csproj should not kill the scan; it just yields no references.
        }
        return includes;
    }
}
