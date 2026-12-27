# Hardening pass — December 2026

Branch `hardening/2026-12`, based on `02ab452` (main). Since P7 the work is published as a stack of PRs, one per
phase (#74–#80, see P7.6); nothing is merged and `main` is untouched.
All times are Africa/Cairo (UTC+2). Written 2026-12-03.

## 1. Baseline (before any change)

| Item | Result |
| --- | --- |
| Build | `dotnet build -c Release -warnaserror`: 0 warnings, 0 errors (SDK 10.0.404) |
| Tests | 1004 passed, 68 skipped, 0 failed (1072 total) |
| Runtime note | The projects target `net8.0`. The CLI rolls forward to .NET 10, but the test host needs the .NET 8 runtime; on a machine with only .NET 10 the suite does not start. Installed 8.0.34 to run it. |

After this pass: **1059 passed, 68 skipped, 0 failed (1127 total), 0 build warnings.** Each fix commit was checked twice: its new test fails without the fix, and the whole suite passes with it.

## 2. Testbed

The testbed is at `/workspace/cqrslens-testbed`. It is not committed. Each repo is a shallow clone, scanned with `--analysis text` and `--analysis roslyn` by `_harness/run.py`, which records exit code, time, peak memory and counts.

| Repo | Commit | Why it is in the set |
| --- | --- | --- |
| jasontaylordev/CleanArchitecture (`jt-clean`) | cee5565745f8 | Reference Clean Architecture + MediatR |
| ardalis/CleanArchitecture (`ardalis-clean`) | 72ff83b87816 | Template + sample, Aspire, several solutions in one repo |
| dotnet/eShop (`eshop`) | f75cb1d7f56b | Microservices, gRPC, Aspire, `.slnx` / `.slnf` |
| amantinband/clean-architecture (`amantin-clean`) | 582281115489 | Domain events through an event buffer |
| kgrzybek/modular-monolith-with-ddd (`modmono`) | 91c8ef24b4cb | Large modular monolith, about 1,000 files |
| evolutionary-architecture/evolutionary-architecture-by-example (`evo-arch`) | 441a7cd94d3a | Staged architecture evolution |
| MassTransit/Sample-Twitch (`masstransit-twitch`) | bc1e1a5240ce | Message consumers, no mediator |
| oskardudycz/EventSourcing.NetCore (`eventsourcing`) | 41dbe2802ad6 | Event sourcing, 2,000 files |
| davidfowl/TodoApi (`todoapi`) | 307a1eadbbd7 | Minimal API, no CQRS |
| dotnet-architecture/eShopOnWeb (`eshoponweb`) | 4da8212117e8 | Classic layered app |
| dotnet-architecture/eShopModernizing (`eshop-modernizing`) | 63bc9ec4414d | **Legacy non-SDK csproj**, WCF, WinForms, .NET Framework |
| jbogard/MediatR (`mediatr-lib`) | 1fad4c7a35c8 | The library itself, plus test fixtures |
| martinothamar/Mediator (`mediator-sg`) | 8b87a0ed7474 | Source generator, linked `common/*.cs`, `#if` |
| OrchardCMS/OrchardCore (`orchardcore`) | 2050870ca0f6 | Scale: 267 projects, 6,739 files |
| abpframework/abp (`abp`) | 7658b3b3b3a5 | Scale: 712 projects, 8,569 files |
| `edge/` (hand-made) | — | empty folder; folder with no csproj; broken csproj; UTF-16 file; old-style csproj with explicit/linked/excluded Compile items; multi-target project with conditional reference; path with Arabic characters and spaces; CRLF; Central Package Management; Directory.Build.props; global usings; partial classes; block and nested namespaces; record struct; generic and multi-interface handlers; `#if NEVER`; primary constructor; `Shop.slnx` |

Every CLI command was run against the testbed, with outputs kept in `_cmd/`. The MCP server was checked over stdio with `_harness/mcp_probe.py`, covering initialize, all 14 tools, 3 prompts, error codes and path-traversal rejection.

### Final numbers (run5, all fixes applied)

Every scan exited 0. The table shows text mode, then Roslyn mode.

| Repo | Time (s) | Peak RSS (MB) | Requests | Errors | Warnings | Unresolved dispatches |
| --- | --- | --- | --- | --- | --- | --- |
| abp | 6.3 / 18.5 | 307 / 681 | 0 / 0 | 0 / 0 | 4 / 4 | 0 / 0 |
| orchardcore | 4.2 / 12.6 | 306 / 623 | 0 / 0 | 0 / 0 | 1 / 1 | 0 / 0 |
| modmono | 1.4 / 3.0 | 150 / 286 | 105 / 105 | 0 / 0 | 204 / 204 | 26 / 26 |
| mediator-sg | 3.7 / 15.4 | 225 / 670 | 82 / 82 | 6 / 6 | 14 / 14 | 36 / 36 |
| mediatr-lib | 0.9 / 2.3 | 92 / 248 | 64 / 64 | 0 / 0 | 6 / 6 | 12 / 12 |
| ardalis-clean | 0.8 / 2.3 | 100 / 261 | 23 / 23 | 0 / 0 | 34 / 34 | 0 / 0 |
| amantin-clean | 0.7 / 1.5 | 74 / 210 | 12 / 12 | 0 / 0 | 3 / 3 | 4 / 4 |
| jt-clean | 0.7 / 1.4 | 71 / 195 | 11 / 11 | 0 / 0 | 5 / 5 | 3 / 3 |
| eventsourcing | 2.0 / 6.0 | 176 / 366 | 9 / 9 | 0 / 0 | 7 / 7 | 240 / 240 |
| eshop | 1.2 / 2.7 | 134 / 278 | 8 / 8 | 0 / 0 | 5 / 5 | 11 / 11 |
| evo-arch | 0.9 / 2.4 | 145 / 276 | 6 / 6 | 0 / 0 | 32 / **33** | 9 / 9 |

Text/Roslyn deltas that remain (see R6): evo-arch warnings 32 vs 33; mediator-sg handlers 78 vs 76; mediatr-lib diagnostics 6 vs 0; jt-clean diagnostics 0 vs 1.

## 3. Bugs

The testbed column gives the measured effect.

| ID | Severity | Bug and repro | Status |
| --- | --- | --- | --- |
| B1 | High | Request/notification hygiene checks counted test-project doubles. A fake handler in a test project raised **MultipleHandlers errors**, and a production request handled only by a test double looked handled. Seen in mediatr-lib, mediator-sg and amantin-clean (`--strict` failed on test fixtures). | **Fixed** `3ade680`. Test handlers are ignored for MultipleHandlers. A production request with only test handlers gets MissingHandler with "no production handler". amantin errors went from 3 to 0. |
| B2 | High | Domain events raised through an event buffer (`_domainEvents.Add(e)`, `RegisterDomainEvent(e)`) were not treated as publishes. That produced false **UnpublishedNotification** warnings, and evo-arch text mode found 9 notifications where Roslyn found 14. | **Fixed** `6b2c699`. evo-arch is now 14 = 14, and its diagnostics fell from 42 to 2. |
| B3 | Medium | In text mode, a relative `using Foo.Bar;` inside `namespace Company.App` was not resolved against ancestor namespaces (the C# lookup rule). The result was unresolved contracts and dispatches. | **Fixed** `f197bdc`. jt-clean unresolved dispatches went from 8 to 3. |
| B4 | Low | "Ambiguous request base" infos were raised for every ambiguous base type, not just request-shaped ones, and the message said the literal word "base" instead of naming the type. | **Fixed** `95f0234` |
| B5 | Medium | Class libraries that contain an `IHostedService` were profiled as **Worker hosts**. That inflated the service count and labelled single apps "Microservices" (amantin-clean). | **Fixed** `263b4f3`. A Worker must be an executable host (OutputType Exe, Web/Worker SDK, Functions, or a host builder in Program). |
| B6 | High (usability) | `cqrslens MyApp.sln` failed with "path not found", although passing a solution file is the natural .NET invocation. Repos with several solutions (ardalis, eShop `.slnx` / `.slnf`) could not be scanned one solution at a time. | **Fixed** `f2620ae`. `.sln`, `.slnx`, `.slnf` and `.csproj` are accepted and the scan is limited to the listed projects. Missing projects raise a `ProjectNotFound` diagnostic, and strict checks fail closed on it. |
| B7 | Medium | `#if` handling. Text mode scanned every branch of `#if SYMBOL`, so `#if NEVER` types gave **false MissingHandler errors**. mediator-sg showed **682 text vs 82 Roslyn requests** because of one `#if Mediator_Large_Project` file. Roslyn mode had the opposite problem: it defined no symbols, so code under `#if DEBUG` or `#if NET8_0_OR_GREATER` was silently dropped. | **Fixed** `e142f72`. Both modes now see the default Debug build (see D5). mediator-sg is now 82 = 82, and abp DbContexts went from 85 / 83 to 84 = 84. |
| B8 | Medium | A legacy non-SDK csproj compiles only its `<Compile Include>` items, but every `.cs` file under the folder was scanned. Stale excluded files gave false findings. eshop-modernizing has 9 such files: 7 in eShopWinForms and 1 in each WCF service. Linked files outside every project folder (`..\Shared\X.cs`) got no project. | **Fixed** `ad66e9c`. This also covers `EnableDefaultCompileItems=false`. Skipped files are summarised in an info `SourceNotCompiled` diagnostic. |
| B10 | Medium | A dispatch argument was resolved against a class-wide variable map, which drops names declared in two methods. `var cmd = …; Send(cmd)` in two methods became unresolved. | **Fixed** `8ff3590`. The enclosing member's scope is checked first. |
| B11 | Low (usability) | `--focus DoesNotExist` gave an unfocused report with no warning. `--impact` and `--draft-slice` with a typo gave a bare `not_found`. | **Fixed** `ddb6dc7`. A stderr warning lists the closest names (role suffixes such as Command/Query are ignored), and draft `candidates` are filled in. Exit codes are unchanged (D7). |
| B9 | Gap | MassTransit / NServiceBus consumers and request clients are not modelled as CQRS handlers. masstransit-twitch shows 0 requests, although its consumers do appear as system entrypoints and as broker tech. | Remaining → R1 |
| B12 | Low | MCP tools accept only folder paths, not solution files, so the CLI and MCP differ. | Fixed in Phase 3 (R4, 0b6d8b5). |
| B13 | Low | Style detection still reports "Microservices" for an Aspire AppHost plus one web app (ardalis), and for repos that contain several independent solutions. | Fixed in Phase 3 (R5). |
| B14 | Low | The existing competitive doc says "13 MCP tools" and "zero text/Roslyn parity deltas". The server exposes 14 tools, and the testbed found deltas: large before this pass, small now (R6). | Remaining → R7 (docs) |

No crashes, hangs or unhandled exceptions were seen on any repo or edge fixture. All of these were handled correctly: spaces, Arabic paths, CRLF, UTF-16, broken csproj, CPM, global usings, partial classes, primary-constructor dispatch, record struct and multi-interface handlers.

## 4. Decisions made without the owner (and why)

| # | Decision | Reason |
| --- | --- | --- |
| D1 | Test-project handlers do not count for MultipleHandlers, but a production request whose only handlers are in tests is still MissingHandler. | Test doubles are not production wiring. Hiding the finding entirely would mask a real gap. |
| D2 | Event-buffer publish detection uses receivers ending in `Events` (`Add` / `Enqueue` / `Push`) plus `Register/Publish/EnqueueDomainEvent`. | Covers the common DDD base-entity patterns seen in 3 repos. Narrow enough to avoid matching arbitrary lists. |
| D3 | A solution-file scan roots at the common directory of the solution and its projects, and reads `.cqrslens.json` from the solution's folder. Projects listed but missing on disk raise `ProjectNotFound`, which disables strict checks. | Fail-closed is a project value: a partial model must never look clean. |
| D4 | Legacy or explicit-items projects: unlisted files are skipped (with an info diagnostic). A linked file is attributed to its linking project only when no project folder already contains it. With several linkers, the first project by name wins. | Matches what MSBuild compiles, keeps the result deterministic, and avoids double counting. The info diagnostic keeps it transparent. |
| D5 | Conditional compilation models the **default `dotnet build` (Debug)**. Defined symbols are DEBUG, TRACE, the implicit TFM symbols of **all** declared TFMs (a union for multi-targeting), literal `DefineConstants` outside Release-only groups, and file-level `#define` / `#undef`. `$(Var)` references are ignored (empty by default, as in MSBuild). A group whose deciding condition is unknown is left as written. Framework symbols are unknown when no TFM was read, and files outside any project are not touched. Unbalanced directives leave the file untouched. Inactive text is blanked in place. | This is what a developer gets from a plain build. It fixes both modes, and blanking keeps line and column positions exact for every report link. The union for multi-targeting can keep both arms of `#if NET8_0 … #else`, which matches the old behaviour and does not lose code. |
| D6 | Unknown-condition groups keep the old behaviour: text scans all branches, while Roslyn treats undefined symbols as false. | Blanking an unknown group could leave unbalanced braces and break the Roslyn parse. This is rare after D5, and the deltas are recorded. |
| D7 | `not_found` for `--impact` / `--draft-slice` keeps exit code 0 and gains stderr hints and candidates. | Changing exit codes breaks existing scripts and CI. The JSON already carries the status. |
| D8 | MassTransit consumer modelling (R1) was not started in this pass. | It is a feature with a new data model and rules, not a bug fix, and it needs a design. Starting it at the end of a hardening pass risks a half-done model. |

## 5. Competitive gap matrix

This builds on `docs/competitive-analysis-and-security-audit.md`. Web facts were checked on 2026-12-03:

- **NDepend** 2027.1 (Nov 2026): AI fix issues, test code analysed, SARIF/JSON export, .NET 11. The open-source NDepend.MCP.Server was released on 2026-02-26, so "NDepend has no MCP" is **no longer true**.
- **ArchUnitNET**: 0.13.5 (2026-10-26).
- **NetArchTest.Rules**: 1.3.2, unchanged since 2021. The eNhancedEdition fork is at 1.4.5 (2025-06).
- **DependenSee**: project and package graph only.
- **Pretty Good UML** (VS Code): Roslyn-based MediatR/Mediator endpoint sequence diagrams with failure paths, plus git-change diagrams.

Key: ✅ yes · ◐ partial · ❌ no. "CqrsLens" means this branch.

| Need of a .NET developer | CqrsLens | NDepend | ArchUnitNET / NetArchTest | SonarQube / Roslyn analyzers | Structurizr / C4 | DependenSee | Pretty Good UML |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Works without building | ✅ | ❌ (assemblies) | ❌ (assemblies) | ❌ (MSBuild) | n/a | ✅ | ❌ (compiler load) |
| Scan by `.sln` / `.slnx` / `.slnf` / `.csproj` | ✅ (B6) | ✅ | n/a | ✅ | n/a | ❌ (folder) | ✅ |
| Legacy csproj and `#if` correctness | ✅ (B7, B8) | ✅ | ✅ | ✅ | n/a | ◐ | ✅ |
| CQRS slice map (entrypoint → request → validator → behaviours → handler → DbContext/events) | ✅ | ❌ | ❌ | ❌ | ❌ | ❌ | ◐ (sequence per endpoint) |
| Message-bus consumers (MassTransit, NServiceBus, Wolverine, Brighter) as slices | ◐ (Wolverine; others are entrypoints only) **gap R1** | ❌ | ❌ | ❌ | manual | ❌ | ❌ |
| Layer and project dependency rules, cycles | ✅ | ✅ | ✅ | ◐ | manual | ◐ (graph only) | ◐ |
| Custom type-level rules (naming, attributes, "X must not use Y") | ◐ (layer rules plus config) **gap R2** | ✅ (CQLinq) | ✅ | ✅ | ❌ | ❌ | ❌ |
| Code metrics (complexity, maintainability, coupling per type) | ◐ (project Ca/Ce/I in proposals) **gap R3** | ✅ | ❌ | ✅ | ❌ | ❌ | ❌ |
| Exception / failure paths per endpoint | ❌ **gap R8** | ❌ | ❌ | ❌ | ❌ | ❌ | ✅ |
| Git-change view ("what did this PR change in the architecture") | ✅ (`--diff` snapshot, PR markdown) | ✅ (baseline trend) | ❌ | ✅ (new code) | ❌ | ❌ | ✅ |
| Hotspots (git churn × complexity, CodeMaat style) | ❌ **gap R9** | ◐ | ❌ | ◐ | ❌ | ❌ | ❌ |
| SARIF / CI gate | ✅ (SARIF, `--strict`, baseline, action.yml) | ✅ | ✅ (test failures) | ✅ | ❌ | ❌ | ❌ |
| MCP server for AI agents | ✅ (14 tools, 3 prompts, fail-closed claims) | ✅ (since 2026-02) | ❌ | ◐ | ◐ | ❌ | ❌ |
| Pre-implementation modelling (proposal overlay, slice-design spec, TDD phase gate) | ✅ | ❌ | ❌ | ❌ | ◐ (diagrams only) | ❌ | ❌ |
| C4 / system view of a distributed solution | ✅ (system map, Aspire/compose) | ◐ | ❌ | ❌ | ✅ (authored) | ❌ | ◐ (component) |
| IDE integration | ❌ **gap R10** | ✅ (VS) | via tests | ✅ | ❌ | ❌ | ✅ (VS Code) |
| Cost | Free | Commercial | Free | Free / commercial | Free / commercial | Free | Free |

**Honest position.** No other tool combines a build-free CQRS slice model, pre-implementation modelling and fail-closed MCP answers. The biggest gaps are:

- message-bus consumers as slices (R1)
- custom type-level rules (R2)
- type-level metrics (R3)
- failure paths per endpoint (R8)
- IDE presence (R10)

NDepend having an MCP server removes the "only MCP tool" argument. The argument that remains is CQRS-specific, build-free and fail-closed.

## 6. Roadmap (small tasks, highest impact first)

| ID | Task | Status / reason |
| --- | --- | --- |
| — | B1–B8, B10, B11 | **Done** (commits above) |
| R1 | Model MassTransit `IConsumer<T>`, NServiceBus `IHandleMessages<T>` and Brighter `RequestHandler<T>` as handlers. `IRequestClient<T>` / `Send` / `Publish` become dispatch edges. Add MissingConsumer / UnpublishedMessage checks. | **Done** in Phase 2 (P2.1: `3c50b8c`, `c75caa4`, `9c915e7`, `f9a8190`). |
| R2 | Rules in `.cqrslens.json`: `forbid` / `require` dependencies by namespace or type glob, naming rules for requests/handlers, and "handlers must be internal/sealed". | **Done** in Phase 2 (P2.2: `4bdac3f`, `393fdfa`, `28d8973`, `7284561`). Visibility/sealed rules were not part of it; see P2.2. |
| R3 | Type-level metrics: handler size, constructor dependency count and fan-out, plus cyclomatic complexity from the Roslyn backend. | **Done** (P3.5: design `4dc0919`, implementation `7db1ba4`). Handlers only; other types are future work. |
| R4 | MCP `path` accepts `.sln` / `.slnx` / `.slnf` / `.csproj`, sharing `ScanPreparer.ResolveScanTarget`. The MCP cache key includes the scope. | **Done** (P3.1, 0b6d8b5). |
| R5 | Style heuristic: an Aspire AppHost with one runnable service should not be "Microservices". Repos with several solutions should be reported per solution. | **Done** (P3.2). Limitation: a distributed system split across several solutions is not detected. |
| R6 | Close the remaining text/Roslyn deltas: evo-arch warnings 32 vs 33, mediator-sg handlers 78 vs 76, mediatr-lib diagnostics 6 vs 0, jt-clean diagnostics 0 vs 1. | **Partly done** (P2.3): mediator-sg handlers `be90f71`, MediatR/Mediator catch-all notification `539b5a7`, jt-clean diagnostics `10299d8`, mediatr-lib diagnostics `eea3b27`. Left at the start of Phase 3: evo-arch warnings 32 vs 33, mediator-sg behaviors 13 vs 32, abp diagnostics 1 vs 2. **Done in P3.3**: those three are fixed or explained, and the remaining deltas are inherent and reported by a diagnostic. |
| R7 | Update `competitive-analysis-and-security-audit.md`: 14 tools, NDepend MCP, the parity statement, and solution-file input. | **Done** in Phase 4 (P4.1), after the owner approved it. |
| R8 | Failure paths per slice: `throw` sites in handlers and validators, mapped to HTTP status through exception-middleware conventions. | **Done** (P3.4: design `6597b27`, implementation `a95b7f5`). |
| R9 | `--hotspots`: git churn × handler size per slice. | **Done** (P3.6: design `f86bc13`, implementation `f8d9ddc`). |
| R10 | VS Code extension or a `dotnet tool` LSP-lite exposing the slice map. | **Done (MVP)** in Phase 4 (P4.3): `vscode/`, local `.vsix`, not published. |
| R11 | Test-host runtime: add `RollForward` or a `net10.0` target to the test project, so machines with only .NET 10 can run the suite. | **Done** in Phase 4 (P4.2), after the owner approved it. |
| R12 | Downstream helpers (`ProjectLocator.FindOwningProject` in modelling and reporting) still use folder ownership, so a *linked* file's later lookups return no project. | **Still proposed.** `be90f71` extended `CompileItemOwnership` (honours `<Compile Remove>`) for the source scan only; the 18 downstream `FindOwningProject` call sites are unchanged. Rare (linked files only). |

## 7. How to reproduce

```bash
cd /workspace/cqrslens-testbed
bash _harness/fullcheck.sh            # Release build with -warnaserror plus the full test suite
python3 _harness/run.py eshop abp     # text and Roslyn scans, results in _out/, one JSON line per run
python3 _harness/mcp_probe.py <root>  # MCP stdio smoke test
```

---

# Phase 2 (started 2026-12-04, Africa/Cairo)

## P2.1 Message-bus consumers: done

The design note is `docs/design/message-bus-consumers.md`.

| Commit | Change |
| --- | --- |
| `3c50b8c` | Design note |
| `c75caa4` | Consumers modelled as slices: MassTransit (`IConsumer<T>`, `Batch<T>` unwrapped, `Fault<T>` skipped, state machines, class sagas), NServiceBus (`IHandleMessages<T>`, `IAmStartedByMessages<T>`), Rebus and Brighter |
| `9c915e7` | Dispatch verbs: `GetResponse` on `IRequestClient<T>`, `SendLocal`, `Post` / `DepositPost` |
| `f9a8190` | Bus-aware checks |

Verified results. Text and Roslyn give identical counts on every row.

| Testbed | Before | After |
| --- | --- | --- |
| MassTransit/Sample-Twitch | 0 requests, 0 handlers | 6 commands, 5 events, 11 consumers; 0 errors, 0 warnings |
| Particular/Workshop, `exercises/04-integration/after` (NServiceBus) | 0 / 0 | 3 commands, 2 events (`OrderSubmittedEvent` has 3 subscribers including a saga); 0 warnings |
| BrighterCommand/Brighter, `samples/WebAPI` | 0 / 0 | 3 commands, 1 event; 1 true warning (`TodoCreated` has no producer in the sample) |

The full Workshop repo collapses to 3 commands and 2 events, because every exercise copies the same types under the same namespaces, so identical full names merge. This is inherent to that repo layout. The Brighter *library* repo declares `IRequest` in source, so its own Command/Event types are picked up by the mediator scanner as requests; that is expected for the library itself, not for applications that use it.

| # | Decision | Reason |
| --- | --- | --- |
| D9 | Bus messages reuse `CqrsRequest` / `CqrsNotification` with `ViaMarker` = the bus name, instead of new model types | Every downstream feature (slices, trace, draft, impact, diagrams, MCP, claims) works without changes. Wolverine already used this approach. |
| D10 | Kind is decided in this order: explicit marker, then production verbs, then naming, then the default **event** | Events allow 0..N consumers, so the default never produces a false MultipleHandlers error. |
| D11 | Consumers only count when there is bus evidence: a using, a package, or a qualified base name | A homegrown `IConsumer<T>` is not MassTransit. Covered by a regression test. |
| D12 | "No producer" stays a **Warning** with a note, rather than a new Info severity | `CheckSeverity` has only two levels. A third would change the JSON/SARIF schema, summary counts and rule-override values. The finding can be baselined. |
| D13 | CommandWithoutValidator is skipped for bus messages. MultipleHandlers is skipped only when each handler is in a different project. | Competing consumers per endpoint are a normal bus pattern. Validators on bus contracts are rare. Two handlers in one endpoint are still flagged. |

Still out of scope for P2.1:
- topology and routing
- `RespondAsync` pairing
- MassTransit `Init<T>` inside state-machine `PublishAsync` lambdas, which is not yet a dispatch site
- CAP, Dapr and Kafka riders, which remain system entrypoints only

## P2.2 Custom dependency and naming rules: done

| Commit | Change |
| --- | --- |
| `4bdac3f` | `architectureRules` model, strict validation and JSON schema; plumbed into the CLI, MCP and diff analysis options |
| `393fdfa` | Dependency rules: layer/project graph (transitive, shortest path), packages of reached projects, `using` directives and project `<Using>` items; namespace sources; scan cache key includes the rule set |
| `28d8973` | Convention rules: name and namespace patterns for requests, commands, queries, handlers, notifications, notification handlers, validators and DbContexts, optionally scoped |
| `7284561` | SARIF descriptors for custom rules (configured level + reason), `--strict`/SARIF/MCP integration tests, docs in `docs/configuration.md` |

SARIF output already existed (`--sarif`); only the descriptor for unknown codes changed.

Verified on jason-taylor/CleanArchitecture with six probe rules, identical in text and Roslyn mode: `Application` references EF Core directly and imports `Microsoft.EntityFrameworkCore` (true: the template's `IApplicationDbContext` exposes `DbSet<T>`), and `Web` references `Infrastructure` (true: composition root). No naming or namespace findings, which matches the template's conventions.

| # | Decision | Reason |
| --- | --- | --- |
| D14 | Rules are a new `architectureRules` array, with the rule kind inferred from its fields (`from`/`mustNotDependOn` vs `types`) rather than a `kind` property | One less field to get wrong; a rule that mixes both shapes is rejected with a specific message. |
| D15 | Rule ids become check codes and may not clash with built-in codes; ids are case-insensitively unique | Findings then flow through baselines, SARIF, `--strict` and MCP filters without new plumbing, and a typo cannot shadow a built-in rule. |
| D16 | Dependency evidence is project references, evaluated PackageReferences and written `using` directives; fully qualified names in code are not scanned | These are exact in both scanner modes; textual FQN matching would be noisy. The limit is documented. |
| D17 | Project and package targets are transitive by default, and only unique project names are followed | Matches how NuGet and MSBuild flow references; follows the same ambiguity rule as the built-in layer checks. `"transitive": false` opts out. |
| D18 | A trailing `.*` in a pattern also matches the bare prefix | Same meaning as ArchUnit's "reside in namespace or below"; avoids having to write two selectors. |
| D19 | Custom rules are kept on `AnalysisResult` as an internal property | SARIF can describe them while the JSON report contract stays unchanged. |

## P2.3 Text/Roslyn parity fixes: done

These four commits followed P2.2 (after `9d0c3a4`); each has a regression test and a green suite.

| Commit | Change | Delta closed |
| --- | --- | --- |
| `be90f71` | `<Compile Remove>` is honoured when attributing source files; removed files are reported through `SourceNotCompiled` | mediator-sg: about 200 test resources under `resources\*.cs` with duplicate full names produced phantom handlers, 6 false MultipleHandlers errors and the 78 vs 76 handler delta |
| `539b5a7` | `INotificationHandler<INotification>` is a catch-all subscriber, not a notification named `INotification`; materialised external notifications pick their representative handler in source order | False "never published" and namespace/file differences between modes on MediatR and Mediator |
| `10299d8` | Roslyn mode no longer warns about loose files outside every project (dotnet-new item templates) | jt-clean diagnostics 0 vs 1 |
| `eea3b27` | Text mode no longer reports a class deriving from a source-declared abstract base as an unresolved contract | mediatr-lib diagnostics 6 vs 0 |

Testbed parity at the start of Phase 3 (run6, 15 repos): 12 repos identical on every counted field. Left: evo-arch warnings 32 vs 33, mediator-sg behaviors 13 vs 32, abp diagnostics 1 vs 2.

# Phase 3 (started 2026-12-06, Africa/Cairo)

## P3.1 R4: MCP accepts solution and project paths: done (0b6d8b5)

- MCP `path` now goes through the same `ScanPreparer.ResolveScanTarget` as the CLI and accepts a folder, `.sln`, `.slnx`, `.slnf` or `.csproj`.
- Decision: `McpPathGuard.TryValidateScanTarget` checks the solution's root and **every listed project, including missing ones**, against the allowed roots **before** any existence check. Otherwise the error text would reveal whether a file outside the workspace exists. A test pins this.
- Decision: `.slnf` is resolved without reading its parent `.sln` from outside the roots. Symlinked solutions and projects are canonicalised before the containment check.
- Decision: the MCP scan cache key is `root|mode|scope`, so a solution scan and a folder scan of the same root never share an entry. Settings are read from the solution's folder.
- Decision: `diff_architecture` rejects a scoped head compared against a folder base, because that comparison would be misleading.
- Tests: `McpSolutionPathTests` (11), covering traversal, symlinks, outside roots, solutions that list outside projects, the no-probe error and cache separation.

## P3.2 R5: per-solution architecture styles: done

Root causes:
1. Any orchestrator (Aspire AppHost) with at least one integration flow made a repo "Microservices / Distributed". Now only **two or more runnable hosts** count; an AppHost plus one API is a single deployable.
2. A plain class library that maps endpoints was profiled as an API host. Examples: modular-monolith module projects (evo-arch `Fitnet.Common.Api`) and Aspire `ServiceDefaults` health endpoints. The API role now needs `Sdk.Web` or an executable host.
3. Repos with several independent solutions (template + sample, book chapters, ABP modules) were classified as one system.

Decisions:
- When a **folder** scan finds 2 or more `.sln`/`.slnx` files, each solution is classified on its own view (`solutionStyles` in the result; `solutions` in JSON; a row in the Markdown, HTML, DNA and console outputs). Projects that no solution lists form one extra group. Identical project sets are deduplicated, and `.slnf` files are ignored because they are filters.
- The repository's styles are the **union** of the per-solution styles, so a label always traces back to one solution that earns it.
- Views decide ownership by **file location and project path, not project name**, because ABP templates and book chapters reuse names.
- A scan of one solution file (`ProjectScope` set) keeps the old single classification and shows no per-solution breakdown.
- The JSON `solutions` field is additive and omitted when empty. Schema consumers are unaffected.
- Known limitation: a distributed system split across several solutions, each with one host, is not reported as Microservices (evo-arch chapter 3, "microservice extraction"). Linking solutions through shared contracts or a broker is possible future work.

Verified on labelled samples (text mode):

| Repo | Expected | Before | After |
|---|---|---|---|
| ardalis/CleanArchitecture | not Microservices (AppHost + 1 web; template + sample) | Microservices | CQRS / Mediator; 3 solutions, 1 host each |
| dotnet/eShop | Microservices | Microservices | Microservices; `eShop.slnx` has 8 hosts (ServiceDefaults is no longer counted) |
| modular monolith (kgrzybek) | Modular Monolith | Modular Monolith | unchanged |
| evo-arch, chapter 2 "modules separation" | Modular Monolith | (merged into repo) | Modular Monolith, 1 host |
| ABP | per solution | one label for 33 solutions | framework and module dev solutions (AuthServer + HttpApi.Host + Web) are distributed; templates/console is not |
| jt-clean | unchanged | Clean Architecture, CQRS, Minimal API | unchanged |

Tests: `ArchitectureStyleSolutionTests` (5): AppHost + 1 API, AppHost + 2 APIs, a library that maps endpoints, repeated project names across solutions, and independent single-API solutions together with a single-solution scan. Red check: 4 of 5 fail without the change. The AppHost fixture wires a database through `WithReference`, so it has the integration flow the old rule keyed on. The one that passes (AppHost + 2 APIs) guards against swinging the other way.

## P3.3 R6: remaining text/Roslyn deltas: done

Each delta was root-caused on the testbed (run7 = `_logs/run7.jsonl`, both modes, all 18 repos).

| Delta | Root cause | Outcome |
|---|---|---|
| mediator-sg behaviors 13 vs 32 | Text mode only recognised classes that name `IPipelineBehavior` directly. martinothamar/Mediator's `MessagePreProcessor`, `MessagePostProcessor` and `MessageExceptionHandler` reach it through abstract base classes. | **Fixed** in `3646d95`: text now follows base classes and source-declared interfaces, as Roslyn's `AllInterfaces` does. Result: 32 vs 32. |
| edge requests/handlers 8 vs 7 (new fixture; not in run6) | Text mode missed a file-scoped namespace on the same line as a using directive (`using MediatR; namespace App; ...`), so those types landed in the global namespace. | **Fixed** in `b8943d6`. Result: 7 vs 7. Both modes now merge the two `App` projects' identical `App.PingCommand`, because shape identity is keyed by project name (see R12). |
| evo-arch warnings 32 vs 33 | **Inherent to Roslyn mode's single compilation.** The folder holds four book chapters that redeclare the same fully-qualified types (`EvolutionaryArchitecture.Fitnet.Contracts.IntegrationEvents.ContractSignedEvent` exists in chapters 2, 3 and 4). In one compilation, `IIntegrationEventHandler<ContractSignedEvent>` is ambiguous, so Roslyn drops that handler and warns "has no handler". Text mode resolves by name and keeps it. Scanning one chapter's solution gives identical results in both modes (verified on `Chapter-2-modules-separation/Src/Fitnet.slnx`: 3 handlers, 10 warnings each). | **Explained and reported** in `78fe0ab`: the new `RoslynDuplicateTypes` warning names the count and one example with both project paths, and recommends scanning one solution. Count difference unchanged. |
| brighter handlers 346 vs 285 (new repo; not in run6) | Same cause: the samples copy namespaced types (`HelloWorld.GreetingCommand` in several samples, `Greeting` in two transforms samples). The `RoslynDuplicateTypes` warning fires. Roslyn also reports 5 handler entries that text does not: one handler in a top-level `Program.cs`, and two nested test-double handler names counted once per containing class (text dedupes them). | **Inherent** (duplicate types). The 5 Roslyn-only entries are left open: low value, tests and samples only. |
| abp diagnostics 1 vs 2 (now 1 vs 3) | Roslyn alone can say it could not bind FluentValidation's `IPropertyValidator`, because there is no build and no package metadata (`RoslynUnresolvedContracts`). Text mode has no binding step to fail. The third diagnostic is the new duplicate-types warning (ABP templates and module test fixtures). | **Inherent**: the diagnostics describe Roslyn-only limits. |
| eshop-modernizing, eventsourcing, nsb-workshop, mediator-sg diagnostics +1 in Roslyn | The new duplicate-types warning: copies of samples or chapters. | **By design.** |

Decisions:
- Duplicate-type warning scope: only types named in some declaration's base list count (requests, events, handler targets). Duplicated extension-method holders and DTOs do not change what the scan finds, and counting them fired on 10 of 18 repos (jt-clean's two `DependencyInjection` classes, for example). Partial declarations are compared by **project file**, not project name, because chapters repeat project names. `Program` is excluded: every web host declares `partial class Program` for `WebApplicationFactory<Program>`.
- It is a **warning that does not block strict checks.** It explains possible misses; it does not invalidate the rest of the scan.
- Not done: compiling each project against its own reference closure, which would remove the ambiguity at the cost of compiling shared files once per closure (281 projects in ABP). The diagnostic plus a per-solution scan is the supported path. Logged as future work.

Style changes seen in run7 (from R5, recorded here because run7 is the first full run after it):
- todoapi: no longer Microservices. Its AppHost runs one API and one Blazor web front end, which is client/server, not a service mesh.
- eshop-modernizing: was Microservices and is now **Modular Monolith**, through `eShopLegacyMVC.sln`. That sln holds the legacy MVC app and its ported copy, each with a DbContext, which trips the existing "two DbContext projects means modular monolith" signal. **Known weakness, left open**: that heuristic predates this pass, and a better signal needs its own labelled samples.
- abp and eventsourcing: gained styles because the repo label is now the union of per-solution labels.

## P3.4 R8: failure paths per slice: done (design 6597b27, implementation a95b7f5)

Design note: `docs/design/failure-paths.md`. Each request gets `failurePaths`: what can fail (exception type or result
failure such as `Result.NotFound` / `Error.Validation`), where it is raised (handler, validator, service, domain, with
`via` and a location), and the HTTP status with its source (`mapped` from a source-declared mapping, `convention`, or
`unmapped`). The source-declared mappings found are listed once in JSON `exceptionMappings`. Shown in JSON, the Markdown
and HTML "Failure Paths" section, the agent slice ("Fails with"), and MCP `trace_slice`.

Decisions:
- **Source-declared mappings win over conventions.** Recognised mapping shapes: `switch` arms (`NotFoundException =>`,
  `case NotFoundException:`, `NotFoundException e =>`), `catch (X)` blocks, `typeof(X)` dictionaries (Jason Taylor's
  `ProblemDetailsExceptionHandler`), `MapToStatusCode<X>`, and Ardalis `ResultStatus.Y` / ErrorOr `ErrorType.Y` switches.
  The status is read from `StatusCodes.StatusNNN`, `HttpStatusCode.Name`, `Status = NNN` or `Results`/`TypedResults`
  helpers within the arm. Only statuses ≥ 400 count. Test projects are skipped.
- A mapping applies through the exception's **source-declared ancestry** (a `TodoNotFoundException : NotFoundException`
  inherits the 404). Mappings in projects that reference the handler's project are preferred, so a sample's middleware
  does not decide a template's status. When candidates disagree, the status is left empty and marked `mapped`: no guess.
- **Unmapped exceptions report 500** (what ASP.NET Core does); unmapped result failures report no status, because the
  endpoint decides.
- **Validators report what the validation behavior actually raises**, not a blanket 400. eShop's behavior throws
  `OrderingDomainException`, which nothing maps, so eShop's validators correctly show 500. amantinband's returns
  `Error.Validation`, mapped to 400 by its `ApiController`. Only without such a behavior does the
  `ValidationException → 400` convention apply.
- **Fail-closed following.** Services are followed through the existing service-call edges (depth 3). Domain methods
  are followed only when the called name is declared by exactly one domain class. Same-class helpers are followed two
  levels deep. Constructor `ArgumentNullException` guards are dropped because they fail at DI time, not per request.

Verified (both modes give identical failure paths on all four repos):

| Repo | Slices with paths | Paths (mapped / unmapped) | Mappings | Notable |
|---|---|---|---|---|
| jt-clean | 9 / 11 | 15 (11 / 4) | 4, all in `ProblemDetailsExceptionHandler` | validators → 400; `Guard.Against.NotFound` → 404; `UnsupportedColourException` from domain `Colour.From` → 500 (a real unhandled path) |
| dotnet/eShop | 3 / 8 | 6 (0 / 6) | 0 | `CancelOrder`/`ShipOrder`: `OrderingDomainException` from the validator behavior and from `Order.Set*Status` → 500; `CreateOrder`: `ArgumentNullException` via `IntegrationEventLogService.SaveEventAsync` → 500 |
| ardalis/CleanArchitecture | 15 / 23 | 16 (16 / 0) | 10 | `Result.NotFound` → 404 and `Result.Invalid` → 400 via the endpoint/extension switches; `DeleteContributor` found through `DeleteContributorService` |
| amantinband/clean-architecture | 7 / 12 | 14 (14 / 0) | 4 in `ApiController` | `Error.NotFound` → 404, `Error.Conflict` → 409, `Error.Validation` → 400; this repo maps `Error.Unauthorized` → 403, and the report says so |

Full testbed run8 (`_logs/run8.jsonl`): all 18 repos exit 0, no slowdown flagged; the only count changes versus run7
come from edge's namespace fix (P3.3).

Tests: `FailurePathTests` (10): a Clean Architecture fixture in both modes; JSON, Markdown, agent and MCP surfaces;
Ardalis Result through a service; ErrorOr by convention; an eShop-style wrapping validation behavior; an ErrorOr
validation behavior; four mapping shapes, with a test-project mapping excluded. Red check: all fail without the analyzer.

Left open (scope limits, documented in the design note):
- Behaviors other than validation (authorization behaviors that throw `ForbiddenAccessException`) are not attached to
  slices yet; a behavior applies to every request, which needs the behavior's constraints to be precise.
- Statuses written directly in endpoint bodies (`return Results.NotFound()` without a handler failure) are not failure
  paths of the handler and are not reported.
- Framework-thrown exceptions (EF `DbUpdateConcurrencyException`, `OperationCanceledException`) are not inferred.
- Polymorphic or name-ambiguous domain calls are not followed (fail-closed).

## P3.5 R3: handler metrics with opt-in limits: done (design 4dc0919, implementation 7db1ba4)

Design note: `docs/design/handler-metrics.md`; user docs: `docs/configuration.md#handler-metric-limits`.

Decisions:
- **Syntax only, shared by both modes.** Each file that declares a handler is parsed once with Roslyn's parser (no
  compilation), so text and Roslyn modes give the same numbers by construction. Verified: identical metrics on all 18
  repos for every handler both modes find (the only differences are the brighter/evo-arch handlers one mode does not
  find at all, the inherent duplicate-type cases from P3.3).
