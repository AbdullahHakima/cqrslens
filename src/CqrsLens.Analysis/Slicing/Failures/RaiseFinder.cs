namespace CqrsLens;

/// <summary>
/// Raise sites in a span of a class: what <see cref="FailureRaiseScanner.Scan"/> finds, plus documented framework exceptions
/// (P5.3 §4). Knows which members of a class are typed as a DbContext: a scanned DbContext, or an interface the service index
/// resolves to one without ambiguity.
/// </summary>
internal sealed class RaiseFinder {
    private readonly Dictionary<string, List<CSharpScanner.ClassDecl>> _classesByFile = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dbContextTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<CSharpScanner.ClassDecl, HashSet<string>> _dbContextMembers = new(ReferenceEqualityComparer.Instance);

    internal RaiseFinder(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan, SourceMask Mask)> parsedFiles, AnalysisResult result) {
        foreach (var (file, scan, _) in parsedFiles) _classesByFile.TryAdd(file.Path, scan.Classes);
        var contexts = result.DbContexts.Select(c => c.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var context in result.DbContexts) _dbContextTypes.Add(context.Name);
        foreach (var resolution in result.ServiceResolutions)
            if (!resolution.IsAmbiguous && resolution.Implementation is { } implementation && contexts.Contains(implementation))
                _dbContextTypes.Add(CSharpScanner.SimpleName(resolution.InterfaceName));
    }

    internal IEnumerable<FailureRaiseScanner.RaiseSite> Find(CSharpScanner.ClassDecl decl, SourceFile file, SourceMask mask, int start, int end) {
        foreach (var raise in FailureRaiseScanner.Scan(file.Code, mask, start, end)) yield return raise;
        foreach (var raise in FailureRaiseScanner.ScanFramework(file.Code, mask, start, end, name => DbContextMembers(decl, file, mask).Contains(name)))
            yield return raise;
    }

    private HashSet<string> DbContextMembers(CSharpScanner.ClassDecl decl, SourceFile file, SourceMask mask) {
        if (_dbContextMembers.TryGetValue(decl, out var members)) return members;
        members = new HashSet<string>(StringComparer.Ordinal);
        if (_dbContextTypes.Count == 0 || !_classesByFile.TryGetValue(file.Path, out var classes)) return _dbContextMembers[decl] = members;
        // Fields and properties, plus constructor parameters (primary-constructor parameters are used directly in the body).
        var typed = ApiEndpointDiscovery.CollectClassMemberTypes(decl, file.Code, mask, classes).Select(kv => (Type: kv.Value, Name: kv.Key)).ToList();
        ReceiverTypeMapBuilder.ExtractParameters(decl, file.Code, mask, classes, typed);
        foreach (var (type, name) in typed) {
            var (typeName, _) = CSharpScanner.ParseTypeReference(type.Trim().TrimEnd('?'));
            if (_dbContextTypes.Contains(CSharpScanner.SimpleName(typeName))) members.Add(name.TrimStart('@'));
        }
        return _dbContextMembers[decl] = members;
    }
}
