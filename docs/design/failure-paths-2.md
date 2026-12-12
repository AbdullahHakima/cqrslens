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
- ~~The uniqueness rule is unchanged~~ (replaced in P6.3, below), and visited methods are not followed again.

### 3.1 Receiver-type-aware matching (P6.3)

The name-only rule followed `_shipping.Ship(id)` into `Order.Ship` when `Order` was the only domain class with a `Ship` method, even
though `_shipping` is an application service. Since P6.3 (`DomainCallResolver`) a call `receiver.Name(...)` is followed into the
domain class that the receiver's type says is called, and into nothing when that type cannot be known for certain:

- **Roslyn mode** asks the semantic model for the called method; its containing type (and that type's base classes) is matched
  against the domain classes declaring `Name`. When the call does not bind, the receiver expression's type is used. Interfaces,
  error types, `dynamic` and extension methods are not followed.
- **Text mode** infers the receiver's type from what is declared in scope: typed locals and `var x = new T(...)`, parameters,
  fields, properties and constructor-injected (also primary-constructor) parameters, a type name (static call), `new T(...).Name()`,
  `var x = [await] recv.Method(...)` through the declared return type of `Method` on `recv`'s source type (`Task<T>`/`ValueTask<T>`
  unwrapped, exactly one return type among the overloads), and `First/Single/Last/ElementAt/Find(...)` on a BCL sequence
  (`List<T>`, `IEnumerable<T>`, `T[]`, ...). The type name is resolved with the scanner's hierarchy; when two classes match, the
  using directives written inside the namespace declaration decide, as in C#. Inherited methods match through source-declared base
  classes.
- **Refuse to guess.** A chained or computed receiver (`a.b.Name()`, `x().Name()`), an unknown name, a name that resolves to two
  classes, an interface-typed receiver, or the same full name declared in two projects means the call is not followed.
- A known type removes the old uniqueness requirement: `order.Archive()` is followed into `Order.Archive` even when `Shipment` also
  declares `Archive`.

Text and Roslyn give identical failure paths on jt-clean (34), eShop (15) and ardalis (28), unchanged from P6.2.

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