- **Scope is handlers** (request and notification), because R3 is about slices. The calculator takes any type
  declaration, so services or entities can be added later without new counting rules.
- **Metrics:** code lines (lines holding a token, so comments and blank lines do not count), constructor parameters
  (primary constructors included), fan-out to source-declared types (framework types cannot be told apart without a
  compilation, so they are left out on purpose), and the highest McCabe complexity of any member (lambdas count toward
  their member; on a tie the report names a method, not the constructor).
- **Limits are opt-in** (`metrics` in `.cqrslens.json`). Default limits would add warnings to every existing baseline
  and CI run on upgrade, and good limits differ between vertical-slice and layered codebases. Each configured limit
  enables one warning code (`HandlerTooLong`, `HandlerTooManyDependencies`, `HandlerHighFanOut`, `HandlerTooComplex`);
  `rules` can raise them to `error` for `--strict`. Limits are inclusive. Test-project handlers are measured but not
  checked. The JSON schema and the rule-code list were updated, and limits are part of the analysis cache key.
- The metrics are additive JSON (`metrics` on `handlers[]` and `notificationHandlers[]`); no existing field changed.

Verified (text mode, with limits lines 60 / dependencies 5 / fan-out 10 / complexity 8 given through `--config`):

| Repo | Most complex handler (lines, ctor deps, fan-out, complexity) | Findings |
|---|---|---|
| jt-clean | `UpdateTodoListCommandHandler` (20, 1, 4, 2) | none: thin template handlers |
| dotnet/eShop | `CreateOrderCommandHandler` (35, 5, 7, 6) | none (5 dependencies is at the limit) |
| ardalis/CleanArchitecture | `CheckoutHandler` (35, 3, 13, 5) | 1 `HandlerHighFanOut` |
| brighter | `FireSchedulerRequestHandler` (84, 2, 12, 12) | 2 too long, 1 high fan-out, 1 too complex |
| modular monolith (kgrzybek) | `AuthenticateCommandHandler` (47, 1, 7, 4) | 10 too long, 3 high fan-out |

