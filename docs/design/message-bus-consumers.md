# Design note: message-bus consumers as slices

Status: implemented on `hardening/2026-12` (Phase 2, item 1). Written 2026-12-04, Africa/Cairo (UTC+2).

## Problem

Distributed .NET solutions often handle work through a message bus instead of an in-process mediator. CqrsLens already listed bus consumers as *system entrypoints* (`messageConsumer`) and drew cross-service integration flows. They were not part of the CQRS model, though, so `trace_slice`, `--slice`, `--draft-slice`, `--impact`, the CQRS map and the hygiene checks did not see them. The MassTransit sample (`MassTransit/Sample-Twitch`) reported 0 requests and 0 handlers.

## Scope

| Bus | Consumer shapes | Message-kind signals |
| --- | --- | --- |
| MassTransit | `IConsumer<T>`. `Batch<T>` is unwrapped to `T`; `Fault<T>` is skipped because it is a fault observer, not a handler of `T`. Saga state machines (`MassTransitStateMachine<TState>`) with `Event<T>` members. Class sagas with `InitiatedBy<T>` / `Orchestrates<T>` / `Observes<T, …>`. | Verbs: `Send` / `IRequestClient<T>` mean a command; `Publish` means an event. |
| NServiceBus | `IHandleMessages<T>`, `IAmStartedByMessages<T>`, `IHandleTimeouts<T>` (skipped: timeouts are not messages from outside). | `ICommand` / `IEvent` / `IMessage` markers, `Send` / `SendLocal` versus `Publish`, and unobtrusive conventions (names ending in `Command` / `Event`, namespaces `.Commands` / `.Events`). |
| Rebus | `IHandleMessages<T>`, told apart from NServiceBus by `using Rebus…`. | Verbs |
| Brighter | `RequestHandler<T>`, `RequestHandlerAsync<T>` | `Command` / `Event` base classes, `ICommand` / `IEvent` |
| Wolverine | Already modelled by convention (`*Handler` / `*Consumer` methods). Unchanged. | — |

## Model (reuse, no new top-level types)

A bus message declared in the scanned source becomes:

- a **command**: a `CqrsRequest` with `ViaMarker = <bus>`, and each consumer becomes a `HandlerInfo`; or
- an **event**: a `CqrsNotification` with `ViaMarker = <bus>`, and each consumer becomes a `NotificationHandlerInfo`.

**Why reuse:** slices, tracing, drafts, impact, diagrams, JSON, MCP and the claim verifier all work on requests and notifications. A parallel "bus" model would need every one of them to be taught twice. `ViaMarker` already carries the provenance (as Wolverine does), and reports show it.

### Kind decision, first match wins

1. An explicit marker in the base list (NServiceBus or Brighter `ICommand` / `Command`, or `IEvent` / `Event`).
2. Verbs seen in production code: only `Send` / `SendLocal` / `Post` / `IRequestClient<T>` means command; any `Publish` means event.
3. Naming conventions: `…Command` or namespace `…Commands` means command; `…Event` or `…Events` means event.
4. Otherwise **event**. Pub/sub is the default delivery for MassTransit and Rebus, and an event allows 0..N consumers without false MultipleHandlers errors.

Message types that are not declared in the scan (framework types such as `RoutingSlipCompleted`, or messages owned by another repo) are not invented. They stay visible as system entrypoints only.

## Dispatch edges

`FlowAnalyzer` already matches `.Send(` and `.Publish(`. It is extended with:

- NServiceBus `SendLocal`
- Brighter `Post` / `PostAsync` / `DepositPost`
- MassTransit `GetResponse` on an `IRequestClient<T>` receiver, where the target is `T` rather than the generic response argument

Generic forms with anonymous payloads (`Publish<OrderSubmitted>(new { … })`) already resolve through the generic argument.

## Checks

| Check | Behaviour for bus messages | Reason |
| --- | --- | --- |
| MultipleHandlers | Not raised for bus commands whose handlers each live in a different project | Competing consumers on separate endpoints are a deliberate bus pattern. Several handlers in one project are still reported. |
| UnreachableRequest / UnpublishedNotification | Still a **Warning**, but the message adds that bus messages are often produced by another service and the finding can be baselined | A consumer often serves messages produced outside the repo. Silence would hide genuinely dead consumers. The design first called for Info severity, but `CheckSeverity` has only Warning and Error. Adding a level would change the JSON/SARIF schema, the summary counts and the rule-override values, which is too wide a change for this item (logged as D12). |
| CommandWithoutValidator | Not raised for bus messages | Bus messages are validated at the producing edge or by bus filters. FluentValidation on a message contract is rare, so the check was pure noise on every bus sample. |
| MissingHandler / OrphanNotification | Unchanged | Bus messages are only created from consumers, or from dispatches of declared types, so these fire only when a declared message is sent but nothing in the scan consumes it. |

## Parity

The pass runs over the shared parsed workspace after either scanner, the same way the Wolverine pass does. Text and Roslyn modes therefore produce the same bus model. Tests assert both modes.

## Not in scope (recorded as remaining)

- Routing and topology: queue and exchange names, and endpoint mapping (`routing.RouteToEndpoint`)
- Request/response pairing (`RespondAsync<T>`)
- Outbox and inbox semantics
- Kafka/Event Hubs riders
- CAP and Dapr pub/sub. These remain system entrypoints only.
