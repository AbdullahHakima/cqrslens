using System.Text.Json;
using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>Reads Visual Studio solution files (<c>.sln</c>), XML solutions (<c>.slnx</c>) and solution filters (<c>.slnf</c>) without MSBuild.</summary>
public static partial class SolutionFileReader {
    private const long MaxSolutionBytes = 8 * 1024 * 1024;

    [GeneratedRegex(@"^\s*Project\(""\{[^}]*\}""\)\s*=\s*""[^""]*""\s*,\s*""(?<path>[^""]+)""", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SlnProjectLineRegex();

    public static bool IsSolutionFile(string path) {
        var ext = Path.GetExtension(path);
        return ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) || ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".slnf", StringComparison.OrdinalIgnoreCase);
    }

    /// <exception cref="InvalidDataException">The file is not a readable solution or lists no C# projects.</exception>
    public static SolutionScope Read(string solutionPath) {
        var full = Path.GetFullPath(solutionPath);
        var ext = Path.GetExtension(full);
        IReadOnlyList<string> listed;
        try {
            listed = ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ? ReadSlnx(full)
                : ext.Equals(".slnf", StringComparison.OrdinalIgnoreCase) ? ReadSlnf(full)
                : ReadSln(full);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or JsonException or RegexMatchTimeoutException) {
            throw new InvalidDataException($"could not read solution '{solutionPath}': {ex.Message}", ex);
        }
        var csproj = listed.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Distinct(PathComparer.Ordinal).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        if (csproj.Count == 0) throw new InvalidDataException($"solution '{solutionPath}' lists no C# (.csproj) projects.");
        var existing = csproj.Where(File.Exists).ToList();
        var missing = csproj.Where(p => !File.Exists(p)).ToList();
        var root = CommonDirectory(existing.Select(Path.GetDirectoryName).Append(Path.GetDirectoryName(full)).OfType<string>());
        return new SolutionScope(full, root, existing, missing);
    }

    private static List<string> ReadSln(string path) {
        var dir = Path.GetDirectoryName(path)!;
        var text = BoundedFileReader.ReadAllText(path, MaxSolutionBytes);
        return SlnProjectLineRegex().Matches(text).Select(m => Resolve(dir, m.Groups["path"].Value)).ToList();
    }

    private static List<string> ReadSlnx(string path) {
        var dir = Path.GetDirectoryName(path)!;
        var doc = SafeXmlLoader.LoadDocument(path, MaxSolutionBytes);
        return doc.Descendants().Where(e => e.Name.LocalName == "Project")
            .Select(e => (string?)e.Attribute("Path")).OfType<string>().Select(p => Resolve(dir, p)).ToList();
    }

    private static List<string> ReadSlnf(string path) {
        var text = BoundedFileReader.ReadAllText(path, MaxSolutionBytes);
        using var json = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!json.RootElement.TryGetProperty("solution", out var solution) || solution.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"solution filter '{path}' has no \"solution\" object.");
        var slnPath = solution.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        if (string.IsNullOrWhiteSpace(slnPath)) throw new InvalidDataException($"solution filter '{path}' has no \"solution.path\".");
        var slnDir = Path.GetDirectoryName(Resolve(Path.GetDirectoryName(path)!, slnPath))!;
        if (!solution.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array) return new List<string>();
        return projects.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => Resolve(slnDir, e.GetString()!)).ToList();
    }

    private static string Resolve(string baseDir, string relative)
        => Path.GetFullPath(Path.Combine(baseDir, relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));

    private static string CommonDirectory(IEnumerable<string> directories) {
        string? common = null;
        foreach (var dir in directories) {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (common is null) { common = normalized; continue; }
            while (!IsSameOrUnder(normalized, common)) {
                var parent = Path.GetDirectoryName(common);
                if (parent is null) return common;
                common = parent;
            }
        }
        return common ?? Directory.GetCurrentDirectory();
    }

    private static bool IsSameOrUnder(string path, string ancestor)
        => path.Equals(ancestor, PathComparer.Comparison) ||
           path.StartsWith(Path.TrimEndingDirectorySeparator(ancestor) + Path.DirectorySeparatorChar, PathComparer.Comparison);
}