Full testbed run9 (`_logs/run9.jsonl`): all 36 runs exit 0 and every count is unchanged from run8. The new phase costs
0.1-0.4 s per repo in text mode, most of it the first use of the Roslyn parser; brighter (346 handlers) is the largest
at 0.38 s.

Tests: `HandlerMetricsTests` (5): exact metrics in both modes (comment and blank lines, primary constructor, discard
switch arm, nested types and framework types excluded from fan-out, notification handler); opt-in limits with
inclusive bounds, a severity override and a skipped test-project handler; config parsing and rejection of non-positive
or unknown limits; JSON, Markdown, agent and MCP `trace_slice`. Red check: the 4 analysis tests fail without the
analyzer call (the config test does not depend on it).

Left open:
- Metrics for services, repositories and domain types.
- Semantic fan-out (framework types, resolved symbols) needs a compilation, which R3 excludes.
- The Roslyn parser's first-use cost in text mode is paid even when no report shows metrics; parsing could be skipped
  for `--format agent --slice` runs that touch one slice. Not worth the complexity at 0.1-0.4 s.

## P3.6 R9: `--hotspots`: done (design f86bc13, implementation f8d9ddc)

Design note: `docs/design/hotspots.md`; CLI reference: `docs/cli-reference.md`.

Decisions:
- One `git log --no-merges --no-renames --relative --since=<window> --name-only -- .` per run, in the scan root. `--relative` gives
  scan-root relative paths directly, which replaced the planned top-level mapping. Merges and renames are not followed (CodeMaat's default).
- A slice's files are its request, handler and validator files. A commit touching several of them counts once. Score =
  commits × handler lines (R3).
- Degrades, never fails: no git binary, not a repository, a git error, or a 2-minute timeout still exits 0 with
  `churnSource: unavailable`, the reason, and slices ranked by handler size. A shallow clone is used as is, flagged
  `shallow: true`, with a note that churn is truncated.
- `--since` is validated (letters, digits, space, `.:-+/`, no leading `-`) and passed as `--since=<value>` without a shell.
- Test-project slices are left out. A solution file as the path scans its folder, so history is the folder's.

Verified on testbed clones with real history (the clones were shallow; `git fetch --unshallow` gave jt-clean 1005 commits,
ardalis 807, eShop 376):
- jt-clean, `--since "5 years ago"`: 642 commits read; `GetTodosQuery` 4 commits, 2 authors, 35 lines, score 140. Cross-checked
  with plain `git log` on its file: 4 commits, 2 authors.
- ardalis: top slice `AddToDoItemCommand` (5 commits, 2 authors, 26 lines, 130); eShop: `CreateOrderCommand` (2 commits, 35 lines, 70).
- Shallow clone (`--depth 20` of jt-clean): flagged shallow, 20 commits, counts truncated as reported.
- Folder with `.git` removed: exit 0, ranked by size with "the folder is not inside a git repository".
- modmono (135 handlers): 1.9 s including the scan.

Tests: `HotspotTests` (11): distinct commits and authors per slice (a commit that touches handler and validator counts once);
subfolder scoping and window; no git; git that cannot run; a real `--depth 2` shallow clone; `--since` validation; the CLI
path and its rejected combinations. Red check: 4 fail with the churn join disabled.

Left open: line-level churn and temporal coupling between slices; an MCP tool; a complexity-weighted score.

## P3.7 Final verification (Phase 3)

- Release build, `-warnaserror`: 0 warnings, 0 errors.
- Tests: **1128 passed** at 800d517 (R4 already in; 68 skipped, 1196 total), **1169 passed** at the end (68 skipped, 0 failed, 1237 total).
  41 new tests: R5 5, R6 10, R8 10, R3 5, R9 11.
- Harness, 18 repos × 2 modes (`_logs/run10.jsonl`): all 36 runs exit 0.
- Against run5 (the last full table in section 2), every difference first appears in run6 or later and traces to a documented change:
  phase 2 fixes (P2.1 consumers: masstransit-twitch requests 0→6; P2.3: mediator-sg requests 82→78 and errors 6→0, mediatr-lib
  diagnostics 6→0, jt-clean Roslyn diagnostics 1→0, B8 `SourceNotCompiled` diagnostics on ardalis, orchardcore diagnostics 12→2), and
  phase 3 style changes (R5: ardalis, todoapi, evo-arch, eshop-modernizing no longer Microservices; abp, eventsourcing gained union styles).
  Three smaller shifts appear at run6 and have been constant since, and were **not individually root-caused**: modmono projects 47→46,
  eventsourcing and mediator-sg unresolved dispatches +1, mediatr-lib notifications 14→13. Brighter, edge and nsb-workshop are new since run5.
- Wall time: run5 took 98.8 s for 15 repos × 2 modes; run10 took 121.0 s for 18 repos × 2 modes (three new repos). The new analysis phases
  (failure paths, handler metrics) cost 0.1-1.0 s on the largest repo (brighter); no per-repo slowdown beyond that.

Final numbers (run10; text / Roslyn):

| Repo | Time (s) | Requests | Handlers | Errors | Warnings | Unresolved dispatches |
| --- | --- | --- | --- | --- | --- | --- |
| abp | 7.58 / 19.03 | 0 / 0 | 0 / 0 | 0 / 0 | 4 / 4 | 0 / 0 |
| orchardcore | 5.33 / 13.72 | 0 / 0 | 0 / 0 | 0 / 0 | 1 / 1 | 0 / 0 |
| modmono | 1.81 / 3.37 | 105 / 105 | 105 / 105 | 0 / 0 | 204 / 204 | 26 / 26 |
| mediator-sg | 1.46 / 2.56 | 78 / 78 | 72 / 72 | 0 / 0 | 13 / 13 | 37 / 37 |
| mediatr-lib | 1.25 / 2.46 | 64 / 64 | 60 / 60 | 0 / 0 | 5 / 5 | 12 / 12 |
| ardalis-clean | 0.95 / 2.41 | 23 / 23 | 23 / 23 | 0 / 0 | 34 / 34 | 0 / 0 |
| amantin-clean | 0.75 / 1.61 | 12 / 12 | 9 / 9 | 0 / 0 | 3 / 3 | 4 / 4 |
| jt-clean | 0.8 / 1.51 | 11 / 11 | 11 / 11 | 0 / 0 | 5 / 5 | 3 / 3 |
| eventsourcing | 2.36 / 6.23 | 9 / 9 | 9 / 9 | 0 / 0 | 7 / 7 | 241 / 241 |
| eshop | 1.56 / 2.96 | 8 / 8 | 8 / 8 | 0 / 0 | 5 / 5 | 11 / 11 |
| evo-arch | 1.36 / 2.51 | 6 / 6 | 6 / 6 | 0 / 0 | 32 / 33 | 9 / 9 |
| brighter | 6.73 / 18.04 | 377 / 377 | 346 / 285 | 23 / 23 | 74 / 74 | 6 / 6 |
| eshop-modernizing | 0.7 / 1.61 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |
| eshoponweb | 0.95 / 1.91 | 2 / 2 | 2 / 2 | 0 / 0 | 0 / 0 | 0 / 0 |
| masstransit-twitch | 0.7 / 1.15 | 6 / 6 | 6 / 6 | 0 / 0 | 0 / 0 | 0 / 0 |
| nsb-workshop | 0.9 / 1.56 | 3 / 3 | 3 / 3 | 0 / 0 | 0 / 0 | 0 / 0 |
| edge | 0.45 / 0.95 | 7 / 7 | 7 / 7 | 0 / 0 | 9 / 9 | 0 / 0 |
| todoapi | 0.5 / 1.3 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 | 0 / 0 |

# Phase 4 (started 2026-12-06 15:25, Africa/Cairo): R7, R11, R10, approved by the owner

## P4.1 R7: competitive positioning, facts only: done

Facts checked on 2026-12-06 against public sources:
- CqrsLens exposes 14 MCP tools (`tools/list` on the current build; `McpToolCatalog.KnownTools`). The competitive doc still said 13 in three places.
- NDepend released an open-source MCP server (NDepend.MCP.Server) on 26 February 2026, with 14 tools over the NDepend API; it needs an
  NDepend 2026.1.3+ redistributable and a built solution (ndepend.com/release-notes, ndepend.com/docs/mcp-server, github.com/ndepend/NDepend.MCP.Server).
- NDepend 2027.1 (3 November 2026) adds NDepend.AI, which drives coding agents to fix issues and write tests, plus 28 security rules and .NET 11 support (ndepend.com/whatsnew).

Changes:
- Competitive doc: NDepend's MCP column is now "Yes" with those facts; the NDepend paragraph says MCP is not a differentiator. The parity bullet
  states the run10 result (equal on 18 repos except brighter handlers and evo-arch warnings, both from duplicate fully qualified types, reported by
  `RoslynDuplicateTypes`; diagnostics differ by design). Added solution-file input, the Phase 2/3 capabilities, three matrix rows (failure paths,
  metrics, hotspots, with NDepend and SonarQube marked as far deeper on metrics), and a "verified as distinctive" list limited to the four points the
  owner named, with an explicit "not distinctive" line (MCP, metrics, rules in general).
- README: the "100% shape and check parity" sentence is replaced by the same scoped statement; new capability bullets.
- `docs/hardcore-legacy-validation.md`: marked as a historical record with a pointer to the current parity statement (its numbers were not re-run).
- Decision: the distinctive points are worded as "compared with the tools in this matrix, per their public docs", not "the only tool", because we
  have not surveyed every tool.
- Regression test: `PositioningDocsTests` (5) pins every "N tools" count in README and the competitive doc to `McpToolCatalog.KnownTools.Count`
  and rejects "only/first/sole … MCP" wording. Red check: the old competitive doc fails (13 tools).

## P4.2 R11: the suite runs on machines with only .NET 10: done

- Reproduced first: a DOTNET_ROOT holding only the .NET 10 SDK and runtime (`/tmp/dn10`, SDK and runtime copied, not symlinked, because a
  symlinked SDK resolves back to the full install and hides the problem) fails with "Framework Microsoft.NETCore.App 8.0.0 not found".
- Decision: `<RollForward>Major</RollForward>` on the test project, not multi-targeting. The product targets net8.0 only, so a net10.0 test
  target would test the same product binaries twice and double test time; roll-forward exercises the real case (net8.0 code on a newer runtime).
  `Major` rather than `LatestMajor`, so machines with .NET 8 keep testing on 8 (host trace confirms 8.0.34 there).
- Verified: .NET 8 + 10 machine: 1175 passed (runtime 8.0.34). .NET 10 only: restore `--locked-mode`, Release build with `-warnaserror`
  (0 warnings) and 1175 passed, host trace showing 8.0.0 requested, 10.0.15 resolved with `version_compatibility_range=major`.
- CI: new `tests-on-dotnet10-only` job installs only 10.0.x into its own DOTNET_ROOT, fails if an 8.0 runtime is visible, then restores,
  builds with `-warnaserror` and tests. The workflow was parsed as YAML locally; it has not run on GitHub (no push).
- `docs/ci.md`: new "Supported runtimes for building and testing CqrsLens itself" section.
- Regression test: `TestRuntimeRollForwardTests` reads the built `CqrsLens.Tests.runtimeconfig.json` and asserts `rollForward: Major`
  with `tfm: net8.0`. Red check: fails without the property.

## P4.3 R10: VS Code extension MVP

- Design note first: [docs/design/vscode-extension.md](design/vscode-extension.md).
- Decision: the extension shells out to the CLI (`--format json -o <tmp>`), not the MCP server. Checked in the code: the MCP server has
  no tool that returns the full report model, handles one request at a time, and has no `notifications/cancelled` support, so a scan
  cannot be cancelled without killing the server and its cache. The CLI's JSON report is already a versioned contract (`schemaVersion: 1`)
  with documented exit codes, and cancelling is killing one child process. The MCP server's real advantage, warm-cache rescans, is noted
  as the follow-up if cold scans get slow (jt-clean: about 1.5 s per scan).
- Layers: `src/model` (report parsing with a schemaVersion guard, slice tree, diagnostics plan, CodeLens text) and `src/cli` (CLI resolution,
  arguments, a runner with cancel, timeout and exit-code mapping) have no `vscode` import and are unit tested in plain Node (47 tests,
  against real jt-clean CLI output in `vscode/test-fixtures/`, plus a fake CLI for failure, cancel and timeout). `src/views` and
  `src/extension.ts` are the VS Code wiring.
- Decisions made while building:
  - Hotspots run in parallel with the scan and are optional: a failure (no git, shallow clone) is logged and only drops the hotspot part of
    the CodeLens. A failed or cancelled scan also cancels the hotspot child.
  - The scan writes JSON to a temp file (`-o`), never parsed from stdout, so console lines cannot corrupt it.
  - A `.dll` CLI path runs through the `dotnet` host under `DOTNET_ROOT` when there is one. Found by the integration tests: VS Code's
    extension host did not have a user-local `~/.dotnet` on PATH, so the plain `dotnet` lookup failed.
  - No `cwd` for CLI runs: the target is absolute, and a missing cwd made Node report the CLI itself as missing (found by a unit test).
  - Baselined findings show as information with "(baselined)"; scanner diagnostics show as information; findings without a location are
    counted in the Noctua output, since the Problems panel cannot show them.
  - An incomplete scan (`canRunStrictChecks: false`) turns the status bar item yellow and says why, rather than presenting partial
    results as complete.
  - A request with no handler shows a visible "no handler found" child.
  - Scans are on demand only (no scan on save).
- Integration tests: `@vscode/test-electron` works headless under `xvfb-run` on the box (VS Code 1.149.0). 8 tests run in a real VS Code
  window: commands registered, a missing CLI reported as "CLI not found" and recovered from, scan fills the tree and every request appears,
  reveal and click-to-source land on the handler line, Problems entries match the located checks, a metrics CodeLens on a handler, slice
  trace and impact open as Markdown previews, a picked `.sln` resolves locations against its folder, and cancel kills a running scan.
  Red check: disabling the diagnostics publisher fails the Problems test.
- E2E against jt-clean: the same suite with `NOCTUA_TEST_WORKSPACE=jt-clean NOCTUA_EXPECT_REQUESTS=11` passes (11 slices, 5 warnings in
  Problems, hotspots from git).
- Package: `npm run package` writes `/workspace/cqrslens-artifacts/noctua-vscode-0.1.0.vsix` (21 files, about 27 KB). `npm run test:vsix`
  installs that file into a clean extensions folder and runs the integration suite against the installed copy (8 tests; the suite asserts
  the extension really runs from the install folder).
- Screenshot: `/workspace/cqrslens-artifacts/noctua-vscode-jt-clean.png`, captured under xvfb with ffmpeg by the `NOCTUA_SCREENSHOT` mode of
  the integration runner: the Slices tree with CreateTodoItemCommand expanded, the handler CodeLens
  ("1 failure path | 20 lines · 1 dependency · fan-out 4 · CC 1 | hotspot #2 · 1 commit"), Problems with the 5 jt-clean warnings, and the
  status bar ("Noctua: 11 slices · 0E 5W").
- CI: a `vscode-extension` job builds the CLI, runs unit and xvfb integration tests, packages the `.vsix`, runs the installed-package test, and
  uploads the `.vsix` as a build artifact. Nothing is published to the Marketplace.
- Roslyn mode was run through the extension's session layer against `jt-clean/CleanArchitecture.slnx` (scanner `roslyn`, 9 requests, the same
  as text mode on the solution, which leaves out `templates/`; hotspots from git).
