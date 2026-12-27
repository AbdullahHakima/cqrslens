# Noctua

**Architectural intelligence for any .NET codebase — drawn without building.**

**Website:** [noctua-map.pages.dev](https://noctua-map.pages.dev) · **Docs:** [docs/README.md](docs/README.md) · **Modeling & TDD:** [docs/modeling.md](docs/modeling.md) · **Changelog:** [CHANGELOG.md](CHANGELOG.md)

> **Naming:** **Noctua** is the product and tool name. **`cqrslens`** is the codename, GitHub repository ([`AbdullahHakima/cqrslens`](https://github.com/AbdullahHakima/cqrslens)), NuGet package ID (`CqrsLens`), and CLI executable (`cqrslens`) — kept stable for backwards compatibility.

Noctua is a .NET CLI tool and read-only MCP server that statically scans any .NET solution **without building or restoring packages**, generating Markdown, interactive or zero-JS SVG HTML portals, JSON models, SARIF, PR architecture diffs, change-impact graphs, and closed-loop TDD checks. Point it at a codebase you just inherited — or your own six months later — and get the map nobody wrote down.

![Running Noctua (cqrslens) on SampleShop: the NOCTUA owl banner and architecture summary card (4 projects, 4 requests, 4 handlers, 2 validators, 1 pipeline behavior, 1 DbContext, 4 warnings, no errors)](docs/images/readme/console-run.png)

**Contents:** [What Noctua Maps](#what-noctua-maps) · [Quick Start](#quick-start) · [What You Get](#what-you-get) · [Architecture Checks & CI](#architecture-checks--ci) · [MCP Server](#mcp-server) · [Real-World Validation](#real-world-validation) · [Documentation](#documentation) · [Development](#development)

---

## What Noctua Maps

- **Any .NET architecture style**: Automatically detects `architectureStyles` across Layered / N-Tier, MVC + Service Layer, Minimal APIs, gRPC, Blazor / Razor UI, Background Workers, Event-Driven / Microservices, Modular Monolith, Clean / Onion / Hexagonal, and CQRS / MediatR / Mediator / Wolverine.
- **System overview & cross-service flows**: Builds a C4-style **System Landscape**, service capability profiles (`Api`, `Worker`, `Ui`, `Orchestrator`, `Library`), all **System Entrypoints** (HTTP, gRPC, Blazor, Razor Pages, workers, message consumers), cross-service **Integration Flows** (integration events, `.NET Aspire` wiring, HTTP/gRPC clients, shared DbContexts), and **Direct Flows & Operation Sequences** for non-MediatR paths — omitting empty CQRS clutter on zero-CQRS apps.
- **Universal data & EF Core ER models**: Maps EF Core / EF6 `DbContext`s (properties, keys, annotations, Fluent API relationships) plus non-EF `DataStores` (`Linq2Db`, `Dapper`, `MongoDB`, `NHibernate`, `ADO.NET`, `Redis`, `Cosmos DB`, `Marten` / `RavenDB`).
- **Full CQRS depth (when present)**: Links commands/queries, handlers, FluentValidation / FastEndpoints validators, `IPipelineBehavior` chains, domain event fan-outs, dispatch call sites, and per-request sequence diagrams.
- **Pre-implementation modeling & closed-loop TDD**: Evaluates proposed project references (`--proposal`), traces bidirectional blast radius (`--impact`), drafts/verifies slice contracts (`--draft-slice` / `--slice-design`), and gates TDD phases from `.trx` test runs (`--tdd-check`).
- **Read-only MCP server**: Exposes 16 evidence-backed tools and 3 hardened workflow prompts over stdio (`cqrslens --mcp`).
- **Message buses as slices**: MassTransit consumers and sagas, NServiceBus, Rebus and Brighter handlers are linked like mediator handlers, with request-client / `Send` / `Publish` dispatch edges.
- **Custom architecture rules**: dependency and naming rules in `.cqrslens.json` (`architectureRules`) flow into `--strict`, baselines and SARIF ([configuration](docs/configuration.md#custom-architecture-rules)).
- **Failure paths per slice**: what each slice can throw or return and the HTTP status a caller sees, from your exception handler / middleware mappings or common conventions.
- **Handler metrics and hotspots**: code lines, constructor dependencies, fan-out and cyclomatic complexity per handler with opt-in limits, and `--hotspots` to rank slices by git churn × handler size (size only when there is no git).
- **Solution-file input**: pass a folder, `.sln`, `.slnx`, `.slnf` or `.csproj` to the CLI or any MCP tool.

---

## Quick Start

Install the published tool with the .NET SDK from a terminal.

```bash
dotnet tool install -g CqrsLens
cqrslens .
```

This writes `ARCHITECTURE.md` in the current directory. To open a local HTML report without JavaScript, run `cqrslens . --format html --render svg`.

The examples below target **1.2.0**. If `cqrslens --version` reports 1.1.0, use the [1.1.0 guide](https://github.com/AbdullahHakima/cqrslens/blob/v1.1.0/README.md) for that package. To try the newer features from source, run these commands from the repository root in Bash with the .NET 8 SDK or newer.

```bash
dotnet restore CqrsLens.sln --locked-mode
dotnet build src/CqrsLens.Cli -c Release --no-restore
cqrslens() { dotnet src/CqrsLens.Cli/bin/Release/net8.0/cqrslens.dll "$@"; }
```

Common workflows:

```bash
# 1. Generate ARCHITECTURE.md on the bundled Clean Architecture sample
cqrslens samples/SampleShop -o docs/sample-output/ARCHITECTURE.md

# 2. Generate a zero-JavaScript, offline, CSP-locked HTML portal with inline SVGs
cqrslens <path-to-solution> --format html --render svg -o ARCHITECTURE.html

# 3. Interactive HTML portal or deterministic JSON model
cqrslens <path-to-solution> --format html --render interactive
cqrslens <path-to-solution> --format json

# 4. Fast executive brief (or zoom onto one service excluding tests)
cqrslens <path-to-solution> --view overview --exclude-tests
cqrslens <path-to-solution> --focus Ordering.API --exclude-tests

# 5. Use opt-in Roslyn symbol resolution (still build-free)
cqrslens <path-to-solution> --analysis roslyn

# 6. Architecture modeling, impact trace, PR diff & closed-loop TDD
cqrslens <path-to-solution> --impact Order --impact-kind entity
cqrslens <path-to-solution> --draft-slice CreateOrderCommand --format json -o create-order.slice.json
cqrslens <path-to-solution> --slice-design create-order.slice.json --strict
cqrslens <path-to-solution> --tdd-check create-order.slice.json --test-results TestResults/run.trx --strict
cqrslens <path-to-solution> --diff base-architecture.json --diff-output cqrslens-diff.md
```

For the full CLI flag reference, output modes, custom `--markers` / `--handler-markers`, and detector details, see [`docs/cli-reference.md`](docs/cli-reference.md) and [`docs/configuration.md`](docs/configuration.md).

---

## What You Get

Everything below is **actual output** generated from [`samples/SampleShop`](samples/SampleShop) (full report: [`docs/sample-output/ARCHITECTURE.md`](docs/sample-output/ARCHITECTURE.md)):

### Project dependency graph & layers

![Project dependency graph for SampleShop (4 projects, 5 references)](docs/images/readme/project-dependency-graph.svg)

![Layer diagram for SampleShop (4 projects in Api, Application, Infrastructure and Domain layers)](docs/images/readme/layers.svg)

### CQRS map

![CQRS map for SampleShop (4 requests, 4 handlers, 2 validators)](docs/images/readme/cqrs-map.svg)

| Request | Type | Response | Handler | Validators | Project |
| --- | --- | --- | --- | --- | --- |
| CreateOrderCommand | Command | Guid | CreateOrderCommandHandler | CreateOrderCommandValidator | SampleShop.Application |
| DeleteOrderCommand | Command | — | DeleteOrderCommandHandler | DeleteOrderCommandValidator | SampleShop.Application |
| GetOrderDetailsQuery | Query | OrderDetailsDto | GetOrderDetailsQueryHandler | — | SampleShop.Application |
| GetProductListQuery | Query | List&lt;ProductDto&gt; | GetProductListQueryHandler | — | SampleShop.Application |

### EF Core ER diagram

![ShopDbContext ER diagram (Customer, Order, OrderLine, Product)](docs/images/readme/er-shopdbcontext.svg)

One ER diagram per DbContext, built the same way in text and Roslyn mode. Entities come from `DbSet<T>`, `modelBuilder.Entity<T>()`, `ApplyConfiguration(...)`/`ApplyConfigurationsFromAssembly(...)` registrations and navigations, including getter-only collection navigations over backing fields. Keys follow EF precedence (`HasNoKey`, `HasKey`, `[Keyless]`, `[PrimaryKey]`, `[Key]`, then the `Id`/`<Entity>Id` convention). Owned and complex types (`OwnsOne`/`OwnsMany`, `ComplexProperty`, `[Owned]`, `[ComplexType]`) are linked to their owner, and derived entities link to their base entity. `[NotMapped]`, `Ignore(...)` and `Ignore<T>()` are respected. Tables (`ToTable`, `[Table]`), keyless and owned flags, and field or shadow members appear in the JSON report and in the data-model table. Agents can ask for the same model with the `get_data_model` MCP tool.

Reports also include **System at a Glance** (C4 Landscape, service inventory, cross-service flows, entrypoints catalog), **Direct Flows & Operation Sequences**, **CQRS Flow**, **Notifications Fan-Out**, **Pipeline Behaviors**, **Per-Request Sequences**, and **Architecture Checks** — exportable standalone via `--export-svg <dir>` or `--export-mermaid <dir>`.

---

### Cross-solution microservices

A repository with several solutions is read as a workspace. Each solution is a unit, a duplicate of another, a subset of a larger one, or an aggregate of several; solutions that share a host project form one deployable unit. Units are linked only by evidence, each with a File:Line source:

- an integration event published in one unit and consumed in another, where the consumer references the contract by package (`PackageReference` to the contract's `PackageId`/`AssemblyName`) or by project reference;
- typed HTTP/gRPC clients and `.proto` stubs (`GrpcServices="Client"` to the one `"Server"` project);
- Aspire `WithReference` between orchestrated projects;
- docker-compose `depends_on` and service URLs between services whose builds map to scanned projects.

A shared library or co-deployment alone is not a link, and ambiguous evidence (two equally near candidates) is counted, not guessed. Two or more linked service units add **Microservices / Distributed** to the architecture styles. Pass several solutions to scan exactly those (`cqrslens Ordering.sln Basket.slnx`); `--workspace` prints the topology alone. Text and Roslyn mode build the same topology.

## Architecture Checks & CI

Every scan runs static architecture rules (configurable in `.cqrslens.json`) and supports `--strict` (exit code `4` on trusted errors):

| Check | Severity | Meaning |
| --- | --- | --- |
| `MissingHandler` | error | A request has no handler |
| `MultipleHandlers` | error | A request has more than one handler |
| `LayerViolation` | error | A Domain project references an Application / Infrastructure / Api / Web / UI project |
| `ApplicationLayerViolation` | error | An Application project references an Infrastructure / Api / Web / UI project |
| `CircularProjectDependency` | error | A cycle exists in the resolved `.csproj` dependency graph |
| `CircularServiceDependency` | warning | Two or more production DI services form a constructor dependency cycle |
| `CommandWithoutValidator` | warning | A command has no FluentValidation / FastEndpoints validator |
| `OrphanValidator` | warning | A validator targets a type matching no discovered CQRS request |
| `OrphanNotification` | warning | A notification / domain event (`INotification` / `IDomainEvent`) has no handler |
| `UnreachableRequest` | warning | A request has a handler but no production call site sends it |
| `UnpublishedNotification` | warning | A notification / domain event has handlers but no production publisher |
| `AmbiguousProjectName` | warning | Duplicate project names make reference resolution ambiguous |

**How job reachability works:** in both modes, a simple Quartz `IJob.Execute` can count as
a production call site when it constructs a request and invokes a same-project static helper.
The helper must open an Autofac `BeginLifetimeScope()`, resolve a MediatR `IMediator` or
`ISender` from that scope, and pass its parameter unchanged to `Send`. This is a narrow
source pattern, not proof of registration or execution. The JSON `dispatchCallSites` entry
points to the job invocation. The helper's open-ended
`Send(parameter)` can still appear in `unresolvedDispatches` because other callers are unknown.
A mention, mixed forwarding/non-forwarding overloads, test-only calls, or a cross-project
request without a resolved direct reference will not clear the warning.

**Triage overlapping cycles:** run `cqrslens . --view overview -o overview.md` and look for
**Cyclic project groups** under Architecture Checks. For example, if Billing and Orders
reference each other, and Orders and Stock also reference each other, you get one row:

| Size | Projects | Example reference loop |
| ---: | --- | --- |
| 3 | Billing, Orders, Stock | Billing/Billing.csproj → Orders/Orders.csproj → Billing/Billing.csproj |

Inspect the `ProjectReference` entries on that path, then rescan: breaking one loop may
leave another. Both full and overview Markdown group the whole scan by mutual reachability,
including known cycles and projects beyond the per-group finding cap. The example is a
shortest loop through the first sorted member, not a suggested edge to remove. Groups do
not add findings or change baseline keys or exit codes.

Adopt `--strict` incrementally on legacy codebases with a baseline ([`docs/baseline.md`](docs/baseline.md)):

```bash
cqrslens . --write-baseline cqrslens-baseline.json
cqrslens . --baseline cqrslens-baseline.json --strict
```

[Copy the read-only GitHub Actions workflow](docs/ci.md#read-only-pull-request-workflow)
to see which new reference closed a loop and how the dependencies lead back.
In the [example PR, App adds a reference to Orders](docs/sample-output/pr-cycle.md#added-project-references-on-cycles)
when Orders already reaches App through Billing.

The workflow pins a reviewed commit rather than the moving `AbdullahHakima/cqrslens@main`.
Keep `version: 'source'` for this feature: the published v1.1.0 package predates it.
[CI options](docs/ci.md) include sticky comments, SARIF, annotations and strict checks.

---

## MCP Server

`cqrslens --mcp` starts a read-only Model Context Protocol server over JSON-RPC 2.0 stdio (confined to the startup workspace root via `McpPathGuard`; pass repeatable `--allow-root DIR` for sibling folders):

```json
{
  "mcpServers": {
    "cqrslens": { "command": "cqrslens", "args": ["/absolute/path/to/solution", "--mcp"] }
  }
}
```

It provides 16 read-only tools and 3 workflow prompts (`model_feature`, `plan_refactor`, `review_architecture_change`) — see [`docs/modeling.md`](docs/modeling.md) for the full walkthrough:

| Tool | Purpose |
| --- | --- |
| `get_architecture_dna` | Compact topology, `architectureStyles`, direct entrypoints, data stores, and CQRS index |
| `get_system_overview` | Solution-wide service roles, detected stack, integration flows, entrypoints, and blind spots |
| `trace_slice` | Vertical CQRS slices and `Direct Operations & Non-CQRS Entrypoints` matching a keyword |
| `trace_entity_impact` | Entity schema plus every CQRS handler, data store, and direct entrypoint touching it |
| `get_data_model` | EF Core data model per DbContext with a Mermaid ER diagram, keys, tables, [views and SQL query mappings](docs/cli-reference.md#ef-core-query-mappings), owned/complex types and inheritance (text or JSON) |
| `get_workspace_topology` | Solution roles, deployable units and the evidence links that make several solutions one distributed system (text or JSON) |
| `trace_request_impact` | Request handler, validators, pipeline behaviors, endpoints, DbContext edges, and callers |
| `check_architecture` | Filterable and groupable architecture check findings (including `CircularServiceDependency`) |
| `verify_claim` | Fail-closed verification (`supported` / `not supported` / `not determinable`) of structural claims |
| `diff_architecture` | Diff against a saved `ARCHITECTURE.json` snapshot or base checkout |
| `evaluate_architecture_proposal` | Evaluates proposed projects/references for layer/cycle errors, coupling metrics, and blast radius |
| `analyze_change_impact` | Bounded bidirectional impact graph across projects, entrypoints, events, services, stores, and tests |
| `draft_slice_design` | Seeds a v1 `SliceDesign` JSON from scanned CQRS or universal (`Endpoint`, `Grpc`, `Worker`, `Consumer`, `Service`) targets |
| `plan_slice_tests` | Turns Given/When/Then scenarios into payload, collaborator doubles, test boundaries, and Red/Green/Refactor steps |
| `verify_slice_design` | Compares a `*.slice.json` contract against a fresh static scan |
| `verify_tdd_cycle` | Computes fail-closed TDD phase (`spec_draft`, `red`, `green_incomplete`, `verified`, `drifted`, `inconclusive`) with `.trx` results |

---

## Real-World Validation

Noctua is validated against public repositories in both analysis modes. On the pinned gallery below, shape and check counts are identical between `--analysis text` and `--analysis roslyn`. On the 18-repository hardening testbed (December 2026), they are identical everywhere except brighter handlers and evo-arch warnings: those repositories repeat the same fully qualified types across samples or chapters, which Roslyn mode cannot bind in one compilation and reports with a `RoslynDuplicateTypes` diagnostic ([details](docs/hardening-2026-12.md#p33-r6-remaining-textroslyn-deltas-done)). Validation sets:

1. **Pinned 4-repository public benchmark gallery** (**105 projects, 154 requests, 154 handlers** — [`docs/validation.md`](docs/validation.md)):

| Repository | Projects | Requests | Handlers | Validators | Behaviors | DbContexts | Checks (E/W) | Generated Report |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| [jasontaylordev/CleanArchitecture](https://github.com/jasontaylordev/CleanArchitecture) | 13 | 11 | 11 | 6 | 4 | 1 | `0 / 6` | [`jasontaylor-ARCHITECTURE.md`](docs/sample-output/real-world/jasontaylor-ARCHITECTURE.md) |
| [ardalis/CleanArchitecture](https://github.com/ardalis/CleanArchitecture) | 22 | 23 | 23 | 21 | 3 | 3 | `0 / 38` | [`ardalis-ARCHITECTURE.md`](docs/sample-output/real-world/ardalis-ARCHITECTURE.md) |
| [kgrzybek/modular-monolith-with-ddd](https://github.com/kgrzybek/modular-monolith-with-ddd) | 46 | 105 | 105 | 5 | 0 | 4 | `0 / 205` | [`kgrzybek-ddd-ARCHITECTURE.md`](docs/sample-output/real-world/kgrzybek-ddd-ARCHITECTURE.md) |
| [martinothamar/Mediator](https://github.com/martinothamar/Mediator) (`samples`) | 24 | 15 | 15 | 1 | 9 | 0 | `0 / 12` | [`mediator-ARCHITECTURE.md`](docs/sample-output/real-world/mediator-ARCHITECTURE.md) |

![CQRS map of jasontaylordev/CleanArchitecture (11 requests, 11 handlers, 6 validators)](docs/images/readme/cqrs-map-jasontaylor.svg)

![MeetingsContext ER diagram from kgrzybek/modular-monolith-with-ddd (10 entities)](docs/images/readme/er-meetingscontext.svg)

2. **10-repository legacy & enterprise gauntlet** (`152` projects, `1,289` system entrypoints, `177` integration flows, `34` data stores across `.NET Framework 4.x`, `nopCommerce`, `dotnet/eShop`, `eShopOnContainers`, `Wolverine`, Blazor, and gRPC): [`docs/hardcore-legacy-validation.md`](docs/hardcore-legacy-validation.md).
3. **Production backend & performance benchmarks** (`El-Hakim` API, `295` files in `508 ms`, plus synthetic 400-slice benchmarks): [`docs/benchmarks.md`](docs/benchmarks.md).

---

## Documentation

Browse the full documentation index at [`docs/README.md`](docs/README.md):

| Guide | Covers |
| --- | --- |
| [`docs/cli-reference.md`](docs/cli-reference.md) | All CLI options, exit codes, HTML/JSON modes, custom markers/wrappers, detectors & limits |
| [`docs/configuration.md`](docs/configuration.md) | `.cqrslens.json` schema, globs, layer overrides, and per-rule severities |
| [`docs/modeling.md`](docs/modeling.md) | Architecture proposals, change impact, slice contracts, and closed-loop TDD via CLI & MCP |
| [`docs/ci.md`](docs/ci.md) & [`docs/baseline.md`](docs/baseline.md) | GitHub Action, SARIF 2.1.0, PR architecture diffs, and incremental `--strict` baselines |
| [`docs/analysis-backends.md`](docs/analysis-backends.md) | Default `text` scanner vs. opt-in `--analysis roslyn` |
| [`vscode/README.md`](vscode/README.md) | VS Code extension (preview, local `.vsix`, not on the Marketplace): slice tree, checks in Problems, handler CodeLens |
| [`docs/benchmarks.md`](docs/benchmarks.md) | `--profile`, warm/cold benchmark harness, and El-Hakim production case study |
| [`docs/architecture.md`](docs/architecture.md) & [`docs/INVARIANTS_AND_PROOFS.md`](docs/INVARIANTS_AND_PROOFS.md) | Four-project codebase layout, formal invariants, and counterexample suites |
| [`ROADMAP.md`](ROADMAP.md) & [`CHANGELOG.md`](CHANGELOG.md) | Shipped milestones and release history |

---

## Development

```bash
dotnet build CqrsLens.sln -c Release
dotnet test  CqrsLens.sln -c Release
dotnet pack  src/CqrsLens.Cli/CqrsLens.Cli.csproj -c Release
```

The VS Code extension lives in [`vscode/`](vscode/) (TypeScript; `npm run test:unit`, `xvfb-run -a npm run test:integration`, `npm run package`). It is not published to the Marketplace.

Production code is split into `CqrsLens.Core`, `CqrsLens.Analysis`, `CqrsLens.Reporting`, and `CqrsLens.Cli` (with inward-only boundaries enforced by tests). See [`CONTRIBUTING.md`](CONTRIBUTING.md) before opening a pull request.

## License

MIT — see [LICENSE](LICENSE). Built by [Abdullah Hakim](https://github.com/AbdullahHakima).
