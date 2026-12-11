using System.Text.Json.Serialization;
using System.Text.Json;

namespace CqrsLens;

/// <summary>Reads and deserializes .cqrslens.json. By default the file is looked up only at the scan root so a parent repository's config cannot silently affect a nested scan. --config can point at an explicit file.</summary>
public static class ConfigurationLoader {
    public const string FileName = ".cqrslens.json";
    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    public static CqrsLensSettings Load(string scanRoot, string? explicitPath = null) {
        var path = ResolvePath(scanRoot, explicitPath);
        if (path is null) return CqrsLensSettings.Empty;
        CqrsLensConfiguration? config;
        try {
            var json = BoundedFileReader.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                throw new ConfigurationException($"config file is empty: {path}");
            config = JsonSerializer.Deserialize<CqrsLensConfiguration>(json, JsonOptions);
        } catch (ConfigurationException) {
            throw;
        } catch (JsonException ex) {
            throw new ConfigurationException($"invalid config '{path}': {ex.Message}");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
            throw new ConfigurationException($"could not read config '{path}': {ex.Message}");
        }
        if (config is null)
            throw new ConfigurationException($"config file is empty: {path}");
        return ConfigurationValidator.Validate(path, config);
    }
    private static string? ResolvePath(string scanRoot, string? explicitPath) {
        if (explicitPath is null) { var defaultPath = Path.Combine(scanRoot, FileName); return File.Exists(defaultPath) ? defaultPath : null; }
        string path;
        try {
            path = Path.GetFullPath(explicitPath);
        } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) {
            throw new ConfigurationException($"invalid config path '{explicitPath}': {ex.Message}");
        }
        return File.Exists(path) ? path : throw new ConfigurationException($"config file not found: {explicitPath}");
    }

    internal static class ConfigurationValidator {
        public static CqrsLensSettings Validate(string path, CqrsLensConfiguration config) {
            var analysis = ValidateAnalysisMode(path, config.Analysis);
            var render = ValidateRenderMode(path, config.Render);
            var cqrsMapSplit = ValidateCqrsMapSplit(path, config.CqrsMapSplit);
            var markers = ValidateMarkerNames(path, "markers", config.Markers);
            var watermark = ValidateWatermark(path, config.Watermark);
            var handlerMarkers = ValidateMarkerNames(path, "handlerMarkers", config.HandlerMarkers);
            var include = ValidatePatterns(path, "include", config.Include);
            var exclude = ValidatePatterns(path, "exclude", config.Exclude);
            var layers = ValidateLayers(path, config.Layers);
            var rules = ValidateRules(path, config.Rules);
            var architectureRules = ValidateArchitectureRules(path, config.ArchitectureRules);
            var metricThresholds = ValidateMetricThresholds(path, config.Metrics);
            return new CqrsLensSettings(path, analysis, markers, handlerMarkers, include, exclude, layers, rules, render, watermark, cqrsMapSplit) {
                ArchitectureRules = architectureRules, MetricThresholds = metricThresholds,
            };
        }
        private static CqrsMapSplitMode? ValidateCqrsMapSplit(string path, string? value) {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return CqrsMapSplitValues.TryParse(value, out var mode) ? mode
                : throw Invalid(path, $"unknown cqrsMapSplit '{value}' - use {CqrsMapSplitValues.Accepted}");
        }
        private static AnalysisMode? ValidateAnalysisMode(string path, string? value) {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value.Trim().ToLowerInvariant() switch {
                "text" => AnalysisMode.Text, "roslyn" => AnalysisMode.Roslyn, _ => throw Invalid(path, $"unknown analysis mode '{value}' - use text or roslyn"),
            };
        }
        private static DiagramRenderMode? ValidateRenderMode(string path, string? value) {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return value.Trim().ToLowerInvariant() switch {
                "mermaid" => DiagramRenderMode.Mermaid, "interactive" => DiagramRenderMode.Interactive,
                "svg" => DiagramRenderMode.Svg, _ => throw Invalid(path, $"unknown render mode '{value}' - use mermaid, interactive, or svg"),
            };
        }
        private static string? ValidateWatermark(string path, string? value) {
            if (value is null) return null;
            if (string.IsNullOrWhiteSpace(value)) throw Invalid(path, "watermark cannot be an empty value");
            return value.Trim();
        }
        private static IReadOnlySet<string> ValidateMarkerNames(string path, string property, IReadOnlyList<string>? values) {
            var markers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var marker in values ?? Array.Empty<string>()) {
                if (string.IsNullOrWhiteSpace(marker))
                    throw Invalid(path, $"{property} cannot contain an empty value");
                markers.Add(CSharpScanner.SimpleName(marker.Trim()));
            }
            return markers;
        }
        private static IReadOnlyList<string> ValidatePatterns(string path, string property, IReadOnlyList<string>? patterns) {
            var raw = patterns ?? Array.Empty<string>();
            var values = new string[raw.Count];
            for (var i = 0; i < raw.Count; i++) {
                var p = raw[i];
                if (string.IsNullOrWhiteSpace(p))
                    throw Invalid(path, $"{property} cannot contain an empty value");
                values[i] = p.Trim();
            }
            try {
                _ = new SourcePathFilter(property == "include" ? values : null, property == "exclude" ? values : null);
            } catch (Exception ex) when (ex is ArgumentException or NotSupportedException) {
                throw Invalid(path, $"invalid {property} glob: {ex.Message}");
            }
            return values;
        }
        private static IReadOnlyDictionary<string, string> ValidateLayers(string path, IReadOnlyDictionary<string, string>? layers) {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (project, layer) in layers ?? new Dictionary<string, string>()) {
                if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(layer))
                    throw Invalid(path, "layers require non-empty project names and layer names");
                result[project.Trim()] = layer.Trim();
            }
            return result;
        }
        private static IReadOnlyDictionary<string, CheckSeverity?> ValidateRules(string path, IReadOnlyDictionary<string, string>? rules) {
            var result = new Dictionary<string, CheckSeverity?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (code, severity) in rules ?? new Dictionary<string, string>()) {
                var known = KnownRules.All.FirstOrDefault(rule => string.Equals(rule, code, StringComparison.OrdinalIgnoreCase));
                if (known is null) {
                    throw Invalid(path, $"unknown rule '{code}' - known rules: {string.Join(", ", KnownRules.All)}");
                }
                if (string.IsNullOrWhiteSpace(severity)) {
                    throw Invalid(path, $"invalid severity '{severity}' for rule '{code}' - use off, warning or error");
                }
                result[known] = severity.Trim().ToLowerInvariant() switch {
                    "off" => null, "warning" => CheckSeverity.Warning, "error" => CheckSeverity.Error, _ => throw Invalid(
                        path, $"invalid severity '{severity}' for rule '{code}' - use off, warning or error"),
                };
            }
            return result;
        }
        private static IReadOnlyList<ArchitectureRule> ValidateArchitectureRules(string path, IReadOnlyList<ArchitectureRuleConfiguration>? rules) {
            var result = new List<ArchitectureRule>();
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules ?? Array.Empty<ArchitectureRuleConfiguration>()) {
                if (rule is null) throw Invalid(path, "architectureRules cannot contain null entries");
                var id = rule.Id?.Trim() ?? "";
                if (id.Length == 0 || id.Length > 100 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    throw Invalid(path, $"architecture rule id '{rule.Id}' must be 1-100 characters of letters, digits, '-', '_' or '.'");
                if (KnownRules.All.Contains(id, StringComparer.OrdinalIgnoreCase))
                    throw Invalid(path, $"architecture rule id '{id}' collides with a built-in rule code");
                if (!ids.Add(id)) throw Invalid(path, $"architecture rule id '{id}' is used more than once");
                var severity = (rule.Severity?.Trim().ToLowerInvariant() ?? "warning") switch {
                    "warning" => CheckSeverity.Warning, "error" => CheckSeverity.Error,
                    _ => throw Invalid(path, $"architecture rule '{id}': invalid severity '{rule.Severity}' - use warning or error"),
                };
                var isDependency = rule.MustNotDependOn is { Count: > 0 } || rule.From is { Count: > 0 };
                var isConvention = rule.Types is not null || rule.NameMatches is not null || rule.NamespaceMatches is not null || rule.In is { Count: > 0 };
                if (isDependency == isConvention)
                    throw Invalid(path, $"architecture rule '{id}' must be either a dependency rule (from + mustNotDependOn) or a convention rule (types + nameMatches/namespaceMatches)");
                var because = string.IsNullOrWhiteSpace(rule.Because) ? null : rule.Because.Trim();
                if (isDependency) {
                    var from = Selectors(path, id, "from", rule.From);
                    var targets = Selectors(path, id, "mustNotDependOn", rule.MustNotDependOn);
                    if (from.Count == 0 || targets.Count == 0) throw Invalid(path, $"architecture rule '{id}' needs both from and mustNotDependOn");
                    if (from.Any(f => f.Kind == RuleSelectorKind.Package)) throw Invalid(path, $"architecture rule '{id}': from cannot select packages");
                    if (from.Any(f => f.Kind == RuleSelectorKind.Namespace) && targets.Any(t => t.Kind is not RuleSelectorKind.Namespace))
                        throw Invalid(path, $"architecture rule '{id}': a namespace 'from' can only be checked against namespace targets");
                    result.Add(new ArchitectureRule(id, ArchitectureRuleKind.Dependency, severity, because) {
                        From = from, MustNotDependOn = targets, Transitive = rule.Transitive ?? true,
                    });
                } else {
                    if (rule.Transitive is not null) throw Invalid(path, $"architecture rule '{id}': transitive only applies to dependency rules");
                    var types = rule.Types?.Trim().ToLowerInvariant() switch {
                        "requests" => RuleTypeSet.Requests, "commands" => RuleTypeSet.Commands, "queries" => RuleTypeSet.Queries,
                        "handlers" => RuleTypeSet.Handlers, "notifications" => RuleTypeSet.Notifications,
                        "notificationhandlers" => RuleTypeSet.NotificationHandlers, "validators" => RuleTypeSet.Validators,
                        "dbcontexts" => RuleTypeSet.DbContexts,
                        _ => throw Invalid(path, $"architecture rule '{id}': types must be one of requests, commands, queries, handlers, notifications, notificationHandlers, validators, dbContexts"),
                    };
                    var scope = Selectors(path, id, "in", rule.In);
                    if (scope.Any(s => s.Kind == RuleSelectorKind.Package)) throw Invalid(path, $"architecture rule '{id}': in cannot select packages");
                    if (rule.NameMatches is null && rule.NamespaceMatches is null)
                        throw Invalid(path, $"architecture rule '{id}' needs nameMatches and/or namespaceMatches");
                    result.Add(new ArchitectureRule(id, ArchitectureRuleKind.Convention, severity, because) {
                        Types = types, In = scope, NameMatches = Pattern(path, id, "nameMatches", rule.NameMatches),
                        NamespaceMatches = Pattern(path, id, "namespaceMatches", rule.NamespaceMatches),
                    });
                }
            }
            return result;
        }
        private static MetricThresholds ValidateMetricThresholds(string path, MetricThresholdsConfiguration? metrics) {
            if (metrics is null) return MetricThresholds.None;
            int? Positive(string property, int? value) => value is null or > 0 ? value
                : throw Invalid(path, $"metrics.{property} must be a positive whole number, got {value}");
            ComponentMetricLimits? Limits(string group, ComponentLimitsConfiguration? limits) => limits is null ? null : new ComponentMetricLimits {
                MaxLines = Positive($"components.{group}.maxLines", limits.MaxLines),
                MaxConstructorDependencies = Positive($"components.{group}.maxConstructorDependencies", limits.MaxConstructorDependencies),
                MaxFanOut = Positive($"components.{group}.maxFanOut", limits.MaxFanOut),
                MaxCyclomaticComplexity = Positive($"components.{group}.maxCyclomaticComplexity", limits.MaxCyclomaticComplexity),
            };
            return new MetricThresholds {
                MaxHandlerLines = Positive("maxHandlerLines", metrics.MaxHandlerLines),
                MaxConstructorDependencies = Positive("maxConstructorDependencies", metrics.MaxConstructorDependencies),
                MaxFanOut = Positive("maxFanOut", metrics.MaxFanOut),
                MaxCyclomaticComplexity = Positive("maxCyclomaticComplexity", metrics.MaxCyclomaticComplexity),
                Service = Limits("service", metrics.Components?.Service), Entity = Limits("entity", metrics.Components?.Entity),
                Endpoint = Limits("endpoint", metrics.Components?.Endpoint), DbContext = Limits("dbContext", metrics.Components?.DbContext),
            };
        }
        private static List<RuleSelector> Selectors(string path, string id, string property, IReadOnlyList<string>? values) {
            var list = new List<RuleSelector>();
            foreach (var value in values ?? Array.Empty<string>()) {
                if (!RuleSelector.TryParse(value ?? "", out var selector, out var error)) throw Invalid(path, $"architecture rule '{id}' {property}: {error}");
                list.Add(selector!);
            }
            return list;
        }
        private static NamePattern? Pattern(string path, string id, string property, string? value) {
            if (value is null) return null;
            return NamePattern.TryCreate(value, out var pattern, out var error) ? pattern : throw Invalid(path, $"architecture rule '{id}' {property}: {error}");
        }
        private static ConfigurationException Invalid(string path, string message) => new($"invalid config '{path}': {message}");
    }

    internal sealed class CqrsLensConfiguration {
        [JsonPropertyName("$schema")] public string? Schema { get; set; }
        public string? Analysis { get; set; } public string? Render { get; set; }
        public string? CqrsMapSplit { get; set; } public string? Watermark { get; set; }
        public List<string>? Markers { get; set; } public List<string>? HandlerMarkers { get; set; }
        public List<string>? Include { get; set; } public List<string>? Exclude { get; set; }
        public Dictionary<string, string>? Layers { get; set; } public Dictionary<string, string>? Rules { get; set; }
        public List<ArchitectureRuleConfiguration>? ArchitectureRules { get; set; }
        public MetricThresholdsConfiguration? Metrics { get; set; }
    }

    internal sealed class MetricThresholdsConfiguration {
        public int? MaxHandlerLines { get; set; } public int? MaxConstructorDependencies { get; set; }
        public int? MaxFanOut { get; set; } public int? MaxCyclomaticComplexity { get; set; }
        public ComponentGroupsConfiguration? Components { get; set; }
    }

    internal sealed class ComponentGroupsConfiguration {
        public ComponentLimitsConfiguration? Service { get; set; } public ComponentLimitsConfiguration? Entity { get; set; }
        public ComponentLimitsConfiguration? Endpoint { get; set; } public ComponentLimitsConfiguration? DbContext { get; set; }
    }

    internal sealed class ComponentLimitsConfiguration {
        public int? MaxLines { get; set; } public int? MaxConstructorDependencies { get; set; }
        public int? MaxFanOut { get; set; } public int? MaxCyclomaticComplexity { get; set; }
    }

    internal sealed class ArchitectureRuleConfiguration {
        public string? Id { get; set; } public string? Severity { get; set; } public string? Because { get; set; }
        public List<string>? From { get; set; } public List<string>? MustNotDependOn { get; set; } public bool? Transitive { get; set; }
        public string? Types { get; set; } public List<string>? In { get; set; }
        public string? NameMatches { get; set; } public string? NamespaceMatches { get; set; }
    }

    internal static class CqrsMapSplitValues {
        internal const string Accepted = "count, feature or unsplit";
        internal static bool TryParse(string? value, out CqrsMapSplitMode mode) {
            switch (value?.Trim().ToLowerInvariant()) {
                case "count":
                    mode = CqrsMapSplitMode.Count;
                    return true;
                case "feature":
                    mode = CqrsMapSplitMode.Feature;
                    return true;
                case "unsplit":
                    mode = CqrsMapSplitMode.Unsplit;
                    return true;
                default:
                    mode = CqrsMapSplitMode.Count;
                    return false;
            }
        }
    }

    internal static class KnownRules {
        public static readonly string[] All = {
            ArchitectureChecker.MissingHandlerCode, ArchitectureChecker.MultipleHandlersCode,
            ArchitectureChecker.LayerViolationCode, ArchitectureChecker.ApplicationLayerViolationCode,
            ArchitectureChecker.CircularProjectDependencyCode, ArchitectureChecker.CommandWithoutValidatorCode,
            ArchitectureChecker.OrphanValidatorCode, ArchitectureChecker.OrphanNotificationCode,
            ArchitectureChecker.AmbiguousProjectNameCode, ArchitectureChecker.UnreachableRequestCode,
            ArchitectureChecker.UnpublishedNotificationCode, ArchitectureChecker.CircularServiceDependencyCode,
            MetricThresholdChecks.HandlerTooLongCode, MetricThresholdChecks.HandlerTooManyDependenciesCode,
            MetricThresholdChecks.HandlerHighFanOutCode, MetricThresholdChecks.HandlerTooComplexCode,
            MetricThresholdChecks.ComponentTooLongCode, MetricThresholdChecks.ComponentTooManyDependenciesCode,
            MetricThresholdChecks.ComponentHighFanOutCode, MetricThresholdChecks.ComponentTooComplexCode,
        };
    }
}