- Open: Roslyn mode and `noctua.configFile` are not driven end to end inside VS Code (argument unit tests cover them); Pick solution's quick
  pick is not driven by a test (the setting it writes is); scans start cold each time (the MCP server's warm cache is the follow-up); the
  Markdown files behind the slice-trace and impact previews stay in the OS temp folder.

# Phase 5

Approved by the owner on 11 December 2026. Same rules as before.

## P5.1 Warm rescans: `cqrslens --serve`

- Design note first: [docs/design/serve-mode.md](design/serve-mode.md). Decision: a dedicated `--serve` mode that runs ordinary CLI
  invocations inside one long-lived process, so the existing in-process analysis cache (whole-result plus per-file parse reuse) survives
  between scans. The MCP server is left unchanged; it is agent-facing, and the extension needs the CLI's own outputs. `run` executes the
  same `CliRunner` code as a one-shot process, so warm and one-shot output can only differ through the cache, which the invalidation tests
  compare byte for byte against cache-disabled scans.
- Found by the new invalidation tests and fixed: per-file parse reuse ignored the project's preprocessor symbols, so after a
  `DefineConstants` edit an unchanged file kept the parse of its old `#if` branches (warm and cold scans differed). Reuse now also
  requires the same symbol-set signature. The stat walk now also tracks `.sln`/`.slnx`/`.slnf` and `.cqrslens.json`/`cqrslens.json`.
- `--serve` implemented: `ServeSession` answers `initialize`, `$/cancelRequest` and `shutdown` at once and queues `run`s one at a time.
  Cancellation is a `CancellationToken` from `CliRunner.Run` through `PreparedScan` into `AnalysisOptions`, checked at every phase
  boundary and in the parallel read and parse loops. A cancelled scan throws, stores nothing, and the run answers `-32800`. While serving,
  `Console.Out` is redirected to stderr so stray writes cannot corrupt the protocol.
- Tests: `ScanCacheInvalidationTests` (8: edited handler, a same-size edit with the write time restored, an added file, a deleted file, a
  csproj `DefineConstants` edit, a config change, and config/solution edits never served from cache; each warm result compared byte for
  byte with a cache-disabled scan) and `ServeModeTests` (15: protocol, cancelling a running and a queued run, answers during a run, bad
  requests, duplicate ids, shutdown, a real warm run against a cold one-shot after an edit, cancelled CLI and mid-scan cancellation).
  Red checks: the DefineConstants case failed before the fix; removing the token checks fails the two cancellation tests.
- Measured with `benchmarks/serve-bench.py` (median of 3, milliseconds, this box: 8 cores, .NET 8.0.34). "cold" is a new one-shot process;
  "first" is the first run in a new `--serve` process; "unchanged" repeats it with no change (whole-result cache hit); "1 edit" follows
  appending a comment to one handler file (a validator file on ABP, which has no handlers), so only that file is re-read and re-parsed and
  the whole-program phases rerun.

  | repo | mode | cold one-shot | serve first | serve unchanged | serve after 1 edit |
  |---|---|---:|---:|---:|---:|
  | jt-clean | text | 964 | 900 | 4 | 138 |
  | eShop | text | 1875 | 1785 | 13 | 672 |
  | ABP | text | 8119 | 8170 | 251 | 3720 |
  | jt-clean | roslyn | 1708 | 1645 | 4 | 270 |
  | eShop | roslyn | 3447 | 3534 | 12 | 1261 |
  | ABP | roslyn | 21392 | 21189 | 254 | 8705 |

  The unchanged rescan is the stat walk plus a result copy; on ABP (about 10,000 tracked files) the walk dominates its 251 ms. After an edit,
  the saving is process start and JIT plus re-reading and re-parsing every other file; what remains is the whole-program phases, which
  this design does not make incremental (open: phase-level incrementality).
- Extension (dbfbb08): `noctua.serverMode` (`auto` default: one warm `cqrslens --serve` process per CLI command; `off`: a process per run).
  A CLI without `--serve` (exit before `initialize`) switches the session to one-shot for good; a serve failure mid-run retries that run
  one-shot unless it was cancelled. Cancel sends `$/cancelRequest` and kills the server if no answer arrives within 5 s. After a first scan,
  saving a scanned input under the scanned root (`.cs`, `.razor`, `.cshtml`, project/props/targets, solution files, `.cqrslens.json`;
  never `bin`/`obj`) rescans after `noctua.rescanOnSaveDelayMs` (600 ms debounce); a save during a scan cancels and restarts it. Only saved
  files are scanned (unsaved buffers are open). The scan request is sent before the hotspot request so the hotspot run's internal scan is a
  cache hit. Tests: 13 ServeClient unit tests against a fake server (fallback, retry, cancel, kill on no answer, stale child events),
  `rescanTrigger` unit tests, and integration tests for the warm path, `serverMode: off`, and a save-triggered rescan that picks up a new
  request. The MCP server still has no cancellation; it is unchanged by design.

## P5.2 Metrics beyond handlers

- Design note first: [docs/design/component-metrics.md](design/component-metrics.md). Decisions: one `componentMetrics[]` list with a
  `kind`, each type measured once with the most specific kind (DbContext > controller > endpoint > aggregate root > entity > service);
  the R3 syntax calculator unchanged so text and Roslyn agree; a separate Roslyn-only `frameworkFanOut` (a lower bound, because package
  types without shims do not bind) instead of changing `fanOut`, so thresholds never depend on the mode; four `Component*` check codes
  configured per group under `metrics.components`, all opt-in.

- Found while building P5.2: two analyzer warnings (CS0114, CA1001) in the P5.1 serve test helpers (7cfe078). The full check had reported
  0 warnings because its solution build was incremental and the test project had already been compiled by `dotnet test` without
  `-warnaserror`. Fixed in 3e26336; the full-check harness now builds with `--no-incremental`, so every check compiles every project.
- Component metrics implemented (`ComponentMetricsAnalyzer`, JSON `componentMetrics[]`). Candidates come from DbContexts, the classes that
  declare HTTP/gRPC endpoints or entrypoints, EF entities and entity/aggregate base chains, and resolved service implementations; each
  declaration is claimed once, after handlers, notification handlers, validators and behaviors have claimed theirs. Candidate files are
  parsed in parallel and types measured in parallel (read-only walks); on ABP (1,195 components) the phase costs about 550 ms of an
  8 s scan, 66 ms on eShop. `CodeLines` now reads the line table directly instead of allocating a `Location` per token (same numbers).
  Testbeds: jt-clean 9 components, eShop 68, ardalis 44, ABP 1,195.
- Framework fan-out (Roslyn mode): the scanner hands its compilation to the later passes through `RoslynSemanticContext`, which
  `FrameworkFanOutAnalyzer` takes (and so releases) once handler and component metrics exist; a cached result never holds a compilation.
  It counts distinct named types, by original definition, that bind to a type not declared in a scanned file, minus keyword types; method
  and last-member names are not bound. Measured cost in Roslyn mode: about 1.1 s on ABP (21 s scan) and 0.5 s on eShop (3.4 s), mostly
  the semantic binding of each measured type's members. `fanOut` and every threshold stay mode-independent. Tests: exact counts for each
  kind and for handlers (`HandlerMetricsTests` now expects them in Roslyn mode), `null` in text mode, JSON presence only in Roslyn mode,
  and the compilation released after analysis. Red check: without the hand-off the Roslyn expectations fail.
- Component limits: `metrics.components.{service,entity,endpoint,dbContext}` with `maxLines`, `maxConstructorDependencies`, `maxFanOut`,
  `maxCyclomaticComplexity`, four `Component*` codes (warnings; `rules` can change them), test projects skipped, unknown groups/keys and
  non-positive values rejected. `MetricThresholds.ToString()` (the cache-key part) now includes every group. SARIF now carries rule
  metadata for all eight metric codes; the handler codes previously fell back to a bare code. `cqrslens.schema.json` and
  `docs/configuration.md` updated. Tests: per-group findings with inclusive limits, a test-project service skipped, a rule severity
  override, config parsing and errors, the cache key for each group, SARIF rule metadata. Red check: dropping the groups from
  `ToString()` fails the four cache-key cases.
- Report surfaces: a "Component Metrics" section in Markdown and HTML (top 20 by complexity, then lines; kind column; breaches of the
  group's limits marked), also for systems without CQRS; MCP `get_system_overview` gains "Most Complex Components" (top 10, respecting
  its `service` focus); handler and component tables show `5 (+7 framework)` for fan-out in Roslyn mode. `check_architecture`, baselines
  and `--strict` pick up the `Component*` findings like any check. Tests cover each surface, the no-CQRS layout and the Roslyn fan-out cell.
- VS Code: the report model reads `componentMetrics[]` (unknown kinds from a newer CLI are skipped; a CLI without the section gives no
  components) and `frameworkFanOut`; a component CodeLens shows `Aggregate root · 11 lines · 2 dependencies · fan-out 2 · CC 3`, and
  handler and component lenses add `(+N framework)` in Roslyn mode. The jt-clean fixture gained only the `componentMetrics` section.
  Tests: 67 unit tests (component lenses, framework fan-out text, old-CLI reports) and an integration test that a component lens is shown
  on its declaration line (11 integration tests pass on SampleShop).

## P5.3 Failure paths beyond handlers

- Design note first: [docs/design/failure-paths-2.md](design/failure-paths-2.md). Decisions: non-validation behaviors attach to slices
  only as far as the source shows they apply (attribute-gated → requests with that attribute; `where TRequest : X` → requests of X;
  otherwise all); endpoint-written statuses are a new `kind: status` with `statusSource: direct` scanned only in the endpoint's own code
  (helpers are mappings, already covered); domain calls go two levels, still only for method names exactly one domain class declares;
  framework exceptions come from a short table of documented contracts, and `SaveChanges` only on members typed as a DbContext or an
  interface resolved to one. The component-metrics design note is marked implemented, with its measurement limits written down.
- Behaviors: every non-validation pipeline behavior with a raise (constructor guards, argument checks and `throw;` excluded) adds
  `origin: behavior` paths, scoped by attribute read, `where TRequest` constraint and project reachability (a behavior in another
  solution of the same repo does not apply). jt-clean: `GetTodosQuery` (the one `[Authorize]` request) gains
  `UnauthorizedAccessException` 401 and `ForbiddenAccessException` 403 from `AuthorizationBehaviour`; no other request changes.
  eShop's and ardalis' behaviors only log or rethrow, so they add nothing. `ProjectReach` is extracted from the status resolver
  for reuse. Red checks: dropping the attribute gate, the constraint gate or the project gate each fails the new test.
- Domain depth 2: unambiguous domain calls are now followed from a followed domain method once more, and from service methods reached
  through resolved service calls; a visited set per request stops loops. eShop gains exactly the design example:
  `CreateOrderCommand` and `CreateOrderDraftCommand` → `Order.AddOrderItem` → `OrderItem.AddUnits` / `OrderItem.SetNewDiscount` →
  `OrderingDomainException` (OrderItem.cs:58 and :48, checked by hand). jt-clean and ardalis are unchanged. Known limit, kept from
  R8: the follow is by method name, so a service method that shares a name with a unique domain method is matched as the domain
  method (the test renames the service method to keep the service → domain hop distinct). Red checks: depth 1, depth 3 and no
  service → domain hop each fail the new test.
- Framework exceptions: `RaiseFinder` adds the curated table (`kind: framework`) wherever raises are scanned (handlers, followed
  services and domain methods, behaviors). `SaveChanges(Async)` counts only on a field, property or constructor parameter typed as a
  scanned DbContext or as an interface the service index resolves to one without ambiguity, so ardalis' and eShop's repository /
  unit-of-work saves add nothing (their behavior depends on the implementation). jt-clean: the 7 write commands each gain
  `DbUpdateException` (500, unmapped) and `DbUpdateConcurrencyException` (409, convention) at their `SaveChangesAsync` line. The
  seen-key of a slice's paths now includes the kind, so a framework `InvalidOperationException` and a thrown one stay distinct. Red
  checks: treating every receiver as a DbContext, or dropping interface resolution, each fails the new test.
- Endpoint statuses: for each endpoint (and HTTP entrypoint) that dispatches a request, `EndpointStatusScanner` reads only the
  endpoint's own code (inline lambda or method group on its `Map*` line; the method declared on or just after its line, attributes
  skipped; for a FastEndpoints class, `HandleAsync`/`ExecuteAsync`, never its constructor or other methods) and adds `kind: status`,
  `origin: endpoint`, `statusSource: direct` paths for 4xx/5xx it returns. `Problem` without a status is 500 (its documented
  default); a computed status is `statusCode: null`, rendered "computed (direct)". Unqualified helpers count only in controllers,
  FastEndpoints helpers only in FastEndpoints classes. Results, checked by hand against the source: jt-clean 3
  (`TypedResults.BadRequest` in UpdateTodoItem/UpdateTodoItemDetail/UpdateTodoList), eShop 5 (BadRequest and
  `Problem(statusCode: 500)` in OrdersApi), ardalis 12 (TypedResults NotFound/Problem/ValidationProblem in the MinimalClean
  endpoints, `Send.NotFoundAsync`/`Send.ErrorsAsync(statusCode: 400)` in FastEndpoints ones). Ardalis' `result.ToGetByIdResult()`
  helpers are not followed, by design. Red checks: no lambda scope, no attribute-line window, no FastEndpoints fallback (with the
  constructor guard), Problem without a default, and no controller gate each fail the new test.
