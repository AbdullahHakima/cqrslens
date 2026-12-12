# Handler metrics (R3)

Status: implemented on `hardening/2026-12` (design written first, 4dc0919). Roadmap item R3 in `docs/hardening-2026-12.md`.

## Goal

Answer "which slices are getting too big or too tangled?" without a build. NDepend and SonarQube answer this per
type. CqrsLens should answer it per slice, where a team reads its code: the handler.

## What is measured

For every request handler and notification handler, from the Roslyn **syntax tree** of the declaring file (no
compilation, no restore, so the numbers are the same in text and Roslyn modes):

| Field | Meaning |
|---|---|
| `lines` | Lines of the handler's declaration that hold code: lines with at least one token. Blank lines, comment-only lines and `#region` lines do not count. A multi-line string literal counts every line it spans. |
| `constructorDependencies` | The largest parameter count among the instance constructors, including a primary constructor. This is the number of things DI must supply. |
| `fanOut` | Distinct source-declared types (classes, records, structs, interfaces found by the scan) named anywhere in the handler, except the handler itself and types nested in it. Framework and package types are not counted, because a syntax-only scan cannot tell `ILogger<T>` coupling from `string`. |
| `cyclomaticComplexity` | The highest McCabe complexity of any member (method, constructor, accessor, operator), or 0 for a declaration with no members. |
| `mostComplexMember` | The member with that complexity. On a tie, a method is named rather than a constructor. |

Cyclomatic complexity of a member is 1 plus one for each of: `if`, `case` label (not `default`), switch-expression arm
(not a discard `_` arm), `for`, `foreach`, `while`, `do`, `catch`, `?:`, `&&`, `||`, `??`, `??=`, and the `and` / `or`
pattern combinators. Lambdas and local functions inside a member count toward that member, because they are read as
part of it. That is the usual McCabe count, as used by Visual Studio code metrics and SonarQube's cyclomatic measure.

A handler whose declaration cannot be found in its file (generated code, a moved file) gets no metrics rather than
zeros.

## Thresholds as checks

`.cqrslens.json`:

```json
{
  "metrics": {
    "maxHandlerLines": 150,
    "maxConstructorDependencies": 6,
    "maxFanOut": 15,
    "maxCyclomaticComplexity": 10
  }
}
```

Each configured threshold turns on one check. A value above the threshold gives a finding on the handler:

| Threshold | Check code |
|---|---|
| `maxHandlerLines` | `HandlerTooLong` |
| `maxConstructorDependencies` | `HandlerTooManyDependencies` |
| `maxFanOut` | `HandlerHighFanOut` |
| `maxCyclomaticComplexity` | `HandlerTooComplex` |

- Findings are warnings. The existing `rules` map changes their severity (`off`, `warning`, `error`), so they work with
  `--strict`, baselines and SARIF like every built-in check.
- **Opt-in.** A threshold that is not configured runs no check. The metrics themselves are always reported. Default
  thresholds would add new warnings to every existing baseline and CI run on upgrade, and good limits differ between a
  vertical-slice codebase (fat handlers by design) and a layered one (thin handlers).
- Handlers in test projects are measured but never checked.
- Thresholds must be positive integers; anything else is a config error.

## Surfaces

- JSON: `metrics` on each `handlers[]` and `notificationHandlers[]` entry.
- Markdown and HTML: a "Handler Metrics" section listing the handlers with the highest complexity, then lines, with
  each configured threshold shown and breaches marked.
- Agent output and MCP `trace_slice`: the slice's handler metrics.

## Out of scope

- Metrics for non-handler types (services, domain entities). The roadmap item is about slices; the same calculator can
  be pointed at other types later.
- Maintainability index and Halstead measures: they need operator/operand counts whose value for a reviewer is low.
- Semantic fan-out (resolved symbols, framework types): needs a compilation, which this item excludes.
