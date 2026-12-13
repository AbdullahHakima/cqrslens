namespace CqrsLens;

public sealed class ProjectInfo {
    public required string Name { get; init; } public required string FilePath { get; init; }
    public required string DirectoryPath { get; init; } public string Layer { get; set; } = "Other";
    /// <summary>Stable across checkout locations. Never put a machine path into a finding or snapshot.</summary>
    internal string? RelativePath(string root) {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(FilePath)) return null;
        var path = Path.GetRelativePath(root, FilePath).Replace(Path.DirectorySeparatorChar, '/');
        return Path.IsPathRooted(path) || path.StartsWith("../", StringComparison.Ordinal) ? null : path;
    }

    // Raw Include values as written in the .csproj.
    public List<string> ReferenceIncludes { get; } = new();
    // Frozen per-scan bindings, never substituted into the raw includes or the reusable project evaluation.
    internal IReadOnlyDictionary<string, string>? SolutionReferencePaths { get; set; }
    // ReferenceIncludes resolved to project names found in the same scan.
    public List<string> ReferenceNames { get; } = new();
    // PackageReference Include values evaluated from Directory.Build.props/targets and .csproj.
    public List<string> PackageReferences { get; } = new();
    // Global <Using> items evaluated from Directory.Build.props/targets and .csproj.
    public List<UsingDirective> ProjectUsings { get; } = new();
    // True when <ImplicitUsings> is enable/true in Directory.Build.props/targets or .csproj.
    public bool ImplicitUsings { get; set; }
    // Evaluated <TargetFramework> and <TargetFrameworks> values, deduplicated case-insensitively.
    public List<string> TargetFrameworks { get; } = new();
    // <ProjectReference> items gated by a Condition on the item or an ancestor ItemGroup/When.
    public List<ConditionalProjectReference> ConditionalReferences { get; } = new();
    // Evaluated MSBuild SDK attribute or <Sdk Name="..." /> from the project file.
    public string? Sdk { get; set; }
    // Evaluated <OutputType> property (for example Exe, WinExe, Library).
    public string? OutputType { get; set; }
    // True for a pre-SDK (MSBuild 2003 namespace) project, which compiles only the files its <Compile> items list.
    public bool IsLegacyFormat { get; set; }
    // False when <EnableDefaultCompileItems> is false, so an SDK-style project also compiles only its listed items.
    public bool EnableDefaultCompileItems { get; set; } = true;
    // Literal <DefineConstants> symbols outside Release-only property groups (MSBuild $(...) references are ignored).
    public List<string> DefineConstants { get; } = new();
    // <Compile Include> items as absolute '/'-separated paths or globs, resolved against the project directory.
    public List<string> CompileIncludes { get; } = new();
    // <Compile Remove> items in the same form; a file removed here and not re-included is not compiled by this project.
    public List<string> CompileRemoves { get; } = new();
    // Evaluated <AssemblyName>, with $(MSBuildProjectName) substituted; null when unset or not literal after substitution.
    public string? AssemblyName { get; set; }
    // Evaluated <PackageId>, with $(MSBuildProjectName) and $(AssemblyName) substituted; null when unset.
    public string? PackageId { get; set; }
    // <Protobuf> items: the .proto files the project compiles and whether it generates the server, the client or both.
    public List<ProtobufItem> ProtobufItems { get; } = new();
    // The id a package built from this project is published under: PackageId, else AssemblyName, else the project name.
    public string PublishedPackageId => PackageId ?? AssemblyName ?? Name;
}