- P5.3 verification (text and Roslyn, `failurePaths` compared field by field including locations: identical in all three):

  | Repo | Paths before → after | New by origin | New by kind |
  |---|---|---|---|
  | jt-clean | 15 → 34 | behavior 2, endpoint 3 | framework 14, status 3 |
  | eShop | 6 → 15 | domain +4 (depth 2), endpoint 5 | status 5 |
  | ardalis | 16 → 28 | endpoint 12 | status 12 |

  "Before" is the R8 count at 09d5131. Every new path was opened in the source. Cost of the "Failure paths" phase: eShop
  137 → 186 ms; ABP (no MediatR requests, so only the mapping scan runs) unchanged within noise (740–950 → 860–1020 ms).

## P5.4 Release artifacts

- Extension version 0.2.0 (warm `--serve` scans and rescan on save, component CodeLens, direct/endpoint failure display).
  `npm run package` → `/workspace/cqrslens-artifacts/noctua-vscode-0.2.0.vsix` (24 files, 33.9 KB, sha256 a6a6557cae5c6b3b…); only
  `lib/` runtime files, `media/`, README and LICENSE are inside, no tests, fixtures or source maps. Not published anywhere.
- Headless VS Code 1.150.0 integration suite: 11 passing on SampleShop, 11 passing on jt-clean (`NOCTUA_TEST_WORKSPACE`), and 11
  passing against the installed .vsix (`npm run test:vsix`). The warm `--serve` test and the rescan-on-save test pass in all three.
  Unit tests: 68.
