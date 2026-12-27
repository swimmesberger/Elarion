---
type: Concept
title: "Next generation: the application model rewritten for developer experience"
description: "Proposed direction for the feat/next-gen branch: what an application's host, module, handler and decorator look like afterwards, the decisions that get it there, and the slices in the order they are built. Backward compatibility is not a goal on this branch."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T20:30:00Z }
status: draft
stale_after: 2027-03-31
---

# Next generation: the application model rewritten for developer experience

The [framework review of December 2026](framework-review-2026-12.md) lists nine changes. This page turns the ones
that change code into a plan for the branch `feat/next-gen`: the code an application writes afterwards, the
decisions behind it, and the slices in the order they are built.

Nothing on this page is built unless its row in [section 5](#5-the-slices-in-order) says so. It is a concept: each decision becomes an ADR and each slice a spec when its work
begins, as [the workflow](workflow.md) asks for a change to a framework invariant.

## 1. Rules of the branch

- **No backward compatibility.** An attribute, a generated name or a registration method is removed when the new
  shape replaces it. Nothing is kept as an obsolete alias. `CHANGELOG.md` gets one migration section per slice.
- **Developer experience decides.** Where two designs are both sound, the one with less code in the application
  wins. Less code means fewer lines, fewer concepts to learn, and fewer places where a forgotten line fails at
  run time.
- **The samples are the oracle.** Each slice rewrites the Billing sample to the shape of section 2 as far as the
  slice reaches. A slice is done when the sample is shorter, builds, and its tests pass.
- **Safe defaults stay safe.** A convention may only replace a declaration when a wrong guess fails closed: a
  refused call, a build error, a host that does not start. This is the existing rule against a default that
  fails open.
- **The scale tier is unchanged:** one to ten nodes on one PostgreSQL.
- **The generated SQL tier is where applications should end up.** EF Core stays supported as a way to write an
  application's domain model, and is treated as the outlier: nothing new is built on it that could be built on
  the SQL session, and a design is judged on the EF-free host first. The SQL tier is not there yet (decision
  14 says what is missing), so both samples stay.
- **The branch stays green.** A slice lands as its own branch and pull request into `feat/next-gen`, with the
  full validation of `AGENTS.md`.
- **The branch targets `net11.0` only** (the author's decision of 2026-12-05, taken on the finding below;
  [ADR-0136](decisions/0136-runtime-packages-target-the-current-dotnet-release-only.md)). The generators stay on
  `netstandard2.0`, which the compiler requires.

**What one target framework gains, and what it costs.** Checked on 2026-12-05 against the repository and the
pages named under Sources.

- *It costs no support time.* .NET 10 (long-term support) and .NET 11 (standard-term support, two years) both end
  on 2028-11-14. What is lost is an application whose organisation allows long-term-support releases only, and
  hardware below .NET 11's raised minimum instruction sets on x86/x64 and on Windows Arm64 (Linux Arm64 is
  unchanged).
- *The `net10.0` assets are the untested ones.* CI builds both frameworks and runs the suite on `net11.0` only,
  so every release ships a build that no test has run.
- *One behaviour instead of two.* Today the two builds differ in more than their compiler: validation
  (`Elarion.Validation` carries its own metadata types for Microsoft.Extensions.Validation 11 and a second code
  path for 10), OpenAPI (Microsoft.OpenApi 2.x against 3.x), the async model (runtime async on `net11.0`, state
  machines on `net10.0`, ADR-0092) and the Typst process (ended with its parent only on .NET 11). Each becomes
  one. The wire gains the most: the OpenAPI document is always 3.2, which describes `QUERY`, the items of a
  server-sent event stream and binary file responses.
- *C# 15 in the framework's own API.* Shared source is limited to C# 14 today. C# 15 adds union types and closed
  hierarchies, both with exhaustive `switch`; unions need types of the .NET 11 runtime, and System.Text.Json and
  the OpenAPI generator of .NET 11 understand them. This is the largest gain and the least certain: nothing on
  this page uses it yet (section 6 names the first candidate).
- *What it does not gain.* Little code goes away: fifteen `#if` directives in eleven files, seven of them under `src/`, and one of two blocks
  of package versions. The build no longer compiles every project twice. The saving is not the reason; the
  three points above are.

The published packages then follow the current .NET release. When .NET 12 arrives, the next long-term-support
release, the question is whether to move to it or to add it, and it is asked then. The change is made, ahead of
slice A: beyond the directives it removed 112 package references in 52 projects, because the Microsoft.Extensions
abstractions are part of the framework on `net11.0`, and the validation generator's second shape.

## 2. The application afterwards

The Billing sample, as it should read when every slice has landed. What is absent is the point.

**The host.** About 200 lines and 20 registration calls today.

```csharp
var builder = WebApplication.CreateSlimBuilder(args);

builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("billing"))   // the database, named once
    .UseDbContext<BillingDbContext>()                                      // only while the application uses EF Core
    .UseMcp(mcp => mcp.ServerName = "Billing")
    .UseOpenApi());

builder.Services.AddAuthentication("Bearer").AddJwtBearer(/* the application's issuer */);
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Elarion.*").AddOtlpExporter())
    .WithMetrics(m => m.AddMeter("Elarion.*").AddOtlpExporter());

var app = builder.Build();
app.UseAuthentication();
app.UseElarion();   // the current user, and what else must run per request
app.MapElarion();   // a route per operation under /rpc, /mcp, the session and the OpenAPI document
app.Run();
```

There is no call for validation, authorization, the scheduler, resilience policies, caching, the unit of work,
durable jobs and events, auditing, actor snapshots or kernel services: `AddElarion` registers the default of every capability
the composed modules use. There is no `[assembly: GenerateModuleBootstrapper]`, no delegate handed to each
transport and no branch for schema generation. `"Elarion.*"` reaches every source and meter once JSON-RPC's are
renamed from `"JsonRpc"` to `"Elarion.JsonRpc"`; the others carry the prefix already.

