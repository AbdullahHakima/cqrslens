# Design note: cross-solution microservice discovery

Status: implemented on `feat/cross-solution-microservices` (stacked on PR #81). Written 2026-12-12, Africa/Cairo (UTC+2).

## Problem

Phase 3 (R5) made architecture styles per solution, so a repository holding several independent solutions (template + sample,
book chapters) is no longer called "Microservices" just because it has two hosts. The price was a known gap: a distributed system
whose services live in **separate solutions** (one repo per service, checked out side by side, or one folder per service with its
own `.sln`) is never reported as distributed, because each solution has one host. evo-arch chapter 3 ("microservice extraction")
is the real example in the testbed: `Fitnet.slnx` (the remaining modular monolith) consumes `ContractSignedEvent` that
`Fitnet.Contracts.slnx` publishes, through a NuGet package built from the producer's `IntegrationEvents` project.

Splitting by solution is also where duplicates hide: `Foo.sln` + `Foo.All.sln`, a `Build.sln` umbrella that lists every service,
or exercise `before/after` copies. Those must never be mistaken for services talking to each other.

## Rule

**A workspace is called distributed across solutions only when two service units are linked by evidence that one talks to,
deploys with, or consumes the published contract of the other.** Hosts in different solutions are not evidence. Repeated project
names are not evidence. When an endpoint of a link cannot be pinned to exactly one project, the link is refused and counted, not
guessed.

## 1. Discovering the solutions of a workspace

Input:

- **Folder scan** (no project scope): every `.sln` / `.slnx` under the root, through the scan's own file listing (same folder rules,
  so `bin`/`obj`/`node_modules`/`.git` are skipped). `.slnf` filters are subsets by definition and are ignored, as in P3.
- **Explicit multi-solution input**: `cqrslens A.sln B.slnx` scans the union of the listed projects from their common directory, and the
  workspace is exactly those solutions.
- A single-solution scan (`cqrslens Foo.sln`, `.csproj`) has no workspace. A repository with fewer than two solutions has no
  workspace. **Neither output changes** for those repositories (no `workspace` key is written).

Each solution is mapped to the scanned project files it lists (by full path, never by name). Roles, decided in this order:

| Role | Rule |
| --- | --- |
| `duplicate` | Lists exactly the same project files as an earlier solution (ordinal path order). Points at that solution. |
| `aggregate` | A strict superset of two or more other solutions whose runnable hosts are pairwise disjoint (`All.sln`, `Build.sln`). It is a view over the services, not a service. |
| `subset` | A strict subset of one other (non-aggregate) solution, e.g. `Foo.sln` beside `Foo.All.sln` that adds tests. Points at the superset. |
| unit member | Everything else. Members that share a runnable host project are merged into one unit (partial overlap = same deployable). |

A **unit** is then classified by its non-test projects: `service` (at least one API, worker or UI host), `orchestration` (only an
Aspire AppHost), `library` (no runnable project, e.g. `Fitnet.Common`), `tests`. Shared projects (listed by more than one
unit without being a host) are reported per unit, but sharing a library is **not** a link: a shared kernel is not communication.

## 2. Evidence-based links between units

Every link has a kind, the two projects (by file), a label, a location and the evidence that produced it. Units are linked when the
two projects belong to different units.

