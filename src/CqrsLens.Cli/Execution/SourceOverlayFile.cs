using System.Text.Json;

namespace CqrsLens;

/// <summary>Reads <c>--overlays FILE</c>: a JSON object mapping file paths to unsaved buffer text. Design: docs/design/unsaved-buffers.md.</summary>
internal static class SourceOverlayFile {
    internal static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    /// <summary>Overlay files hold whole buffers, so they may be larger than a config file.</summary>
    private const long MaxBytes = 64L * 1024 * 1024;

    internal static IReadOnlyDictionary<string, string> Read(string path) {
        string json;
        try { json = BoundedFileReader.ReadAllText(path, MaxBytes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
            throw new CliFailureException($"cannot read --overlays file '{path}': {ex.Message}", ExitCodes.Usage);
        }
        try {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("expected a JSON object of path -> text");
            var overlays = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject()) {
                if (property.Value.ValueKind != JsonValueKind.String) throw new JsonException($"the value for '{property.Name}' is not a string");
                // Relative paths are relative to the working directory, like every other path argument.
                overlays[Path.GetFullPath(property.Name)] = property.Value.GetString()!;
            }
            return overlays;
        } catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or PathTooLongException) {
            throw new CliFailureException($"invalid --overlays file '{path}': {ex.Message}", ExitCodes.Usage);
        }
    }
}
