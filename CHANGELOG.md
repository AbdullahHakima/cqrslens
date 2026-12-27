# Changelog

All notable changes to CqrsLens are documented here.

## [Unreleased]

### Fixed

- Both scanners now recognize [EF Core store mappings](docs/cli-reference.md#ef-core-query-mappings)
  configured through a local entity builder. Each DbContext keeps its own tables, views,
  SQL query flags and keyless settings, even when configuration blocks reuse a variable name.

## [1.2.0] - In preparation

This update maps .NET projects with or without a mediator. Start with the
[SampleShop report](docs/sample-output/ARCHITECTURE.md) to see which findings
to review first, then [compare two revisions](docs/ci.md) or trace a change
with the [modeling tools](docs/modeling.md).

The CLI is still `cqrslens` and the NuGet package is still `CqrsLens`.
The scanner reads your source without building the target solution. The
[CLI reference](docs/cli-reference.md) covers source analysis limits, report
formats and new options.

### Added

- Markdown and HTML reports now show up to three groups of new findings in
  **Review first**, with a suggested next step and an example source location.
  See the [updated SampleShop report](docs/sample-output/ARCHITECTURE.md#review-first).
- The [benchmark harness](docs/benchmarks.md#measure-report-generation) can time
  notification maps, Markdown and HTML independently of scanning.

- [Read-only PR workflow](docs/ci.md#read-only-pull-request-workflow) and a
  [sample review](docs/sample-output/pr-cycle.md) showing the new project
  reference and the path that closes the loop.

- CLI `--diff` now compares a selected solution, filter or project with its
  [counterpart in the base worktree](docs/ci.md#compare-the-same-solution-in-two-worktrees)
  instead of treating unrelated base projects as removals.

- [Markdown architecture diffs](docs/ci.md#review-project-references-that-close-loops)
  show added project references on cycles and a return path when comparing complete
  folders. Diff JSON and strict checks are unchanged.

- **Cyclic project groups** in full and overview Markdown reports: one row per mutually
  reachable set of projects, with a sample reference loop using scan-relative project
  files. Membership is independent of the cycle finding cap. Checks, baselines and
  `--strict` behavior are unchanged.

- **Cross-solution microservices** ([design](docs/design/cross-solution-microservices.md)), identical in text and Roslyn mode:
  - Workspace topology for a folder with several solutions: solution roles (unit, duplicate, subset, aggregate), deployable
    units formed by shared host projects (service, orchestration, library, tests), evidence links and systems.
  - Links: integration events whose consumer references the contract package or project, HTTP clients, `.proto`
    client/server stubs, Aspire references, and docker-compose `depends_on`/service URLs. Ambiguous evidence is refused
    and counted (`refusedLinks`). Two linked service units add **Microservices / Distributed** to the styles.
  - `cqrslens A.sln B.slnx` scans several solutions as one workspace; `--workspace` prints the topology as Markdown or JSON.
  - JSON `workspace` section, a Markdown/HTML **Workspace Topology** section with a Mermaid unit graph, an agent line and a
    console row. New MCP tool `get_workspace_topology` (16 tools).
  - Project evaluation reads `AssemblyName`, `PackageId` and `<Protobuf>` items; compose, `.proto` and Dockerfile changes
    invalidate the incremental cache and the MCP fingerprint.

- **EF Core data model (#6)**, identical in text and Roslyn mode:
  - [View and SQL query mappings](docs/cli-reference.md#ef-core-query-mappings) appear in Markdown, HTML, JSON and
    `get_data_model`. The new optional fields are `view` and `hasSqlQuery`. Reports omit SQL text.
    Fluent table and query mappings and `HasNoKey()` stay with the DbContext that applies them.
  - Entities registered with `modelBuilder.Entity<T>()`, `ApplyConfiguration(new XConfig())` or
    `ApplyConfigurationsFromAssembly(...)` join their DbContext. Expression-bodied `OnModelCreating`/`Configure` are read.
  - Getter-only collection navigations (`IReadOnlyCollection<OrderItem> OrderItems => _items.AsReadOnly()`) and getter-only
    members that Fluent configuration names are mapped. `Ignore(x => x.P)` and `Ignore<T>()` are respected.
  - Keys follow EF precedence: `HasNoKey`, `HasKey`, `[Keyless]`, `[PrimaryKey]`, `[Key]`, then the convention.
  - Owned and complex types (`OwnsOne`/`OwnsMany` with nested blocks, `ComplexProperty`, `[Owned]`, `[ComplexType]`,
    `Owned<T>()`) become entities linked to their owner (`||--o|`, `||--o{`, `||--||`, labelled `Nav (owned)`).
  - Derived entities point at their nearest base entity (`baseEntity`); the ER diagram draws an `inherits` link.
  - JSON entities gain `table`, `keyless`, `ownership` and `baseEntity`; properties gain `mappedFrom` (`field` or `shadow`)
    for `Property("_field")` and `Property<T>("Name")`. The Markdown and HTML data-model tables gain a **Mapping** column.
  - New MCP tool `get_data_model` (15 tools): per DbContext, a Mermaid `erDiagram` and a mapping table with sources, or JSON.
    Filters: `dbContext`, `entity` (keeps direct neighbours), `match`, `limit`.
  - `benchmarks/parity-check.py` compares the EF model (entities, properties, relationships) per DbContext.

- **Architecture modeling & proposal upgrades**:
  - Evaluate hypothetical .NET projects and references through `--proposal` or
    `evaluate_architecture_proposal`, now detecting `SelfProjectReference`,
    `UnknownLayerName`, `TransitiveLayerViolation` (with `dependencyPath`), and
    `ConditionalProjectReference` warnings from conditioned MSBuild
    `ProjectReference` / `<Choose>/<When>` blocks and `TargetFrameworks`, plus
    per-project coupling `metrics` ($C_a$, $C_e$, $I$) and `blastRadius`.
  - Draft schema-valid v1 slice designs from static scan facts with
    `--draft-slice <request>` or the `draft_slice_design` MCP tool.
  - Extend `cqrslens.slice-design.schema.json` and `--slice-design` /
    `verify_slice_design` with optional `properties`, `publishes`, `dispatches`,
    `persistence` (`dbContexts`, `entities`), `dependencies`, and
    `forbiddenDependencies`, plus recursive `*.slice.json` directory batch
    evaluation via `--slice-design <dir>`.
- **Bidirectional change impact analysis**:
  - Trace bounded upstream/downstream impact across projects, CQRS slices, DI
    services, notifications, DbContexts, entities, and static test references
    via `--impact <target> [--impact-kind <kind>]` or `analyze_change_impact`,
    surfacing `affectedProjects`, `uncoveredHotspots`, and explicit `blindSpots`.
- **Closed-loop TDD verification & enriched test plans**:
  - Discover test projects (xUnit, NUnit, MSTest, TUnit; mocking and assertion
    libraries) and static test references (`dispatch`, `instantiation`,
    `type-reference`) across test attributes and helper/ctor SUTs.
  - Enrich `plan_slice_tests` with `payload`, `collaborators` (including
    recommended test doubles), `activeBehaviors`, `testProjects`,
    `discoveredTests`, and `scenarioMappings`.
  - Parse Visual Studio `.trx` results safely (`TrxTestResultsParser`) and
    evaluate the fail-closed TDD phase (`spec_draft`, `red`, `green_incomplete`,
    `verified`, `drifted`, `inconclusive`) via `--tdd-check <slice.json>
    [--test-results <results.trx>] [--strict]` or `verify_tdd_cycle`.
- **Expanded claim verification & MCP prompts**:
  - Add `calls service`, `references project`, `touches entity`, and
    `has test reference` (with absence forms) to `verify_claim`.
  - Add `plan_refactor` and `review_architecture_change` MCP prompts alongside
    an updated `model_feature` prompt.
- **Security hardening & MCP path confinement**:
  - Confine MCP `path`, `base`, and `testResultsPath` arguments to the startup
    workspace root via `McpPathGuard` (blocking traversal, sibling-prefix
    bypasses, control chars, and symlink escapes), with opt-in `--allow-root`
    and `--allow-external-paths`.
  - Prohibit DTDs/XXE in XML loading (`SafeXmlLoader`), bound file reads at
    32 MB (`BoundedFileReader`), bound `McpMessageFraming` headers/bodies and
    `McpScanCache` LRU size, add regex timeouts, isolate untrusted prompt text
    in XML delimiters, and emit a strict CSP meta tag in `--render svg` HTML.

### Changed

- Scans share type, service and database lookups. Roslyn indexes discovered
  contracts, and failure analysis reuses exception ancestry during each scan.
- Reports resolve diagram labels in batches and skip building diagrams that
  exceed the existing display limit. The notification table retains every row.

- [Incremental rescans](docs/design/incremental-rescans.md) reuse syntax measurements for unchanged
  non-partial request and notification handlers, reducing allocations after edits.

- JSON architecture diffs now use schema 2 and include endpoint changes.
  Pass `--legacy-diff-json` for schema 1. Scan snapshots retain schema 1.
- The GitHub Action builds the CLI from its own revision by default.
  The `version` input still accepts an explicit NuGet release.
- `--draft-slice -o FILE` writes a contract ready for `--slice-design`.
  Standard output retains the draft envelope when no output path is supplied.
- `LayerViolation` now also checks dependencies from Domain to Application.
  Both scans and proposals honor the existing severity override.
- JSON slice traces and the new modeling tools include native structured MCP
  content alongside the text projection.

### Fixed

- Reports and the console summary flag incomplete scans even when there are
  no findings. A skipped file can hide errors.

- Text and Roslyn now resolve literal `$(SolutionDir)` project references when the declaring solution directory is
  unambiguous. Unresolved references produce a warning rather than disappearing silently.

- Publishes through a static factory (`Publish(ContractSignedEvent.Create(id))`) are detected, and a publish call inside a
  method body is no longer mistaken for a method header.
- A generic envelope publish (`new EventEnvelope<CartFinalized>(...)`) no longer links to every envelope handler by the
  wrapper's name (18 false integration flows on eventsourcing).
- Integration flows from repeated copies of a project name (sample chapters) are kept per owning project instead of collapsed.
- Text mode missed properties whose accessors have bodies (`public int Id { get => _id; protected set => _id = value; }`),
  so eShop `Entity.Id` and jt-clean `TodoItem.Done` were absent from the ER diagram (#6).
- Project cycles and comparisons use project file paths to distinguish same-name projects. Regenerate ambiguous legacy snapshots from the base checkout.
- Streamed slices honor strict checks, baselines, diffs and side files.
  The CLI rejects missing option values and conflicting input and output paths.
- Baseline JSON uses LF across platforms. The TDD gate requires an unambiguous
  test identity before it credits a passing test to a slice.
- Cycle checks include stored constructor dependencies and retain a witness
  for long cycles. CLI and MCP now report route-only changes.
- The renderer runs on a supported Chromium image. A separate workflow runs
  the frozen regression tests against pinned repositories and detects skips.
- MCP architecture diffs now show project reference changes and identify
  findings-only changes correctly.
- Malformed JSON-RPC requests no longer terminate the MCP server, and explicit
  zero limits are rejected consistently with the tool schemas.
- SampleShop now declares the logging dependency used by its pipeline behavior.

## [1.1.0] - 2026-11-13

### Added

- **Handlers that depend on a DbContext abstraction now resolve to the
  concrete DbContext.** When a handler takes an `IDbContext` (or any
  registered abstraction) instead of the concrete context, the scan
  follows the DI registrations to the implementation and draws the
  handler → DbContext edge it previously missed. The resolved edges
  appear on flow diagrams and per-request sequences, in the JSON
  report, and in the MCP `trace_request_impact` answers.
- **Direct service calls are now tracked.** Calls a handler makes on an
  injected service — `repository.Add(...)`,
  `eventService.Publish(...)` — are extracted and drawn: a
  `serviceCallEdges` field in the JSON report, service-call steps on
  flow diagrams and per-request sequences, and service calls in the
  MCP request-impact answers. Calls through interfaces resolve to
  their implementations through the same DI registrations; calls the
  scanner cannot resolve are reported as unresolved, never guessed.

### Changed

- **The Resolve phases run faster with identical output.** The
  service-resolution and service-call analysis now shares one type
  hierarchy and memoizes type-name resolution: about a third faster
  on the largest benchmark codebase, a tenth on a medium one, with
  byte-identical reports.

## [1.0.0] - 2026-11-07

### Added

- **`--ascii` / `--unicode`** (or `CQRSLENS_ASCII=1`) switch the console to a
  single-width character set. Terminals using a CJK font draw box-drawing and
  block characters two cells wide, which sheared the summary card, the
  progress bar and the banner apart; ASCII mode substitutes `+ - |` chrome,
  `#`/`-` bar cells and `+ ! x` status icons, and drops the pixel wordmark and
  the watermark block art, which have no single-width equivalent. Reports
  always keep the Unicode frame — they are files, not terminals.

- **Per-request sequence diagrams** in Markdown and HTML reports: one per
  request with a resolved handler — endpoint → mediator → pipeline behaviors
  (registered order) → handler → DbContext → published notifications — each
  captioned with what it is built from.
- **MCP tools for agent workflows**: `verify_claim` checks a subject /
  relation / object claim against the scan and answers `supported`,
  `not supported` or `not determinable` with its evidence;
  `check_architecture` accepts rule, severity and project filters and can
  group findings by project; `trace_slice` returns a structured slice;
  `trace_request_impact` lists what a request reaches; `diff_architecture`
  diffs two scans. All MCP tools are read-only.
- **`--export-mermaid <directory>`** writes every diagram in the report as a
  standalone `.mmd` file, under the same names as the SVG export.
- **`--export-svg` now includes the sequence diagrams**: one
  `sequence-<Request>.svg` per handled request, with a numeric suffix when
  two requests share a name.

### Changed

- `--help` now honours the display flags around it, so `--help --ascii
  --banner` renders the ASCII banner instead of ignoring both.
- **Console branding now matches the product identity.** The banner is the
  owl monogram beside the stepped-pixel `NOCTUA` wordmark, drawn in the
  lapis / papyrus / saffron palette instead of a cyan-violet gradient. The
  lockup degrades through four sizes so it never wraps mid-glyph, and
  `COLUMNS` is honoured as a width override. `NOCTUA` is the display
  identity only; the `cqrslens` command and the `CqrsLens` package keep
  their technical names.
- **Summary card rebuilt** as a single-column lapis plate with right-aligned
  values and a diagnostic status strip. The card sizes itself to the
  terminal, and the header no longer truncates long repository names.
- Scan totals, report paths, warnings, errors and architecture-check counts
  are colourised. The duplicated `Scanned …` line is dropped when the summary
  card is shown.
- Console output adapts to light terminals via `COLORFGBG`, falling back to
  the deep lapis plate when the background cannot be detected.
- **`--help` regrouped** into Report / Analysis / Checks and CI / Console /
  Other, with aligned flag and description columns that wrap to the terminal
  width instead of one 700-character usage line.
- The `--watermark` stamp now uses the brand accent-to-ink gradient instead of
  the previous amber/pink/purple ramp.

## [0.9.0] - 2026-11-02

The reporting release: the flow data the scanner already collected is now
drawn as diagrams, and every diagram can be exported on its own. JSON
output is unchanged from 0.8.0.

### Added

- **Flow diagrams** in Markdown and HTML reports: endpoint → request →
  handler → DbContext, rendered as Mermaid and inline SVG. Dispatches the
  scanner cannot resolve statically are counted in the diagram caption,
  never drawn as edges.
- **Behavior chain** visual: the pipeline behaviors around a request drawn
  as one chain, in the order they were found in the code.
- **CQRS map splitting**: `--cqrs-map-split count|feature|unsplit`, or the
  `cqrsMapSplit` key in `.cqrslens.json`. The flag overrides the config
  file; unknown values are rejected with an error.
- **Standalone SVG export**: `--export-svg <directory>` writes one .svg
  file per diagram in the report.

### Changed

- Report diagrams carry captions that say what to look at, and diagram
  labels use full request and handler names instead of shortened ones.


## [0.8.0] - 2026-10-31

First NuGet release since 0.6.0; also includes everything from the GitHub-only
0.7.0 tag below.

### Added

- **Dispatch call-site tracking & flow graph**:
  - Finds `Send` / `Publish` call sites across MediatR, martinothamar Mediator
    and Wolverine, including handler → request chains and handler →
    notification publishes.
  - Exports flow edges in `--format json`: `endpoint → request`,
    `handler → request`, `handler → notification`, and `handler → DbContext`
    (type level).
  - Dispatches whose target type cannot be resolved statically are reported
    as unresolved instead of being guessed.
- **Reachability checks**:
  - `UnreachableRequest` (`warning`): flags requests that have a handler but
    no production call site. Sends from test projects never count as
    production reachability.
  - `UnpublishedNotification` (`warning`): flags notifications that have
    handlers but no production publisher.
  - Both checks are warning-only; `--strict` outcomes are unchanged.
- **Built-in Model Context Protocol (MCP) Server (`--mcp`)**:
  - `McpServer` (`cqrslens --mcp [path]`) speaks JSON-RPC 2.0 over `stdio` (supporting both newline-delimited JSON-RPC and `Content-Length` framed messages) with zero external MCP package dependencies and automatic source-timestamp scan caching.
  - Exposes 4 token-efficient MCP tools for AI coding agents (Claude Code, Cursor, Windsurf, Copilot, Antigravity): `get_architecture_dna`, `trace_slice`, `trace_entity_impact`, and `check_architecture`.
- **Deep Vertical Slice Tracing & AI Agent Mode (`--format agent`, `--slice <filter>`)**:
  - `DeepSliceAnalyzer` traces end-to-end vertical slices across ASP.NET Core Controllers, Minimal APIs (`MapGet`/`MapPost`/`MapPut`/`MapDelete`/`MapPatch` + `MapGroup`), and FastEndpoints (`Endpoint<TRequest, TResponse>`) → Request payload properties → Validators → Handlers (constructor/primary-constructor DI dependencies) → touched EF Core `DbSet`s/entities + published Domain Events/Notifications (`INotification` / `IDomainEvent`) in both `text` and `roslyn` modes.
  - `AgentReportGenerator` (`--format agent`, default `ARCHITECTURE.agent.md`) generates a token-optimized, Mermaid-free architectural map with synthesized **Architectural DNA & Conventions** (layer topology, co-located vs. separate handler layout, active pipeline behaviors) and full vertical slice causal chains with `File:Line` source locations.
  - `--slice <filter>` queries and streams matching vertical slices directly to `stdout` when `-o` is omitted, enabling AI coding agents to inspect any feature slice in milliseconds with minimal token usage.
- **Domain events & notifications (`INotification` / `IDomainEvent`)**:
  - Discovers notifications and domain events (`INotification`, `IDomainEvent`, and
    source-declared wrapper interfaces/base classes) along with their 1-to-many
    `INotificationHandler<T>` / `IDomainEventHandler<T>` handlers in both `text` and
    `roslyn` modes.
  - Renders a **Domain Events & Notifications** `flowchart LR` fan-out diagram and
    summary table in Markdown and HTML reports (supporting both `--render mermaid`
    and zero-JS `--render svg` modes) and exports `notifications` /
    `notificationHandlers` in `--format json`.
- **Expanded Clean Architecture & CQRS rules (`ArchitectureChecker`)**:
  - `MultipleHandlers` (`error`): flags requests with more than one linked handler.
  - `ApplicationLayerViolation` (`error`): flags `Application` projects referencing
    `Infrastructure`, `Api`, `Web`, or `UI` projects, and highlights violating edges
    in the project and layer diagrams.
  - `CircularProjectDependency` (`error`): detects cycles in the `.csproj` dependency
    graph.
  - `OrphanValidator` (`warning`): flags validators whose target type does not match
    any discovered CQRS request.
  - `OrphanNotification` (`warning`): flags notifications / domain events with no
    handlers.
  - All 5 rules are configurable (`off`, `warning`, `error`) in `.cqrslens.json`
    (`cqrslens.schema.json`) and included in SARIF 2.1.0 output.
- **Interactive HTML CQRS Explorer (`--format html`)**:
  - `ARCHITECTURE.html` now includes an **Interactive CQRS Explorer** section with
    expandable inspector cards for every request, displaying its contract metadata
    (`FullName`, `Kind`, `ViaMarker`, `ResponseType`, `Project`, and source
    `File:Line:Col`), linked handlers with their project and source `File:Line:Col`,
    linked validators with their project and source `File:Line:Col`, and per-request
    architecture check findings.
  - Pure CSS filter pills (`All`, `Commands`, `Queries`, `With Findings`) and
    clickable request anchors (`#explorer-...`) from the Requests table work in both
    `--render mermaid` and zero-JavaScript `--render svg` modes.
  - In `--render mermaid` mode, the explorer also adds live text filtering,
    **Expand all** / **Collapse all** controls, and click handlers on Mermaid CQRS
    diagram nodes (`g.node`) that jump directly to and open the matching request
    inspector card.
  - Added a `Source` (`File:Line:Col`) column to the HTML **Pipeline Behaviors**
    table.

### Changed

- Split the tool into `CqrsLens.Core`, `CqrsLens.Analysis`, `CqrsLens.Reporting`
  and `CqrsLens.Cli` with a one-way dependency direction, enforced by
  `ArchitectureBoundaryTests`.
- Decomposed the remaining reporting and diff god classes behind stable
  facades: HTML sections and assets, Mermaid flowchart/ER rendering, diagram
  families, agent-report writers, and architecture-diff loading/calculation/
  Markdown rendering are now separate single-responsibility collaborators.
  `CqrsLens.Reporting` is organized by output format (`Markdown/`, `Html/`,
  `Json/`, `Mermaid/`, `Agent/`, `Sarif/`, `Console/`) and its sources now
  declare one top-level type per file, enforced by
  `ArchitectureBoundaryTests`.
- Split the `CqrsLens.Core` model god file into one type per file by
  responsibility (`Architecture`, `Analysis`, `Checks`, `Configuration`,
  `Source`), separated baseline storage from matching, and centralized type
  full-name composition in `TypeFullName`.
- Decomposed `CqrsLens.Analysis` god classes behind stable facades: `Analyzer`
  (workspace building, phase timing, linking), `CSharpScanner` text scanning,
  `TextArchitectureScanner` (contract roots, global usings, interface maps,
  marker discovery), `TypeHierarchy` (type index, name resolution, shape and
  target resolution), Roslyn CQRS shape readers (one per shape family), endpoint
  discovery strategies, `ArchitectureChecker` check families,
  `EfFluentConfigurationParser` (source/call/type/statement/relationship),
  shared EF key/entity/relationship rules between the text and Roslyn model
  builders, `CsprojParser` (file discovery, MSBuild loading, reference resolution),
  `MediatorConventions` (detection and Wolverine discovery), and deep-slice
  enrichment (`HandlerEffectRollup`, handler effect passes, domain-index passes,
  `EnclosingMemberLocator`).
  Analysis sources now declare one top-level type per file, enforced by
  `ArchitectureBoundaryTests`.
- Decomposed the `CqrsLens.Cli` god files (`Cli`, `McpServer`, `Configuration`,
  the diff models/calculator/renderer and `SummaryGenerator`) into
  folder-by-responsibility collaborators (`CommandLine`, `Execution`,
  `Configuration`, `Diff`, `Mcp`, `Summary`). The public CLI entry points are
  unchanged, and CLI sources now declare one top-level type per file, enforced
  by `ArchitectureBoundaryTests`.
- Every analysis now parses each file once into a shared `SourceWorkspace`
  (source text, source mask and cheap scan) reused by text, Roslyn, EF and
  deep-slice analysis.
- Added per-phase timing and allocation profiling (`--profile`) plus the
  `benchmarks/CqrsLens.Benchmarks` harness, synthetic solution generator and
  `scripts/benchmark.ps1` warm/cold-process runner.
- Reduced the 400-slice synthetic text scan from roughly 610 ms / 190 MB to
  roughly 270–320 ms / 74 MB (warm median) through direct-root gating, span-based
  parsing, source-mask reuse, and cheap prechecks before endpoint/EF/constructor
  regexes.
- Added a checked-in golden corpus that asserts exact shape sets, text/Roslyn
  parity, determinism and decoy suppression independently of either scanner.

### Fixed

- Text-mode scanning no longer stalls on files with very long single lines: a
  1.5 MB one-line data file that took ~295 s now scans in under a second.
- Open-generic request wrappers such as `IdentifiedCommand<T, R>` no longer
  produce false `MultipleHandlers` errors; eShop Ordering passes `--strict`
  again in both modes.
- `OrphanValidator` no longer fires on codebases with no CQRS request model
  (nopCommerce reported 116 false warnings).
- Layer findings from name-guessed layer models are warnings, not errors;
  error severity is kept for asserted layer models and configured overrides
  (ABP went from 1 error / 52 warnings to 0 errors / 4 warnings).
- Notifications are now inventoried from the handlers that handle them on
  custom mediator shapes (Ardalis CleanArchitecture reported 7 notification
  handlers but 0 notifications; it now reports the events they handle).

## [0.7.0] - 2026-10-25

### Added

- **Architecture diffing (`--diff` / `--diff-output`)**:
  - New `ArchitectureDiffer` compares the current scan against a base
    `ARCHITECTURE.json` report or a base solution folder (`--diff <PATH_OR_JSON>`).
  - Tracks added, removed, and modified projects (layers, project references,
    package references), CQRS requests (kind, response type, project, linked
    handlers and validators), handlers, validators, pipeline behaviors, EF Core
    `DbContext`s (`DbSet`s, entities, relationships), and newly introduced vs.
    resolved architecture check findings (matched with line-independent baseline
    keys).
  - `--diff-output <FILE>` emits either a pull-request-ready Markdown diff report
    (headed by `<!-- cqrslens-architecture-diff -->` and a Mermaid CQRS delta
    diagram for changed requests) or a deterministic, schema-versioned
    (`schemaVersion: 1`) JSON diff report when `FILE` ends with `.json`.
- **GitHub Action pull request diff comments (`action.yml`)**:
  - Added `comment-pr`, `diff-base`, `diff-output`, and `github-token` inputs plus
    the `diff-path` output and `cqrslens-architecture-diff` artifact upload.
  - When `comment-pr: 'true'` runs on a `pull_request` without an explicit
    `diff-base`, the Action automatically fetches `origin/$GITHUB_BASE_REF` into a
    temporary worktree, diffs the PR against the base branch, and posts or updates
    a sticky PR comment in place.
- **Mediator (martinothamar) conventions**: when a project references
  `Mediator.Abstractions` / `Mediator.SourceGenerator` or imports the `Mediator`
  namespace, `ICommand`, `IQuery`, `IStream*` requests and `ICommandHandler`,
  `IQueryHandler`, `IStream*Handler` handlers are recognised automatically in
  both text and Roslyn modes, without `--markers` / `--handler-markers`.
- **Wolverine conventions**: when a project references `WolverineFx` or imports
  `Wolverine`, classes named `*Handler` / `*Consumer` with `Handle`,
  `HandleAsync`, `Consume` or `ConsumeAsync` methods are linked to the message
  type of their first parameter, as long as that message is declared in the
  scanned source.
- Detected conventions are listed in the Markdown report header and the JSON
  report (`conventions`).

## [0.6.0] - 2026-10-25

### Added

- **EF Core ER diagrams (#6)**: each discovered `DbContext` now builds an entity-relationship
  model (`DbContextInfo.Entities` and `DbContextInfo.Relationships`) in both `text` and
  `roslyn` modes and renders a Mermaid `erDiagram` in the Markdown and HTML reports.
  `DbSet<T>` types act as roots; classes reached through navigation properties join the
  model when a key can be established (`Id`, `<Entity>Id`, `[Key]`, or Fluent `HasKey`),
  keeping value objects out of the diagram. Supports `[ForeignKey]`, `[InverseProperty]`,
  `[Required]`, `[NotMapped]`/`[Ignore]`, and Fluent API calls (`HasKey`, `HasOne`/`HasMany`,
  `WithOne`/`WithMany`, `HasForeignKey`, `IsRequired`) in `OnModelCreating` and
  `IEntityTypeConfiguration<T>.Configure`. Ambiguous inverse navigations are reported as
  `EfNavigationUnresolved` diagnostics instead of being paired by guesswork.
- **Roslyn hardening and MSBuild `<Using>` evaluation (#1)**:
  - `CsprojParser` now evaluates ancestor `Directory.Build.props`, `.csproj`, and
    `Directory.Build.targets` files for `<Using Include="..." />` (including `Alias`,
    `Static="true"`, and `<Using Remove="..." />`), `<PackageReference>`, and
    `<ImplicitUsings>`.
  - Project-level `<Using>` items and `.cs` `global using` directives are scoped per
    project in both `text` and `roslyn` modes so `global using` directives in one
    module never bleed into sibling projects, while `#line 1` mapping keeps Roslyn
    source locations exact.
  - `RoslynArchitectureScanner` now propagates `ViaMarker`, `ResponseType`, and request
    `Kind` through inherited base-class interfaces (`QueryBase<T> : IQuery<T>`), binds
    configured external `--markers` and `--handler-markers` even when their package
    assembly is not in the runtime reference set, populates `ImportedNamespaces` on
    handlers and validators for linker parity, and emits `AmbiguousContract` and
    `UnresolvedContract` informational diagnostics matching text mode.
- **Pre-rendered SVG diagrams (`--render svg`)**:
  - New `MermaidSvgRenderer` compiles CqrsLens flowcharts (`ProjectGraph`, `LayerGraph`,
    `CqrsMapSections`) and EF Core `erDiagram`s to deterministic, accessible inline
    `<svg>` ahead of time.
  - `--render mermaid|svg` on the CLI, `"render": "mermaid" | "svg"` in `.cqrslens.json`,
    and the `render` GitHub Action input select between browser-rendered Mermaid (the
    default) and zero-JavaScript, offline-ready inline SVG HTML reports.
- **JSON architecture report (`--format json`)**:
  - New `JsonReportGenerator` emits a deterministic, schema-versioned (`schemaVersion: 1`)
    JSON document containing summary counts, projects, requests, handlers, validators,
    pipeline behaviors, DbContexts (with entities, properties, and relationships),
    architecture checks, and diagnostics.
  - Supported via `--format json` or by passing a `.json` path to `-o`.
- **Console ASCII artwork, TrueColor gradients, progress bar, and watermarks**:
  - Zero-dependency `ConsoleArtwork` engine renders a 24-bit ANSI TrueColor gradient
    CqrsLens ASCII art banner, live scan progress bar, and Unicode box-drawing summary
    card on interactive terminals (`--banner`/`--no-banner`, `--color`/`--no-color`, and
    automatic `NO_COLOR`/CI pipe fallback).
  - Custom watermark support via `--watermark <TEXT>`, `"watermark"` in `.cqrslens.json`,
    and the Action `watermark` input renders a 5-row block ASCII art watermark stamp in
    the console and embeds watermarks in Markdown, HTML, and JSON reports.

## [0.5.1] - 2026-10-23

### Changed

- Mermaid reports hardened for GitHub rendering: role-prefixed ASCII node ids,
  reserved-word handling, GitHub-safe label entities, and diagrams split at
  15 requests grouped by project.

### Fixed

- Text mode missed DbContext classes declared with a primary constructor, such
  as `class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext`.
  The base-call argument list is now stripped before the base type is matched,
  and the declaration scan no longer reads `DbContext(options)` as part of the
  parameter list when it is the only base entry. These contexts and their
  `DbSet<>` properties are detected, matching the Roslyn backend.

## [0.5.0] - 2026-10-22

### Added

- **FastEndpoints validators**: `Validator<T>` is recognized as a validator root
  in text mode, and the Roslyn backend shims the same contract. Its first generic
  argument is linked with the existing FluentValidation identity rules, so
  endpoint validators appear in the CQRS map and no longer produce
  `CommandWithoutValidator` warnings when they target a request (#51).
- **External handler wrappers**: `--handler-markers ICommandHandler,IQueryHandler`
  and the `handlerMarkers` config key (plus the Action's `handler-markers` input)
  describe wrappers supplied by a package. CqrsLens reads the first generic
  argument as the request type, matching MediatR. Without configuration, external
  wrappers remain opaque and the scan diagnostic points to the option (#54).
- **Module-aware contract resolution**: same-named requests, handlers and
  validators are resolved through each file's namespace and `using` directives,
  including global usings and namespace aliases. Genuine ambiguity is reported as
  an informational diagnostic instead of linking the wrong contract (#52).
- **Source-declared request base classes**: `CommandBase` / `QueryBase<T>` chains
  declared in the scanned source are followed transitively, with concrete generic
  response substitution and arity-aware handler/validator resolution (#53).

### Changed

- The real-world validation corpus records request and handler roots separately;
  the ardalis row opts into `ICommandHandler,IQueryHandler`. The snapshot now
  links 23/23 handlers there and recognizes 21 FastEndpoints validators, while
  keeping the 13 genuine command-without-validator warnings.
- FastEndpoints validators are discovered by default; other external validator
  wrappers still require source declarations. Text analysis remains the default
  and Roslyn remains opt-in.

## [0.4.0] - 2026-10-22

### Added

- **Project configuration**: `.cqrslens.json` (with a published JSON schema) for
  `analysis`, custom `markers`, source `include`/`exclude` globs, project `layers`,
  and per-rule severities. Unknown keys and invalid values are usage errors;
  CLI flags override config values (#43).
- **Baselines and new-only strict checks**: `--write-baseline` captures current
  findings, `--baseline` matches them by rule, target identity and root-relative
  file (not line number), and `--strict` fails only on new errors. Known findings
  stay quiet across unrelated edits and moved lines (#44).
- **CI-native outputs**: SARIF 2.1.0 with rule metadata, locations, stable
  fingerprints and baseline state; `--summary` Markdown; and
  `--github-annotations` for new findings. `--ci-root` rebases paths so a scan of
  `src/` still produces repository-relative annotations and SARIF URIs (#45).
- **Runtime compatibility**: the packed global tool rolls forward to .NET 9/10
  while still building on .NET 8. CI verifies the installed package on .NET
  8, 9 and 10; the composite Action sets up .NET 10 (#46).
- **Real-world validation**: a pinned public MediatR/Clean Architecture corpus,
  a local runner, and a nightly/manual non-blocking workflow that publishes
  counts, diagnostics, reports and SARIF. Known limitations and false
  positives are documented before they become 1.0 contracts (#47).

### Changed

- The GitHub Action exposes `config`, `baseline`, `sarif-output`, `upload-sarif`
  and `annotations` inputs, uploads both report and SARIF artifacts, writes a job
  summary, and passes `--ci-root "$GITHUB_WORKSPACE"` so subfolder scans stay
  repository-relative.
- Text analysis remains the default; `--analysis roslyn` remains an explicit
  opt-in.

## [0.3.0] - 2026-10-22

### Added

- **Opt-in Roslyn analysis** (`--analysis roslyn`) that resolves real
  MediatR/FluentValidation/EF Core contracts, compiles source groups together,
  reports unresolved contracts, and keeps text mode as the default and fallback.
  `samples/SampleShop` parity is enforced in both modes (#1, #28).
- **Traceable analysis results**: source locations on every request, handler,
  validator, behavior and DbContext; structured diagnostics for skipped files,
  unresolved contracts, scanner failures and ambiguous links; scanner identity
  and a single `GeneratedAt` timestamp. Reports render the diagnostics section
  in Markdown and HTML (#29).
- **Reproducible reports** via `--generated-at`; timing is reported as `0 ms`
  in this mode so golden files are byte-identical (#31).
- Installed-package smoke tests, an Ubuntu/Windows CI matrix, locked NuGet
  restore, and an adversarial fixture with a golden CQRS map (#30).

### Fixed

- Test projects are classified as `Tests`, not production layers, and duplicate
  project names no longer produce false layer violations (#22).
- Custom handler/validator interfaces, multiple implemented interfaces, generic
  open-type identity and nested type identity are resolved correctly (#23, #26).
- Multi-namespace files, nested namespaces, and braces inside comments, strings,
  chars and raw literals no longer corrupt shape identities or links
  (#15, #25).
- EF Core `DbContext`/`DbSet` detection uses balanced declarations and no longer
  misattributes DbSets across classes (#26).
- Project discovery skips only root-relative `bin`/`obj` segments, handles
  inaccessible paths and reparse points, creates output directories, and returns
  stable CLI exit codes (#27).
- Mermaid ids are collision-free with readable stable suffixes; report labels,
  Markdown tables and HTML are escaped; Mermaid is pinned to `10.9.4` with a
  SHA-384 SRI check and documented as requiring network on first view
  (#13, #16, #31).
- The GitHub Action pins a published version, exposes `markers` and `analysis`
  inputs, always uploads the report, and the release workflow refuses a tag that
  does not match the package version (#24).

### Changed

- `--strict` only exits with code `4` when architecture errors are found and the
  scan is complete enough to trust them; incomplete scans report diagnostics.
- CI now restores lock files, builds and tests on Ubuntu and Windows, scans the
  sample through the packed `.nupkg`, and verifies CLI exit codes.

## [0.2.1] - 2026-10-21

### Fixed

- Keep handler and validator identities fully-qualified after linking, so
  same-named types in different namespaces remain separate Mermaid nodes (#7).
- Ignore generic `where` constraints when detecting implemented request shapes,
  avoiding false requests such as pipeline behaviors constrained by `IRequest<T>`
  (#8).
- Resolve custom marker-interface inheritance by namespace before falling back
  to a simple-name match, preventing unrelated `ICommand<T>` interfaces from
  sharing inheritance (#9).
- Pin the GitHub Action to the matching CqrsLens package version, so a tagged
  action does not silently install a later NuGet release (#10).

## [0.2.0] - 2026-10-21

### Added

- **Parallel scanning** — source files are scanned concurrently (deterministic,
  sorted output as before), and every report now ends with a timing footer:
  `Generated by CqrsLens 0.2.0 in {elapsed} ms — {fileCount} files scanned.`
- **Custom marker interfaces** (#2) — requests are followed through interface
  inheritance: any interface chain reaching `IRequest` (e.g. a home-grown
  `ICommand<T> : IRequest<T>`) now yields requests. New `--markers
  ICommand,IQuery,IMessage` option names additional request roots for marker
  hierarchies that do not derive from `IRequest`.
- **Namespace-aware linking** (#3) — requests, handlers and validators are keyed
  by fully-qualified name; edges resolve by namespace first, and a bare
  simple-name match is used only when it is unambiguous. Same-named requests in
  different namespaces no longer share handlers/validators (diagram labels stay
  short).
- **Multiple DbContexts per file** (#4) — `DbSet`s are attributed to the
  DbContext class that declares them (class-span analysis) instead of to the
  whole file.
- **HTML output** (#5) — `--format md|html` (default `md`; a `.html` output
  path implies HTML). The HTML report is a single portable file with embedded
  CSS, summary stat cards, and diagrams/tables rendered via Mermaid in the
  browser (Mermaid is loaded from a pinned, SRI-checked CDN, so first view needs
  network access). Diagram rendering sits behind a single seam method, so a
  future pre-rendered mode can replace it without touching the generator.
- **Architecture checks + `--strict`** — every report gains an
  *Architecture Checks* section: `MissingHandler` (error), `LayerViolation`
  (error — a Domain project referencing Infrastructure / Api / Web), and
  `CommandWithoutValidator` (warning). `--strict` exits with code `4` when any
  error is found (the report is still written).
- **GitHub Action** — `action.yml` at the repo root: a composite action that
  installs CqrsLens, scans, and uploads the report as a workflow artifact
  (inputs: `path`, `output`, `format`, `strict`).

## [0.1.0] - 2026-10-21

### Added

- `cqrslens <path> [-o OUTPUT.md]` CLI (installable as a .NET tool) that statically
  scans a .NET solution without building it.
- Project dependency graph (Mermaid flowchart) from `.csproj` ProjectReferences.
- CQRS map: MediatR requests (`IRequest` / `IRequest<T>`), their handlers
  (`IRequestHandler<...>`) and validators (FluentValidation `AbstractValidator<T>` /
  `IValidator<T>`), drawn as a Mermaid diagram plus a table.
- Pipeline behavior detection (`IPipelineBehavior<...>` implementations).
- Layer diagram grouping projects by Clean Architecture naming convention
  (Domain / Application / Infrastructure / Api / Web / UI), with top-level-folder
  fallback.
- DbContext overview: `DbContext` classes with their `DbSet<T>` entities.
- Sample solution (`samples/SampleShop`) and a generated sample report under
  `docs/sample-output/`.