**What the separate calls cost today.** An inventory of the registration surface (154 public `AddElarion*`,
`UseElarion*`, `MapElarion*` and `ConfigureElarion*` methods) found that a forgotten call is rarely a clean
error:

| Forgotten | What happens |
|---|---|
| `AddElarionAuthorization`, `AddElarionValidation`, `AddElarionHandlerCaching`, `AddElarionResilience`, the generated resilience-policy method | an exception when the handler is first resolved, which is the first call of that operation, not the start of the host |
| `AddElarionUnitOfWork<T>` in a host that has the outbox or the in-memory event bus | **nothing**: `AddElarionIdempotency`, which both call, registers a no-op `InMemoryUnitOfWork`, so commands run without a transaction and nothing says so |
| an audit trail for `[Auditable]` handlers | **nothing**: both audit decorators attach only when a trail is registered, so the handlers run unaudited |
| the `Elarion.Validation` package | a warning (`ELVAL002`); the DataAnnotations are exported to every contract and not enforced |
| `UseElarionCurrentUser` with generated `[HttpEndpoint]` routes | every caller is anonymous, so requirements refuse with 401 or 403 and nothing explains why |
| a backend for backend-owned feature flags | the host refuses to start; this is the one capability with a start check |

Two of these fail open. The composition entry of decision 7 exists to remove the whole table.

**The assembly.** `[assembly: UseElarion]` and `[assembly: DefaultPipeline]` are gone. Referencing the `Elarion`
package turns generation on.

**A module.**

```csharp
[AppModule("Invoicing")]
public static partial class InvoicingModule;
```

No `GetJsonTypeInfoResolver()` and no context: the generators write the JSON metadata of the module's contract types
(decision 11, both stages built), and a `JsonSerializerContext` under the module's namespace is needed only for a
shape they do not describe.

**A handler.** Six attributes today.

```csharp
[Handler("invoices.create")]
[Auditable]
[ProducesError(ErrorKind.BusinessRule)]
[Description("Creates a draft invoice and sends it to the client in the background.")]
public sealed class CreateInvoice(BillingDbContext db, ICurrentUser user, /* … */)
    : IHandler<CreateInvoice.Command, Result<CreateInvoice.Response>> {
    public sealed record Command : ICommand { /* … */ }
    public sealed record Response(Guid InvoiceId, string Number, Guid SendJobId);
    public async ValueTask<Result<Response>> HandleAsync(Command command, CancellationToken ct) { /* … */ }
}
```

The operation is `invoices.create`, so its resource is `invoices`, the prefix of its name as today. It requires
the permission `invoices.create`, its own name; it is a command, so it invalidates the cache of `invoices` and runs
in a transaction; and its audit record names `invoices`. Each of the four can be declared when it differs; none has
to be. A bare `[Handler]` keeps today's inferred name (`invoicing.createInvoice` in this module), and its
resource is then `invoicing`.

**An application decorator.** Today a decorator class, an attribute class that lists it, and an assembly
attribute that applies the list.

```csharp
[HandlerDecorator(PipelineSlot.Outer)]
public sealed class LoggingDecorator<TRequest, TResponse>(
    IHandler<TRequest, TResponse> inner,
    ILogger<LoggingDecorator<TRequest, TResponse>> logger) : IHandler<TRequest, TResponse> { /* … */ }
```

It wraps every handler in its scope. The transaction is not listed anywhere, because it is a stage of the
pipeline.

**The `DbContext`.**

```csharp
[GenerateDbSets]
public sealed partial class BillingDbContext(DbContextOptions<BillingDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => ConfigureElarion(modelBuilder);
}
```

`ConfigureElarion` applies the application's entity configurations. The context holds the application's domain
model and nothing else: the tables of the job store, the audit trail and the other framework stores are no longer
part of an EF model (decision 14).

**The same host without EF Core** differs by one line, the `UseDbContext` call, and its handlers inject
`ISqlSession` where Billing's inject the context. Every other line of this section is the same on both host
tiers.

**A module in assemblies of its own.**

```csharp
// Acme.TimeTracking.Contract
[assembly: ModuleContracts("TimeTracking")]   // every public type here is the module's contract

// Acme.TimeTracking
[AppModule("TimeTracking")]
public static partial class TimeTrackingModule;

// Acme.TimeTracking.Excel, a provider
[assembly: ModulePart("TimeTracking")]        // its services register and are gated with the module
```

The host adds a package reference and nothing else. A module that injects a type from
`Acme.TimeTracking.Contract` depends on `TimeTracking` without saying so.

## 3. Decisions

Each is revisable and becomes an ADR when its slice begins. The slice that carries it is in brackets.

1. **A module is defined for the assembly case; a namespace module is the same model under an analyzer** [A].
   One rule decides membership everywhere: a type belongs to the module whose `[AppModule]` namespace contains
   it, or to the module its assembly names with `[assembly: ModulePart]` or `[assembly: ModuleContracts]`.
   Rejected: matching by namespace prefix across assemblies (today's rule for transports only, so a service in
   a provider assembly falls outside its module). A constraint for the plan: a contract assembly references
   only `Elarion.Abstractions`, which bundles no generator that writes a manifest (its one generator writes the
   members of declared errors, ADR-0210), so nothing writes a manifest for it; the reader of
   referenced assemblies must read these two attributes from metadata itself.
2. **Dependencies between modules are derived, not declared** [A]. A module that injects a contract of another
   module depends on it. The generator records the dependency in the manifest; the bootstrapper orders modules
   by it and the host refuses to start when an enabled module depends on a disabled or missing one, naming
   both. `DependsOn` and `ELMOD008` are removed. Rejected: keeping the string as an override (two sources that
   can disagree).
3. **Which modules cannot be switched off is the host's decision** [A]. `AppModuleKind` is removed. Every module
   is switchable through `Modules:{Name}:Enabled`; the host pins the ones the application cannot run without.
   Rejected: a kind chosen by the module's author, which a packaged module cannot know.
