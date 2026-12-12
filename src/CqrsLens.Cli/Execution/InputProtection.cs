using static CqrsLens.CliRunner;

namespace CqrsLens;

/// <summary>Reject input and output collisions before the first file of a command is written.</summary>
internal static class InputProtection {
    public static void ValidateScan(CliOptions options, PreparedScan scan, ReportOutputPaths report,
        IReadOnlyList<(string Name, string Source)> diagrams, DiffScope? diffScope) {
        // A streamed slice has no report file, but its side files are still destinations.
        var outputs = new List<string?> { report.Report, report.Sarif, report.Summary, report.Diff, options.WriteBaselinePath };
        foreach (var (name, _) in diagrams) {
            if (options.ExportSvgDirectory is not null)
                outputs.Add(Path.Combine(options.ExportSvgDirectory, name));
            if (options.ExportMermaidDirectory is not null)
                outputs.Add(Path.Combine(options.ExportMermaidDirectory, Path.ChangeExtension(name, ".mmd")));
        }
        Validate(options, scan, outputs, [options.BaselinePath, options.DiffPath, .. diffScope?.Inputs ?? []]);
    }

    public static void Validate(CliOptions options, PreparedScan scan, IEnumerable<string?> outputs, IEnumerable<string?>? otherInputs = null) {
        var destinations = new HashSet<string>(PathComparer.Ordinal);
        foreach (var output in outputs) {
            if (string.IsNullOrEmpty(output)) continue;
            if (!destinations.Add(Canonical(output)))
                throw new CliFailureException($"Output paths must be different files: {output}", ExitCodes.Usage);
        }
        if (destinations.Count == 0) return;

        // A solution's scan root is a directory, not the positional file the user supplied.
        string?[] inputs = [scan.ProjectScope is null ? null : options.Path, .. options.ExtraPaths, scan.Settings.ConfigPath,
            options.SourceOverlays is null ? options.OverlaysPath : null, options.ProposalPath,
            options.SliceDesignPath, options.TddCheckPath, options.TestResultsPath];
        foreach (var input in inputs.Concat(otherInputs ?? [])) Check(input);
        foreach (var path in scan.SourceOverlays.Keys) Check(SourceOverlays.ResolveInputPath(scan.RootPath, path));

        void Check(string? input) {
            if (input is not null && destinations.Contains(Canonical(input)))
                throw new CliFailureException($"Output would overwrite input file: {input}", ExitCodes.Usage);
        }
    }

    private static string Canonical(string path) {
        try {
            if (McpPathGuard.TryResolveCanonicalPath(Path.GetFullPath(path), out var canonical, out var error))
                return canonical;
            throw new CliFailureException(error ?? $"Cannot resolve path: {path}", ExitCodes.Usage);
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
            throw new CliFailureException($"Invalid path: {path}", ExitCodes.Usage);
        }
    }
}
