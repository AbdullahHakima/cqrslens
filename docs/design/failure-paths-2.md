# Failure paths beyond handlers (P5.3, extends R8)

Status: implemented on `hardening/2026-12` (P5.3). Extends [failure-paths.md](failure-paths.md); its fields, mapping and convention rules are unchanged.

R8 left four gaps, recorded in its "Not in scope" list. This item closes each one with the same fail-closed rule: a missed path beats
an invented one. Everything runs on the shared parsed workspace, so text and Roslyn modes give the same paths by construction.

## 1. Non-validation pipeline behaviors

Every pipeline behavior whose name does not contain `Validat` is scanned like a handler body: `throw new X`, `throw X.Create(...)`,
guard clauses and failure results. Each raise becomes a path with `origin: behavior` and `via` = the behavior name, on the slices the
behavior applies to:

- **Attribute-gated** behaviors read an attribute from the request (`request.GetType().GetCustomAttributes<AuthorizeAttribute>()`, or
  `GetCustomAttribute<T>`). They apply only to requests whose declaration carries that attribute (`[Authorize]` or
  `[AuthorizeAttribute]`, with or without arguments). jt-clean's `AuthorizationBehaviour` is the model: it throws
  `UnauthorizedAccessException` and `ForbiddenAccessException`, and only for `[Authorize]` requests.
- **Constrained** behaviors (`where TRequest : ICommand`) apply only to requests that implement that type (directly or through
  scanned base types). A constraint that cannot be resolved means the behavior is not attached.
- Otherwise the behavior applies to every request.

A rethrow (`throw;`) is not a raise, so logging, unhandled-exception and transaction behaviors that catch and rethrow add nothing.
Validation behaviors keep their R8 treatment (attached only to requests with validators).

## 2. Statuses returned directly by endpoints

For each endpoint that dispatches a request (`endpoints[]` and HTTP system entrypoints with target requests), the endpoint's own code
is scanned for error statuses it returns itself, before or after sending the request. They become paths with `kind: status`,
`origin: endpoint`, `via` = the endpoint name, and `statusSource: direct`, so the status resolver never overrides them.

Which code is the endpoint's: the method declared on the endpoint's line (minimal-API handler methods, controller actions); the method
named by a method-group argument on a `Map*` line (`api.MapPost("/", CreateOrderAsync)`); an inline lambda starting on that line; or,
for a FastEndpoints class whose route is set in `Configure()`, its `HandleAsync`/`ExecuteAsync`.

Recognised (4xx and 5xx only; success results are ignored):

| Written | Status |
|---|---|
| `Results.X(...)` / `TypedResults.X(...)` with X = `NotFound`, `BadRequest`, `Conflict`, `Unauthorized`, `Forbid`, `UnprocessableEntity`, `ValidationProblem`, `InternalServerError` | 404, 400, 409, 401, 403, 422, 400, 500 |
| `Problem(...)` (Results, TypedResults or a controller), `StatusCode(n)` | the `statusCode:` argument / `n` when it is a literal or `StatusCodes.StatusNNN…`; `Problem` without one is 500 (its documented default) |
| controller helpers `NotFound()`, `BadRequest()`, `Conflict()`, `Unauthorized()`, `Forbid()`, `UnprocessableEntity()`, `ValidationProblem()` inside a controller | as above |
| `new NotFoundResult()`, `new NotFoundObjectResult(...)`, `BadRequest…`, `Conflict…`, `Unauthorized…`, `UnprocessableEntity…` result types | as above |
| FastEndpoints `Send.NotFoundAsync`/`SendNotFoundAsync`, `…UnauthorizedAsync`, `…ForbiddenAsync`, `…ErrorsAsync`, `ThrowError(...)` | 404, 401, 403, 400, 400 |

A status the endpoint computes (`Problem(statusCode: code)`) is reported with `statusCode: null`. Helper methods the endpoint calls
(Ardalis' `result.ToGetByIdResult(...)`) are not followed: those are mappings, already found by the R8 mapping scan.

## 3. Domain calls followed two levels

R8 follows a method name called on a receiver in the handler only when exactly one non-handler class in a Domain-layer project declares
it, one level deep. Now:

- From a followed domain method, unambiguous domain calls are followed one more level (depth 2), e.g. `Order.AddOrderItem` →
  `OrderItem.AddUnits` → `OrderingDomainException`. `via` names the method that raises it.
- Service methods reached through resolved service calls also follow unambiguous domain calls (depth 1 from the service, 2 at most).
- The uniqueness rule is unchanged, and visited methods are not followed again.

## 4. Well-known framework-thrown exceptions

A curated table of calls whose exceptions are part of the documented API contract. They are only inferred in the same spans as raise
sites (handler bodies without constructors, followed service and domain methods, behaviors). They get `kind: framework`; `location` is
the call.

| Call | Exceptions | Documented in |
|---|---|---|
| `x.SaveChanges()` / `x.SaveChangesAsync(...)` where `x` is a member whose type is a scanned DbContext, or an interface the service index resolves to one | `DbUpdateException`, `DbUpdateConcurrencyException` | EF Core `DbContext.SaveChanges(Async)` "Exceptions" |
| `.First(`, `.Single(`, `.Last(` and their `Async` forms (not `OrDefault`) | `InvalidOperationException` | `Enumerable.First/Single/Last`, EF Core `FirstAsync`/`SingleAsync` ("the source sequence is empty") |
| `.ValidateAndThrow(`, `.ValidateAndThrowAsync(` | `ValidationException` | FluentValidation "Throwing exceptions" |
| `.EnsureSuccessStatusCode()` | `HttpRequestException` | `HttpResponseMessage.EnsureSuccessStatusCode` |
| `int/long/short/byte/decimal/double/float/Guid/DateTime/DateTimeOffset/TimeSpan.Parse(` | `FormatException` | each type's `Parse` "Exceptions" |

Statuses follow R8: a mapping if one exists, else the convention (`DbUpdateConcurrencyException` → 409, `ValidationException` → 400),
else unmapped (500). A receiver that is not a DbContext (a repository's `SaveChangesAsync`) is not inferred: what it throws depends on
its implementation.

## Implementation notes

- An endpoint whose location is its first attribute line (`[HttpPut("{id}")]`) is matched by looking ahead to the declaration's
  body. A FastEndpoints endpoint named after its class never scans its constructor or other methods.
- Method declarations with return types nested two generics deep (`Task<Results<Ok, NotFound<string>, ProblemHttpResult>>`) are
  recognised; deeper nesting is not.
- The DbContext member check covers fields, properties and constructor parameters (primary constructors included).

## Output changes

- `origin` gains `behavior` and `endpoint`; `kind` gains `status` and `framework`; `statusSource` gains `direct`. All additive.
- Reports and the agent slice trace print the new origins as they print the others. The extension's CodeLens counts them.

## Verification

jt-clean, eShop and ardalis, text and Roslyn: the failure paths per request must be identical between modes, and each new path is
checked by hand against the source.

## Tests

One fixture per feature: an attribute-gated authorization behavior on an `[Authorize]` request and not on another; a constrained
behavior; a rethrowing behavior that adds nothing; endpoint statuses for minimal-API methods, method groups, inline lambdas,
controllers and FastEndpoints; `Problem` with and without a status; depth-2 domain calls and an ambiguous name that is not followed; a
service that calls a domain method; each framework call, and `SaveChangesAsync` on a repository that is not inferred. Each runs in
text and Roslyn modes.