| Kind | Evidence | Source |
| --- | --- | --- |
| `integrationEvent` | A publish of message type T in one unit and a consumer of T in another: MassTransit, NServiceBus, Rebus, Brighter, CAP, custom `IIntegrationEventHandler`; full-name match first, simple name only when it names one consumer; broker topics for string-topic publishes. | existing integration flows (text/Roslyn shared) |
| `httpClient` / `grpcClient` | `AddHttpClient`/`AddGrpcClient` whose base address host, named client, gRPC client stem or typed client resolves to one project. | existing integration flows |
| `grpcProto` | The same `.proto` service (`package.Service`) is a `<Protobuf GrpcServices="Server">` item in exactly one project and a `Client` item in another. Default `GrpcServices` is `Both`, which is neither a server nor a client claim. | csproj `Protobuf` items + `.proto` files |
| `aspireReference` | `WithReference` between two projects in an AppHost. | existing integration flows |
| `aspireOrchestration` | One AppHost `AddProject`s projects from two or more units: they deploy together. Linked AppHost unit → each service. | AppHost source |
| `compose` | A docker-compose service `depends_on` another, or sets an environment value whose URL host is another compose service, and both build from a project (Dockerfile in a project folder, or `ENTRYPOINT` naming the project's assembly). Infrastructure images (`rabbitmq`, `postgres`) are never services. | `docker-compose*.yml`/`compose*.yaml` |
| `contractPackage` | A `PackageReference` whose id is the `PackageId` (else `AssemblyName`, else project name) of a non-test project in another **service** unit. A package built from a library-only unit is a shared kernel and is not a link. | csproj (`$(MSBuildProjectName)` substituted) |
| `contractProject` | A `ProjectReference` that crosses into another service unit. | csproj |
| `sharedDbContext` | Two units use one DbContext (shared database). Reported as evidence of coupling. | existing integration flows |

**Pinning endpoints.** A flow's source project comes from its location (owning project by path). Its target is a project *name*;
when that name is unique it is the target. When several projects share the name (book chapters, copied samples), the target is the
candidate whose directory shares the strictly longest path prefix with the source; a tie refuses the link. Refusals are counted
per reason in `workspace.refusedLinks` so the gap is visible.

**Publisher inference fix.** evo-arch publishes with `var @event = ContractSignedEvent.Create(...); await publishEndpoint.Publish(@event)`.
The publish scanner typed only `new T(...)` and declared locals, so the flow was missing even inside one solution. A local initialised
with `T.Method(...)` is now typed as T **only** when T resolves to a scanned class that declares `static T Method(` (or a
`static` expression-bodied member with that return type). Shared system phase, so text and Roslyn agree.

## 3. Workspace classification

Systems are the connected components of service and orchestration units over links (undirected). Per system:

- two or more service units → **Microservices / Distributed (cross-solution)**; `Microservices / Distributed` is added to the
  repository's `architectureStyles` (per-solution styles stay as they are);
- one service unit → an independent system.

Two or more unlinked service units stay independent systems ("independent solutions"), which is exactly the P3 behaviour for
ardalis (template + sample) and the evo-arch chapters 1/2/4 copies.

## 4. Surfaces

- **JSON**: `workspace` = `{ solutions[{path, role, of, unit}], units[{name, kind, solutions, hosts, projects, sharedProjects}], links[{kind, fromUnit, toUnit, fromProject, toProject, label, location}], systems[{units, distributed}], refusedLinks{reason: count} }`. Absent when there is no workspace.
- **Markdown / HTML**: a "Workspace topology" section after the solution styles: a Mermaid flowchart (one node per unit, edges grouped
  by kind with labels), a solutions table with roles, and a links table with locations.
- **Agent report / console**: one line each (units, links, distributed systems).
- **CLI**: `cqrslens A.sln B.sln` multi-solution input; `--workspace` prints only the topology (Markdown, or JSON with `--json`).
- **MCP**: `get_workspace_topology` (path, optional `format: "json"`), 16 tools.

## 5. Parity, caching, tests

- Every input is text-level (solution files, csproj, compose, proto) or an existing shared system phase, so text and Roslyn modes
  produce the same workspace by construction; `benchmarks/parity-check.py` compares it.
- `docker-compose*.yml`/`compose*.yaml`, `Dockerfile` and `.proto` join the scan's stat walk and the MCP fingerprint, so editing them
  invalidates the warm cache; the result clone copies `Workspace`.
- Fixtures: linked microservices across solutions (events, HTTP, gRPC client and proto, compose, Aspire, contract package), the
  overlapping `Foo.sln`/`Foo.All.sln` and umbrella negatives, repeated-name chapters, ambiguous targets refused, both modes.

## Out of scope (deferred)

- Solutions in **separate repositories** that are not checked out under one root: CqrsLens scans one tree.
- Broker topology from configuration (`appsettings.json` queue names, Kubernetes manifests, Helm, Dapr components).
- HTTP links from raw `HttpClient.GetAsync("http://orders/...")` without a registration (needs URL-to-route matching).
