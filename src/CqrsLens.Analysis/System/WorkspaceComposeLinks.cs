using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// Compose evidence for the workspace topology: a docker-compose service that <c>depends_on</c> another, or points an environment
/// URL at it, links the projects the two services build. A service maps to a project only through its build: the Dockerfile's
/// folder holds exactly one scanned project, or the Dockerfile's <c>ENTRYPOINT</c> runs a project's assembly. Image-only services
/// (brokers, databases) never map.
/// </summary>
internal static partial class WorkspaceComposeLinks {
    [GeneratedRegex(@"^\s*(?:ENTRYPOINT|CMD)\b[^\r\n]*?[""\s/](?<dll>[A-Za-z_][\w.]*)\.dll\b", RegexOptions.Multiline | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex EntrypointDllRegex();

    [GeneratedRegex(@"://(?<host>[A-Za-z0-9_.-]+)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex UrlHostRegex();

    private const long MaxFileBytes = 1024 * 1024;

    internal static void Link(SystemEntrypointDiscovery.Context context, WorkspaceTopologyBuilder.Linker linker) {
        var result = context.Result;
        var composeFiles = ScanFiles.For(result).WorkspaceInputs().Where(f => ComposeFileReader.IsComposeFileName(Path.GetFileName(f))).ToList();
        foreach (var group in composeFiles.GroupBy(f => Path.GetDirectoryName(f)!, PathComparer.Ordinal)) {
            var parsed = group.Select(f => (File: f, Services: TryRead(f) is { } text ? ComposeFileReader.Parse(text) : new())).ToList();
            // docker-compose.yml + docker-compose.override.yml in one folder describe one application: merge builds by service name.
            var builds = new Dictionary<string, (string? Context, string? Dockerfile)>(StringComparer.Ordinal);
            foreach (var (_, services) in parsed)
                foreach (var s in services)
                    if (s.BuildContext is not null && !builds.ContainsKey(s.Name)) builds[s.Name] = (s.BuildContext, s.Dockerfile);
            var projects = new Dictionary<string, ProjectInfo>(StringComparer.Ordinal);
            foreach (var (name, build) in builds) {
                if (MapToProject(result, group.Key, build.Context!, build.Dockerfile) is { } project) projects[name] = project;
                else linker.Refuse("compose-service-unmapped");
            }
            foreach (var (file, services) in parsed)
                foreach (var s in services) {
                    if (!projects.TryGetValue(s.Name, out var from)) continue;
                    foreach (var (target, line) in s.DependsOn)
                        if (projects.TryGetValue(target, out var to) && !string.Equals(target, s.Name, StringComparison.Ordinal))
                            linker.TryLink(WorkspaceLinkKind.Compose, from, to, target, SourceLocation.FromLine(file, result.RootPath, line, 1));
                    foreach (var (value, line) in s.Environment)
                        foreach (Match m in DeepSliceSyntax.SafeMatches(UrlHostRegex(), value))
                            if (projects.TryGetValue(m.Groups["host"].Value, out var to) && !string.Equals(m.Groups["host"].Value, s.Name, StringComparison.Ordinal))
                                linker.TryLink(WorkspaceLinkKind.Compose, from, to, m.Groups["host"].Value, SourceLocation.FromLine(file, result.RootPath, line, 1));
                }
        }
    }

    internal static ProjectInfo? MapToProject(AnalysisResult result, string composeDirectory, string context, string? dockerfile) {
        string contextDir, dockerfilePath;
        try {
            contextDir = Path.GetFullPath(Path.Combine(composeDirectory, Normalize(context)));
            dockerfilePath = Path.GetFullPath(Path.Combine(contextDir, Normalize(dockerfile ?? "Dockerfile")));
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var dockerDir = Path.GetDirectoryName(dockerfilePath)!;
        var inFolder = result.Projects.Where(p => PathComparer.Ordinal.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.DirectoryPath)), dockerDir)).ToList();
        if (inFolder.Count == 1) return inFolder[0];
        if (TryRead(dockerfilePath) is { } text && DeepSliceSyntax.SafeMatch(EntrypointDllRegex(), text) is { Success: true } m) {
            var dll = m.Groups["dll"].Value;
            var byAssembly = result.Projects.Where(p => string.Equals(p.AssemblyName ?? p.Name, dll, StringComparison.OrdinalIgnoreCase)).ToList();
            return byAssembly.Count == 1 ? byAssembly[0] : byAssembly.Count > 1 ? WorkspaceTopologyBuilder.PickNearest(byAssembly, dockerDir) : null;
        }
        var inContext = result.Projects.Where(p => PathComparer.Ordinal.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.DirectoryPath)), Path.TrimEndingDirectorySeparator(contextDir))).ToList();
        return inContext.Count == 1 ? inContext[0] : null;
    }

    private static string Normalize(string path) => path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

    private static string? TryRead(string path) {
        try {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= MaxFileBytes ? File.ReadAllText(path) : null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }
}
