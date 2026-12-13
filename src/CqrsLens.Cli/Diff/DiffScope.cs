using static CqrsLens.CliRunner;

namespace CqrsLens;

/// <summary>Match a scoped CLI scan to the same selectors in a base checkout, not to all its projects.</summary>
internal sealed record DiffScope(ScanTarget Target, IReadOnlyList<string> Selectors)
{
    internal IEnumerable<string> Inputs => Selectors.Concat(Target.ProjectScope!)
        .Append(Path.Combine(Target.ConfigRoot, ConfigurationLoader.FileName));

    internal static DiffScope? Resolve(CliOptions options, PreparedScan head)
    {
        if (options.DiffPath is not { } path) return null;
        var folder = Directory.Exists(path);
        var file = !folder && (SolutionFileReader.IsSolutionFile(path) || path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        if (!folder && !file) return null; // Existing JSON snapshot path, with no selector metadata.
        if (head.ProjectScope is null)
        {
            if (file) throw Mismatch("a folder cannot be compared to a selected solution or project");
            return null;
        }

        var relative = (head.WorkspaceSolutions ?? [Path.GetFullPath(options.Path!)])
            .Select(p => Path.GetRelativePath(head.RootPath, p)).ToArray();
        if (file && relative.Length != 1) throw Mismatch("a multi-solution scan requires a base folder");
        if (head.ProjectScope.FirstOrDefault(p => !File.Exists(p)) is { } missing)
            throw Mismatch($"the head solution lists a missing project: {missing}");

        // An explicit file must have the same path relative to its scan root. Infer that
        // root from the selector depth, never by searching the checkout for a similar name.
        var root = Path.GetFullPath(path);
        if (file)
        {
            foreach (var _ in relative[0].Split(Path.DirectorySeparatorChar))
                root = Path.GetDirectoryName(root) ?? throw Mismatch($"expected a base file matching '{relative[0]}'");
            if (!PathComparer.Ordinal.Equals(Path.Combine(root, relative[0]), Path.GetFullPath(path)))
                throw Mismatch($"expected a base file matching '{relative[0]}'");
        }

        var selectors = relative.Select(p => Path.GetFullPath(p, root)).ToArray();
        foreach (var selector in selectors)
        {
            if (!WithinRoot(selector, root)) throw Mismatch($"base selector outside the comparison root: {selector}");
            if (!File.Exists(selector)) throw Mismatch($"missing base selector: {selector}");
        }
        ScanTarget target;
        try
        {
            target = head.WorkspaceSolutions is null
                ? ScanPreparer.ResolveScanTarget(selectors[0])
                : ScanPreparer.ResolveWorkspaceTarget(selectors);
        }
        catch (CliFailureException ex) { throw Mismatch(ex.Message); }

        if (!PathComparer.Ordinal.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(target.Root)))
            throw Mismatch("the base and head selectors resolve to different scan roots");
        foreach (var project in target.ProjectScope!)
        {
            if (!WithinRoot(project, root)) throw Mismatch($"base project outside the comparison root: {project}");
            if (!File.Exists(project)) throw Mismatch($"the base solution lists a missing project: {project}");
        }
        return new DiffScope(target, selectors);
    }

    private static bool WithinRoot(string path, string root) =>
        McpPathGuard.TryValidatePath(path, root, [], false, out _, out _);

    private static DiffException Mismatch(string reason) =>
        new($"--diff scope mismatch: {reason}. Pass the corresponding base folder or matching solution/project file, or compare two full folders.");
}
