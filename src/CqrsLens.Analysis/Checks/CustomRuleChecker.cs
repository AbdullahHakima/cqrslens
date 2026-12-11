namespace CqrsLens;

/// <summary>
/// Evaluates the user-defined <c>architectureRules</c> from .cqrslens.json. Dependency rules read the project-reference
/// graph, evaluated PackageReferences and written <c>using</c> directives; convention rules read the discovered shapes.
/// Everything comes from the shared source workspace and project model, so text and Roslyn modes agree by construction.
/// </summary>
internal static class CustomRuleChecker {
    internal static List<CheckFinding> Run(AnalysisResult result,
        IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> files, IReadOnlyList<ArchitectureRule> rules) {
        var findings = new List<CheckFinding>();
        if (rules.Count == 0) return findings;
        var projectsByName = result.Projects.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        List<FileUsings>? usings = null;
        foreach (var rule in rules) {
            if (rule.Kind == ArchitectureRuleKind.Convention) { CheckConvention(result, rule, projectsByName, findings); continue; }
            usings ??= CollectUsings(files);
            CheckDependencies(result, rule, projectsByName, usings, findings);
        }
        return findings;
    }

    private sealed record Shape(string Label, string Name, string Namespace, string FullName, string? ProjectName, SourceLocation? Location);

    private static IEnumerable<Shape> Shapes(AnalysisResult result, RuleTypeSet types) => types switch {
        RuleTypeSet.Requests => result.Requests.Select(r => new Shape("Request", r.Name, r.Namespace, r.FullName, r.ProjectName, r.Location)),
        RuleTypeSet.Commands => result.Requests.Where(r => r.Kind == "Command").Select(r => new Shape("Command", r.Name, r.Namespace, r.FullName, r.ProjectName, r.Location)),
        RuleTypeSet.Queries => result.Requests.Where(r => r.Kind == "Query").Select(r => new Shape("Query", r.Name, r.Namespace, r.FullName, r.ProjectName, r.Location)),
        RuleTypeSet.Handlers => result.Handlers.Select(h => new Shape("Handler", h.Name, h.Namespace, h.FullName, h.ProjectName, h.Location)),
        RuleTypeSet.Notifications => result.Notifications.Select(n => new Shape("Notification", n.Name, n.Namespace, n.FullName, n.ProjectName, n.Location)),
        RuleTypeSet.NotificationHandlers => result.NotificationHandlers.Select(h => new Shape("Notification handler", h.Name, h.Namespace, h.FullName, h.ProjectName, h.Location)),
        RuleTypeSet.Validators => result.Validators.Select(v => new Shape("Validator", v.Name, v.Namespace, v.FullName, v.ProjectName, v.Location)),
        RuleTypeSet.DbContexts => result.DbContexts.Select(d => new Shape("DbContext", d.Name, d.Namespace, d.FullName, d.ProjectName, d.Location)),
        _ => [],
    };

