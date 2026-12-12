namespace CqrsLens;

/// <summary>Validate every destination before writing even the first output of a multi-file command.</summary>
internal static class InputProtection {
    public static void Validate(CliOptions options, string? config, IEnumerable<string?> outputs,
        IEnumerable<string>? designs = null) {
        var destinations = new HashSet<string>(PathComparer.Ordinal);
        foreach (var output in outputs) {
            if (string.IsNullOrEmpty(output)) continue;
            if (!destinations.Add(Canonical(output)))
                throw new CliFailureException($"Output paths must be different files: {output}", ExitCodes.Usage);
        }
        if (destinations.Count == 0) return;
        string?[] inputs = [config, options.BaselinePath, options.DiffPath, options.ProposalPath,
            options.SliceDesignPath, options.TddCheckPath, options.TestResultsPath];
        foreach (var input in inputs.Concat(designs ?? Array.Empty<string>())) {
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