- Screenshot `/workspace/cqrslens-artifacts/noctua-vscode-0.2.0-jt-clean.png` (CreateTodoItemCommand slice, handler CodeLens,
  Problems panel). The first capture had a stray "All installed extensions are temporarily disabled" toast: `--disable-extensions`
  causes it. The screenshot run now isolates extensions with an empty `--extensions-dir` instead, and ffmpeg no longer draws the
  mouse cursor. The test runs keep `--disable-extensions`. The 0.1.0 .vsix and screenshot are left in place for comparison.

## P6.1 Unsaved editor buffers: done (983e451 CLI/serve, 2a6a42d extension)

Design: [design/unsaved-buffers.md](design/unsaved-buffers.md).

- **Model:** an overlay maps an absolute path to buffer text and replaces that file's content for one scan. Only existing `.cs`
  files under the scan root are overlaid; other entries are ignored (project discovery, compile-item ownership and markup
  discovery keep reading disk). The single substitution point is `SourceWorkspace.Build`, so text and Roslyn mode see the same text.
- **Cache:** an overlaid file's stat entry becomes `(length -1, mtime 0, SHA-256 of the buffer)`. Disk/overlay transitions always
  miss, equal buffers hit, and typing re-parses only the edited file. BuildKey is unchanged (one slot per root and options).
- **Surfaces:** `AnalysisOptions.SourceOverlays`; CLI `--overlays FILE` (JSON object; bad files exit 1); `--serve` `run` takes
  `params.overlays`, and `initialize` advertises `capabilities.overlays` (protocol stays 1).
- **Extension 0.3.0:** collects dirty `file:` `.cs` documents under the root for every scan, hotspot and Markdown run. Serve sends
  them in the request; one-shot writes a 0600 temp file passed as `--overlays` and removes it. `noctua.rescanOnChange` (default on)
  debounces edits by `noctua.rescanOnChangeDelayMs` (1500 ms); a save cancels a pending edit rescan; revert and
  close-without-saving rescan from disk. A 0.2.0 CLI (no capability / unknown `--overlays`) scans the saved files, logged once.
- **Tests:** .NET +7 (overlay output byte-identical to a cold scan of the saved buffer in text and Roslyn across disk → overlay →
  overlay → disk transitions; ignored entries and BOM; `--overlays` parsing and errors; serve capability, pass-through, rejection
  and a real serve session). Extension unit 68 → 74 (collection filters, temp file, serve/one-shot/old-CLI paths); integration
  11 → 12 (edit without saving → rescan sees it via serve and one-shot → revert → gone).
- **Not supported (documented):** unsaved `.razor`/`.cshtml`/project files, and new files that do not exist on disk yet.

## P6.2 Phase-level incremental rescans: done (ffdc451)

Design: [design/incremental-rescans.md](design/incremental-rescans.md).

- **Rule:** per-file results are memoized on the parse objects the P5 cache already reuses for an unchanged file (`SourceFile`,
  `SourceMask`, `ClassDecl`, Roslyn `SyntaxTree`): an edit makes new keys, so there is no invalidation code. Anything that depends
  on several files is split into a memoized per-file syntax part and a cheap per-scan join that always runs.
- **Text phases memoized:** component-metric declarations and handler-metric syntax measures, failure mappings, class member maps
  and dependencies, constructor parameters and class-level declarations, scope-variable declarations (content-keyed), compile-item
  globs. **Reused across scans:** project evaluation (`ProjectDiscoveryMemo`: reused only when project stat entries, every MSBuild
  file read and every build-file probe are unchanged; inputs younger than 2 s are never trusted), file listings filtered from the
  scan's own stat walk (`ScanFiles`, falls back to the walk on a sort tie or an untracked extension), markup text.
