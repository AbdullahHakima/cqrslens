using System.Text.RegularExpressions;

namespace CqrsLens;

/// <summary>
/// The conditional-compilation symbols of a project's default <c>dotnet build</c> (Debug configuration): DEBUG,
/// TRACE, the implicit target-framework symbols of every declared TFM, and literal <c>DefineConstants</c>.
/// Framework-shaped symbols are unknown (null) when no TFM could be read, so such regions are left as written.
/// </summary>
internal sealed partial class PreprocessorSymbols {
    private static readonly string[] FrameworkVersions = ["20", "35", "40", "45", "451", "452", "46", "461", "462", "47", "471", "472", "48", "481"];
    private static readonly string[] CoreAppVersions = ["1.0", "1.1", "2.0", "2.1", "2.2", "3.0", "3.1"];
    private static readonly string[] StandardVersions = ["1.0", "1.1", "1.2", "1.3", "1.4", "1.5", "1.6", "2.0", "2.1"];
    private readonly HashSet<string> _defined = new(StringComparer.Ordinal);
    private readonly bool _frameworkKnown;

    private PreprocessorSymbols(bool frameworkKnown) { _frameworkKnown = frameworkKnown; }

    public static PreprocessorSymbols For(ProjectInfo project) {
        var symbols = new PreprocessorSymbols(project.TargetFrameworks.Count > 0);
        symbols._defined.Add("DEBUG");
        symbols._defined.Add("TRACE");
        foreach (var tfm in project.TargetFrameworks) AddFrameworkSymbols(symbols._defined, tfm);
        foreach (var constant in project.DefineConstants) symbols._defined.Add(constant);
        return symbols;
    }

    /// <summary>Identity of the symbol set. A file's parse depends on it, so cached parses are reused only under the same signature.</summary>
    public string Signature => (_frameworkKnown ? "1|" : "0|") + string.Join(";", _defined.OrderBy(d => d, StringComparer.Ordinal));

    public bool? IsDefined(string name) {
        if (_defined.Contains(name)) return true;
        if (!_frameworkKnown && FrameworkSymbolRegex().IsMatch(name)) return null;
        return false;
    }

    internal static void AddFrameworkSymbols(ISet<string> defined, string tfm) {
        var lower = tfm.Trim().ToLowerInvariant();
        var dash = lower.IndexOf('-');
        if (dash > 0) {
            var platform = Regex.Replace(lower[(dash + 1)..], "[0-9.]+$", "");
            if (platform.Length > 0) defined.Add(platform.ToUpperInvariant());
            lower = lower[..dash];
        }
        if (lower.StartsWith("netstandard", StringComparison.Ordinal)) {
            defined.Add("NETSTANDARD");
            AddVersioned(defined, "NETSTANDARD", lower["netstandard".Length..], StandardVersions);
        } else if (lower.StartsWith("netcoreapp", StringComparison.Ordinal)) {
            defined.Add("NETCOREAPP");
            AddVersioned(defined, "NETCOREAPP", lower["netcoreapp".Length..], CoreAppVersions);
        } else if (lower.StartsWith("net", StringComparison.Ordinal) && lower.Contains('.', StringComparison.Ordinal)
                   && Version.TryParse(lower[3..], out var modern) && modern.Major >= 5) {
            defined.Add("NET");
            defined.Add("NETCOREAPP");
            defined.Add($"NET{modern.Major}_{modern.Minor}");
            for (var major = 5; major <= modern.Major; major++) defined.Add($"NET{major}_0_OR_GREATER");
            if (modern.Minor > 0) defined.Add($"NET{modern.Major}_{modern.Minor}_OR_GREATER");
            foreach (var core in CoreAppVersions) defined.Add($"NETCOREAPP{core.Replace('.', '_')}_OR_GREATER");
        } else if (lower.StartsWith("net", StringComparison.Ordinal) && Array.IndexOf(FrameworkVersions, lower[3..]) is var index and >= 0) {
            defined.Add("NETFRAMEWORK");
            defined.Add($"NET{FrameworkVersions[index]}");
            for (var i = 0; i <= index; i++) defined.Add($"NET{FrameworkVersions[i]}_OR_GREATER");
        }
    }

    private static void AddVersioned(ISet<string> defined, string prefix, string version, string[] ordered) {
        var index = Array.IndexOf(ordered, version);
        if (index < 0) return;
        defined.Add(prefix + version.Replace('.', '_'));
        for (var i = 0; i <= index; i++) defined.Add($"{prefix}{ordered[i].Replace('.', '_')}_OR_GREATER");
    }

    [GeneratedRegex("^(NET|NETCOREAPP|NETSTANDARD|NETFRAMEWORK)([0-9_]*(_OR_GREATER)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex FrameworkSymbolRegex();
}