    private static void CheckConvention(AnalysisResult result, ArchitectureRule rule, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName,
        List<CheckFinding> findings) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shape in Shapes(result, rule.Types!.Value).OrderBy(s => s.FullName, StringComparer.Ordinal)) {
            if (!seen.Add(shape.FullName + "\u001f" + shape.Location?.File) || !InScope(shape, rule.In, projectsByName)) continue;
            var problems = new List<string>(2);
            if (rule.NameMatches is { } name && !name.IsMatch(shape.Name, ignoreCase: false)) problems.Add($"its name does not match `{name}`");
            if (rule.NamespaceMatches is { } ns && !ns.IsMatch(shape.Namespace, ignoreCase: false))
                problems.Add($"its namespace `{(shape.Namespace.Length == 0 ? "(global)" : shape.Namespace)}` does not match `{ns}`");
            if (problems.Count == 0) continue;
            findings.Add(new CheckFinding(rule.Severity, rule.Id, Describe(rule, $"{shape.Label} `{shape.FullName}`: {string.Join(" and ", problems)}."),
                Target: shape.FullName, Location: shape.Location, ProjectName: shape.ProjectName));
        }
    }

    private static bool InScope(Shape shape, IReadOnlyList<RuleSelector> scope, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName) {
        if (scope.Count == 0) return true;
        var projects = shape.ProjectName is not null && projectsByName.TryGetValue(shape.ProjectName, out var found) ? found : [];
        return scope.Any(s => s.Kind == RuleSelectorKind.Namespace
            ? s.Pattern.IsMatch(shape.Namespace, ignoreCase: false)
            : projects.Count > 0 && projects.All(p => MatchesProject(p, s)));
    }

    private sealed record FileUsings(SourceFile File, IReadOnlyList<string> DeclaredNamespaces, IReadOnlyList<(string Target, int Index)> Usings);

    private static List<FileUsings> CollectUsings(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> files) {
        var list = new List<FileUsings>(files.Count);
        foreach (var (file, scan, mask) in files) {
            var found = new List<(string, int)>();
            foreach (System.Text.RegularExpressions.Match match in SourceFileScanner.UsingRegex().Matches(file.Code)) {
                if (!mask.IsCode(match.Index)) continue;
                var target = match.Groups["target"].Value.Trim();
                if (target.StartsWith("global::", StringComparison.Ordinal)) target = target[8..];
                var generic = target.IndexOf('<');
                found.Add((generic > 0 ? target[..generic].TrimEnd() : target, match.Groups["target"].Index));
            }
            var namespaces = scan.Classes.Select(c => c.Namespace).Concat(scan.InterfaceDecls.Select(i => i.Namespace)).Append(scan.Namespace)
                .Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToList();
            list.Add(new FileUsings(file, namespaces, found));
        }
        return list;
    }

    private static bool MatchesProject(ProjectInfo project, RuleSelector selector) => selector.Kind switch {
        RuleSelectorKind.Layer => selector.Pattern.IsMatch(project.Layer, ignoreCase: true),
        RuleSelectorKind.Project => selector.Pattern.IsMatch(project.Name, ignoreCase: true),
        _ => false,
    };

    private static string Describe(ArchitectureRule rule, string message) =>
        rule.Because is null ? message : $"{message} Reason: {rule.Because}";

    private static void CheckDependencies(AnalysisResult result, ArchitectureRule rule, IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName,
        IReadOnlyList<FileUsings> usings, List<CheckFinding> findings) {
        var projectFrom = rule.From.Where(s => s.Kind is RuleSelectorKind.Layer or RuleSelectorKind.Project).ToList();
        var namespaceFrom = rule.From.Where(s => s.Kind == RuleSelectorKind.Namespace).ToList();
        var projectTargets = rule.MustNotDependOn.Where(s => s.Kind is RuleSelectorKind.Layer or RuleSelectorKind.Project).ToList();
        var packageTargets = rule.MustNotDependOn.Where(s => s.Kind == RuleSelectorKind.Package).ToList();
        var namespaceTargets = rule.MustNotDependOn.Where(s => s.Kind == RuleSelectorKind.Namespace).ToList();

        foreach (var source in result.Projects.Where(p => projectFrom.Any(s => MatchesProject(p, s))).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)) {
            var reached = Reachable(source, projectsByName, rule.Transitive);
            foreach (var (target, path) in reached) {
                if (ReferenceEquals(target, source) || !projectTargets.Any(s => MatchesProject(target, s))) continue;
                findings.Add(new CheckFinding(rule.Severity, rule.Id,
                    Describe(rule, $"Project `{source.Name}` ({source.Layer}) depends on project `{target.Name}` ({target.Layer}) via {string.Join(" -> ", path)}."),
                    Target: $"{source.Name} -> {target.Name}", Location: SourceLocation.FromLine(source.FilePath, result.RootPath, 1, 1), ProjectName: source.Name));
            }
            var reportedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (owner, path) in reached) {
                foreach (var package in owner.PackageReferences.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
                    if (!packageTargets.Any(s => s.Pattern.IsMatch(package, ignoreCase: true)) || !reportedPackages.Add(package)) continue;
                    var via = ReferenceEquals(owner, source) ? "directly" : $"through {string.Join(" -> ", path)}";
                    findings.Add(new CheckFinding(rule.Severity, rule.Id,
                        Describe(rule, $"Project `{source.Name}` ({source.Layer}) references package `{package}` {via}."),
                        Target: $"{source.Name} -> package:{package}", Location: SourceLocation.FromLine(source.FilePath, result.RootPath, 1, 1), ProjectName: source.Name));
                }
            }
            if (namespaceTargets.Count == 0) continue;
            foreach (var directive in source.ProjectUsings.Select(u => u.Target).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
                if (!namespaceTargets.Any(s => s.Pattern.IsMatch(directive, ignoreCase: false))) continue;
                findings.Add(new CheckFinding(rule.Severity, rule.Id,
                    Describe(rule, $"Project `{source.Name}` ({source.Layer}) imports `{directive}` through a project-level <Using>."),
                    Target: $"{source.Name} -> namespace:{directive}", Location: SourceLocation.FromLine(source.FilePath, result.RootPath, 1, 1), ProjectName: source.Name));
            }
            foreach (var file in usings.Where(f => string.Equals(f.File.ProjectName, source.Name, StringComparison.OrdinalIgnoreCase)))
                ReportUsings(result, rule, file, namespaceTargets, $"Project `{source.Name}` ({source.Layer})", source.Name, findings);
        }

        if (namespaceFrom.Count == 0) return;
        foreach (var file in usings) {
            var declared = file.DeclaredNamespaces.FirstOrDefault(n => namespaceFrom.Any(s => s.Pattern.IsMatch(n, ignoreCase: false)));
            if (declared is null) continue;
            ReportUsings(result, rule, file, namespaceTargets, $"Namespace `{declared}`", declared, findings,
                ownZone: directive => namespaceFrom.Any(s => s.Pattern.IsMatch(directive, ignoreCase: false)));
        }
    }

    private static void ReportUsings(AnalysisResult result, ArchitectureRule rule, FileUsings file, IReadOnlyList<RuleSelector> targets,
        string subject, string targetPrefix, List<CheckFinding> findings, Func<string, bool>? ownZone = null) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (directive, index) in file.Usings) {
            if (ownZone?.Invoke(directive) == true) continue;
            if (!targets.Any(s => s.Pattern.IsMatch(directive, ignoreCase: false)) || !seen.Add(directive)) continue;
            findings.Add(new CheckFinding(rule.Severity, rule.Id, Describe(rule, $"{subject} imports `{directive}`."),
                Target: $"{targetPrefix} -> namespace:{directive}", Location: SourceLocation.Create(file.File.Path, result.RootPath, file.File.Code, index),
                ProjectName: file.File.ProjectName));
        }
    }

    /// <summary>Breadth-first walk of unique-name project references; each reached project carries its shortest path. Includes the source itself.</summary>
    private static List<(ProjectInfo Project, IReadOnlyList<string> Path)> Reachable(ProjectInfo source,
        IReadOnlyDictionary<string, List<ProjectInfo>> projectsByName, bool transitive) {
        var reached = new List<(ProjectInfo, IReadOnlyList<string>)> { (source, new[] { source.Name }) };
        var visited = new HashSet<ProjectInfo>(ReferenceEqualityComparer.Instance) { source };
        var queue = new Queue<(ProjectInfo Project, List<string> Path)>();
        queue.Enqueue((source, [source.Name]));
        while (queue.Count > 0) {
            var (current, path) = queue.Dequeue();
            if (!transitive && !ReferenceEquals(current, source)) continue;
            foreach (var reference in current.ReferenceNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase)) {
                if (!projectsByName.TryGetValue(reference, out var candidates) || candidates.Count != 1 || !visited.Add(candidates[0])) continue;
                var next = new List<string>(path) { candidates[0].Name };
                reached.Add((candidates[0], next));
                queue.Enqueue((candidates[0], next));
            }
        }
        return reached;
    }
}