- **Roslyn:** syntax trees are reused for unchanged files. Per-file shape facts (requests, handlers, notifications, validators,
  behaviors, DbContexts, unbound contracts) are computed as plain data and applied in the original order with the original
  de-duplication. They are reused for unchanged files only when no file's *declaration skeleton* changed (SHA-256 of every token
  and directive except member bodies), the contract stubs and markers match, and each edited file's text-scanner declarations are
  unchanged. A declaration edit (new member, rename, base list) falls back to binding everything, as before.
- **Bug found by the new test:** a newly added `packages.config` alone did not invalidate the P5 result cache. It is now tracked.
- **Equivalence:** `IncrementalRescanTests` (13 tests: SampleShop copy in text and Roslyn through 9 disk edits incl. csproj,
  Directory.Build.props, packages.config, add/empty/delete, each compared in JSON+Markdown+agent with a cold
  `CQRSLENS_DISABLE_CACHE=1` scan right after the edit and after settling; unsaved-buffer edits on jt-clean/ardalis (text+Roslyn)
  and eShop; memo reuse counters; skeleton hash; `Clone` reflection; listings; `FileMemo` bypass).
  `benchmarks/incremental-equivalence.py` (warm `--serve` vs fresh process, 7 edits, json/agent/md): PASS on jt-clean, eShop,
  ardalis and ABP in both modes.
- **Timings, ABP, `serve-bench.py --repeat 3`, same machine, run back to back (Dec 11, ~07:00 Cairo time):**

  | mode | serve after 1 edit, before (dad9621 bits) | after (ffdc451) | brief's reference |
  |---|---:|---:|---:|
  | text | 4104 ms | 2074 ms (-49%) | 3720 ms |
  | Roslyn | 10868 ms | 4838 ms (-55%) | 8705 ms |

  The machine was slower today than when the 3720/8705 references were measured; both "after" numbers are well below the
  references too. Cold one-shot and first serve scans are unchanged (text ~8.9 s, Roslyn ~25 s); unchanged rescans stay ~235 ms.
- **Gaps:** a declaration-level edit in Roslyn mode still rebinds every file (~7 s on ABP); the EF Roslyn model builder and the
  framework fan-out pass are not incremental (~1.5 s and ~0.7–0.9 s of the Roslyn rescan); text "Scan shapes" (~0.5 s) is the
  largest remaining text phase.

## P6.3 Receiver-type-aware domain-call matching: done (483f30d)

Design: [design/failure-paths-2.md §3.1](design/failure-paths-2.md).

- `DomainCallResolver` decides which class `receiver.Name(...)` calls. Roslyn: the semantic model's method symbol (containing type
  and its bases), else the receiver expression's type. Text: typed locals, `var x = new T(...)`, parameters, fields, properties,
  constructor/primary-constructor parameters, type names (static calls), `new T(...).Name()`, `var x = [await] recv.Method(...)`
  via the declared return type (Task unwrapped, one return type only), and `First/Single/Last/ElementAt/Find` on BCL sequences.
  Two classes with the same name are decided by the using directives inside the namespace declaration, as in C#.
- **Refuses to guess:** chained or computed receivers, unknown names, interfaces, `dynamic`, extension methods, ambiguous type
  names and the same full name in two projects are not followed. The old "exactly one domain class declares this name" rule is
  gone; a known type also follows a name two domain classes declare.
- **Parity:** text and Roslyn give identical failure paths on jt-clean (34), eShop (15) and ardalis (28), identical to P6.2.
- **Tests:** `DomainCallMatchingTests` (5 theories × 2 modes: a service method `_shipping.Ship()` / interface-typed local with the
  same name as `Order.Ship` is not followed; typed via repository return type, static factory and inherited base method; element
  from a typed collection at depth 2; namespace-using precedence; `dynamic` receiver refused). Two P5.3 expectations changed on
  purpose: `line.Check()` (receiver `OrderLine`) and `list.Archive()` (receiver `TodoList`) are now followed instead of being
  dropped for a shared name.
- **Gaps:** text mode does not infer through chained calls, LINQ projections (`Select`), pattern variables or `out var`; Roslyn
  can in principle resolve more than text there, which would show up as a parity difference (none on the three testbeds).

## P6.4 Extension 0.3.0 release build

- `/workspace/cqrslens-artifacts/noctua-vscode-0.3.0.vsix` (25 files) and
  `/workspace/cqrslens-artifacts/noctua-vscode-0.3.0-jt-clean.png` (CreateTodoItemCommand slice, CodeLens, Problems panel).
- Unit 74 passing; integration 12 passing on SampleShop, 12 on jt-clean, 12 against the installed .vsix. Not published.
- .NET: 1252 passed, 68 skipped (corpus-dependent), 0 failed, build 0 warnings.

## P7 Remaining gaps, parity widening and the PR stack