4. **One export rule per boundary** [A]. Inside an assembly: `[ModuleContract]` and `ELMOD002`, unchanged.
   Across assemblies: the assembly marked `[assembly: ModuleContracts]` is the export, and a public type in an
   implementation assembly is a diagnostic, except the module class.
5. **The handler pipeline has fixed stages and named slots** [B]. The transaction is a framework stage: it wraps
   a command unless the handler is `[NoTransaction]` or an outer stage owns the unit of work. An application
   decorator names a slot with `[HandlerDecorator]` and attaches to every handler in its scope, narrowed by its
   generic constraints and its `AppliesTo` predicate. `[DecoratorList]`, pipeline attribute classes and the
   "a named pipeline replaces the default" rule are removed. Rejected: keeping lists beside slots.
6. **A host-wide decorator wraps handlers of every assembly** [B]. The host's bootstrapper generates one
   pipeline contributor that constructs the host's decorators for any request and response type; the pipeline
   of a handler in a referenced assembly asks for it at each slot. It is generated code with no reflection. A
   host-wide decorator may not carry generic constraints and narrows itself with `AppliesTo`. Rejected:
   constructing open generic decorators at run time (not trimming-safe); a second, non-generic interceptor
   shape (two ways to write the same thing).
7. **One composition entry** [C]. `builder.AddElarion(…)`, `app.UseElarion()` and `app.MapElarion()` are the
   host's surface. A package publishes its default registration in its manifest; the bootstrapper calls it when
   the package is referenced and a composed module uses the capability. A used capability without a provider is
   a build error where the generator can see it, and a refusal to start otherwise. Kernel services of every
   referenced assembly are registered by the same entry, which replaces the per-assembly method of ADR-0135.
   The dispatcher is built once inside the entry. Three rules follow from the inventory in section 2. No
   package registers an in-memory stand-in for a capability as a side effect: a host without a database says so
   (`UseInMemory()`), and a host that names neither does not start. A declared capability is never skipped
   silently: `[Auditable]` without an audit trail refuses to start. And nothing the entry registers touches
   infrastructure before the first request, because the schema export keeps starting the host: the set of
   operations depends on which modules the configuration enables, and the request and response schemas come
   from the composed JSON options, so neither is known to the compiler alone. Rejected: keeping one call per
   capability "so the host sees it" (the host does not need to see what it cannot get wrong); deriving the
   schema from the compilation (the review's first suggestion, withdrawn for the reason above).
8. **Generation is on when the package is referenced** [C]. `[assembly: UseElarion]` and
   `[assembly: GenerateModuleBootstrapper]` are removed; an application assembly gets the bootstrapper. A build
   property turns generation off for an assembly that references the package for its types only.
9. **An operation's resource is the default for its permission, its cache and its audit record** [D]. An
   operation requires the permission named like it (`invoices.create`), and the catalog groups permissions by
   resource and by query or command, so `{resource}.read` and `{resource}.write` are two groups rather than two
   permissions; a command invalidates the cache of its resources; `[Cacheable]` and `[Auditable]` take the resource
   when they name none. The explicit attributes remain for what differs. A permission that nobody holds refuses the
   call, so the convention fails closed; the host grants in one line and warns at start when it grants nothing.
   Rejected: authentication only as the default (it leaves "who may do this" undeclared on most handlers). Built:
   [ADR-0141](decisions/0141-an-operation-requires-its-own-permission-by-default.md).
10. **A handler requires an authenticated caller unless it says otherwise** [D]. `[AllowAnonymous]` opens it.
    `[ElarionAuthorizationDefaults]` is removed, since its effect is the default. Event consumers stay exempt
    from the implicit requirement, as today: they act on behalf of the application, and so does every handler an
    admitted caller's handler calls in process (ADR-0141).
11. **JSON metadata stays source-generated on every host tier; the hand-written list shrinks in two stages**
    [D]. Stage one: a `JsonSerializerContext` under a module's namespace is discovered, so the
    `GetJsonTypeInfoResolver()` hook goes; a contract type in no context (`ELRPC016`) becomes an error with a
    code fix that adds the line. Stage two, after a spike: Elarion's generator emits the metadata for the
    contract types it already walks for validation and the schema (handler requests and responses, events,
    actor state), and a hand-written context remains only for what that does not cover. Rejected: reflection
    on the EF tier (the first draft of this decision). The author's answer of 2026-12-05 is that EF Core is
    the outlier and the generated SQL tier is where applications should end up, so a reflection path would
    spare a list only on the tier the framework wants to leave, give the two tiers different serialization, and
    let an EF application collect types that block its move. Also rejected: a build task that writes the
    contexts before compilation (a second discovery path beside the generators). Both stages are built
    ([ADR-0149](decisions/0149-json-metadata-is-found-and-checked-per-module.md)); the spike's findings are in
    [plan 0022](../specs/0022-json-metadata.plan.md).
12. **The unit of work is the SQL session** [E]. One scoped `ISqlSession` owns the connection and the
    transaction on both host tiers. An EF host's contexts are created on that connection and enlist in that
    transaction, so a handler that uses a context, a handler that uses the session and every framework store
    commit together, and several contexts can share one database. Rejected: a unit of work per `DbContext`
    (today's, where the last registration wins and a second context cannot join).
13. **One URL per operation, over HTTP/2, with no batch** [F]. `POST /rpc/{operation}` is the wire of the HTTP
    host and of the generated client, with the HTTP status taken from the error kind as `[HttpEndpoint]` does
    today. HTTP/2 is the baseline (the author's answer, 2026-12-05): the calls of one page share one connection,
    so the wire defines no batch. JSON-RPC over HTTP goes with it, entirely and not as an opt-in adapter (the
    author's answer, 2026-12-05), which leaves one wire to document, test and secure: `POST /rpc` with the
    method name in the body, `MaxBatchSize`, `IBatchExecutionStrategy` and the generated client's `$batch`.
    `Elarion.JsonRpc` stays as the format MCP speaks at `/mcp`; connections never used it.
    - *What a batch did.* Each item of a batch runs in its own scope today, so a batch saves round trips and
      shares no transaction. Calls that must succeed or fail together are one handler, as before.
    - *What the baseline rests on.* It is an assumption of this branch, not a finding: the
      [research note](research/2026-12-05-rpc-over-http-one-url-per-operation.md) found no first-party source
      that says multiplexing replaces batching. It did find that gRPC, Connect, Twirp and Smithy RPC v2 define no
      batch, and that Dropbox models bulk work as operations of its own.
    - *Where the baseline does not hold.* A browser speaks HTTP/2 only over TLS, so against `http://localhost` it
      falls back to HTTP/1.1 and its small number of connections per origin: calls queue, none fails. Develop
      against `https://localhost`. This sentence is from general knowledge, not from the research note.
    - Rejected: a batch on the operation URLs as tRPC does it (names joined by commas, `207` for mixed
      outcomes), because the access log, the trace and a rate limit then see the combination, not the operation.
      Rejected: `GET` for queries; a query is served under the `QUERY` method as well (the author's answer,
      2026-12-05).
    - Section 4 holds the whole wire: where each member of the envelope goes, the errors, the reads, the
      description and what stays as it is.
14. **A store is written once, against the SQL session** [G]. The outbox (since replaced by the job store,
    [ADR-0232](decisions/0232-an-integration-event-is-delivered-as-one-job-per-consumer.md)), idempotency, scheduling claims,
    auditing, settings, blobs, actor snapshots, role leases and the stores of the other batteries are
    implemented on `ISqlSession` with generated mappers, and work unchanged in an EF host through decision 12.
    Their tables are steps of the one migration plan that the package ships, not part of an EF model. The
    `*.EntityFrameworkCore` store packages and the `modelBuilder.UseElarion…()` calls go. What stays in EF
    packages is what is about EF itself: the `DbContext` generator, change capture for `[Audited]` entities,
    query filters and paging over `IQueryable`, running EF migrations as steps of the plan, and Identity's model.
    When the review was written 22 packages referenced EF Core, three of them named `.PostgreSql`, and only the two
    SQL providers built on `Elarion.Sql`, so an EF-free host had none of these stores. Since slice G, 13 packages
    reference EF Core, every one of them for EF Core's own sake (the context generator and unit-of-work enlistment,
    change capture, Identity, query filters and paging, bulk inserts, leased work on application tables, the
    in-memory bus's commit gate, EF migrations as plan steps), and every store builds on `Elarion.Sql`. Rejected: a
    store per tier (the matrix the review counted); stores on EF only (the tier the framework is moving away
    from).

Not on this branch: stating the positioning and giving each package a stability level (review point 1) and
freezing the public surface (point 8) are not code. Write ownership of entities (point 7) follows
[ADR-0107](decisions/0107-a-shared-entity-names-the-module-that-writes-it.md), implemented as an opt-in check.

## 4. The wire in full

What the published page says for JSON-RPC stays true: the wire exposes operations, not resources, and no handler
gets a URL, a verb or a status code designed for it. Those are fixed once, by rule. Only the envelope moves into
HTTP, where logs, traces, proxies, rate limits and a browser's network panel can read it. The precedents are in
the [research note](research/2026-12-05-rpc-over-http-one-url-per-operation.md); its section numbers are cited
below as "note §n".

**Where each member of the envelope goes.**

| JSON-RPC today | The wire afterwards |
|---|---|
| `method` | the path: `POST /rpc/invoices.create`, and `QUERY` for a query. The operation name is unchanged, dot included; the host chooses the prefix where it maps the operations, and `/rpc` is the default |
| `params` | the request body: the request DTO as JSON. `Content-Type: application/json` stays required and a request without it is refused with `415`, for the reason it is today |
| the idempotency key at `params._meta` | the `Idempotency-Key` header, which is ambiguous for a batch today and is not afterwards |
| `id` | nothing: HTTP pairs a response with its request |
| `result` | the response body: the response DTO with `200`, or `204` for an operation without a value |
| `error.code`, the coarse kind | the HTTP status, from the one mapping `[HttpEndpoint]` uses (`HttpAppErrorMapper`) |
| `error.data.code`, `.data`, `.reference` | a problem details body (RFC 9457) with the extension members `code`, `data` and `reference`, as `[HttpEndpoint]` answers today |
| a batch | nothing (decision 13) |
| a notification | nothing: a caller that does not want the result ignores it |

**The rules, with what they rest on.**

1. *The name is in the path.* All nine systems of the note do this (note §1); JSON-RPC and MCP are the two that
   keep it in the body, and MCP's revision of 2026-07-28 now requires the name in an `Mcp-Method` header as well,
   "so that intermediaries (load balancers, gateways, observability tooling) can route and inspect requests
   without parsing the body" (note §6). That is this decision's reason, given by the protocol that keeps the
   envelope.
2. *`POST` for every operation.* It is the one method every system accepts, and gRPC, Twirp and Smithy allow no
   other (note §1). An application never chooses a verb.
3. *A query is served under `QUERY` as well, never under `GET`* (the author's answer, 2026-12-05). The HTTP
   QUERY method is RFC 10008 since June 2026: safe, idempotent, cacheable, with a body (note §2). A query, which
   the schema marks `readOnly`, is served at the same URL with the same body under `QUERY` and under `POST`; a
   command under `POST` only. The generated client sends `QUERY` for a query, and one client option sends `POST`
   instead, for a deployment where something between browser and host refuses the method. `GET` is rejected
   because Connect and tRPC both had to put the whole request into one encoded query parameter and add a `POST`
   fallback for long URLs, which is a second request encoding; `QUERY` reuses the body.
   - *What it buys.* At once: a caller and an intermediary may repeat a query without an idempotency key, and a
     log line says whether a call was a read. Later: HTTP caching, once a handler can say how long its answer
     holds; Connect states that the method alone caches nothing (note §2).
   - *What is not verified.* That Kestrel routes the method: ASP.NET Core has the constant since .NET 10 and no
     `MapQuery`, and `MapMethods` takes the name (note §2). What browsers, development proxies, reverse proxies
     and CDNs do with it (note §8). Slice F starts with the test for the first and with a browser call through
     the samples' development proxy for the second; the `POST` route is the fallback for whatever fails. Built
     (slice F): Kestrel routes `QUERY` to the operation through `MapMethods`, tested on a real Kestrel host; the
     browser and the development proxy are still not verified.
   - *What follows.* A .NET caller before .NET 12 sends `new HttpRequestMessage(HttpMethod.Query, …)`, since
     `HttpClient.QueryAsync` exists only from there (note §2). The cross-origin protection middleware keeps
     checking `QUERY` like `POST`: it is not in the middleware's list of safe methods today, and a same-origin
     call passes either way. How the OpenAPI document describes the method is rule 5.
4. *The status is derived, the code in the body decides.* Connect, Twirp, tRPC, Smithy and Dropbox derive the
   status from a closed set of codes and repeat the code in the body, because the mapping is many-to-one (note
   §3); here `Conflict` and `DecisionRequired` both answer `409`. Always `200`, as gRPC and Slack do, is rejected:
   gRPC's own specification names the cost, that other HTTP clients read the error as a success. None of the nine
   uses problem details; Elarion does, because `[HttpEndpoint]` already answers with it and one error shape on
   HTTP is better than two. A request that never reaches a handler answers the same way: `404` for an unknown
   operation, `400` for a body that is not the request, `415` for the wrong content type.
5. *The schema stays the contract, and OpenAPI follows from it.* `rpc-schema.json` remains what the generated
   client is built from, since it carries what OpenAPI has no place for: requirements, `readOnly`, client tags. The
   declared errors do have a place in OpenAPI, and ADR-0235 puts them there. The OpenAPI package can now emit one path item per operation with the operation name as
   `operationId`; a single endpoint is one operation object whatever stands behind it (note §5). A third party
   then gets a client from any OpenAPI generator, with no `[HttpEndpoint]` written for it. tRPC ships the same
   projection (note §5).
   - *The document is OpenAPI 3.2*, ASP.NET Core 11's default, whose generator maps `QUERY`: a query is
     described under `query` and `post`. A stream's items and a binary file response are described there too.
   - *A host may set the version down to 3.1* for a consumer whose tools need it (the author's answer,
     2026-12-05). 3.1 has no field for the method (note §5), so a query is then described under `post` only, and
     its route still answers `QUERY`. Built (slice F): ASP.NET's 3.1 writer drops the `query` operation, and
     Elarion keeps the `operationId` on `post`; a test pins both versions.
6. *The generated client keeps its surface.* `rpc.invoices.create(input)` is the same call; underneath, the
   client sends the DTO to the operation's URL and reads the status and the problem details. `$batch` goes.

**Mapping, in the style of Minimal APIs.** The operations are mapped like every other route of the host, and
the prefix is the argument of that call:

```csharp
app.MapElarionOperations();                                    // /rpc/{operation}
app.MapElarionOperations("/api").RequireRateLimiting("api");   // /api/{operation}, with a host policy
app.MapGroup("/api/v1").MapElarionOperations("");              // under a group the host owns
```

- The method returns a `RouteGroupBuilder`, as `MapElarionEndpoints` does today, so the host adds its own
  conventions to all operations: a rate limit, CORS, an endpoint filter, metadata. Every operation is an endpoint
  of its own in that group, named after the operation. Authorization stays in the handler pipeline, where every
  transport gets it; `RequireAuthorization()` on the group adds a host condition and replaces nothing.
- `app.MapElarion()` is the sum of the mapping methods with their defaults (operations, the module endpoints,
  MCP, the session, the OpenAPI document). A host that places one part calls the parts instead. The start check
  of decision 7 covers what that reopens: a capability that was declared and has no route fails the start.
- The operations are mapped once per host; a second call fails at start. Rejected: the prefix as an option on
  `AddElarion`, since it would be a second place to say where a route lives.
- The client learns the prefix from the schema: the export starts the host anyway (decision 7), reads the mapped
  prefix and writes it into `rpc-schema.json`, and the generated client uses it as its default URL. The client's
  `url` option still overrides it, for a reverse proxy that adds a path.

**What does not change.**

- `[HttpEndpoint]` stays for a URL someone else dictates or that must be a resource: a webhook, a public API with
  resource paths, a protocol such as DAV. Its first-party uses that existed to get a readable URL or a status
  code go.
- Files keep their two tiers: `ElarionFile` as the base64 envelope inside a DTO, `UploadedFile` as a blob
  reference. A raw-bytes answer for an operation that returns a file is possible on this wire and is not part of
  this decision.
- `IStreamHandler` keeps its SSE route, connections their codecs, and MCP its endpoint: MCP requires JSON-RPC 2.0
  on a single URL with one message per `POST`, and removed its own batching in 2025-06-18 (note §6).

## 5. The slices, in order

| | Slice | Changes | Oracle | Needs |
|---|---|---|---|---|
| A | The module model (**built**: [ADR-0140](decisions/0140-the-module-model.md), [spec 0013](../specs/0013-module-model.md); the pinned modules became the host's `[assembly: SwitchableModules]`) | `ModuleScanner`, `ModuleProviders`, the manifest (membership, derived dependencies), `AppModuleDiscoveryGenerator` (order, start check, pinned modules), `ModuleBoundaryAnalyzer` (cross-assembly export rule), `ModuleServiceRegistrationGenerator` (services of module parts) | a new sample with one module in three assemblies and a second module that depends on it; the generator suite | nothing |
| B | Pipeline stages and slots (**built**: [ADR-0146](decisions/0146-pipeline-stages-and-slots.md), [spec 0019](../specs/0019-pipeline-slots.md)) | `HandlerRegistrationGenerator` (pipeline resolution and emission), `TransactionDecorator`, the `PipelineSlot` and `[HandlerDecorator]` contracts, the host pipeline contributor | Billing without `Pipelines.cs`; the multi-assembly sample with a host-wide decorator; the handler pipeline tests | A for the host-wide part |
| D | Handler defaults (**built**: [ADR-0141](decisions/0141-an-operation-requires-its-own-permission-by-default.md), [spec 0014](../specs/0014-handler-defaults.md); decision 11's stage one: [ADR-0149](decisions/0149-json-metadata-is-found-and-checked-per-module.md), [spec 0022](../specs/0022-json-metadata.md)) | resource-derived requirements, cache and audit; authenticated by default; discovery of JSON contexts and `ELRPC016` as an error with a code fix (decision 11, stage one) | Billing's handlers and modules as in section 2 | nothing |
| E | The SQL session as the unit of work (**built**: [spec 0015](../specs/0015-sql-session-unit-of-work.md), [ADR-0142](decisions/0142-the-sql-session-is-the-unit-of-work.md)) | `ISqlSession` and `IUnitOfWork`, the EF unit of work replaced by contexts that enlist, the `DbContext` generator (`ConfigureElarion`) | a test host where a handler on a context and a handler on the session commit and roll back together; EdgeTelemetry unchanged | nothing |
| C | The composition entry (**built**: [ADR-0152](decisions/0152-one-composition-entry-and-generation-on-reference.md), [spec 0025](../specs/0025-composition-entry.md)) | the bootstrapper's emitted surface, a default-registration entry in the manifest, each package's registration, kernel services, the dispatcher's construction (today a delegate per transport, first registration wins), the start checks, the telemetry names | `Program.cs` of Billing and of EdgeTelemetry as in section 2; a test per row of the table in section 2 that the host now refuses to start | A, E |
| G | Stores written once (**built**: part 1 the outbox, idempotency with the event inbox, and the scheduling claims; part 2 the audit trail, settings, the PostgreSQL blob and staged-upload stores, actor snapshots, role leases, app passwords, device identity, resource grants, Web Push and WebDAV — [ADR-0145](decisions/0145-framework-stores-are-written-once-against-the-sql-session.md), [spec 0018](../specs/0018-stores-on-the-sql-session.md)) | one store at a time onto `ISqlSession`, each with its migration steps: the outbox, idempotency and scheduling claims first, then auditing and settings, then the rest; the EF store package removed with each | each battery's existing test suite run against an EF host and an EF-free host; EdgeTelemetry gains the outbox | E |
| F | The wire (**built**: [ADR-0161](decisions/0161-the-operation-wire.md), [spec 0034](../specs/0034-operation-wire.md); Billing.Web builds against the new routes, which run over HTTPS and HTTP/2 in development, not yet exercised in a browser) | the HTTP host's mapping (a route per operation; the JSON-RPC endpoint and its batch removed; `QUERY` beside `POST` for a query; `MapElarionOperations`), the OpenAPI document in 3.2, the schema, the TypeScript client generator (no `$batch`) | Billing.Web against the new routes, served over HTTP/2 | C |
| H | Generated JSON metadata (**built**: [ADR-0149](decisions/0149-json-metadata-is-found-and-checked-per-module.md), [spec 0022](../specs/0022-json-metadata.md); every sample runs without a hand-written context) | a spike first (decision 11, stage two): which contract shapes Elarion can emit metadata for, measured against the contexts of both samples | both samples without a hand-written context, or the spike's reasons why not | D |

A comes first because B and C need to know what a module is. D and E are independent of it and can run beside
it. G is the long one and is cut per store, so it can run for as long as it takes without blocking the others.
Every slice removes what it replaces, updates the published pages it changes and rewrites the samples as far as
it reaches.

**What each slice costs.** A and B are generator rewrites with large suites as their oracle. C touches every
package that registers something, which is most of them, but each change is small. D is small in code and large
in effect, since it changes what an unannotated handler does. E changes a seam every store uses. G is the most
work by far: about twenty packages hold a store on EF Core today. F changes a wire and the client generator. H
may end with "not worth it", which is why it starts as a spike.

## 6. Open questions

Nine applications built on the framework were read on 2026-12-05 for what they say about these questions; how
they were read is in [The SQL tier as the main path](sql-tier.md#5-what-the-applications-say). Where they answer
a question, the answer is given as a proposal. They are not named, and nothing here is shaped for one of them.
What applications do measures what a change costs; it does not say which model is right. So each question was
also checked against what other frameworks chose
([research note](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md)), and where the two disagree the precedents weigh
more.

- **Decision 9.** Is a permission derived from the operation name wanted as the default, or only the
  authenticated caller of decision 10? The review recommends the derived permission; it is the more opinionated
  of the two.
  *From the applications:* the shape of decision 9 is confirmed and its enforcement by default is not. One
  application declares 278 permissions, each a resource and a verb: `read` on 91 handlers, `write` on 136, and
  another verb on 33; the resource is the first part of the operation name in four of five cases, and a parent
  resource in the rest. That is decision 9's convention, written out by hand. Three applications use roles and
  no permissions: two put one role on about half of their handlers, one a role on four. Five declare neither.
  Enforced as it stands, the default would refuse every call of eight applications until each had granted
  permissions it never modelled.
  Proposal: every operation declares the derived permission, and the host says in one line who holds permissions
  (every authenticated caller, or grants per role); a host that says neither fails at start, not at the first
  call.
  *From other frameworks:* deriving the name is common (Django, CanCanCan, Laravel policies, Google Cloud IAM).
  Two verbs are not: none stops at read and write, the smallest set is four, and the platforms that enforce by
  default use one permission per operation. No application framework enforces a derived permission on an
  operation that declared nothing, and none fails at start; the nearest is a one-line grant of everything
  (`is_superuser`, `Gate::before`, `can :manage, :all`). Revised proposal, replacing the one above: the permission
  of an operation is its name (`orders.cancel`), which needs no guessed verb; the generated catalog groups
  permissions by resource and by query or command, so that "may read everything" stays one line; the check is
  enforced, and an unknown grant refuses the call; the application template carries the one line that grants
  everything to a role, and a host with no grant at all logs a warning at start. This is stricter than any
  application framework read, and it is the point of decision 9. It changes the decision's text: `{resource}.read`
  and `{resource}.write` become two groups in the catalog instead of two permissions.
- **The SQL tier as the recommended default.** What must it offer before the documentation recommends it over EF
  Core? Decision 14 covers the stores. It does not cover what applications use EF for beyond mapping:
  composing a query from a filter, a sort and a page, resource rules as expressions, and change tracking. Does
  the invariant "not an ORM: no query builder" stay, or is a generated, typed way to compose `WHERE`, `ORDER BY`
  and paging the next thing the SQL tier needs? This decides more of the developer experience than any slice
  above. [The SQL tier as the main path](sql-tier.md) proposes the answer: nine gaps, with keys and the
  statements by key first, and no query builder.
- **Concurrent writes.** Nothing in section 3 says how a command behaves when another runs at the same time.
  The author wants that to be a core concern of every write: versions, row and advisory locks, isolation levels,
  and the framework's answer to the failures they produce. The proposal is its own page,
  [Concurrency control](concurrency.md), because it crosses the pipeline, both persistence tiers and the wire. It
  would add to section 3: a default answer to a stale row, a serialization failure, a deadlock and a lock
  timeout; a repeated run of a transaction the database aborted; a default lock timeout; `[Transaction]` in place
  of `[TransactionIsolation]`; and `[Exclusive]` for commands that must run one after another. The default
  answers, the repeated run, the default lock timeout and `[Transaction]` are built
  ([ADR-0138](decisions/0138-a-concurrency-failure-has-a-default-answer.md),
  [ADR-0147](decisions/0147-transaction-declaration-and-repeated-runs.md)).
  *From the applications:* none of the nine uses `[TransactionIsolation]`, a failure translator or `[Resilient]`,
  seven have no version on any entity, and four take advisory locks by hand.
- **Declared errors as a type.** With C# 15, a handler's errors could be a union (`NotFound`,
  `CreditLimitExceeded`) instead of a list of `[ProducesError]` attributes: a caller's `switch` is then
  exhaustive, the schema's error contract is derived from the type, and the TypeScript client gets a
  discriminated union. *From the applications:* two keep the list in full (538 declarations on 392 handlers, 61
  on 84) and the other seven keep one declaration between them, so the error contract is absent from most
  schemas today. *From other frameworks:* a list carried by the type is established (Effect, tRPC's `.errors()`,
  ASP.NET Core's `Results<…>`). The exhaustive `switch` is a gain only inside one codebase: Swift, Smithy and
  Rust treat exhaustiveness across a published boundary as the cost, because a new error then breaks every
  caller. So the generated client's union stays open (it always has an unknown case), and the union covers the
  handler's own errors, not those of the pipeline around it. It would be a tenth point of the review's kind (a hand-kept list replaced by something
  the compiler checks), and it changes `Result<T>`. Union-typed DTO properties already work on `net11.0` (schema
  `anyOf`, TypeScript and Zod unions, validation of the active case); a union as a handler's return type is what
  the `elarion` skill forbids today. Wanted, and if so as a spike beside slice H?
  *Answered* ([ADR-0170](decisions/0170-declared-errors-are-the-cases-of-the-result.md), spec 0038): built.
  `Result<T, TError1, …>` carries up to six declared errors beside the value and `AppError`, each a type marked
  `[DeclaredError(code, kind)]`; the pipeline stays on `Result<T>`, the contract is derived from the cases, and the
  generated client's union keeps an undeclared case. `[ProducesError]` stays for errors a handler forwards by code
  and for decorators; module and assembly declarations are gone.
- **Decision 3.** Should a module be switchable by default, or only when the host says so? Fewer switchable
  modules mean fewer disabled states to keep consistent.
  *From the applications:* one switches a module per deployment and three mark exactly one module as not
  switchable; no other use of the switch was found. That fits decision 3 as written: everything switchable, the
  host pins. It does not argue for more.
  *From other frameworks:* in the general-purpose frameworks a module is switched only where the host says so
  (NestJS, Laravel, Spring Boot, Rails); switchable by default is what the administrator-operated systems do
  (Orchard Core, Odoo). ABP and Django both state that the schema cannot follow a configuration switch.
  Revised proposal: a module is not switchable unless the host names it, which inverts decision 3 (the host
  names the few that can be off instead of pinning the many that cannot); and the decision gains the sentence it
  lacks: a disabled module's migration steps still run and its tables stay, only its operations, jobs and
  consumers are off.
- **Decision 8.** Is "an application assembly gets the bootstrapper" precise enough for test hosts and tools, or
  does the host keep one attribute?
  *Answered* ([ADR-0152](decisions/0152-one-composition-entry-and-generation-on-reference.md)): no attribute. The rule is an executable (`OutputType` `Exe` or `WinExe`) that is not
  `IsTestProject`, and the build property `ElarionBootstrapper=true|false` overrides it either way. A test project
  gets none and composes the application's host or bootstrapper instead; a tool executable gets one unless it sets
  `ElarionBootstrapper=false`; an in-memory generator test sets `build_property.ElarionBootstrapper=true` in its
  analyzer options. `ElarionGeneration=false` turns generation off for an assembly that references the package for
  its types only.
- Whether `ConfigureServices` on a module survives. With `[Service]`, kernel services and the configuration
  binding generator, the review found few reasons for it, and it is the one hook where order between modules
  matters.
  *From the applications:* six of nine use it, in thirteen modules. Much of what it holds is plain
  registrations that `[Service]` covers and options binding that the configuration binding generator covers. The
  rest has no attribute today: one instance registered as itself, as an interface and as a hosted service;
  several implementations of one interface; a keyed service; a registration computed from configuration.
  Proposal: it survives as the one place for those, and the documentation stops showing it for anything else.
  *From other frameworks:* every framework read that discovers services keeps such a hook (Laravel `register`
  and `boot`, Spring `@Bean`, ABP `ConfigureServices`), and ABP names the same remainder as its purpose. The
  proposal stands on that, not on the applications' use. The order between modules follows the derived
  dependencies of decision 2, as Spring Modulith's initializers do.
- **Three things the applications confirm without a question.** No batch call was found in any of the nine
  clients, so decision 13 removes nothing they use. `DependsOn` is declared on two modules of one application
  and nowhere else, so the declared list is empty almost everywhere, whatever the modules depend on; decision 2
  replaces it. Seven applications keep every module in one project and two spread theirs over four: the
  membership rule of decision 1 has to stay as convenient for the one-project case as it is today.
  The precedents are split on decision 2: ABP, NestJS, Orchard Core and Odoo declare dependencies by hand, Spring
  Modulith and Mix derive them. Spring Modulith also keeps an optional declared list as an allow-list that the
  derived graph is verified against. That is a constraint on the derived graph, not a second source, and a
  possible later addition.
- **Decision 10 has a second entry point.** Authenticated unless `[AllowAnonymous]` is the posture ASP.NET Core
  and Spring recommend. Spring's documentation warns that a default living in one layer is not enough when
  another entry point exists. Event consumers are exempt from decision 10, so what a consumer may do on whose
  behalf needs its own sentence in the decision.
- **All nine target `net10.0`.** Each moves to .NET 11 before it can take this branch
  ([ADR-0136](decisions/0136-runtime-packages-target-the-current-dotnet-release-only.md)).

## Sources

- [Framework review, December 2026](framework-review-2026-12.md), points 2 to 7 and 9
- [SQL mapping](capabilities/sql-mapping.mdx), [Migrations](capabilities/migrations.mdx) and the EdgeTelemetry
  sample under `samples/EdgeTelemetry/`, for the SQL tier as it is
- [Packaged modules](packaged-modules.md), whose steps 3 to 5 assume decisions 1, 2 and 12
- [Tenant scoping, authorization defaults, module hooks and declared errors in other frameworks](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md),
  for the precedents the open questions of section 6 were checked against
- [Decorator pipelines](concepts/decorator-pipelines.mdx), [Modules](concepts/modules.mdx),
  [Services](concepts/services.mdx), [Authorization](concepts/authorization.mdx),
  [Serialization](capabilities/serialization.mdx)
- [ADR-0014](decisions/0014-cross-assembly-generator-composition.md) (the manifest as the cross-assembly
  channel), [ADR-0135](decisions/0135-the-host-registers-the-kernel-services-with-one-generated-method.md),
  [ADR-0124](decisions/0124-commands-invalidate-the-queries-that-read-what-they-write.md),
  [ADR-0015](decisions/0015-ef-core-transaction-participation.md)
- In `src/Elarion.Generators/`: `HandlerRegistrationGenerator.Pipeline.cs`, `HandlerRegistrationGenerator.Emit.cs`,
  `ModuleBoundaryAnalyzer.cs`, `ElarionManifest.cs`, `AppModuleDiscoveryGenerator.cs`
- For the table in section 2: `HandlerRegistrationGenerator.Emit.cs` (which decorators resolve a required
  service and which attach only when one is registered), `src/Elarion/Idempotency/IdempotencyServiceCollectionExtensions.cs`,
  `src/Elarion.JsonRpc/JsonRpcTelemetry.cs`, `src/Elarion.JsonRpc/JsonRpcDispatcherServiceExtensions.cs` and
  `src/Elarion.AspNetCore.SchemaGeneration.Tool/`. The two rows that fail open were checked in source; the
  others are taken from a read of the code by a second agent and were not run.
- For the OpenAPI versions in section 4, read on 2026-12-05 in dotnet/aspnetcore:
  [`OpenApiOptions.cs` on release/11.0](https://github.com/dotnet/aspnetcore/blob/release/11.0/src/OpenApi/src/Services/OpenApiOptions.cs)
  (default `OpenApi3_2`), [the same file on release/10.0](https://github.com/dotnet/aspnetcore/blob/release/10.0/src/OpenApi/src/Services/OpenApiOptions.cs)
  (default `OpenApi3_1`),
  [`ApiDescriptionExtensions.cs` on release/11.0](https://github.com/dotnet/aspnetcore/blob/release/11.0/src/OpenApi/src/Extensions/ApiDescriptionExtensions.cs)
  (`QUERY` mapped to `HttpMethod.Query`), and `Directory.Packages.props` here for Microsoft.OpenApi 2.x on
  `net10.0` and 3.x on `net11.0`
- For the target framework in section 1, read on 2026-12-05: the
  [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) (both releases
  end on 2028-11-14), [What's new in C# 15](https://learn.microsoft.com/en-us/dotnet/csharp/whats-new/csharp-15),
  [Union types](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/union) (the
  runtime types), [What's new in ASP.NET Core in .NET 11](https://learn.microsoft.com/en-us/aspnet/core/release-notes/aspnetcore-11)
  (unions in System.Text.Json and OpenAPI, `QUERY` and server-sent events in OpenAPI 3.2) and
  [What's new in the .NET 11 runtime](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime)
  (minimum hardware); in the repository `Directory.Build.props`, `Directory.Build.targets`,
  `Directory.Packages.props`, `.github/workflows/ci.yml` and the `#if NET11_0_OR_GREATER` directives under `src/`
- The Billing sample under `samples/Billing/`
