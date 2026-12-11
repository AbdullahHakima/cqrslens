namespace CqrsLens;

/// <summary>Joins each slice's handler size (R3) with the git churn of the slice's files. See docs/design/hotspots.md.</summary>
public static class HotspotAnalyzer {
    public const string DefaultSince = "12 months ago";

    /// <summary>Accepts what <c>git log --since</c> understands in practice; the value is never passed through a shell.</summary>
    public static bool IsValidSince(string since) =>
        since.Length is > 0 and <= 64 && !since.StartsWith('-') && since.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or ':' or '-' or '+' or '/');

    public static HotspotReport Analyze(AnalysisResult result, string since, Func<string, string, GitChurnResult>? readChurn = null) {
        var churnResult = (readChurn ?? GitChurnReader.Read)(result.RootPath, since);
        var churn = churnResult.Churn;
        var testProjects = ArchitectureChecker.CollectTestProjects(result);
        var handlers = result.Handlers.GroupBy(h => h.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var validators = result.Validators.GroupBy(v => v.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var rows = new List<SliceHotspot>();
        foreach (var request in result.Requests) {
            if (request.ProjectName is not null && testProjects.Contains(request.ProjectName)) continue;
            var files = new SortedSet<string>(StringComparer.Ordinal);
            if (request.Location is not null) files.Add(request.Location.File);
            var lines = 0;
            foreach (var name in request.Handlers)
                if (handlers.TryGetValue(name, out var handler)) {
                    lines += handler.Metrics?.Lines ?? 0;
                    if (handler.Location is not null) files.Add(handler.Location.File);
                }
            foreach (var name in request.Validators)
                if (validators.TryGetValue(name, out var validator) && validator.Location is not null) files.Add(validator.Location.File);

            int? commits = null, authors = null; long? score = null;
            if (churn is not null) {
                var touching = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in files)
                    if (churn.CommitsByFile.TryGetValue(file, out var set)) touching.UnionWith(set);
                commits = touching.Count;
                authors = touching.Select(c => churn.AuthorByCommit.GetValueOrDefault(c, "")).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                score = (long)commits * lines;
            }
            rows.Add(new SliceHotspot(request.Name, request.FullName, request.Kind, lines, files.ToList(), commits, authors, score));
        }
        var ordered = rows.OrderByDescending(r => r.Score ?? 0).ThenByDescending(r => r.HandlerLines)
            .ThenBy(r => r.FullName, StringComparer.Ordinal).ToList();
        return new HotspotReport(since, churn is null ? HotspotReport.SourceUnavailable : HotspotReport.SourceGit, churnResult.UnavailableReason,
            churn?.IsShallow ?? false, churn?.CommitCount ?? 0, ordered);
    }
}