All timings below are ABP (`/workspace/cqrslens-testbed/abp`, ~8,500 C# files, 281 projects), same box, Dec 11 2026 (Cairo time),
Release build, one-shot CLI unless noted.

### P7.1 Roslyn declaration edits rebind only dependents: done (200d007)

- P6.2 reused Roslyn shape facts only when no declaration skeleton changed. Each file now has an **outline** (skeleton hash,
  declared type/delegate names, namespaces, identifiers mentioned outside member bodies, and whether it has a global using or
  extern alias). On a rescan the **changed names** are the declared names (before and after) of changed, added, deleted and
  re-projected files, plus the segments of namespaces that appeared or disappeared and are not declared by an unchanged file. A
  worklist over a name → mentioning-files index invalidates those files; their declared names join the changed set.
- A changed frame (root, markers, contract stubs) or a global using/extern alias change still recomputes everything.
- **Bug found:** a reused DbContext fact shared its `DbSetInfo` objects with the previous result, and the EF builder mutated
  `EntityFullName` in place, so "file emptied" produced a stale entity name. Facts are now copied on apply.
- Timings (Roslyn serve rescan after one declaration edit, P6.2 → P7.1): member added 7239 → ~4300 ms; type renamed 6873 →
  ~4000 ms; new file 6653 → 3959 ms; unsaved-buffer overlay 6732 → ~3900 ms.
- Tests: `IncrementalRescanTests` (reuse counts, add/delete, rename, namespace appearing, global using), and
  `benchmarks/incremental-equivalence.py` PASS (see P7.7).

### P7.2 Cold-scan speed: done (438c232)

- Profiled first (`--profile`, new Roslyn sub-phases `Roslyn: parse / compilation / bind facts / apply facts / keep facts / EF
  model`). The serial costs were fact binding, the EF entity index and the facts snapshot kept for the next scan.
- Fact binding (`ComputeAllFacts`) runs in parallel for 8+ files and is applied in the original order; `TypeHierarchy` caches are
  concurrent. The EF Roslyn entity index binds each file's classes and properties in parallel, then fills the index in file order
  (record-parameter de-duplication unchanged). The facts snapshot (outlines and text declarations) is computed in parallel. Text
  failure-mapping regexes run in parallel and are added in file order.
- Output is byte-identical to 6bf7abf on all 17 testbeds in Roslyn mode (brighter differs only by the 6bf7abf de-duplication).

  | ABP cold one-shot (3 runs each) | before (6bf7abf) | after (438c232) |
  |---|---:|---:|
  | Roslyn | 23.5 / 23.7 / 22.8 s | 20.2 / 19.0 / 17.9 s (−18%) |
  | text | 8.1 / 8.2 / 8.0 s | 8.0 / 8.2 / 8.1 s (unchanged) |

  Sub-phases: EF model 2.9 → 1.1 s, facts snapshot 1.9 → 0.6 s.
- **Not done, with reasons:** caching framework fan-out per file. It binds names inside member bodies, but P7.1's outline only
  tracks names outside bodies, so a per-file cache could keep a stale count after another file adds a same-named type. It is
  already parallel. Text cold time is spread over many ~0.5–1.4 s phases (parse is already parallel); no single change was worth
  the risk in this pass.

### P7.3 Text-mode receiver inference: done (0c6f272)

- `DomainCallResolver` (new `DomainCallResolver.Expressions.cs`) evaluates receivers through member chains, `Select`
  projections and sequence-preserving operators, `ConfigureAwait`, `var` initialisers, `is`/`case` pattern variables, `foreach`
  variables, `out var`, own methods with one return type, record primary-constructor parameters and `this.Method()`.
- Still refuses when ambiguous: overloads with different return types (Roslyn follows `Pick(int)`, text refuses), `object`
  returns, interfaces, `dynamic`.
- Test: `DomainCalls_FollowChainsProjectionsLoopsPatternsAndOutVars` (both modes).

### P7.4 Older open items

| Item | Outcome |
|---|---|
| Partial classes measured from one declaration | **Fixed** (8b34396, 93b2232, 07f8006). Component and handler metrics combine all declarations of the type in the same *owning project file*: lines add up, constructor dependencies and complexity take the largest part, fan-out names are the union. Same generic arity only; `*.Designer.cs`/`*.g.cs`/`*.g.i.cs`/`*.generated.cs` parts are skipped. Roslyn framework fan-out follows the symbol's declarations. Real changes: ABP `TokenController` 42 → 695 lines (8 partial files); eShop `ServiceDefaults.Extensions` 60 → 138. Two bugs caught on the testbeds before commit: merging by project *name* joined eshop-modernizing's two `eShopWCFService` projects, and `EfCoreRepository<T>` vs `<T, TKey>` needed the arity check. |
| Cancellable MCP calls | **Done** (889e41b). `McpServer.Run` reads stdin on the main thread and runs requests one at a time, in order, on a worker. `notifications/cancelled` cancels a queued or running request by JSON-RPC id (`1` ≠ `"1"`); a cancelled request gets no response; scans observe the token through `AnalysisOptions.CancellationToken`. Tests: `McpCancellationTests` (queued, running, token reaches the scan). |
| R12 linked files in downstream lookups | **Done** (a0bea77). `ProjectLocator.FindOwningProject` falls back to the first linking project (by name) for a file outside every project folder, as the source scan does (D4). `CompileItemOwnership` uses the new folder-only `FindByFolder`. No testbed output changed (jt-clean, eshop-modernizing checked). |
| eshop-modernizing "Modular Monolith" heuristic | **Deferred.** The signal (two DbContext projects in one solution) is right for most repos; changing it needs labelled examples of legacy-plus-port solutions to avoid regressing the others. One testbed is not enough evidence. |
| Per-closure Roslyn compilation | **Deferred.** It would remove the single-compilation deltas below, but ABP has 281 projects: shared files would be bound once per reference closure, multiplying the ~19 s cold Roslyn scan. The `RoslynDuplicateTypes` diagnostic plus a per-solution scan stays the supported path. |
| Microservices split across several solutions | **Deferred.** Linking solutions needs evidence across them (shared contracts, broker topics, deployment files). That is a feature with its own design, not a hardening fix. |

### P7.5 Parity on all 17 testbeds: done (1d46502, 6bf7abf)

- New `benchmarks/parity-check.py CLI OUTDIR REPOS...` compares text and Roslyn JSON per section; `ParityRegressionTests` pins the
  fixes.
- **Bugs fixed:** ardalis notifications materialised in the handler's namespace were missed in text mode; modmono
  `this.CheckRule(...)` was followed by Roslyn but not text (a P6.3 regression; fixed with P7.3); brighter listed 61 handlers
  twice in text mode and 6 nested-message handlers twice in Roslyn mode (bus scanner de-duplication now keys on handler full name,
  project and message simple name).
- **Final run (07f8006):** 10 of 17 identical (jt-clean, ardalis-clean, eshop, amantin-clean, modmono, masstransit-twitch,
  todoapi, eshoponweb, mediatr-lib, orchardcore). The rest differ only by Roslyn's single compilation, which merges same-named
  types of different projects and has no per-project references: evo-arch (one notification handler, one DbContext, one
  component), eshop-modernizing (`EntityModel` in two projects), ABP (`BenchDbContext`), brighter (JustSaying `IHandlerAsync`,
  one handler), and an extra `RoslynDuplicateTypes` diagnostic on eventsourcing, mediator-sg and nsb-workshop. These are the
  deltas per-closure compilation would remove (deferred above).

### P7.6 CI and the PR stack

- One branch per phase, cut at the existing phase SHAs, each PR based on the previous phase branch (no rebasing):
  #74 `hardening/p1-bug-fixes` → `main`, #75 p2 → p1, #76 p3 → p2, #77 p4 → p3, #78 p5 → p4, #79 p6 → p5, #80 p7 → p6.
- CI fixes, made on p1 and merged up the stack (merge commits, no force-push):
  - Windows: `BaselineStore` wrote CRLF on Windows (pre-existing on main, Bug95 test); output is normalised to LF.
  - runtime 8.0/9.0 jobs: `setup-dotnet` installed .NET 10 in its LTS prepass, so the "only this runtime" job ran on 10;
    `skip-lts-prepass: true`.

### P7.7 Verification (07f8006)

- .NET: 1268 passed, 68 skipped (corpus-dependent), 0 failed; Release build with warnings as errors: 0 warnings.
- Extension (source unchanged since 0.3.0, run against the 07f8006 CLI): unit 74 passing; integration 12 passing on SampleShop and
  12 on jt-clean; 12 passing against the installed 0.3.0 .vsix.
- `benchmarks/incremental-equivalence.py` (warm `--serve` vs fresh process, json/agent/md): PASS on jt-clean, eShop, ardalis and
  ABP in text and Roslyn mode. ABP serve rescans after one edit: text ~1.7 s, Roslyn 2.7–3.9 s (P6.2: 2.1 s / 4.8 s).
- Parity: as in P7.5.

## Issue #6: EF Core ER diagram (branch `feat/ef-core-er-diagram`, based on `hardening/p7-gaps-parity-speed`)

The ER diagram itself shipped in 0.6.0. The issue was still open, so this pass closed the gaps the testbeds showed, kept text and
Roslyn mode on one shared rule set, and gave agents a direct way to ask for the model. PRs #74–#80 were not merged, so the branch
is cut from the P7 head (5f339a3) and the PR targets `hardening/p7-gaps-parity-speed`.

### What changed

| Commit | Change |
|---|---|
| c4022a1 | Text mode mapped no property whose accessors had bodies. eShop `Entity.Id` and jt-clean `TodoItem.Done` were missing; Roslyn had them. |
| f034110 | Getter-only collection navigations over backing fields (eShop `OrderItems => _orderItems.AsReadOnly()`) and getter-only members named by Fluent configuration are mapped in both modes. `Ignore(x => x.P)` and `Ignore<T>()` are respected. The rules live in `EfMappingRules`, shared by both builders. |
| cb9d44d | Key precedence (`HasNoKey`, `HasKey`, `[Keyless]`, `[PrimaryKey]`, `[Key]`, convention); tables (`ToTable`, `[Table]`); members mapped by name (`Property("_field")` → `mappedFrom: field`, `Property<T>("X")` → `shadow`); owned and complex types (`OwnsOne`/`OwnsMany` with nested blocks, `ComplexProperty`, `[Owned]`, `[ComplexType]`, `Owned<T>()`) linked to their owner. |
| 0076eca | Entities registered by `Entity<T>()`, `ApplyConfiguration(new XConfig())` and `ApplyConfigurationsFromAssembly(...)` join their context (eShop `ClientRequest`, eventsourcing `ChemicalReactionModel`, evo-arch `Annex`/`BindingContract`). Expression-bodied `OnModelCreating`/`Configure` are read. |
| b04052c | `EntityInfo.BaseEntity`: the nearest base class that is also an entity of the context; JSON `baseEntity`; the ER diagram draws `Base ||..o| Derived : "inherits"`. Markdown and HTML data-model tables gain a **Mapping** column (table, owned/complex, keyless, base). |
| 457ad91 | MCP tool `get_data_model` (now 15 tools): per DbContext, the Mermaid `erDiagram` plus a mapping table with sources, or JSON; filters `dbContext`, `entity` (keeps direct neighbours), `match`, `limit`. README, competitive doc and the package smoke updated to 15. |
| ab82286 | `benchmarks/parity-check.py` compares the EF model per DbContext: entities (table, ownership, keyless, base), properties (type, PK/FK, target, mappedFrom) and relationships. |

### Decisions

- Getter-only properties are kept in a separate list (`ClassDecl.GetterOnlyProperties`), so the service-call, tracer and
  messaging analyses that read `ClassDecl.Properties` see no change.
- `ApplyConfigurationsFromAssembly` is resolved only when the assembly expression is clear: `GetExecutingAssembly()` or
  `GetType().Assembly` (the context's project) and `typeof(T).Assembly` (T's project). Anything else is skipped, not guessed.
- Derived entities keep their inherited properties in the model and JSON (that is what EF maps for them); the diagram adds the
  `inherits` link rather than hiding columns.
- Mermaid has no inheritance notation; a dotted, non-identifying `||..o|` link labelled `inherits` is used.
- NDepend's MCP tool count is written in words in the competitive doc, so the "every digit count is ours" docs test stays strict.

### Testbed results (text = Roslyn on every repo)

| Repo | Entities | Relationships | Before this pass |
|---|---:|---:|---|
| ABP | 234 | 96 | 224 entities |
| ardalis-clean | 11 | 4 | 0 relationships |
| eShop | 10 | 7 | 3 relationships; `OrderItems`, `Buyer`, `Address`, `ClientRequest` missing |
| eShopOnWeb | 9 | 6 | 2 relationships |
| eventsourcing | 4 | 1 | `ChemicalReactionModel` missing |
| evo-arch | 8 | 1 | registered entities missing |
| jt-clean | 3 | 2 | owned `Colour` missing |
| modmono | 20 | 3 | 3 entities without a key |

`parity-check.py` on 12 testbeds: `efEntities`, `efProperties` and `efRelationships` are identical in every repo. The remaining
differences are the known single-compilation deltas (P7.5).

### Verification

- .NET: see the PR description for the final counts; Release build with warnings as errors: 0 warnings.
- `scripts/smoke-modeling.py` passes against the branch CLI (15 tools, `get_data_model` returns the ShopDbContext diagram).
- Extension unit tests: 74 passing (the extension source is unchanged; JSON fields are additive).

### Deferred, with reasons

- ardalis-clean entities have no key in either mode: `Id` comes from `EntityBase` in the Ardalis.SharedKernel NuGet package,
  which neither mode reads. Reading package metadata for keys is a separate feature.
- ABP configures most entities in extension methods (`builder.ConfigureIdentity()`); following Fluent calls into other methods
  needs call-graph resolution in the Fluent parser.
- [View and SQL query mappings](cli-reference.md#ef-core-query-mappings) were added after this pass.
  Table splitting, TPT/TPC strategy (`UseTptMappingStrategy`) and generic base configuration classes
  (`BaseConfig<T> : IEntityTypeConfiguration<T>`) are not modelled.
- Same-named DbContexts in different projects are still merged by Roslyn's single compilation (per-closure compilation, deferred
  in P7.4).

## Cross-solution microservices (branch `feat/cross-solution-microservices`, based on `feat/ef-core-er-diagram`)

A folder with several solutions was scanned as one pile of projects: per-solution styles existed (P3), but nothing said which
solutions are separate deployables, which are umbrella or copy solutions, and whether the deployables talk to each other. The
design is in [docs/design/cross-solution-microservices.md](design/cross-solution-microservices.md). Rule: link units only on
evidence with a File:Line source; refuse and count ambiguous evidence.

### What changed

| Commit | Change |
|---|---|
| ce97941 | Design note. |
| cc3addb | Project evaluation reads `AssemblyName`, `PackageId` (with `$(MSBuildProjectName)` substituted) and `<Protobuf>` items with their `GrpcServices` role. |
| b7adcc9 | Publish scanner types a static-factory result (`T.Create(...)` returning T). The declaration-header window now stops at statement boundaries; an inline `Publish(T.Create(id))` in a method body was read as a method header and skipped. |
| d48a7c1 | `WorkspaceTopologyBuilder`: solution roles (unit, duplicate, subset, aggregate), units by shared host projects, links from integration flows, Aspire orchestration and consumed contracts (package or project reference), systems; **Microservices / Distributed** when two service units link. JSON `workspace` section. Integration flows from repeated project names are kept per owning project. |
| abe1607 | A generic envelope publish (`new EventEnvelope<CartFinalized>(...)`) is not matched by the wrapper's name. |
| 700b12f | docker-compose `depends_on` and service URLs link services whose builds map to projects (Dockerfile folder, `ENTRYPOINT` dll, build context). Compose, `.proto` and Dockerfile inputs join the incremental stat walk and the MCP fingerprint. |
| 2b92dc6 | `.proto` client stubs (`GrpcServices="Client"`) link to the single `"Server"` project for the same `package.Service`. |
| 2a592b9 | Markdown/HTML **Workspace Topology** section (Mermaid unit graph, solutions, units, links, refused counts), HTML nav entry, agent line, console row. |
| 86893b1 | `cqrslens A.sln B.slnx` scans several solutions as one workspace (common folder, union scope, exactly those solutions); `--workspace` prints the topology as Markdown or JSON. |
| 7d9514f | MCP tool `get_workspace_topology` (16 tools); docs and package smoke updated. |
| 52837b0 | README and CHANGELOG. |
| badcfec | `parity-check.py` compares the workspace (solution roles, units, links, systems, refused). |

### Decisions

- Evidence only. A shared library, a co-hosted project, or two services in one compose file without `depends_on` or a URL is
  not a link. Infrastructure images never map to a project.
- Consumed contracts need a reference: the consumer's project must reference the contract by `PackageReference` to the
  contract's `PackageId`/`AssemblyName`, or by a transitive project reference. Otherwise the link is refused
  (`unreferenced-contract`).
- Name targets resolve to the project with the longest shared directory prefix; a tie is refused (`ambiguous-project`).
- Duplicate order is by path (OrdinalIgnoreCase), so the first solution in path order is the unit and the others are duplicates.
- gRPC `GrpcServices="Both"` (the SDK default) is neither client nor server; two servers for one service refuse the link.
- Generic publishes stay unlinked instead of matching by payload; payload matching needs consumer-side envelope unwrapping.
- The workspace is built only for a whole-root scan or an explicit solution list, so a single `.sln` scan is unchanged.

### Testbed results

Scanned every testbed before (9b5feb4) and after, in both modes, with a fixed `--generated-at`. No architecture style changed
on any whole-repo scan. Other changes:

- eventsourcing: 18 false integration flows removed (every `EventEnvelope<T>` publish was linked to every envelope handler,
  including `Core.Testing` → all). The 9 remaining flows are unchanged.
- evo-arch: 5 more integration flows (static-factory publishes and per-chapter copies). nsb-workshop: 16 more (publishes
  inside method bodies that the header window hid). ABP, masstransit-twitch, eShop: newly detected publishes in
  `publishedMessages`; eShop's `IdentifiedCommand<T,R>` now resolves to its full name.
- Workspace sections:

| Repo | Solutions (roles) | Units | Links | Refused | Distributed |
|---|---|---|---:|---|---|
| evo-arch (whole repo) | 8 units | 6 service, 2 library | 0 | ambiguous-project 8 | no |
| evo-arch Chapter 3 | 3 units | Fitnet, Fitnet.Contracts (service), Fitnet.Common (library) | 2 | none | **yes**: ContractSignedEvent from Fitnet.Contracts to Fitnet.Passes.Api, consumed through the contract package |
| eventsourcing | 19 units, 1 aggregate | 13 service, 4 library, 1 tests | 0 | ambiguous-project 2 | no |
| nsb-workshop | 10 units | 9 service | 0 | unreferenced-contract 2 | no |
| ABP | 30 units, 1 subset | 22 service, 5 library, 3 tests | 0 | compose-service-unmapped 8 | no |
| eShop | 1 unit, 2 subsets | 1 service | 0 | none | no |
| eShopOnWeb | 1 unit, 1 duplicate | 1 service | 0 | none | no |
| eshop-modernizing | 6 units | 3 service, 3 library | 0 | compose-service-unmapped 4 | no |
| ardalis-clean | 3 units | 3 service | 0 | none | no |
| mediator-sg | 2 units, 1 subset | 1 service, 1 library | 0 | none | no |

Passing the three Chapter 3 solutions explicitly (`cqrslens Fitnet.Common.slnx Fitnet.Contracts.slnx Fitnet.slnx --workspace`)
gives the same two links and a distributed system.

**Parity:** `parity-check.py` on 11 targets (the 10 multi-solution testbeds and evo-arch Chapter 3): the workspace fields
are identical in text and Roslyn mode everywhere. The remaining non-workspace deltas (evo-arch notification handlers and checks,
diagnostics on several repos, ABP/eshop-modernizing DbContexts) are the same before and after this branch (the known
single-compilation deltas, P7.5).

### Verification

- .NET: 1351 passed, 68 skipped, 0 failed (1419 total); Release build with warnings as errors: 0 warnings, 0 errors (read from
  the fullcheck log, not its exit code).
- `scripts/smoke-modeling.py` passes against the packed and installed CLI (16 tools).
- Extension unit tests: 74 passing (no extension change; JSON fields are additive).

### Deferred, with reasons

- **Copies of one system in one repo** (evo-arch chapters 2–4 declare the same full type names). Type resolution and bus
  conventions refuse the ambiguous names, so a whole-repo scan finds no links. Scan one chapter folder, or pass its
  solutions. Telling copies apart would need per-folder type scopes.
- **Separate repositories** not checked out under one root: a scan only sees one file tree.
- **Broker and Kubernetes configuration** (topic bindings, Helm, manifests) and raw `HttpClient` URLs without a
  registration: no reliable mapping from config to project.
- **Payload matching for generic envelopes** (`EventEnvelope<T>`): needs consumer-side unwrapping of the handler's type
  argument.
- **WebForms and full-framework web projects** are not hosts, so eshop-modernizing's WebForms solutions are library units. This
  is the existing role classification.
- ABP's 8 unmapped compose services build from template Dockerfiles that hold no single project; correct to leave unmapped.
