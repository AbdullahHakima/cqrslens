using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// gRPC evidence for the workspace topology: a project that compiles a <c>.proto</c> service with <c>GrpcServices="Client"</c> links to
/// the one project that compiles the same <c>package.Service</c> with <c>GrpcServices="Server"</c>. <c>Both</c> (the SDK default) is
/// neither side, and two servers for one service refuse the link rather than guess.
/// </summary>
internal static partial class WorkspaceGrpcLinks {
    [GeneratedRegex(@"^\s*package\s+(?<name>[A-Za-z_][\w.]*)\s*;", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex PackageRegex();

    [GeneratedRegex(@"^\s*service\s+(?<name>[A-Za-z_]\w*)\s*\{", RegexOptions.Multiline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ServiceRegex();

    private const long MaxFileBytes = 1024 * 1024;

    internal static void Link(SystemEntrypointDiscovery.Context context, WorkspaceTopologyBuilder.Linker linker) {
        var result = context.Result;
        var protoCache = new Dictionary<string, IReadOnlyList<(string Service, int Line)>>(PathComparer.Ordinal);
        var servers = new Dictionary<string, HashSet<ProjectInfo>>(StringComparer.Ordinal);
        var clients = new List<(string Service, ProjectInfo Project, string File, int Line)>();
        foreach (var project in result.Projects) {
            foreach (var item in project.ProtobufItems) {
                var isServer = string.Equals(item.GrpcServices, "Server", StringComparison.OrdinalIgnoreCase);
                var isClient = string.Equals(item.GrpcServices, "Client", StringComparison.OrdinalIgnoreCase);
                if (!isServer && !isClient) continue;
                if (!protoCache.TryGetValue(item.Path, out var services)) protoCache[item.Path] = services = ReadServices(item.Path);
                foreach (var (service, line) in services) {
                    if (isServer) {
                        if (!servers.TryGetValue(service, out var set)) servers[service] = set = new();
                        set.Add(project);
                    } else clients.Add((service, project, item.Path, line));
                }
            }
        }
        foreach (var (service, client, file, line) in clients) {
            if (!servers.TryGetValue(service, out var set)) continue;
            if (set.Count != 1) { linker.Refuse("ambiguous-grpc-server"); continue; }
            var server = set.First();
            if (ReferenceEquals(server, client)) continue;
            linker.TryLink(WorkspaceLinkKind.GrpcProto, client, server, service, SourceLocation.FromLine(file, result.RootPath, line, 1));
        }
    }

    /// <summary>The fully qualified services a .proto declares (<c>package.Service</c>, or the bare name without a package) and their lines.</summary>
    internal static IReadOnlyList<(string Service, int Line)> ParseServices(string text) {
        var package = DeepSliceSyntax.SafeMatch(PackageRegex(), text) is { Success: true } p ? p.Groups["name"].Value + "." : "";
        var found = new List<(string, int)>();
        foreach (var m in DeepSliceSyntax.SafeMatches(ServiceRegex(), text)) {
            var name = m.Groups["name"];
            found.Add((package + name.Value, 1 + text.AsSpan(0, name.Index).Count('\n')));
        }
        return found;
    }

    private static IReadOnlyList<(string Service, int Line)> ReadServices(string path) {
        try {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= MaxFileBytes ? ParseServices(File.ReadAllText(path)) : [];
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
            return [];
        }
    }
}
