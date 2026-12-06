# Design note: failure paths per slice (R8)

Status: implemented on `hardening/2026-12` (Phase 3, item 4). Written 2026-12-06, Africa/Cairo (UTC+2).

## Problem

A slice trace shows the happy path: endpoint → request → validator → handler → DbSets, events and dispatches. It does
not say how the slice fails, or what HTTP status the caller then sees. Reviewers and agents had to read handlers, guard
clauses, domain methods and the exception-handling middleware by hand to answer "what does `DELETE /todo-lists/{id}`
return when the list is missing?".

## Output

Every request (slice) gets `failurePaths`. Each entry has these fields:

| Field | Meaning |
|---|---|
| `failure` | An exception type's simple name (`NotFoundException`), or a result factory (`Result.NotFound`, `Error.Conflict`, `Result.Fail`). |
| `kind` | `exception`, `result` or `validation`. |
| `origin` | `handler`, `validator`, `service` (reached through a resolved service call) or `domain` (a domain method the handler calls). |
| `via` | The member that raises it when that member is not the handler itself (`DeleteContributorService.DeleteContributor`, `TodoList.AddItem`). |
| `statusCode` | The HTTP status, or null when it cannot be determined. |
| `statusSource` | `mapped` (a mapping in the scanned source, with `mappingLocation`), `convention` (a well-known library default, with no mapping found) or `unmapped` (no mapping and no convention, so an exception ends up as an unhandled 500 and a result has no known status). |
| `location` | The throw or return site. |

The result also gets `exceptionMappings`: every key → status pair found in source, with its location. This is the
"declared" side, which can be reviewed on its own.

Surfaces:
- JSON: `requests[].failurePaths` and top-level `exceptionMappings`. Both are additive and omitted when empty.
- Markdown and HTML reports: a "Failure paths" table (slice, failure, origin, HTTP).
- CLI and MCP: the agent slice trace (`--format agent --slice X`, MCP `trace_slice` text and JSON) prints a
  **Fails with** line per slice.

## Discovery (shared pass, so text and Roslyn modes agree)

The pass runs over the shared parsed workspace after service-call resolution, as the other deep-slice passes do.

### 1. Raise sites

Scanned in the handler class body. Then, for every resolved service call made from the handler, in the called method's
body (depth 3, cycle-safe). Then in domain methods the handler calls (below).

- `throw new X(...)` and `throw X.Create(...)` style factories, where the type name ends in `Exception`.
- Guard clauses: `Guard.Against.NotFound` → `NotFoundException` (Ardalis.GuardClauses);
  `Guard.Against.*` → `ArgumentException`; `ArgumentNullException.ThrowIfNull` / `ArgumentException.ThrowIfNullOrEmpty`
  and similar → that exception.
- Results:
  - Ardalis.Result: `Result.NotFound/Invalid/Error/Conflict/Unauthorized/Forbidden/CriticalError/Unavailable`, also on `Result<T>`.
  - ErrorOr: `Error.NotFound/Validation/Conflict/Unauthorized/Forbidden/Failure/Unexpected`.
  - FluentResults: `Result.Fail`.
- Validators: a request with one or more validators gets the failure its validation pipeline behavior raises: the
  exception a behavior named `*Validat*` throws (eShop wraps failures in `OrderingDomainException`), or the failure result
  it returns (ErrorOr's `Error.Validation` in amantinband/clean-architecture). When no behavior raises anything
  (FluentValidation auto-validation, endpoint filters), the failure is FluentValidation's `ValidationException`.
  `origin` is `validator`.
- Constructor guards in the handler (`?? throw new ArgumentNullException(nameof(repo))`) are skipped. They fail when DI
  builds the handler, not per request.

Comments and strings are masked out. A `throw;` rethrow and `throw ex;` (no type) are ignored.

**Domain methods.** A method name called on a receiver in the handler body (`entity.Complete(`) is followed only when
exactly one non-handler class in a Domain-layer project declares a method with that name. An ambiguous name is not
followed. That is fail-closed: a missed path beats an invented one. Depth 1. Inside a followed service or domain method,
calls to methods of the same class are followed two levels deep, so a throw moved into a private helper is still found
(eShop's `Order.SetCancelledStatus` → `StatusChangeException`).

### 2. Mappings (key → status)

Mappings are found in all non-test source. A mapping is an *arm* that starts with a key and contains a status before
the next key:

- Keys:
  - exception types in `case X`, `X x =>`, `X =>`, `catch (X ...)`, `typeof(X)` dictionary entries (followed through to the named method), and `MapToStatusCode<X>(...)` (Hellang.ProblemDetails);
  - `ResultStatus.Y` → `Result.Y`;
  - `ErrorType.Y` → `Error.Y`.
- Statuses: `StatusCodes.Status404NotFound`, `HttpStatusCode.NotFound`, `StatusCode = 404`, and result helpers
  (`Results/TypedResults.NotFound()`, `NotFound()`, `BadRequest()`, `ValidationProblem()`, `Conflict()`, `Unauthorized()`,
  `Forbid()`, `UnprocessableEntity()`, `Problem(statusCode: …)`).

When one key is mapped to different statuses in different places, the mapping in a project that references the
handler's project (directly or transitively) wins. If that still leaves more than one status, the entry is reported with
`statusCode: null`. Nothing is guessed.

### 3. Conventions (used only when no mapping is found)

| Key | Status | Why |
|---|---|---|
| `ValidationException` | 400 | FluentValidation and the common templates. |
| `*NotFoundException`, `KeyNotFoundException` | 404 | |
| `UnauthorizedAccessException`, `*UnauthorizedException` | 401 | |
| `*ForbiddenException`, `ForbiddenAccessException` | 403 | |
| `*ConflictException`, `DbUpdateConcurrencyException` | 409 | |
| Ardalis `Result.NotFound/Invalid/Error/Conflict/Unauthorized/Forbidden/CriticalError/Unavailable` | 404/400/422/409/401/403/500/503 | Ardalis.Result.AspNetCore defaults. |
| ErrorOr `Error.NotFound/Validation/Conflict/Unauthorized/Forbidden/Failure/Unexpected` | 404/400/409/401/403/500/500 | The `Problem()` mapping in the ErrorOr templates. |

Any other exception with no mapping is `unmapped`, `statusCode: 500`: ASP.NET Core's default for an unhandled exception.
`Result.Fail` with no mapping is `unmapped`, `statusCode: null`.

## Not in scope (recorded as remaining)

- Pipeline behaviors other than validation (authorization behaviors throw for some requests only, decided by attributes).
- Status codes written directly in endpoint bodies (`return TypedResults.NotFound()` when the handler returns null).
- Exceptions thrown by framework or package code (EF `DbUpdateException` and similar).
- Inter-procedural flow beyond resolved service calls and uniquely named domain methods.
