using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Links requests, notifications, handlers, validators and pipeline behavior registrations.</summary>
internal static partial class ShapeLinker {
    public static void Link(AnalysisResult result) { LinkRequests(result); LinkNotifications(result); }
    internal static void ResolveBehaviorRegistrations(SourceWorkspace workspace, AnalysisResult result) {
        if (result.Behaviors.Count == 0) return;
        var regexes = new[] {
            DirectDiRegex(), DirectDiGenericRegex(), MediatRTwoArgRegex(), MediatROpenRegex(), MediatROneArgGenericRegex(), MediatRTwoArgGenericRegex(),
        };
        var registrations = new List<BehaviorReg>();
        foreach (var parsed in workspace.ParsedFiles.OrderBy(f => f.File.Path, StringComparer.Ordinal)) {
            var file = parsed.File;
            if (file.Code.Length == 0 || file.Code.IndexOf("Behavior", StringComparison.Ordinal) < 0) continue;
            var mask = parsed.Mask ?? SourceMask.Build(file.Code);
            var found = new List<(int Index, string Name)>();
            foreach (var regex in regexes) CollectBehaviorMatches(regex, file.Code, mask, found);
            foreach (var (index, name) in found.Distinct().OrderBy(f => f.Index)) {
                registrations.Add(new BehaviorReg(
                    file.Path, file.ProjectName, name, index, LineOf(file.Code, index), EnclosingBlockStart(file.Code, mask, index)));
            }
        }
        if (registrations.Count == 0) return;
        var sites = new Dictionary<(string File, int Block), (string Label, List<BehaviorReg> Regs)>();
        foreach (var group in registrations.GroupBy(r => (r.File, r.Block)).OrderBy(g => g.Key.File, StringComparer.Ordinal).ThenBy(g => g.Key.Block)) {
            var ordered = group.OrderBy(r => r.Index).ToList();
            var min = ordered.Min(r => r.Line);
            var max = ordered.Max(r => r.Line);
            var rel = Path.GetRelativePath(result.RootPath, group.Key.File).Replace(Path.DirectorySeparatorChar, '/');
            sites[group.Key] = (min == max ? $"{rel}:{min}" : $"{rel}:{min}-{max}", ordered);
        }
        foreach (var behavior in result.Behaviors) {
            var matches = registrations.Where(r => r.Name == behavior.Name).ToList();
            if (matches.Count == 0) continue;
            var candidates = matches.Select(m => m.ProjectName).Distinct(StringComparer.Ordinal).Count() > 1
                ? matches.Where(m => m.ProjectName == behavior.ProjectName).ToList() : matches;
            if (candidates.Count == 0) continue;
            var candidateSites = candidates.Select(c => (c.File, c.Block)).Distinct().ToList();
            if (candidateSites.Count != 1) continue;
            var site = sites[candidateSites[0]];
            var ordinal = site.Regs.FindIndex(r => r.Name == behavior.Name);
            if (ordinal < 0) continue;
            behavior.RegistrationOrder = ordinal + 1;
            behavior.RegistrationSite = site.Label;
        }
    }
    private static void LinkRequests(AnalysisResult result) {
        if (result.NonConcreteRequestNames.Count > 0 && result.Handlers.Count > 0) {
            var concrete = result.Requests.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            result.Handlers.RemoveAll(h => result.NonConcreteRequestNames.Contains(h.RequestName) && !concrete.Contains(h.RequestName));
        }
        var index = new LinkIndex<CqrsRequest>(result.Requests, r => r.FullName, r => r.Name, r => r.ProjectName);
        foreach (var h in result.Handlers.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)) {
            var req = index.Resolve(h.RequestName, h.RequestNamespace, h.Namespace, h.ImportedNamespaces,
                h.ProjectName, h.ContainingTypes, h.RequestFullNameHint);
            if (req is null) {
                RecordAmbiguous(result, "Handler", h.FullName, h.RequestName, h.Location, h.ProjectName,
                    index.SimpleMatches(h.RequestName).Select(m => m.FullName).ToList());
                continue;
            }
            h.RequestNamespace = req.Namespace;
            if (!req.Handlers.Contains(h.FullName)) req.Handlers.Add(h.FullName);
        }
        foreach (var v in result.Validators.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)) {
            var req = index.Resolve(v.TargetType, v.TargetNamespace, v.Namespace, v.ImportedNamespaces, v.ProjectName, v.ContainingTypes, v.TargetFullNameHint);
            if (req is null) {
                RecordAmbiguous(result, "Validator", v.FullName, v.TargetType, v.Location, v.ProjectName,
                    index.SimpleMatches(v.TargetType).Select(m => m.FullName).ToList());
                continue;
            }
            v.TargetNamespace = req.Namespace;
            if (!req.Validators.Contains(v.FullName)) req.Validators.Add(v.FullName);
        }
        foreach (var r in result.Requests) { r.Handlers.Sort(StringComparer.OrdinalIgnoreCase); r.Validators.Sort(StringComparer.OrdinalIgnoreCase); }
        result.Requests.Sort(static (a, b) => {
            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.FullName, b.FullName, StringComparison.Ordinal);
        });
    }
    private static void LinkNotifications(AnalysisResult result) {
        var declared = result.Notifications.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        bool IsCatchAll(NotificationHandlerInfo h) => h.NotificationName is "INotification" or "IAsyncNotification" && !declared.Contains(h.NotificationName);
        if (result.NotificationHandlers.Count > 0) {
            var known = new HashSet<string>(declared, StringComparer.Ordinal);
            var materialized = new List<CqrsNotification>();
            // Source order, not scanner order, picks the representative handler, so both scanner modes agree.
            foreach (var h in result.NotificationHandlers.OrderBy(h => h.Location?.File, StringComparer.Ordinal).ThenBy(h => h.Location?.Line)) {
                // INotificationHandler<INotification> subscribes to every notification; it is not a notification type of its own.
                if (IsCatchAll(h)) continue;
                if (!string.IsNullOrEmpty(h.NotificationName) && known.Add(h.NotificationName)) {
                    materialized.Add(new CqrsNotification {
                        Name = h.NotificationName, Namespace = h.NotificationNamespace ?? h.Namespace, ProjectName = h.ProjectName, Location = h.Location,
                    });
                }
            }
            result.Notifications.AddRange(materialized);
        }
        var index = new LinkIndex<CqrsNotification>(result.Notifications, n => n.FullName, n => n.Name, n => n.ProjectName);
        foreach (var h in result.NotificationHandlers.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)) {
            if (IsCatchAll(h)) continue;
            var notif = index.Resolve(h.NotificationName, h.NotificationNamespace, h.Namespace, h.ImportedNamespaces,
                h.ProjectName, h.ContainingTypes, h.NotificationFullNameHint);
            if (notif is null) {
                RecordAmbiguous(result, "NotificationHandler", h.FullName, h.NotificationName, h.Location, h.ProjectName,
                    index.SimpleMatches(h.NotificationName).Select(m => m.FullName).ToList());
                continue;
            }
            h.NotificationNamespace ??= notif.Namespace;
            if (!notif.Handlers.Contains(h.FullName)) notif.Handlers.Add(h.FullName);
        }
        foreach (var n in result.Notifications) n.Handlers.Sort(StringComparer.OrdinalIgnoreCase);
        result.Notifications.Sort(static (a, b) => {
            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : string.Compare(a.FullName, b.FullName, StringComparison.Ordinal);
        });
    }
    private static void RecordAmbiguous(AnalysisResult result, string ownerKind, string owner,
        string target, SourceLocation? location, string? project, IReadOnlyList<string> candidates) {
        if (candidates.Count < 2) return;
        var names = string.Join(", ", candidates.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.AmbiguousLinkCode,
            AnalysisDiagnosticSeverity.Warning, $"{ownerKind} `{owner}` targets `{target}`, which matches {candidates.Count} " +
            $"{(ownerKind == "NotificationHandler" ? "notifications" : "requests")} ({names}); " + "the link was omitted.", location, project));
    }

    [GeneratedRegex(
        @"\bAdd(?:Transient|Scoped|Singleton)\s*\(\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*IPipelineBehavior\s*<(?:[^<>]|<[^<>]*>)*>\s*\)\s*,\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*\)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectDiRegex();

    [GeneratedRegex(
        @"\bAdd(?:Transient|Scoped|Singleton)\s*<\s*(?:global::)?(?:[A-Za-z_]\w*\.)*IPipelineBehavior\s*<(?:[^<>]|<[^<>]*>)*>\s*,\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*>",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex DirectDiGenericRegex();

    [GeneratedRegex(
        @"\bAdd(?:Open)?Behavior\s*\(\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*[A-Za-z_]\w*(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*\)\s*,\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*\)",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MediatRTwoArgRegex();

    [GeneratedRegex(
        @"\bAddOpenBehavior\s*\(\s*typeof\s*\(\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*\)\s*(?:\)|,\s*(?!typeof\b))",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MediatROpenRegex();

    [GeneratedRegex(@"\bAdd(?:Open)?Behavior\s*<\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*>",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MediatROneArgGenericRegex();

    [GeneratedRegex(
        @"\bAdd(?:Open)?Behavior\s*<\s*(?:global::)?(?:[A-Za-z_]\w*\.)*[A-Za-z_]\w*(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*,\s*(?:global::)?(?:[A-Za-z_]\w*\.)*(?<name>[A-Za-z_]\w*)(?:\s*<(?:[^<>]|<[^<>]*>)*>)?\s*>",
        RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex MediatRTwoArgGenericRegex();
    private static void CollectBehaviorMatches(Regex regex, string code, SourceMask mask, List<(int, string)> found) {
        try {
            foreach (Match match in regex.Matches(code)) {
                if (!mask.IsCode(match.Index)) continue;
                var name = match.Groups["name"].Value;
                if (name.Length > 0) found.Add((match.Index, name));
            }
        } catch (RegexMatchTimeoutException) { }
    }
    private static int EnclosingBlockStart(string code, SourceMask mask, int index) {
        var stack = new Stack<int>();
        for (var i = 0; i < index && i < code.Length; i++) {
            if (!mask.IsCode(i)) continue;
            if (code[i] == '{') stack.Push(i);
            else if (code[i] == '}' && stack.Count > 0) stack.Pop();
        }
        return stack.Count > 0 ? stack.Peek() : -1;
    }
    private static int LineOf(string code, int index) {
        var line = 1;
        var limit = Math.Min(index, code.Length);
        for (var i = 0; i < limit; i++)
            if (code[i] == '\n') line++;
        return line;
    }

    private sealed record BehaviorReg(string File, string? ProjectName, string Name, int Index, int Line, int Block);

    internal sealed class LinkIndex<T> where T : class {
        private readonly Dictionary<string, List<T>> _byFullName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<T>> _bySimpleName = new(StringComparer.Ordinal); private readonly Func<T, string?> _projectName;
        public LinkIndex(IEnumerable<T> items, Func<T, string> fullName, Func<T, string> simpleName, Func<T, string?> projectName) {
            _projectName = projectName;
            foreach (var item in items) { Add(_byFullName, fullName(item), item); Add(_bySimpleName, simpleName(item), item); }
        }
        public IReadOnlyList<T> SimpleMatches(string simpleName) => _bySimpleName.TryGetValue(simpleName, out var matches) ? matches : Array.Empty<T>();
        public T? Resolve(string simpleName, string? writtenNamespace, string? fallbackNamespace,
            IReadOnlyList<string> importedNamespaces, string? ownerProject, IReadOnlyList<string>? containingTypes = null, string? targetFullNameHint = null) {
            if (!string.IsNullOrEmpty(targetFullNameHint) && _byFullName.TryGetValue(targetFullNameHint, out var hintHits)) {
                return PickHit(hintHits, ownerProject);
            }
            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void AddCandidate(string c) { if (seen.Add(c)) candidates.Add(c); }
            if (containingTypes is { Count: > 0 }) {
                for (var depth = containingTypes.Count; depth >= 1; depth--) {
                    var scope = string.Join(".", containingTypes.Take(depth));
                    var prefix = string.IsNullOrEmpty(fallbackNamespace) ? scope : $"{fallbackNamespace}.{scope}";
                    if (!string.IsNullOrEmpty(writtenNamespace))
                        AddCandidate($"{prefix}.{writtenNamespace}.{simpleName}");
                    if (string.IsNullOrEmpty(writtenNamespace) || string.Equals(writtenNamespace, fallbackNamespace, StringComparison.Ordinal))
                        AddCandidate($"{prefix}.{simpleName}");
                }
            }
            if (!string.IsNullOrEmpty(writtenNamespace)) {
                AddCandidate($"{writtenNamespace}.{simpleName}");
                foreach (var parentNs in EnclosingNamespaces(fallbackNamespace))
                    AddCandidate($"{parentNs}.{writtenNamespace}.{simpleName}");
            } else {
                foreach (var parentNs in EnclosingNamespaces(fallbackNamespace))
                    AddCandidate($"{parentNs}.{simpleName}");
                if (string.IsNullOrEmpty(fallbackNamespace)) AddCandidate(simpleName);
            }
            foreach (var candidate in candidates) { if (_byFullName.TryGetValue(candidate, out var hits)) return PickHit(hits, ownerProject); }
            var importedMatches = new List<T>();
            foreach (var ns in importedNamespaces.Distinct(StringComparer.Ordinal)) {
                var key = !string.IsNullOrEmpty(writtenNamespace) ? $"{ns}.{writtenNamespace}.{simpleName}" : $"{ns}.{simpleName}";
                if (_byFullName.TryGetValue(key, out var hits)) {
                    var picked = PickHit(hits, ownerProject);
                    if (picked is not null && !importedMatches.Contains(picked)) importedMatches.Add(picked);
                }
            }
            if (importedMatches.Count == 1) return importedMatches[0];
            if (importedMatches.Count > 1 || !string.IsNullOrEmpty(writtenNamespace)) return null;
            if (!string.IsNullOrEmpty(fallbackNamespace) && _byFullName.TryGetValue(simpleName, out var globalHits)) return PickHit(globalHits, ownerProject);
            return _bySimpleName.TryGetValue(simpleName, out var matches) && matches.Count == 1 ? matches[0] : null;
        }
        private static IEnumerable<string> EnclosingNamespaces(string? ns) {
            if (string.IsNullOrEmpty(ns)) yield break;
            var current = ns;
            while (!string.IsNullOrEmpty(current)) {
                yield return current;
                var dot = current.LastIndexOf('.');
                if (dot <= 0) yield break;
                current = current[..dot];
            }
        }
        private T? PickHit(List<T> hits, string? ownerProject) {
            if (hits.Count == 1) return hits[0];
            if (!string.IsNullOrEmpty(ownerProject)) {
                var sameProject = hits.Where(item => string.Equals(_projectName(item), ownerProject, StringComparison.OrdinalIgnoreCase)).ToList();
                if (sameProject.Count == 1) return sameProject[0];
            }
            return null;
        }
        private static void Add(Dictionary<string, List<T>> map, string key, T value) {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<T>();
            list.Add(value);
        }
    }
}
