# CqrsLens configuration

CqrsLens looks for `.cqrslens.json` at the scan root:

```bash
cqrslens .                 # reads ./.cqrslens.json when present
cqrslens src --config ci/cqrslens.json
```

`--config` points at an explicit file (relative to the current directory). CLI
flags override the matching config values; config is validated strictly, so an
unknown key or invalid value fails with exit code `1` instead of being ignored.

## Example

```json
{
  "$schema": "https://raw.githubusercontent.com/AbdullahHakima/cqrslens/main/cqrslens.schema.json",
  "analysis": "text",
  "render": "mermaid",
  "cqrsMapSplit": "count",
  "watermark": "CONTOSO ARCHITECTURE",
  "markers": ["ICommand", "IQuery"],
  "handlerMarkers": ["ICommandHandler", "IQueryHandler"],
  "include": ["src/**"],
  "exclude": [
    "**/Migrations/**",
    "**/Generated/**",
    "**/obj/**"
  ],
  "layers": {
    "Contoso.Domain": "Domain",
    "Contoso.Web": "Api"
  },
  "rules": {
    "MissingHandler": "error",
    "LayerViolation": "error",
    "CommandWithoutValidator": "warning",
    "AmbiguousProjectName": "off"
  }
}
```

## Settings

| Setting | Meaning |
| --- | --- |
| `analysis` | `text` (default) or `roslyn`. `--analysis` overrides it. |
| `render` | `mermaid` (default, browser-rendered via Mermaid.js) or `svg` (pre-rendered inline SVG, zero JavaScript). `--render` overrides it. |
| `cqrsMapSplit` | How the CQRS map is split: `count` (default; group by project, then balance into bounded parts), `feature` (one diagram per feature), or `unsplit` (one diagram per project, split further only when a map exceeds the renderer's safety limit). `--cqrs-map-split` overrides it. Reporting-only; does not change JSON output. |
| `watermark` | Optional custom watermark text rendered as block ASCII art in the console and embedded as a watermark stamp in Markdown, HTML, and JSON reports. `--watermark` overrides it. |
| `markers` | Custom marker interfaces that count as request roots. `--markers` overrides the list. |
| `handlerMarkers` | Custom handler-root interfaces for wrappers supplied by an external package. Source-declared wrappers are followed automatically. `--handler-markers` overrides the list. |
| `include` | Optional root-relative globs. When present, only matching source files are scanned. |
| `exclude` | Root-relative globs removed after `include`. |
| `layers` | Project-name to layer overrides; they replace the naming/folder classifier and feed the layer checks. |
| `rules` | Per-rule severity: `off`, `warning`, or `error`. |
| `architectureRules` | Your own dependency and naming rules; see [Custom architecture rules](#custom-architecture-rules). |
| `metrics` | Optional size and complexity limits for handlers and other types; see [Handler metric limits](#handler-metric-limits) and [Component metric limits](#component-metric-limits). |

Glob patterns use `/` separators and are matched case-insensitively:

- `**` crosses directory boundaries;
- `*` matches within one path segment;
- `?` matches one character.

For example, `**/Generated/**` excludes generated source in every folder, while
`src/**/*.cs` includes only C# files below `src/`.

## Rule codes

- `MissingHandler`
- `MultipleHandlers`
- `LayerViolation`
- `ApplicationLayerViolation`
- `CircularProjectDependency`
- `CommandWithoutValidator`
- `OrphanValidator`
- `OrphanNotification`
- `UnreachableRequest`
- `UnpublishedNotification`
- `AmbiguousProjectName`
- `HandlerTooLong`, `HandlerTooManyDependencies`, `HandlerHighFanOut`, `HandlerTooComplex` (only when the matching
  [metric limit](#handler-metric-limits) is set)
- `ComponentTooLong`, `ComponentTooManyDependencies`, `ComponentHighFanOut`, `ComponentTooComplex` (only when a
  [component limit](#component-metric-limits) is set)

Turning a rule `off` removes its findings from the report and from `--strict`
evaluation. Promoting a rule to `error` makes `--strict` fail when that finding
exists.

## Handler metric limits

Every report measures each request and notification handler from its syntax, with no build: lines of code,
constructor dependencies, fan-out (distinct source-declared types it uses) and the highest cyclomatic complexity of
any member. The exact counting rules are in [design/handler-metrics.md](design/handler-metrics.md).

Limits are opt-in. Each one you set turns on one warning, raised when a production handler goes above it:

```json
{
  "metrics": {
    "maxHandlerLines": 150,
    "maxConstructorDependencies": 6,
    "maxFanOut": 15,
    "maxCyclomaticComplexity": 10
  },
  "rules": { "HandlerTooComplex": "error" }
}
```

| Limit | Check code |
| --- | --- |
| `maxHandlerLines` | `HandlerTooLong` |
| `maxConstructorDependencies` | `HandlerTooManyDependencies` |
| `maxFanOut` | `HandlerHighFanOut` |
| `maxCyclomaticComplexity` | `HandlerTooComplex` |

Limits are inclusive: a handler exactly at the limit passes. Values must be positive whole numbers. Handlers in test
projects are measured but never checked. Use `rules` to make a check an `error` for `--strict`, or turn it `off`.

## Component metric limits

Reports also measure services, domain entities and aggregate roots, endpoint classes and controllers, and DbContexts
with the same four numbers (JSON `componentMetrics[]`, the "Component Metrics" report section). For entities,
"constructor dependencies" is simply the largest constructor parameter count. How each kind is recognised is in
[design/component-metrics.md](design/component-metrics.md).

Limits are opt-in per group under `metrics.components`; a group you leave out runs no check:

```json
{
  "metrics": {
    "components": {
      "service":   { "maxLines": 300, "maxConstructorDependencies": 8, "maxFanOut": 20, "maxCyclomaticComplexity": 15 },
      "entity":    { "maxLines": 400, "maxCyclomaticComplexity": 12 },
      "endpoint":  { "maxLines": 250, "maxConstructorDependencies": 6 },
      "dbContext": { "maxLines": 500 }
    }
  }
}
```

| Group | Applies to |
| --- | --- |
| `service` | Resolved implementations of service interfaces |
| `entity` | Entities and aggregate roots |
| `endpoint` | Endpoint classes and controllers |
| `dbContext` | DbContexts |

| Limit | Check code |
| --- | --- |
| `maxLines` | `ComponentTooLong` |
| `maxConstructorDependencies` | `ComponentTooManyDependencies` |
| `maxFanOut` | `ComponentHighFanOut` |
| `maxCyclomaticComplexity` | `ComponentTooComplex` |

The same rules as for handler limits apply: inclusive, positive whole numbers, test projects never checked, severity set
through `rules`. `maxFanOut` compares the source-type fan-out, which is the same in text and Roslyn modes. Roslyn mode also
reports `frameworkFanOut` (BCL and contract types that bind; package types without a reference are not counted), but no
limit uses it.

## Custom architecture rules

`architectureRules` adds project-specific rules on top of the built-in checks.
Each finding uses the rule `id` as its check code, so it appears in the
Markdown/HTML/JSON reports, SARIF (with the configured level and the `because`
text as the rule description), baselines, MCP `check_architecture`, and
`--strict` (only `"severity": "error"` rules fail it).

```json
{
  "architectureRules": [
    {
      "id": "domain-is-pure",
      "from": ["layer:Domain"],
      "mustNotDependOn": ["layer:Infrastructure", "package:Microsoft.EntityFrameworkCore*"],
      "severity": "error",
      "because": "The domain model must not know about persistence."
    },
    { "id": "handlers-named", "types": "handlers", "nameMatches": "*Handler" },
    { "id": "commands-home", "types": "commands", "namespaceMatches": "*.Commands", "in": ["project:*.Application"] }
  ]
}
```

Common fields:

| Field | Meaning |
| --- | --- |
| `id` | Required. 1-100 letters, digits, `-`, `_` or `.`; unique; must not equal a built-in rule code. |
| `severity` | `warning` (default) or `error`. |
| `because` | Optional reason, appended to each finding as `Reason: ...`. |

**Dependency rules** (`from` + `mustNotDependOn`) use selectors written
`kind:pattern`:

| Selector | In `from` | In `mustNotDependOn` | Evidence |
| --- | --- | --- | --- |
| `layer:Domain` | yes | yes | Project layer (classifier or `layers` overrides). |
| `project:*.Infrastructure` | yes | yes | Project name. |
| `package:Microsoft.EntityFrameworkCore*` | no | yes | Evaluated `PackageReference` items. |
| `namespace:Shop.Infrastructure.*` | yes | yes | Written `using` directives and project `<Using>` items. |

- Project and package targets follow project references transitively by
  default; the finding names the shortest reference path. Set
  `"transitive": false` to check direct references only. Projects whose name
  is shared by several `.csproj` files are not followed (the same rule the
  built-in layer checks use).
- A `namespace:` source selects files by the namespaces they declare and can
  only be checked against `namespace:` targets. Imports of the source
  namespace itself are ignored.
- Namespace evidence is the `using` directives as written (comments and
  strings are ignored). Fully qualified names in code without a `using` are
  not detected.

**Convention rules** (`types` + `nameMatches` and/or `namespaceMatches`) check
discovered shapes. `types` is one of `requests`, `commands`, `queries`,
`handlers`, `notifications`, `notificationHandlers`, `validators` or
`dbContexts`. `commands` and `queries` are requests whose kind is Command or
Query (by name suffix or explicit marker). The optional `in` list limits the
rule to `layer:`, `project:` or `namespace:` selectors.

Patterns: `*` matches any characters (dots included) and `?` matches one.
A trailing `.*` also matches the bare prefix, so `Shop.Domain.*` covers
`Shop.Domain` and everything below it. Layer, project and package names match
case-insensitively; type names and namespaces match case-sensitively.

## Projects and source filtering

`include` and `exclude` filter **source files**; project discovery still sees
all `.csproj` files so the project graph remains useful. Use `layers` to correct
a project's classification, or `exclude` generated source that should not affect
the CQRS map or checks.

## External handler wrappers

Source-declared handler abstractions are traversed automatically:

```csharp
public interface ICommandHandler<TCommand> : IRequestHandler<TCommand> { }
public sealed class CreateOrderHandler : ICommandHandler<CreateOrderCommand> { }
```

Some applications instead use wrappers from a package, for example
`Ardalis.SharedKernel.ICommandHandler<TCommand, TResult>`. Because that interface
is not in the scanned source, name it explicitly as a handler root:

```json
{
  "markers": ["ICommand", "IQuery"],
  "handlerMarkers": ["ICommandHandler", "IQueryHandler"]
}
```

or on the command line:

```bash
cqrslens . --markers ICommand,IQuery --handler-markers ICommandHandler,IQueryHandler
```

CqrsLens then reads the first generic argument as the request type, matching the
MediatR convention. Explicit configuration avoids guessing from a type name; the
default scan is unchanged.

FastEndpoints validators do not need configuration: `Validator<T>` is recognized
as a validator root and its first generic argument is linked using the same rules
as FluentValidation validators.
