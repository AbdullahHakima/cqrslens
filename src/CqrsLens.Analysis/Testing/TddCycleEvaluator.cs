namespace CqrsLens;

/// <summary>Evaluates the closed-loop TDD phase of a CQRS slice across its design spec, static scan checks, discovered test references, and optional runtime TRX results.</summary>
public static class TddCycleEvaluator {
    private const string EvaluationScope =
        "Static CQRS design + architecture checks + static test discovery + runtime TRX execution gate. Passing tests verify only the behaviors asserted by those tests.";
    private static readonly string[] TestNameSuffixes = { "Tests", "Test", "Specs", "Spec" };
    public static TddCycleEvaluation Evaluate(AnalysisResult result, SliceDesign design, TrxTestSummary? runtimeResults = null) {
        ArgumentNullException.ThrowIfNull(result); ArgumentNullException.ThrowIfNull(design);
        var designEval = SliceDesignEvaluator.Evaluate(result, design);
        var ownerProject = ResolveProject(result, design.Project);
        var matchedRequest = design.IsCqrsKind ? ResolveRequest(result, design, ownerProject) : null;
        var sliceProjectName = ownerProject?.Name ?? matchedRequest?.ProjectName ?? (!design.Project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ? design.Project : null);
        IReadOnlyList<TestMethodReference> discoveredTests = design.IsCqrsKind
            ? (matchedRequest is not null ? TestProjectDiscovery.FindTestReferencesForSlice(result, matchedRequest)
               : designEval.Status == SliceDesignEvaluator.Missing ? TestProjectDiscovery.FindTestReferencesForSlice(result, BuildSyntheticRequest(design, ownerProject))
               : Array.Empty<TestMethodReference>())
            : (designEval.Status is SliceDesignEvaluator.Matched or SliceDesignEvaluator.Missing or SliceDesignEvaluator.Mismatch
               ? (TestProjectDiscovery.FindTestReferencesForTarget(result, design.Request, sliceProjectName) is { Count: > 0 } dt ? dt
                  : design.Endpoint is { Route: { Length: > 1 } epRoute } && epRoute.StartsWith('/') ? TestProjectDiscovery.FindTestReferencesForTarget(result, epRoute, sliceProjectName) : Array.Empty<TestMethodReference>())
               : Array.Empty<TestMethodReference>());
        var matchedEntrypoint = design.IsCqrsKind ? null : ResolveEntrypoint(result, design, sliceProjectName);
        var sliceChecks = CollectSliceChecks(result, design, matchedRequest, matchedEntrypoint, sliceProjectName);
        var activeChecks = sliceChecks.Where(c => !result.BaselineApplied || !c.IsKnown).ToArray();
        int sliceErrors = activeChecks.Count(c => c.Severity == CheckSeverity.Error), sliceWarnings = activeChecks.Count(c => c.Severity == CheckSeverity.Warning);
        var targetSimpleNames = CollectTargetSimpleNames(design, matchedRequest, matchedEntrypoint);
        List<string> matchingPassed = new(), matchingFailed = new();
        int matchingSkippedCount = 0;
        var hasOtherOutcomes = runtimeResults is not null && runtimeResults.Total > runtimeResults.Passed + runtimeResults.Failed + runtimeResults.Skipped;
        if (runtimeResults is not null) {
            HashSet<string> seenPassed = new(StringComparer.Ordinal), seenFailed = new(StringComparer.Ordinal), seenSkipped = new(StringComparer.Ordinal);
            foreach (var unit in runtimeResults.Results) {
                if (unit.Outcome == "other") hasOtherOutcomes = true;
                if (!MatchesSlice(unit, discoveredTests, targetSimpleNames)) continue;
                if (unit.Outcome == "passed" && seenPassed.Add(unit.TestName)) matchingPassed.Add(unit.TestName);
                else if (unit.Outcome == "failed" && seenFailed.Add(unit.TestName)) matchingFailed.Add(unit.TestName);
                else if (unit.Outcome == "skipped" && seenSkipped.Add(unit.TestName)) matchingSkippedCount++;
            }
        }
        var phase = (designEval.Status == SliceDesignEvaluator.NotDeterminable || !result.CanRunStrictChecks) ? "inconclusive"
            : (designEval.Status == SliceDesignEvaluator.Mismatch || sliceErrors > 0) ? "drifted" : matchingFailed.Count > 0 ? "red"
            : designEval.Status == SliceDesignEvaluator.Missing ? "spec_draft"
            : (runtimeResults is null || discoveredTests.Count == 0 || matchingPassed.Count == 0 || sliceWarnings > 0 || runtimeResults.Failed > 0 || matchingSkippedCount > 0 || hasOtherOutcomes) ? "green_incomplete"
            : "verified";
        return new(phase, designEval.Status, discoveredTests.Count > 0, runtimeResults is not null,
            runtimeResults?.Passed ?? 0, runtimeResults?.Failed ?? 0, runtimeResults?.Skipped ?? 0,
            matchingPassed, matchingFailed, designEval.Checks, sliceChecks, discoveredTests,
            BuildNextActions(phase, result, designEval, activeChecks, discoveredTests, runtimeResults, matchingPassed, matchingFailed, matchingSkippedCount, hasOtherOutcomes),
            EvaluationScope);
    }
    private static ProjectInfo? ResolveProject(AnalysisResult result, string expected) {
        var norm = expected.Replace('\\', '/'); if (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm[2..];
        var m = result.Projects.Where(p => p.Name.Equals(expected, StringComparison.OrdinalIgnoreCase) || string.Equals(SourceLocation.FromLine(p.FilePath, result.RootPath, 1, 1)?.File, norm, StringComparison.Ordinal)).ToArray();
        return m.Length == 1 ? m[0] : null;
    }
    private static CqrsRequest? ResolveRequest(AnalysisResult result, SliceDesign design, ProjectInfo? owner) {
        var candidates = result.Requests.Where(r => string.Equals(r.FullName, design.Request, StringComparison.Ordinal)).ToArray();
        if (candidates.Length == 0) return null;
        if (owner is not null) { var owned = candidates.Where(r => IsOwnedBy(result, r, owner)).ToArray(); return owned.Length == 1 ? owned[0] : null; }
        return candidates.Length == 1 ? candidates[0] : null;
    }
    private static bool IsOwnedBy(AnalysisResult result, CqrsRequest r, ProjectInfo project)
        => (r.Location is { } loc && ProjectLocator.FindOwningProject(result.Projects, Path.Combine(result.RootPath, loc.File.Replace('/', Path.DirectorySeparatorChar))) is { } found)
            ? found == project : string.Equals(r.ProjectName, project.Name, StringComparison.OrdinalIgnoreCase);
    private static CqrsRequest BuildSyntheticRequest(SliceDesign design, ProjectInfo? owner) {
        var req = new CqrsRequest { Name = CSharpScanner.SimpleName(design.Request), Namespace = CSharpScanner.NamespaceOf(design.Request), ProjectName = owner?.Name ?? design.Project };
        if (design.Handler is not null) req.Handlers.Add(design.Handler);
        if (design.Validator is not null) req.Validators.Add(design.Validator);
        return req;
    }
    private static SystemEntrypointInfo? ResolveEntrypoint(AnalysisResult result, SliceDesign design, string? proj) {
        var m = result.SystemEntrypoints.Where(e =>
            (string.Equals(e.Name, design.Request, StringComparison.Ordinal) || string.Equals(e.RouteOrTrigger, design.Request, StringComparison.Ordinal) ||
             string.Equals(e.DisplayLabel, design.Request, StringComparison.Ordinal) || string.Equals($"{e.Name} ({e.RouteOrTrigger})", design.Request, StringComparison.Ordinal)) &&
            (string.IsNullOrEmpty(proj) || string.Equals(e.ProjectName, proj, StringComparison.OrdinalIgnoreCase))).ToArray();
        return m.Length == 1 ? m[0] : null;
    }
    private static IReadOnlyList<CheckFinding> CollectSliceChecks(AnalysisResult result, SliceDesign design, CqrsRequest? req, SystemEntrypointInfo? ep, string? sliceProjectName)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal) { design.Request };
        if (design.Handler is not null) targets.Add(design.Handler);
        if (design.Validator is not null) targets.Add(design.Validator);
        if (req is not null) {
            targets.Add(req.FullName);
            foreach (var x in req.Handlers.Concat(req.Validators).Concat(req.PublishedNotifications).Concat(req.DispatchedRequests)) targets.Add(x);
            foreach (var h in result.Handlers.Where(h => req.Handlers.Contains(h.FullName, StringComparer.Ordinal)))
                foreach (var x in h.PublishedNotifications.Concat(h.DispatchedRequests)) targets.Add(x);
        }
        if (ep is not null) {
            targets.Add(ep.Name);
            if (!string.IsNullOrWhiteSpace(ep.RouteOrTrigger)) targets.Add(ep.RouteOrTrigger);
            foreach (var x in ep.TargetRequests.Concat(ep.PublishedMessages)) targets.Add(x);
            foreach (var rawSvc in ep.CalledServices) {
                var arrow = rawSvc.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow >= 0) { targets.Add(rawSvc[..arrow].Trim()); targets.Add(rawSvc[(arrow + 4)..].Trim()); } else targets.Add(rawSvc.Trim());
            }
        }
        return result.Checks.Where(f =>
            (f.Target is not null && (targets.Contains(f.Target) || (f.Code == ArchitectureChecker.CircularServiceDependencyCode && MatchesServiceCycleTarget(f.Target, targets)))) ||
            ((f.Code is ArchitectureChecker.LayerViolationCode or ArchitectureChecker.ApplicationLayerViolationCode or ArchitectureChecker.CircularProjectDependencyCode or ArchitectureChecker.AmbiguousProjectNameCode) &&
             !string.IsNullOrEmpty(sliceProjectName) && string.Equals(f.ProjectName, sliceProjectName, StringComparison.OrdinalIgnoreCase))).ToList();
    }
    private static bool MatchesServiceCycleTarget(string cycleTarget, HashSet<string> sliceTargets)
        => cycleTarget.Split(" -> ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part => sliceTargets.Contains(part) || sliceTargets.Any(st => string.Equals(CSharpScanner.SimpleName(st), CSharpScanner.SimpleName(part), StringComparison.Ordinal)));
    private static HashSet<string> CollectTargetSimpleNames(SliceDesign design, CqrsRequest? req, SystemEntrypointInfo? ep) {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddSimple(string s) { var t = CSharpScanner.SimpleName(s.Trim()); if (t.Length > 0) names.Add(t); }
        void AddDotted(string raw, bool addDirectIfNoDot) {
            var dot = raw.LastIndexOf('.');
            if (dot > 0 && dot < raw.Length - 1) {
                string left = CSharpScanner.SimpleName(raw[..dot]), right = raw[(dot + 1)..];
                if (!TestProjectDiscovery.IsTrivialTargetToken(left) && left.Length >= 3) { names.Add($"{left}.{right}"); names.Add($"{left}_{right}"); }
                if (!TestProjectDiscovery.IsTrivialTargetToken(right) && right.Length >= 4) names.Add(right);
            } else if (addDirectIfNoDot && !TestProjectDiscovery.IsTrivialTargetToken(raw)) names.Add(raw);
        }
        if (design.IsCqrsKind) {
            AddSimple(design.Request); if (design.Handler is not null) AddSimple(design.Handler); if (design.Validator is not null) AddSimple(design.Validator);
            if (req is not null) { AddSimple(req.FullName); foreach (var x in req.Handlers.Concat(req.Validators)) AddSimple(x); }
            return names;
        }
        if (!design.Request.Contains(' ', StringComparison.Ordinal) && !design.Request.StartsWith('/')) {
            if (design.Kind is "Endpoint" or "Grpc" && design.Request.Contains('.')) AddDotted(design.Request, false);
            else { var s = CSharpScanner.SimpleName(design.Request.Trim()); if (!TestProjectDiscovery.IsTrivialTargetToken(s)) names.Add(s); }
        }
        if (ep is not null) {
            if (!ep.Name.Contains(' ', StringComparison.Ordinal) && ep.Name is not ("MapGet" or "MapPost" or "MapPut" or "MapDelete" or "MapPatch")) AddDotted(ep.Name, true);
            if (ep.Kind == SystemEntrypointKind.MessageConsumer && !string.IsNullOrWhiteSpace(ep.RouteOrTrigger) && !ep.RouteOrTrigger.Contains(' ') && !ep.RouteOrTrigger.Contains('/'))
            { var m = CSharpScanner.SimpleName(ep.RouteOrTrigger); if (!TestProjectDiscovery.IsTrivialTargetToken(m)) names.Add(m); }
        }
        return names;
    }
    private static bool MatchesSlice(TrxUnitTestResult unit, IReadOnlyList<TestMethodReference> discoveredTests, HashSet<string> targetSimpleNames) {
        var raw = unit.TestName.Trim();
        var paren = raw.IndexOf('(');
        var baseName = paren > 0 ? raw[..paren].TrimEnd() : raw;
        if (baseName.Length == 0) return false;
        var lastDot = baseName.LastIndexOf('.');
        string qualifier = lastDot > 0 ? baseName[..lastDot] : "", methodPart = lastDot >= 0 ? baseName[(lastDot + 1)..] : baseName;
        bool ClassMatches(string className) { var sc = CSharpScanner.SimpleName(className); return qualifier.Equals(className, StringComparison.OrdinalIgnoreCase) || qualifier.Equals(sc, StringComparison.OrdinalIgnoreCase) || qualifier.EndsWith("." + sc, StringComparison.OrdinalIgnoreCase); }
        foreach (var tr in discoveredTests) {
            if (tr.MethodName == "<dispatch>") { if (!string.IsNullOrEmpty(tr.ClassName) && ClassMatches(tr.ClassName)) return true; continue; }
            if (string.Equals(methodPart, tr.MethodName, StringComparison.OrdinalIgnoreCase) && (qualifier.Length == 0 || ClassMatches(tr.ClassName))) return true;
        }
        return targetSimpleNames.Any(t => MatchesTargetToken(baseName, t));
    }
    private static bool MatchesTargetToken(string testName, string target) {
        var compound = target.Contains('_') || target.Contains('.');
        bool OkBound(int i) => i < 0 || i >= testName.Length || !(compound ? char.IsLetterOrDigit(testName[i]) : (char.IsLetterOrDigit(testName[i]) || testName[i] == '_'));
        for (var idx = 0; idx < testName.Length;) {
            idx = testName.IndexOf(target, idx, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            var after = idx + target.Length;
            var rightOk = OkBound(after) || TestNameSuffixes.Any(sfx => after + sfx.Length <= testName.Length && string.Compare(testName, after, sfx, 0, sfx.Length, StringComparison.OrdinalIgnoreCase) == 0 && OkBound(after + sfx.Length));
            if (OkBound(idx - 1) && rightOk) return true;
            idx += target.Length;
        }
        return false;
    }
    private static IReadOnlyList<string> BuildNextActions(string phase, AnalysisResult result, SliceDesignEvaluation designEval, CheckFinding[] activeChecks,
        IReadOnlyList<TestMethodReference> discoveredTests, TrxTestSummary? runtimeResults,
        List<string> matchingPassed, List<string> matchingFailed, int matchingSkippedCount, bool hasOtherOutcomes) {
        var actions = new List<string>();
        switch (phase) {
            case "inconclusive":
                if (!result.CanRunStrictChecks) actions.Add($"Resolve blocking scan diagnostics ({string.Join(", ", result.Diagnostics.Select(d => d.Code).Distinct(StringComparer.Ordinal))}) and re-run analysis without source filters.");
                var unclear = designEval.Checks.Where(c => c.Status == SliceDesignEvaluator.NotDeterminable).Select(c => c.Field).ToArray();
                if (unclear.Length > 0) actions.Add($"Resolve `not_determinable` slice design check(s): {string.Join(", ", unclear)}.");
                if (actions.Count == 0) actions.Add("Ensure a complete, unambiguous static scan before evaluating the TDD cycle.");
                break;
            case "drifted":
                var mismatches = designEval.Checks.Where(c => c.Status == SliceDesignEvaluator.Mismatch).Select(c => c.Field).ToArray();
                if (mismatches.Length > 0) actions.Add($"Reconcile mismatched slice design field(s): {string.Join(", ", mismatches)}.");
                var errors = activeChecks.Where(c => c.Severity == CheckSeverity.Error).Select(c => c.Code).Distinct(StringComparer.Ordinal).ToArray();
                if (errors.Length > 0) actions.Add($"Fix active slice architecture error(s): {string.Join(", ", errors)}.");
                break;
            case "red":
                actions.Add($"Fix failing slice test(s): {string.Join(", ", matchingFailed)}.");
                actions.Add(designEval.Status == SliceDesignEvaluator.Missing ? "Implement the slice contract specified in the design so the failing test(s) pass, then re-run TRX tests." : "Make the minimal code or test fix to turn the failing test(s) green, then re-run and supply a fresh TRX.");
                break;
            case "spec_draft":
                if (discoveredTests.Count == 0) actions.Add("Write at least one failing test covering the slice scenarios before implementing production code (TDD Red).");
                else if (runtimeResults is null) actions.Add("Run the discovered test(s) with `--logger trx` to verify the Red phase before implementing the slice.");
                actions.Add(designEval.Design.IsCqrsKind ? "Implement the slice request, handler, and optional validator/endpoint declared in the design." : "Implement the slice operation or service declared in the design.");
                if (runtimeResults is { Failed: > 0 }) actions.Add($"Note: {runtimeResults.Failed} test(s) outside this slice failed in the supplied TRX.");
                break;
            case "green_incomplete":
                if (discoveredTests.Count == 0) actions.Add(designEval.Design.IsCqrsKind ? "Add static test references targeting this slice (request, handler, or validator) in a test project." : "Add static test references targeting this slice (entrypoint, worker, consumer, or service) in a test project.");
                if (runtimeResults is null) actions.Add("Run `dotnet test --logger trx` and pass the TRX summary to verify runtime execution.");
                else {
                    if (matchingPassed.Count == 0) actions.Add("No passing test in the TRX matched this slice; ensure the slice's tests execute and report results.");
                    if (matchingSkippedCount > 0) actions.Add($"Execute {matchingSkippedCount} skipped slice test(s); skipped tests block verified status.");
                    if (hasOtherOutcomes) actions.Add("Resolve timed-out or non-standard test outcomes in the TRX before marking this slice verified.");
                    if (runtimeResults.Failed > 0) actions.Add($"Note: {runtimeResults.Failed} test(s) outside this slice failed in the TRX; resolve all failures for a verified green suite.");
                }
                var warnings = activeChecks.Where(c => c.Severity == CheckSeverity.Warning).Select(c => c.Code).Distinct(StringComparer.Ordinal).ToArray();
                if (warnings.Length > 0) actions.Add($"Address slice-scoped architecture warning(s): {string.Join(", ", warnings)}.");
                break;
            case "verified":
                actions.Add("Refactor cleanly while preserving all matched design checks and passing tests.");
                actions.Add("Re-run tests and slice verification after any refactoring.");
                break;
        }
        return actions;
    }
}
