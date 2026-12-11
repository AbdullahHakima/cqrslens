using System.Text.Json;

namespace CqrsLens;

/// <summary>JSON form of <see cref="WorkspaceTopologyInfo"/> (docs/design/cross-solution-microservices.md).</summary>
internal sealed class JsonWorkspace {
    public bool Distributed { get; set; }
    public List<JsonWorkspaceSolution> Solutions { get; set; } = new(); public List<JsonWorkspaceUnit> Units { get; set; } = new();
    public List<JsonWorkspaceLink> Links { get; set; } = new(); public List<JsonWorkspaceSystem> Systems { get; set; } = new();
    public SortedDictionary<string, int>? RefusedLinks { get; set; }

    internal sealed class JsonWorkspaceSolution {
        public string Path { get; set; } = ""; public string Role { get; set; } = ""; public string? Unit { get; set; }
        public List<string>? Of { get; set; } public int ProjectCount { get; set; }
    }

    internal sealed class JsonWorkspaceUnit {
        public string Name { get; set; } = ""; public string Kind { get; set; } = ""; public List<string> Solutions { get; set; } = new();
        public List<string> Hosts { get; set; } = new(); public List<string> Projects { get; set; } = new(); public List<string>? SharedProjects { get; set; }
    }

    internal sealed class JsonWorkspaceLink {
        public string Kind { get; set; } = ""; public string FromUnit { get; set; } = ""; public string ToUnit { get; set; } = "";
        public string FromProject { get; set; } = ""; public string ToProject { get; set; } = ""; public string Label { get; set; } = "";
        public JsonLocation? Location { get; set; }
    }

    internal sealed class JsonWorkspaceSystem { public List<string> Units { get; set; } = new(); public bool Distributed { get; set; } }

    internal static string Name<TEnum>(TEnum value) where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    internal static JsonWorkspace? From(WorkspaceTopologyInfo? workspace, Func<SourceLocation?, JsonLocation?> location) {
        if (workspace is null) return null;
        var json = new JsonWorkspace { Distributed = workspace.IsDistributed, RefusedLinks = workspace.RefusedLinks.Count > 0 ? new(workspace.RefusedLinks, StringComparer.Ordinal) : null };
        json.Solutions.AddRange(workspace.Solutions.Select(s => new JsonWorkspaceSolution {
            Path = s.Path, Role = Name(s.Role), Unit = s.Unit, Of = s.Of.Count > 0 ? s.Of.ToList() : null, ProjectCount = s.ProjectCount,
        }));
        json.Units.AddRange(workspace.Units.Select(u => new JsonWorkspaceUnit {
            Name = u.Name, Kind = Name(u.Kind), Solutions = u.Solutions.ToList(), Hosts = u.Hosts.ToList(), Projects = u.Projects.ToList(),
            SharedProjects = u.SharedProjects.Count > 0 ? u.SharedProjects.ToList() : null,
        }));
        json.Links.AddRange(workspace.Links.Select(l => new JsonWorkspaceLink {
            Kind = Name(l.Kind), FromUnit = l.FromUnit, ToUnit = l.ToUnit, FromProject = l.FromProject, ToProject = l.ToProject, Label = l.Label,
            Location = location(l.Location),
        }));
        json.Systems.AddRange(workspace.Systems.Select(s => new JsonWorkspaceSystem { Units = s.Units.ToList(), Distributed = s.Distributed }));
        return json;
    }
}
