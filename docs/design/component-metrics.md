# Component metrics (P5.2, extends R3)

Status: implemented on `hardening/2026-12` (P5.2). Extends [handler-metrics.md](handler-metrics.md) from handlers to the other types a reviewer reads.

## Goal

R3 answers "which slices are too big or too tangled?" for handlers. Size and coupling usually pile up elsewhere too:
in application services, in domain entities and aggregates, in endpoint and controller classes, and in DbContexts. This item
measures those types with the same calculator, makes limits on them opt-in checks, and adds a fan-out that also counts framework
types when the Roslyn backend has a semantic model.

## Which types are measured

Each type is measured once, with the first kind that applies in this order:

| Kind | JSON `kind` | Found from |
|---|---|---|
| DbContext | `dbContext` | every scanned DbContext (`dbContexts[]`) |
| Controller | `controller` | the class that declares an HTTP/gRPC entrypoint or endpoint, when it is named `*Controller` or derives from `Controller`/`ControllerBase`/`ApiController` |
| Endpoint | `endpoint` | the class that declares any other HTTP/gRPC entrypoint or endpoint (minimal-API modules such as eShop's `OrdersApi`, endpoint groups, FastEndpoints classes) |
| Aggregate root | `aggregateRoot` | an entity or domain class whose base chain implements `IAggregateRoot` or reaches a base type named `*AggregateRoot` |
| Entity | `entity` | an EF-mapped entity (`dbContexts[].entities[]`), or a non-abstract class whose base chain reaches a type named `*Entity`/`EntityBase` |
| Service | `service` | the single resolved implementation of a service interface (`ServiceResolutions`, declared in source and not ambiguous) |

Handlers, notification handlers, validators and pipeline behaviors are never listed here. They already have their own sections. Types
in test projects are measured but never checked, as with handlers. An entrypoint written in top-level statements (`Program.cs`) has
no declaring type, so it gives no row.

Why this order: a DbContext is also a resolved service in most codebases, and an endpoint class can implement an interface. The
most specific kind wins so that no type is counted twice.

## What is measured

The same four numbers as R3, with the same counting rules and the same syntax-only calculator, so text and Roslyn modes agree:
`lines`, `constructorDependencies`, `fanOut` (distinct source-declared types named in the declaration) and `cyclomaticComplexity`
with `mostComplexMember`.

### Framework fan-out (Roslyn mode only)

New field `frameworkFanOut`, set on handler and component metrics only in Roslyn mode. It is the number of distinct named types
referenced in the declaration that bind, through the semantic model, to a type **not** declared in scanned source: BCL types
(`HttpClient`, `TimeProvider`, `List<T>`) and the contract shims CqrsLens adds (MediatR, FluentValidation, EF Core). C# keyword
types (`int`, `string`, `object`, `void`, …) are left out. Generic instantiations count once per definition (`List<int>` and
`List<Order>` are one).

Limits, written into the docs:
- The Roslyn compilation references the BCL that CqrsLens runs on, not each project's NuGet packages. A package type that has no
  shim (`ILogger<T>`, `IMapper`, ASP.NET Core types) does not bind and is **not** counted. The field is a lower bound.
- In text mode there is no semantic model, so the field is absent (`null`), not zero. A syntax-only scan cannot tell
  `ILogger<T>` from a local type parameter, so text mode does not guess.
- `fanOut` is unchanged in both modes and stays the number the thresholds use, so a check never fires in one mode and not the other.

## Thresholds as checks

Opt-in, per group, under `metrics.components` in `.cqrslens.json`. A group that is not configured runs no check:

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

Groups: `service`; `entity` (entities and aggregate roots); `endpoint` (endpoints and controllers); `dbContext`. Unknown groups or
keys, and values that are not positive whole numbers, are config errors.

| Limit | Check code |
|---|---|
| `maxLines` | `ComponentTooLong` |
| `maxConstructorDependencies` | `ComponentTooManyDependencies` |
| `maxFanOut` | `ComponentHighFanOut` |
| `maxCyclomaticComplexity` | `ComponentTooComplex` |

Four codes, not sixteen: the message names the kind ("Service `X` has 412 lines of code (limit 300)."), and `rules` can turn the codes
off or into errors like every built-in check. Findings are warnings, flow into `--strict`, baselines and SARIF (with rule metadata).
The thresholds are part of the analysis cache key.

Why not default limits: the same reason as R3. Defaults would add warnings to every existing baseline on upgrade.

### Limits of the measurement

- Syntax only (both modes): a `partial` type is one entry measured over all its declarations in the same project (P7.4): lines add
  up, constructor dependencies and complexity take the largest part, fan-out is the union. Parts in designer or generator files
  (`*.Designer.cs`, `*.g.cs`, `*.g.i.cs`, `*.generated.cs`) are not added. "Same project" is the owning project file, so two
  same-named projects never merge their types. Generated code that is not in the scanned
  files is not measured. Roslyn's framework fan-out follows the symbol's declarations, which in the single compilation can include a
  same-named partial type of another project.
- For entities, `constructorDependencies` is the largest constructor parameter count; it is a size signal, not DI coupling.
- Entity and aggregate recognition is by base-type names (`*Entity`, `EntityBase`, `IAggregateRoot`, `*AggregateRoot`) along scanned
  base chains, plus EF-mapped entities. A domain class with none of these and no `DbSet` is not listed.
- Text mode has no `frameworkFanOut`; see above for why Roslyn's is a lower bound.

## Surfaces

- JSON: a new top-level `componentMetrics[]` array: `name`, `fullName`, `kind`, `project`, `location`, `metrics` (including
  `frameworkFanOut` in Roslyn mode). Handler `metrics` also gain `frameworkFanOut` in Roslyn mode. Additive; schema version unchanged.
- SARIF: the four check codes with rule descriptions.
- CLI reports (Markdown, HTML): a "Component Metrics" section, most complex first, top 20, breaches marked.
- MCP: `get_system_overview` lists the most complex components (respecting its `service` filter); `check_architecture` shows the
  threshold findings like any check.
- VS Code: a CodeLens on each measured component type, with the same wording as the handler lens.

## Tests

- One fixture per kind, with exact expected numbers; the kind order (a DbContext that is also a service is listed once, as a DbContext).
- Text and Roslyn modes give identical `componentMetrics` apart from `frameworkFanOut`; text mode never sets it.
- Framework fan-out counts BCL types, ignores keyword types, counts a generic definition once, and ignores unresolved package types.
- Each limit fires above and not at the limit; test projects are skipped; config validation errors; the cache key changes with
  the thresholds; SARIF rule metadata.
