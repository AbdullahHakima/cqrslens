using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Roslyn mode binds every scanned file into one compilation. When two projects declare the same fully-qualified type
/// (book chapters, template copies, side-by-side versions) every reference to it is ambiguous and the semantic model
/// drops the shapes that use it, so the scan says so instead of silently reporting less than text mode. Only types
/// named in some declaration's base list (a request, event or contract that shapes are built from) count: duplicated
/// extension-method holders and DTOs do not change what the scan finds.
/// </summary>
internal static partial class RoslynDuplicateTypeDetector {
    [GeneratedRegex(@"[A-Za-z_]\w*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex IdentifierRegex();

    internal static void Report(IReadOnlyList<(SourceFile File, CSharpScanner.FileScan Scan)> ordered, AnalysisResult result) {
        var firstByType = new Dictionary<string, (SourceFile File, int Index)>(StringComparer.Ordinal);
        var duplicates = new SortedDictionary<string, (SourceFile First, SourceFile Second, int Index)>(StringComparer.Ordinal);
        var owners = new Dictionary<string, ProjectInfo?>(PathComparer.Ordinal);
        ProjectInfo? OwnerOf(SourceFile file) {
            if (!owners.TryGetValue(file.Path, out var owner)) owners[file.Path] = owner = ProjectLocator.FindOwningProject(result.Projects, file.Path);
            return owner;
        }
        foreach (var (file, scan) in ordered) {
            var declarations = scan.Classes.Select(c => (Key: $"{c.FullName}`{c.TypeParameters.Count}", c.NameIndex))
                .Concat(scan.InterfaceDecls.Select(i => (Key: $"{i.FullName}`{i.TypeParameters.Count}", NameIndex: i.BodySpan.Start)));
            foreach (var (key, index) in declarations) {
                if (!firstByType.TryGetValue(key, out var first)) { firstByType[key] = (file, index); continue; }
                // Partial declarations share one project; only a second project makes the type ambiguous.
                // Compared by project file, not name: copies of a codebase (book chapters, templates) repeat project names.
                if (ReferenceEquals(OwnerOf(first.File), OwnerOf(file))) continue;
                duplicates.TryAdd(key, (first.File, file, index));
            }
        }
        if (duplicates.Count == 0) return;
        var baseListNames = ordered.SelectMany(o => o.Scan.Classes.Select(c => c.BaseList).Concat(o.Scan.InterfaceDecls.Select(i => i.BaseList)))
            .SelectMany(baseList => IdentifierRegex().Matches(baseList).Select(m => m.Value)).ToHashSet(StringComparer.Ordinal);
        foreach (var key in duplicates.Keys.ToList()) {
            var fullName = key[..key.LastIndexOf('`')];
            var simpleName = fullName[(fullName.LastIndexOf('.') + 1)..];
            // Every web host declares `partial class Program` for WebApplicationFactory<Program>; it never carries a shape.
            if (!baseListNames.Contains(simpleName) || string.Equals(fullName, "Program", StringComparison.Ordinal)) duplicates.Remove(key);
        }
        if (duplicates.Count == 0) return;
        var (name, (firstFile, secondFile, secondIndex)) = duplicates.First();
        var typeName = name[..name.LastIndexOf('`')];
        string Label(SourceFile file) => OwnerOf(file) is { } owner
            ? Path.GetRelativePath(result.RootPath, owner.FilePath).Replace('\\', '/') : file.ProjectName ?? "(no project)";
        result.RecordDiagnostic(new AnalysisDiagnostic(AnalysisResult.RoslynDuplicateTypesCode, AnalysisDiagnosticSeverity.Warning,
            $"{duplicates.Count} type(s) are declared in more than one project (e.g. `{typeName}` in `{Label(firstFile)}` and `{Label(secondFile)}`). " +
            "Roslyn binds the scan as one compilation, so references to them are ambiguous and shapes that use them may be missed. " +
            "Scan one solution or project file for exact results.",
            SourceLocation.Create(secondFile.Path, result.RootPath, secondFile.Code, secondIndex), secondFile.ProjectName));
    }
}
