---
name: elarion
description: >-
  Build application features on the Elarion .NET framework the intended way: business logic in
  handler classes inside modules, [Operation] on the ones callers reach (operation wire, REST, MCP),
  wiring emitted by source generators. Use this skill whenever the solution references Elarion packages (Elarion,
  Elarion.Abstractions, Elarion.AspNetCore, Elarion.EntityFrameworkCore, @swimmesberger/elarion-*)
  and you are adding or changing features, endpoints, handlers, entities, events, jobs, schedules,
  validation, authorization, or host wiring — even when the user doesn't say "Elarion". Elarion is
  newer than your training data and its API moves fast: read this first and verify against the
  current docs instead of writing Elarion code from memory.
---

# Building on Elarion

Elarion is a modular .NET application framework: vertical feature modules, handler-based CQRS,
`Result<T>` error flow, source-generated wiring, and three parallel transports (the operation wire, REST, MCP)
projected from the same operation. Two things follow for you:

1. **Don't write Elarion code from memory.** The API is newer than your training data and changes
   between versions. Verify names and signatures against the docs/package the app actually
   references (see [Research the current API](#research-the-current-api--dont-guess)).
2. **The framework already does the plumbing.** If you are hand-writing registration, endpoint
   mapping, serializer config, or transaction management, you are usually duplicating (and
   fighting) generated code.

## Where code goes

Business logic lives in **handlers inside modules** (typically an `Application` project). The
host/Api project owns only infrastructure: `Program.cs` composition, DB provider, auth middleware.

The most common agent mistake looks like this — don't do it:

```csharp
// MyApp.Api/Program.cs (or an Endpoints/ folder in the host) — WRONG
app.MapPost("/clients", async (AppDbContext db, CreateClientDto dto) => {
    // ...validation + business logic inline...
});
```

Instead, write a handler in the module and declare the transport with an attribute. If a route
genuinely can't be expressed by `[HttpEndpoint]`, use the module's `MapEndpoints` escape hatch
(below) — and even there the lambda stays thin and calls a handler.

## A feature, end to end

A module is a class marked `[AppModule]`; everything under its namespace prefix belongs to it:

```csharp
namespace MyApp.Application.Modules.Clients;

[AppModule("Clients")]
public static partial class ClientsModule { }
```

A handler is the unit of work; an **operation** (`[Operation]`) is the only way in. One class serves the operation
wire, MCP, and (opt-in) REST. **Who calls is decided by what the code resolves.** An operation is registered twice: as its way in,
`IOperation<,>` (`IStreamOperation<,>`), which a transport resolves and which checks who may call, and as its handler,
`IHandler<,>` (`IStreamHandler<,>`), which the application resolves and which checks only `[RequireResource]`. A
handler without `[Operation]` (a job's, an event consumer, a step the application sends itself) has no permission and
no way in: the application sends it through `IHandlerSender` from anywhere (an operation, a job, a consumer, an actor,
a hosted service, a seed, after-commit work) with nothing to call first, and a route, `[McpTool]`, `[AllowAnonymous]`
or a requirement on it fails the build (`ELAUTH019`). A route by name, a DAV source or a Web Push handler without
`[Operation]` stops the host from starting, and `IOperationSender` throws for one. An event consumer is never an
operation (`ELAUTH022`): to let callers run its work, write an operation with a request of its own that the consumer
sends. A route, a controller or a middleware written by hand serves a caller, so it sends through `IOperationSender`
(or takes `IOperation<,>`); taking `IHandlerSender` or a handler there is the warning `ELAUTH021`, suppressed with a
reason only where the route checks its caller itself (a webhook that verifies a signature). A test sends as a caller
with `scope.SendAsync(request)` and as the application with `scope.SendAsApplicationAsync(request)`. See
<https://elarion.wimmesberger.dev/docs/concepts/authorization#on-whose-behalf-the-application-acts>. `[HandlerScope(ServiceScope.Singleton)]` sets any handler's lifetime;
`[McpTool("name")]` names an operation's MCP tool. New code reads and
writes on the SQL session (`ISqlSession`, `Elarion.Sql`) with generated `[SqlRecord]` mappers:

```csharp
namespace MyApp.Application.Modules.Clients.Handlers;

[Operation("clients.get")]            // operation (QUERY|POST /rpc/clients.get), an MCP tool if the host chooses it; requires the permission "clients.get"
[HttpEndpoint("clients/{id}")]      // REST opt-in: GET inferred from IQuery, ICommand → POST
public sealed class GetClient(ISqlSession db)
    : IHandler<GetClient.Query, Result<GetClient.Response, ClientNotFound>> {   // its own error is in its type

    public sealed record Query : IQuery {
        public required Guid Id { get; init; }
    }

    public sealed record Response(Guid Id, string Name);

    public async ValueTask<Result<Response, ClientNotFound>> HandleAsync(Query query, CancellationToken ct) {
        var client = await db.FindAsync(ClientRow.ByKey(query.Id), ct);   // generated find by [SqlKey]
        return client is null
            ? new ClientNotFound(query.Id)                 // a case of the result; AppError stays the open case
            : new Response(client.Id, client.Name);
    }
}

// A declared error: its code and kind; the type is the typed payload in the schema and the TS client (ADR-0170).
[DeclaredError("clients.not_found", ErrorKind.NotFound, Message = "The client does not exist.")]
public sealed partial record ClientNotFound(Guid ClientId);
```

**Register nothing.** Source generators discover handlers, services (`[Service]`), validators,
jobs, and event consumers, and gate all of it per module. If a handler "isn't found" at runtime, the cause is its
namespace not being under a module, the module being switched off, or a build diagnostic you skipped — never a
missing `AddScoped`. A module is always on unless the host names it in `[assembly: SwitchableModules("Clients")]`;
only then does `Modules:{Name}:Enabled` switch it off. The operations and pages with which a person operates a package
(`Jobs`, `Workflows`, `Settings`, `AuditTrail`, `Mail`, `Devices`, `DeviceUpdates`) are opt-in modules: the host names those it wants,
`[assembly: OptInModules("Jobs")]`, and grants `ElarionPermissionSets.Jobs.Operate`. Without the line the package works and has
no operations. Their pages come in the NuGet package and are mounted with a line each, `...jobs(rootRoute)` or
`...workflows(rootRoute)` (`routes as workflows` of `@swimmesberger/elarion-workflows`), with their `labels` spread into the shell's; name
your workflows for the page with `workflows.workflow.<name>`. Write no page or handler of your own to look at jobs or runs.

**Modules over assemblies.** A type belongs to the module whose `[AppModule]` namespace contains it, or to the module
its assembly names: `[assembly: ModuleContracts("TimeTracking")]` on a contract assembly (every public type there is
the module's contract; it references `Elarion.Abstractions` only) and `[assembly: ModulePart("TimeTracking")]` on a
provider assembly (its services register and are switched with the module). The host adds a reference and nothing
else ([TimeTracking](https://github.com/swimmesberger/Elarion/tree/main/samples/TimeTracking) is that shape;
`dotnet new elarion-module` creates it). **Dependencies are derived**: a
module that injects another module's contract depends on it; there is no `DependsOn`. The bootstrapper orders modules
by what they inject, and the host refuses to start when an enabled module depends on one that is switched off.

**JSON metadata is generated per module.** Do not write a `JsonSerializerContext` for a module's contract types: the
generators write the metadata of its handlers' requests and responses, stream items, events, durable object states and
`[SqlJson]` properties into `{ModuleClass}ElarionJsonMetadata`, and the module's registration contributes it. Records
and classes over primitives, enums, collections and nested records are covered, closed generic ones such as
`OffsetPage<Item>` included. Only a shape the generator does not describe (a struct, a field, extension data) needs a context under the module's namespace;
build error `ELRPC016` names such a type and why, and its code fix adds the line or creates the context. A test or
client that wants the module's wire format uses `{ModuleClass}ElarionJsonMetadata.Default` as its resolver. Types
many modules reach (formatted text, money) belong in a shared-kernel assembly marked `[assembly: SharedJsonMetadata]`:
it gets one `ElarionSharedJsonMetadata`, and the modules leave those types out of theirs and contribute it. An
application whose modules and shared types share one assembly marks that assembly the same way; only the types its
modules reach are described, not its entities or services. A library
with a hand-written context announces it with `[assembly: SharedJsonContext(typeof(TheContext))]` instead; do not
list its types in a module context.

A `[Service]` that two modules share lives under no module (inside one it is module-internal,
`ELMOD002`): it is a kernel service. Do not hand-register it, and declare nothing: the host's
`builder.AddElarion(…)` registers every `[Service]` under no module, of the host and of every referenced Elarion
assembly, never gated.

For module-less infrastructure seams (N implementations of one contract composed into a dispatch
table at boot — packet bindings, codec catalogs, pipeline stages), don't wrap them in a fake module:
author a `static partial IServiceCollection AddMyBindings(this IServiceCollection services);`
extension method annotated `[GenerateContractSetRegistration(typeof(IMyBinding))]` — the generator
fills in the body with every implementation in the assembly — and call it from the host's
composition root, exactly once. It is unconditional (never config-gated) and
`TryAddEnumerable`-idempotent. See the services concept ("module services vs. contract sets") for
when to use which.

Host wiring is one composition entry (ADR-0152; copy the current form from the quickstart doc — these
names have evolved before). Referencing `Elarion` turns generation on, with no attribute; an executable
that is no test project gets the bootstrapper (`ElarionBootstrapper=true|false` overrides,
`ElarionGeneration=false` turns generation off). Project layout is your choice: the bootstrapper
discovers handlers from referenced module assemblies **and from the host compilation itself**, so a tiny
app can be one project (`Program.cs` + modules —
[LiveQuotes](https://github.com/swimmesberger/Elarion/tree/main/samples/LiveQuotes) is that shape); prefer the
host + application split ([Billing](https://github.com/swimmesberger/Elarion/tree/main/samples/Billing))
as the app grows:

```csharp
builder.Services.AddElarionMigrations(o => o.AddScripts(typeof(Program).Assembly, "MyApp.Migrations."));
builder.AddElarion(elarion => elarion
    .UsePostgreSql(builder.Configuration.GetConnectionString("app"))   // or UseSqlite / UseInMemory()
    .UseAuthorization(grants => grants.GrantAll("admin")));          // who holds the operations' permissions
builder.Services.AddElarionSqlMappers();            // the generated [SqlRecord] mappers of this assembly

var app = builder.Build();
app.UseAuthentication();
app.UseElarion();                                   // the current user, after authentication
app.UseAuthorization();
app.MapElarion().RequireAuthorization();            // every Elarion route: [HttpEndpoint], /rpc/{operation}, /session, MCP, OpenAPI
app.MapElarionHealth();                             // GET /healthz, open to everyone: asks the database and every AddHealthChecks() check
```

Write no health endpoint, no `health` command and no wait for the database (ADR-0272): `MapElarionHealth()` is the first,
`RunElarionCommandAsync(args)` brings the second (`HEALTHCHECK CMD ["/app/MyApp", "health"]`), and a host on PostgreSQL
waits at its start up to a minute by itself (`elarion.WaitForDatabase(limit)`, `TimeSpan.Zero` for a host that serves
without its database).

Do not add `AddElarionHandlerCaching` (every host has the cache), `AddElarionValidation`, `AddElarionResilience`, `AddElarionJobs`, the
PostgreSQL idempotency/auditing stores, operation-wire or MCP registrations: referencing the package and
using what it brings is the registration, and a composed module that uses a capability whose package is missing refuses the host at start
with one line per gap (`The host cannot start:` …). The one choice MCP needs is which operations are tools:
`UseMcp(mcp => mcp.Module("Clients").Except("clients.purge"))`, without which a host that references the MCP package
fails its start; a module added later is a tool only when the host names it (ADR-0234). Options with a first-registration-wins shape (the
idempotency purge, audit retention) are set by calling that method *before* `AddElarion`. `MapElarion()` returns
the route group, so `.RequireAuthorization()` on it guards every Elarion route at once; routes of
`[AllowAnonymous]` operations carry `.AllowAnonymous()` and stay open — no path-prefix exception lists.

When a module needs something the host or another module must supply, mark a public interface in its contract
assembly (or its own assembly or a part) `[RequiredPort]` (exactly one implementation, or the host refuses to start)
or `[ExtensionPoint]` (any number, injected as `IEnumerable<T>`), and register the implementation as a `[Service]`
where it lives (ADR-0153; `ELMOD016`/`ELMOD017` report a port in no module or not public).

When a module must read or join another module's data in SQL (a report, statistics), read the owner's **read
surface** (ADR-0171): the owner publishes views over its private tables with `[ReadSurface("billing.invoices")]` on its
module class or contract assembly, created by its own migrations, and the reader names them schema-qualified in its SQL
(`[SqlRecord("billing.invoices", FromSchema = true)]` for a typed row). Declare no dependency: the build derives it from
the SQL, orders the migration streams by it and never ties the switches. Write through the owner's operations or
contract, never the view (`ELMOD021`); a private relation is `ELMOD020`/`ELMOD025`, named with its schema or without
one (resolved against the schema snapshot; `ELMOD030` when several schemas hold the name: write the schema). A module the application may lack
is read only in a handler marked `[OptionalSource("Payroll")]`, which answers not-found while it is absent, and never in
a migration (`ELMOD022`); anything else reading an uncomposed module is `ELMOD024`, or `ELMOD027` in the host when no
module it references owns the schema. An extension's schema (`cron`) or a non-`public` application schema is declared
with `[assembly: ExternalSchema("cron")]`. No `_v1` views: change the view, fix
every reader in the same change, and write the snapshot with `dotnet run -p:ElarionSqlSnapshotBuild=true -- db snapshot`
(`ELSQL043`/`ELSQL044` until you do). On PostgreSQL `.UseModuleRoles()` after `UsePostgreSql(…)` gives each module a
role that owns its schema and runs its migrations, so a migration that reads another module's private table is refused
(SQLSTATE 42501). A host of several modules serves as the login, which inherits every role, and sends no role
statement: the database refuses nothing between its modules, so there the build's checks are the boundary, and
`ELMOD035` warns where a module's SQL text completes a relation name at run time (suppress it with
`#pragma warning disable ELMOD035` and a reason when the name is the module's own). A host that runs as one module,
`.UseModuleRoles(roles => roles.RunAs = "Billing")`, starts every connection with that module's role, so the database
refuses whatever lies outside the module: give a module's own test host or a packaged module's reference host
`RunAs`, and run `db migrate` first, which connects as the login and creates the roles. Nothing in a module enters a
role: a contract is its implementation, a hosted service is itself. See
<https://elarion.wimmesberger.dev/docs/capabilities/migrations#module-roles>. In a module, use the injected
`ISqlSession` or `AddElarionDbContext` context, not a connection from the data source, and avoid `SECURITY DEFINER` in
migration scripts (`ELMOD029`).

## Custom endpoints — the escape hatch

For routes `[HttpEndpoint]` can't express (streaming, SSE, file download; not webhooks, which `[WebhookReceiver]` takes),
the **module** declares hooks — never the host, so the routes stay module-owned and feature-gated:

```csharp
[AppModule("Clients")]
public static partial class ClientsModule {
    // Optional: one group (prefix/policy/conventions) for ALL module routes, generated + hand-written.
    public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGroup("").RequireAuthorization();

    // Hand-written minimal-API routes. Keep the lambda thin: send through the operation's way in, which
    // checks the caller, and translate the Result — the logic itself still lives in the handler, which carries
    // [Operation] (Transports = OperationTransports.None keeps it off the operation wire).
    public static void MapEndpoints(IEndpointRouteBuilder endpoints) {
        endpoints.MapPost("clients/{id}/archive", async (
            Guid id,
            IOperationSender sender,
            CancellationToken ct) =>
            ElarionHttpResults.ToResult(await sender.SendAsync<ArchiveClient.Command, ArchiveClient.Response>(new(id), ct)));
    }
}
```

`ElarionHttpResults.ToResult` / `.ToNoContentResult` / `.ToProblem` produce the same RFC 7807
responses as generated routes; `.ProducesElarionErrors()` adds the OpenAPI failure metadata.

A response that is a lazy sequence (an export, token output, a tail query) is an `IStreamHandler<TRequest, TItem>`,
mapped with `ElarionHttpResults.ToStreamResult` for SSE (ADR-0044). Its `HandleAsync` is an `async` method that
accepts or rejects before the response starts: it returns an `AppError` directly, and on success
`Result.Success(Rows(ct))` over a local `async IAsyncEnumerable<TItem> Rows([EnumeratorCancellation] CancellationToken token = default)`
that reads what the check loaded through its closure. `return Rows(ct);` does not compile: C# applies no
user-defined conversion from an interface type. See
<https://elarion.wimmesberger.dev/docs/capabilities/transports/server-streaming>.

## Stateful in-memory work — actors

Handlers are stateless. **Default to the database for concurrency** — optimistic concurrency (version
column), constraints, `[Idempotent]`/inbox, and jobs solve classical web-app races; most apps
need zero actors, and an actor is never the fix for "two requests raced on a row". An actor is justified
only when what it guards is **alive in memory**, and two uses remain: (1) it owns a live resource of this process
(the TCP session a device opened to this node, the socket of a browser); (2) it holds hot values that may be
lost, where a database round trip per value is pure overhead (live telemetry, presence, progress, write-behind buffers).
State, rules and a deadline per key that must not be lost are a **durable object**; a decision after a series of events is a
durable object the events' consumer calls. When one of the two uses fits, don't hand-roll a `Channel` + loop or a
lock-guarded singleton — that's `Elarion.Actors`:

```csharp
[Actor]                              // generated in every assembly that references Elarion
public sealed class DeviceSessionActor(IActorContext<Guid> context, IDeviceConnection connection) {
    private DeviceReading? _last;                           // plain fields, never locked

    public async Task<Result<DeviceReply>> Send(DeviceCommand command, CancellationToken ct) { ... }
}

// callers — usually an operation, which stays the way in and the authorization gate (a turn is the application's code):
var device = actors.Get<IDeviceSession>(deviceId);          // IActorSystem; facade is generated
var reply = await device.Send(command, ct);                 // mailbox-serialized, no locks
```

- **An actor lives in one process** (ADR-0309). `Get` answers the actor of the process that asks, on three nodes there are
  three for a key, and no setting changes that. Nothing warns where that is wrong: an actor that watches a mailbox or refreshes a
  token does it once per node. A resource that allows one owner in the whole
  application belongs to a worker that asks a role lease (`IRoleLease.IsHeld`) in every cycle and links `lease.HoldEnded` into that
  cycle's token, so a call that hangs stops with the role; a command for that node is a
  message or a job with `Role`. Calls to another system in order per tenant are a `[Queue(…, Key = …, InOrder = true)]`. State every node reads is a table or a durable object. One actor per key for the callers of all
  nodes, or more memory than one node has: Orleans, Akka.NET or Proto.Actor.
- **An actor keeps nothing.** To begin warm, load a row of your own in `IActorLifecycle.OnActivateAsync` and upsert it as
  often as you can afford to lose, each in a scope of its own (`IServiceScopeFactory`), or through one
  `WriteBehindBuffer<T>` for many actors.
- **The constructor takes only what lives as long as the actor** (ELACT015): singletons, and a role lease with
  `[FromKeyedServices("role")] IRoleLease`. `ISqlSession`, a `DbContext`, `IDurableObjects`, `IQueue<T>`, `IJournal<T>`, `IJobs` and
  `IHandlerSender` are scoped, and one kept in a field would keep a pooled connection until the actor passivates. **A method takes
  them as parameters:** `Report(double value, [FromServices] IDurableObjects objects, CancellationToken ct)`, with `[FromServices]` of
  `Elarion.Abstractions.DependencyInjection`. The facade leaves them out (`actor.Report(95.2, ct)`), and each call has a scope of its own. Stream methods and
  `IActorLifecycle` methods cannot (ELACT016): they take `IServiceScopeFactory` in the constructor and create the scope. The caller's
  transaction, user and tenant do not reach a turn: pass what it needs as an argument, put the tenant's id into the key and enter it
  with `using var entered = tenants.Scope(id);` (`[FromServices] ITenantContext tenants`), and call the actor after the commit when it
  must not hear of a command that rolls back. See
  <https://elarion.wimmesberger.dev/docs/concepts/actors/runtime#services-in-a-method>.
- The `IActorContext<TKey>` constructor parameter makes the actor **keyed** (one activation per key,
  activated on first message, passivated after ~5 min idle — in-memory state drops). No context
  parameter → process singleton.
- The generated facade is `I{ClassName-minus-Actor}`; methods must return
  `Task`/`Task<T>`/`ValueTask`/`ValueTask<T>`/`IAsyncEnumerable<T>` (ELACT002 otherwise). Actors are
  module-scoped like handlers — outside a module they warn (ELACT003) and are not registered.
- **An actor consumes no event** (ELACT014): a delivery reaches one node, and each node has an actor of its own for the key.
  Consume the event in a handler that writes a row or calls a durable object; work for the one node that owns something live is a
  message the handler sends with `EnqueueOptions { Role = "…" }`. See
  <https://elarion.wimmesberger.dev/docs/concepts/actors/runtime#events>.
- **Ordered streams (ADR-0052)** — when a consumer needs *every element in order with completion/resume*
  (not latest-wins): the actor owns an `Elarion.Streams.StreamHub<T>` field, publishes inside turns, and
  exposes `IAsyncEnumerable<StreamItem<T>> Watch(StreamPosition? resumeAfter) => _hub.SubscribeSequenced(new() {
  ResumeAfter = resumeAfter })` — a facade stream (attach = mailbox turn, enumeration
  off-mailbox). No `CancellationToken` param on stream methods (ELACT012). A live
  enumeration retains the activation against idle passivation (refCount lifetime); shutdown does not wait for
  it — so still complete the hub in `OnDeactivateAsync` (re-activation = a new hub). A position names its hub: one of another node or from before a restart is answered as for a new
  reader. Serve it with `app.MapElarionStream<T>(route, (ctx, after) => …)` — SSE with `id:` = position,
  `Last-Event-ID`/`?after=` resume. Client events stay the default push tier;
  a hub ends at its process, so ask whether each node can read the source of the values. Yes: each node reads it and serves its
  own browsers. No (one licence, one serial line): the holder of a role lease reads it and appends what each key did in 250 ms as
  one journal entry, which every node streams
  (<https://elarion.wimmesberger.dev/docs/capabilities/events/streams#live-values-on-every-node>). Facts that are written
  anyway need no actor: read them from a journal.
- **Data-rate shaping (ADR-0055)** — don't hand-roll batching/throttling between "samples arrive" and
  "database/UI consume": `Elarion.Buffering` (in `Elarion` core, BCL-only, no DI) ships
  `WriteBehindBuffer<T>` (`Add(item)`; flushes batches via your async delegate — naturally
  `ExecuteInsertAsync` or `ExecuteUpsertAsync` — on `MaxItems` or `FlushInterval`, whichever first; bounded drop-oldest,
  single-flight, `FlushAsync` + flush-on-dispose; pass `onFlushError` to observe dropped batches) and
  `KeyedConflater<TKey,TValue>` (`Post(key, value)` latest-wins; at most one emit per key per
  `MinInterval` via your delegate — naturally `IClientEventPublisher.PublishAsync`; leading emit
  immediate, trailing emit so a quiet key never ends stale; idle keys retire). Typical owner: the actor
  holds both as activation state and disposes them in `OnDeactivateAsync`. Loss-tolerant by contract —
  transactional data goes through handlers, with jobs or integration events for what follows, not these.
- Default is **non-reentrant** (one message start-to-finish; an actor→actor call cycle fails with a
  `TimeoutException` after ~30 s — that's the deadlock backstop, treat it as a design smell).
  `[Reentrant]` opts into Orleans-style interleaving at await points (never parallel); don't use
  `ConfigureAwait(false)` inside a reentrant actor, and never keep a scope or a `[FromServices]` parameter in a field: interleaved
  turns would share it, and a scope serves one flow at a time.
- Stateless parallelism never belongs in actors — that's handlers + `Task.WhenAll`, each send in a scope of its own
  (`IServiceScopeFactory`): a scope serves one flow at a time.

## Long-lived connections — device gateways and interactive clients

Server→client facts are **client events** (SSE; at-most-once hints, client re-queries), ordered outputs
are **streams**, client→server calls are operations. Reach for `Elarion.Connections` only when the
conversation itself is stateful or latency-interactive: a physical device holding a socket, live
collaborative input, or server→client RPC. The kernel (`AddElarionConnections()`) gives you the
node-local `IClientConnectionRegistry`, lifecycle observers, and a bridge that serves client-event
subscriptions over the connection with the exact same topic catalog + fail-closed auth as SSE.

The WebSocket endpoint means you write two things — an authenticator and a codec:

```csharp
public sealed class GatewayHandler(...) : WebSocketConnectionHandler {      // factory: one session per link
    public override async ValueTask<WebSocketConnectionAdmission> CreateSessionAsync(
        HttpContext context, CancellationToken ct) {
        if (...) return WebSocketConnectionAdmission.Refuse(StatusCodes.Status403Forbidden);  // or 401, 429 + a wait
        return new GatewaySession(...);
    }
}
public sealed class GatewaySession(...) : WebSocketConnectionSession {      // per-connection state lives here
    public override async ValueTask<ClientConnectionTicket?> AuthenticateAsync(
        WebSocketHandshakeContext handshake, CancellationToken ct) { ... }   // null = reject
    public override IClientConnectionProtocol CreateProtocol(WebSocketClientConnection c) =>
        new GatewayCodec(c, ...);                                            // parses frames, routes to the twin actor
}
// host: services.AddSingleton<GatewayHandler>(); app.UseWebSockets();
//       app.MapElarionConnectionSocket<GatewayHandler>("/gateway/ws");
```

Set `PrincipalId` to the device id — a device's parallel channels all register under it
(`registry.GetForPrincipal(deviceId)`), and a digital-twin **actor keyed by device id** serializes the
shared state across channels and user-triggered commands. Facts still travel as client events, even
over a connection; the sink (`SendAsync`/`InvokeAsync`) is for conversation traffic only.

To ask one connected client and wait for its answer, declare a **client call**,
`[ClientCall("mower.scan", Timeout = "15s")] record ScanForMowers(int Seconds) : IClientCall<FoundMowers>;`, inject
`IClientCalls` and `await calls.CallAsync(ClientCallTarget.Principal(id), new ScanForMowers(10), cancellationToken: ct)` (or
`ClientCallTarget.Connection(connectionId)` when the principal can have several). The answer is a `Result<FoundMowers>`;
the codes in `ClientCallErrorCodes` say whether the client can have acted (`client.call_failed`, `client.no_answer`) or did
nothing (the others). It is sent at most once and never kept; for something to do later use a client command. A command
handler that calls needs `[NoTransaction]`, or the call throws. Check the answer like a request, and put the permission on
the handler. In tests, `SimulatedClientConnection.InvokeResponder` answers. On several nodes set `Elarion:SeveralNodes`, on PostgreSQL,
or a client of another node is `client.not_connected`.

To tell one client to do something once, also when it is away now, declare a **client command**,
`[ClientCommand("kiosk.update", Expires = "12h")] record UpdateKiosk(string Version) : IClientCommand<KioskUpdated>;`, reference
`Elarion.ClientCommands` (PostgreSQL) and `await commands.SendAsync(principalId, new UpdateKiosk("4.2"), cancellationToken: ct)` with
`IClientCommands`. It is stored in the caller's transaction and always expires (two minutes unless set). Read the end with
`[ConsumeEvent] ClientCommandEnded` or `GetResultAsync<KioskUpdated>(id)`. The client's side is `IClientCommandInbox`: a codec runs
`await foreach (var command in inbox.WatchAsync(principalId, ct))` beside its reading loop, an operation calls `TakeAsync`, and both
report with `ReportAsync`; pass the id of the signed-in principal, never one from the message. It arrives at least once, so the client
remembers the last id with its outcome. One principal must be one program. In tests: `AddElarionInMemoryClientCommands()`. For
paired hardware use a device command. See
[Client commands](https://elarion.wimmesberger.dev/docs/capabilities/connections/client-commands).

Connections and streams end by themselves, on every node, when their sign-in no longer holds: a revoked app password, a
disabled service account, a blocked device, and with `AddElarionIdentity` a person who was locked out, deleted, lost a role or changed
the password. Never write a loop, a hub message or a poll for that. A flag of your own on the Identity user is a rule:
`AddElarionIdentitySignInCheck<TUser, TRole>((user, _) => …)`. For accounts of the
application's own, implement `ISignInCheck` (gets the principals of what is open, returns those that may sign in no longer, one
statement for all), register it with `AddElarionSignInCheck<T>()`, and call `ISignIns.ChangedAsync(userId, ct)` in the command
that closes an account or locks somebody out: a second instead of a minute. An endpoint of yours that keeps an answer open enters it with `IOpenSignIns.OpenAsync`. See
<https://elarion.wimmesberger.dev/docs/capabilities/open-sign-ins>.

End a connection with
`sink.CloseAsync(ClientConnectionCloseReason.Revoked)` (or `Requested`, `Replaced`) on any transport: no further message
is handled, and a client that does not answer is cut off after the close timeout. `OnClosedAsync` and
`OnDisconnectedAsync` receive a `ClientConnectionEnd`: `CloseReason`, `Failure`, or neither when the client left. For
devices, set `o.SingleConnectionPerPrincipal = true` on the endpoint: a device that reconnects replaces its dead connection;
and `o.KeepAliveInterval` with `o.KeepAliveTimeout`, so that a device without power is noticed. On every adapter a send beyond
`MaxPendingSends` throws `ClientConnectionSendQueueFullException`, and one nobody takes within `SendTimeout` ends the link.

Raw TCP devices use `Elarion.Connections` — same authenticator/codec seams over
`AddElarionTcpConnectionListener/Dialer<THandler>` (or `TcpConnectionEndpoints.Apply*` for
bindings-as-data), plus a required `Framer` because TCP has no message boundaries. What the adapter owns
so you don't: optional **TLS before framing** (`o.Tls = new TcpServerTlsOptions/TcpClientTlsOptions { … }`
— fresh BCL options per connection, fail-closed validation, no plaintext fallback), **late
authentication** (register the ticket anonymous, then `registry.PromoteAsync(connectionId, identity)` —
one-way, exactly once, authenticated tickets always need a `PrincipalId`; client-event subscriptions drop
so the peer resubscribes), **bounded backpressure** (`MaxPendingSends` admission throws
`ClientConnectionSendQueueFullException` at capacity; a completed send means the frame was physically written; FIFO by
admission order, so "reply, then follow-ups" is just admitting them in order from one codec/actor turn),
and **deterministic shutdown** (`ShutdownGracePeriod`, then abort — no leaked connection tasks). For
request/reply into the device, correlate with
`ConnectionPendingRequests.SendAndWaitAsync(key, sendCt => connection.SendBinaryAsync(frame, sendCt))` —
registration before send, withdrawal when the send fails. Dispatch decoded commands (each an `[Operation]`; a handler
that is no operation is refused) through a
per-connection `new ConnectionOperationInvoker(services, connection)` —
`invoker.InvokeAsync(decoded, ct)` infers both generic arguments when the request carries a self-typed
marker (`ICommand<TSelf, TResponse>`/`IQuery<TSelf, TResponse>`); marker-free requests use
`invoker.InvokeAsync<TRequest, TResponse>`, named traffic `invoker.InvokeNamedAsync(dispatcher, name,
request, ct)` (full pipeline per message; named routes need `OperationTransports.Connection`). Test codecs
socket-free with `InMemoryTcpLink`. High-rate connections (game-server tier) opt into the
**low-allocation profile** (ADR-0066), each piece independent: construct the invoker with
`new ConnectionOperationInvokerOptions { ScopeMode = ConnectionDispatchScopeMode.PerConnection }` (one
reused dispatch scope + cached chain; sequential dispatch; `await invoker.DisposeAsync()` on close;
transaction/idempotency pipelines warn — they assume per-message scoping), declare hot handlers
`[HandlerScope(ServiceScope.Singleton)]` (compile-time verified, ELSG011–013: all ctor deps provably
singleton, no scope-dependent pipeline features) and `[HandlerTelemetry(HandlerTelemetryMode.None)]`
(also on the module class or assembly, nearest wins), and serialize outbound payloads straight into the
framed buffer with `connection.SendBinaryAsync(state, static (s, output) => …, ct)` (identical
backpressure; custom `TcpMessageFramer`s implement `BeginMessage`/`CompleteMessage`). The full profile
dispatches at 0 B/op; inbound `OnBinaryAsync` memory is pooled and call-scoped on every adapter — copy
it if the codec defers work. Hot value-type requests use the explicit-generic `InvokeAsync` overload
(the marker overload boxes a struct request).

Don't hand-roll devices, pairing codes or device credentials — `Elarion.Devices` owns them (ADR-0269):
the reference alone registers the store on PostgreSQL (its tables come from its own migration
stream; `AddElarionPostgreSqlDevices(o => …)` sets options) and gives you `IDevices`, whose writes are part of the handler's unit of work. An operator's handler calls
`CreateAsync(new DeviceCreateOptions { Kind = "greenhouse.valve", Name = … })`, inserts the application's own row with
`created.Value.Id`, and `IssueCodeAsync(id)`; every call returns a `Result`. The device calls an anonymous, rate-limited
operation of yours that calls `PairAsync(new DevicePairingRequest { Code, Token, HardwareId })`. Let the device make the
token (32 random bytes, base64url) and store it before it sends it: the same request may then be repeated when the answer
was lost. `device.hardware_known` means the chip is already another device; the operator reads which one from
`Device.Refusal`, and a code with `AdoptKnownHardware` pairs it as that device. `BlockAsync`, `UnblockAsync`, `RetireAsync`,
`ReplaceTokenAsync` and `ImportAsync` (an existing fleet, by token hash) do the rest. In a handler `user.GetDeviceId()` and
`GetDeviceKind()` name the calling device; it has the roles `device` and `device:{kind}`. A device calls with
`Authorization: Bearer {deviceId}.{token}`: `AddAuthentication(DeviceAuthenticationDefaults.AuthenticationScheme)` with
`.AddElarionDevices(o => o.ForwardWithoutCredentialTo = …)` (`Elarion.Devices.AspNetCore`) signs it in on operations, uploads and
WebSocket upgrades alike, beside cookies and API tokens; rate-limit by `DeviceRateLimit.PartitionKey(context)`.
Blocking, retiring or pairing a device again ends its open connections and streams on every node; do not close them yourself.
Don't keep a "last seen", a status or an error log of a device in a table of yours, and write no timer that looks for silence
(ADR-0270): declare `[DeviceKind("greenhouse.valve", OfflineAfter = "3m")] class Valve : IDeviceKind<ValveStatus>;`, let your
operation call `ReportAsync(user.GetDeviceId()!, new DeviceReport { SoftwareVersion, Uptime, RestartReason, Status, Entries })`,
and read `Device.Presence`, `LastSeenAt`, `GetStatusAsync<ValveStatus>(id)` and `ListHistoryAsync(id)`. Consume
`DeviceWentOffline` and `DeviceCameBack` with `[ConsumeEvent]` to tell somebody. Every signed-in request is a contact; on a
WebSocket set `KeepAliveTimeout`, or a device that sends nothing counts as silent.
Keep no table of pending settings or instructions for devices, and send neither from a handler (ADR-0280). Settings: let the kind also
implement `IConfiguredBy<ValveSettingsSource>`, an `IDeviceConfigurationSource<ValveSettings>` that reads your rows, and call
`IDeviceConfigurations.ChangedAsync(deviceIds)` in the unit of work that changes them. Something to do once: declare
`[ClientCommand("water", Expires = "10m")] record Water(int Seconds) : IDeviceCommand<Valve, Watered>;`, call
`IDeviceCommands.SendAsync(id, new Water(30))`, which returns an id and does not wait, and consume `DeviceCommandEnded` or read
`GetResultAsync<Watered>(id)`. Send last in the unit of work, and to more than 5,000 devices in several. Arguments are stored in the clear, so a secret goes into the configuration. A
question somebody waits for is neither: declare a `[ClientCall]` and call `IDeviceCalls.CallAsync(id, new ReadValve(3))`, which answers
within seconds or fails with `client.not_connected`, and works only while the device holds a link. A device that polls gets
both from `TakeOpenWorkAsync` after its report; one that stays connected through `IDeviceLinks.OpenAsync(identity, target)`.
Write neither of these, nor a pairing or report operation, for new firmware: `app.UseWebSockets()` and
`app.MapElarionDeviceProtocol("/device")` (`Elarion.Devices.AspNetCore`) serve pairing, reports, configuration, commands and your
operations available over connections, by the published protocol
<https://elarion.wimmesberger.dev/docs/reference/device-protocol>. Add a rate limit to it. Call the services above from code of
your own only for firmware that already speaks something else. A device or a simulator in .NET is `DeviceClient`
(`Elarion.Devices.Client`): give it `OnConfiguration`, `OnCommand` and `OnCall` callbacks, then `RunAsync`.
Write no list, rename or block handlers and no device page for operators: the package's module `Devices` has `devices.list`, `.get`, `.history`,
`.kinds`, `.commands.list`, `.commands.cancel`, `.create`, `.rename`, `.assignKind`, `.issueCode`, `.revokeCodes`, `.block`, `.unblock` and `.retire`; grant
`ElarionPermissionSets.Devices.Read` or `.Operate`, and mount the module's page with
`...devices(rootRoute)` (`routes as devices` of `@swimmesberger/elarion-devices`, in the NuGet package). What you know about a kind, its
label, a panel with its status and command buttons, goes into `contribute(deviceKinds, …)`. The operations refuse devices;
`[RequirePolicy(DevicesModule.PeoplePolicy)]` does the same on an operation of yours.
New software for devices is `Elarion.Devices.Updates` (ADR-0281), not a command, a blob or a table of yours: `AddElarionDeviceUpdates(o =>
o.PublicKeys.Add(pem))`, a release the build signs with `openssl` and adds with `deviceUpdates.releases.add`, and a rollout an operator
starts (`IDeviceReleases`, `ElarionPermissionSets.DeviceUpdates.Operate`). The server never gets the private key. In .NET the device calls
`OnUpdate` on `DeviceClientOptions`. Mount the operators' page with `...deviceUpdates(rootRoute)` (`routes as deviceUpdates` of
`@swimmesberger/elarion-device-updates`, in the NuGet package). Read <https://elarion.wimmesberger.dev/docs/capabilities/device-updates> first.
Only a device that must not send
its secret (no TLS) gets a device key: set `AllowDeviceKeys`, reference `Elarion.DataProtection` and call
`AddElarionColumnProtection()` with a key ring that is kept (see below), pair with `DeviceCredentialKind.Key`, and check it in the socket
handshake with `HmacChallengeVerifier`. `AddElarionInMemoryDevices()` is for tests.

Whatever the application encrypts (secret settings, protected columns, the VAPID key, cookies) opens only with the Data Protection
key ring. On PostgreSQL reference `Elarion.DataProtection` and set a master key instead of calling `PersistKeysTo…`: the key
ring then lives encrypted in the database, and the one secret to keep is `Elarion__KeyRing__MasterKey`, made by
`dotnet run -- key-ring new-master-key`. Never invent, log or commit a master key, and never replace one to get past a refused start:
the message names the id of the one that fits. An application that had `PersistKeysTo…` keeps that call for one release, and
`SetApplicationName` for good. Read <https://elarion.wimmesberger.dev/docs/capabilities/key-ring> before changing a master key.

Don't hand-roll Basic auth for calendar apps or feed links — `Elarion.AppPasswords` owns app passwords (ADR-0111):
injecting `IAppPasswords` registers the store on PostgreSQL (its table comes from its own migration stream, its options from the section
`AppPasswords`); you write the own-account operations calling `IAppPasswords.CreateAsync(user.UserId, name, AppPasswordScope.Dav, ct)` (secret returned
once), `ListAsync` and `RevokeAsync`, and `AddAuthentication().AddElarionAppPasswordAuthentication()` with
`AddElarionIdentityAppPasswordPrincipals<TUser>()` or `o.Events.OnCreatePrincipal`. Name the scheme only on the DAV
routes, never as the default. An app with its own credential table keeps it behind `o.Events.OnVerifyCredential`.

Don't hand-roll API keys, a user for a machine or a second token table either. A script sends an API token
(`AppPasswordScope.Api(permissions)`) on `AddElarionApiTokenAuthentication()`. A machine gets a service account:
`IServiceAccounts.CreateAsync(new ServiceAccountDetails { Name, Roles, Permissions })`, then
`IAppPasswords.CreateAsync(AppPasswordOwner.ServiceAccount(id), …)`; grant permissions to its roles or give it its own, stop it with
`DisableAsync`, change it with `UpdateAsync` from the stored values (what is left out is reset), ask `user.IsServiceAccount()` in a handler. For administrators
name the module instead of writing handlers: `[assembly: OptInModules("AppPasswords")]` and `ElarionPermissionSets.AppPasswords.Read` or `Operate`
(nobody gives an account a right they do not hold), and mount its page with `...serviceAccounts(rootRoute)` (`routes as serviceAccounts` of
`@swimmesberger/elarion-app-passwords`, in the NuGet package). Replace a secret with `RotateAsync` (the old one works for
24 h; `Overlap = TimeSpan.Zero` after a leak), never by revoking and creating. Tools that cannot send Bearer:
`o.AcceptBasic = true` or `o.TokenHeaders.Add("X-Api-Key")`. A right that is no permission (a path pattern):
`AppPasswordScope.Application(name, argument)` with `o.AcceptScope(name, check)`. A protocol's own `401` challenge:
`o.Events.OnChallenge`. To record that an agent session or a build job acted for a person, name it when creating the app
password (`new AppPasswordCreateOptions { Holder = new AppPasswordHolder("agent-session", id) }`), read
`user.GetAppPasswordHolder()` in the handler and end it with `RevokeAllAsync(userId, holder)`; it grants nothing, and no
table of your own is needed. `ListAllAsync` and `RevokeAnyAsync` check no owner: administrators' handlers only.

Don't hand-roll a CalDAV server, a change log or an ICS feed endpoint — `Elarion.WebDav` publishes calendars
(ADR-0111): `AddElarionCalDav()` (options: the sections `WebDav` and `CalDav`; a source brings the store on PostgreSQL, whose tables
come from its own migration stream) and `app.MapElarionDav()`. Who sees which calendar is a query handler of an
`ICalDavSource<TSelf>` request (static `SourceName`), marked `[Operation(Transports = OperationTransports.None)]` because
a calendar app is a caller (without it the source answers `forbidden` and lists nothing; `[RequirePermission]`/resource
rules apply), registered with
`AddElarionCalDavSource<TQuery>()` in the module's `ConfigureServices`; the handler that changes the data calls
`ICalDavPublisher.PublishAsync(new CalDavAddress(source, key), calendarEvent, ct)` in its transaction (items need
`Timestamp`/`LastModified`). Feeds: an app password with `AppPasswordScope.CalendarFeed(address)`, URL from
`CalDavLinks.FeedUrl`. Syncing an external calendar: `CalDavClient.DiscoverAsync`/`SyncAsync(calendar, state)`; store the
returned state string and schedule the steps yourself.

Address books work the same way, in the same package (ADR-0113): `AddElarionCardDav()` and
`MapElarionDav()`; an `ICardDavSource<TSelf>` query handler, `[Operation(Transports = OperationTransports.None)]` as for
CalDAV, registered with `AddElarionCardDavSource<TQuery>()` decides
who sees which address book, and the handler that changes the data calls
`ICardDavPublisher.PublishAsync(new CardDavAddress(source, key), contact, ct)` (the `Contact` needs `Uid` and a name).
Apple clients use one address book per account: publish one per user for them, with groups (`ContactKind.Group`, `Members = [ContactMember.FromUid(uid)]`) for subsets. No feeds or client.
When which contacts a person sees depends on row rules that change without the contacts changing, don't publish one
book per viewer: register a live source, `AddElarionCardDavLiveSource<TQuery, TBooks>()`, whose scoped
`ICardDavLiveAddressBooks` lists (name, ETag) and returns `Contact`s (or the card's own property list) per request, with
the filter's `Allows` in the statement (CTag only, no sync token); an application with only live books registers no DAV store. Keep URLs of a replaced server with `PublishedAddressBookInfo.Segment` / `PublishedCalendarInfo.Segment`.

Don't hand-roll Web Push either — `Elarion.WebPush` owns notifying users whose app is **closed** (ADR-0076):
`AddElarionSqlWebPush(o => o.Subject = "mailto:…")` (on the SQL session; its tables come
from its migration stream, so nothing goes on the context), three `[Operation]`s delegating to `WebPushSubscriptionService` (subscribe, unsubscribe, public key — so your
pipeline applies) that `app.MapElarionWebPush()` binds over HTTP (or call them as operations), plus `AddElarionSettingsDataProtection()`
(the VAPID private key is protected at rest),
then `IWebPushQueue.EnqueueToUsersAsync(userIds, new WebPushMessage { Title, Body, Url, Tag }, ct)` in the command,
consumer or job that owns the trigger: it commits with the transaction, and each device is sent to and retried alone. Dead
subscriptions are cleaned up for you. `IWebPushSender` sends at once, for a "test notification" button; never call it in a
transaction. Browser side:
`@swimmesberger/elarion-webpush` (`pushAvailability()`, `enablePush(api)` straight from the click handler,
`refreshOnStart(api)`) and `registerWebPushHandlers(self)` from its `/sw` export in the service worker. Live
updates for users who have the app open stay client events.

The installable-app shell is `@swimmesberger/elarion-pwa` (ADR-0083), not a hand-written `public/sw.js`:
`registerShellRouter(self, { cacheName, serverPrefixes: [...ELARION_SERVER_PREFIXES, …], navigation })` from its `/sw`
export in the same worker as `registerWebPushHandlers` (`network-only` navigations for server-rendered pages with
personal data, `network-first` for an SPA shell), `registerServiceWorker('/sw.js')`, `createInstallPrompt()` at module
load, and `createUpdateWatcher({ currentVersion })` wired to the router's resolved navigations — it reloads into a new
deploy only on a path change with no dialog open or field focused, never on a foreground return. Behind an
authenticating proxy (Cloudflare Access, IAP, oauth2-proxy) pass `createSessionRenewal()`'s `fetch` to the generated
operation client and as `fetch` to the generated events client: an expired proxy session then renews with one
reload instead of failing as a CORS error — don't hand-roll an `X-Requested-With`/reload-on-401 wrapper.

To ship the built web application inside the host, also as one Native AOT executable, add `Elarion.AspNetCore.WebUi`
([embedded web UI](https://elarion.wimmesberger.dev/docs/capabilities/embedded-web-ui)): set
`<ElarionWebUiDirectory>../web/dist</ElarionWebUiDirectory>` in the host's project file, call `app.MapElarionWebUi();`,
and build the web application before the host. It compresses at build time and answers entity tags, caching headers and
the `index.html` fallback, so write no `UseStaticFiles`, `MapFallbackToFile` or compression plugin beside it. Add the
paths of your own non-Elarion endpoints to `options.ApiPaths`, and `.AllowAnonymous()` when a fallback policy asks for a
signed-in user. Its pages carry a content security policy (ADR-0273): a page that calls another origin needs
`options.ContentSecurityPolicy["connect-src"] = "'self' https://…"`, and inline scripts do not run. While you develop, keep
the Vite dev server and proxy the operations to the host.

## Rules that don't change

- **Errors are values, and a handler's own errors are in its type** (ADR-0170). Return `Result<T>`, or
  `Result<T, TError1, …>` (up to six) when the handler has errors of its own: each is a small **`sealed partial`** type
  marked `[DeclaredError("clients.not_found", ErrorKind.NotFound)]` (`ELRPC031` without `partial`, `ELRPC033` for a
  class without `sealed`), and the handler returns it
  directly (`return new ClientNotFound(query.Id);`). The schema and the TS client take the cases as the operation's
  errors with the case as typed `data`; a caller in process switches over the result, and a switch that misses a case
  does not build (`CS8509` for an expression, `ELRPC032` for a statement; ADR-0210). Never end such a switch in a
  catch-all that throws (`default: throw …;`, `_ => throw …`): `ELRPC032` reports it, because it would hide the next
  error the handler declares. Name every case, and throw behind a statement if the compiler asks for it. An
  application decorator is closed over the handler's own result: constrain it to `IResultError`, or
  `IValueResult<TResponse, Order>` to rebuild a value, and never test `response is Result<T>` in its body. `AppError.Validation /
  NotFound / Conflict / Forbidden / Unauthorized / BusinessRule / RateLimited / Internal` stays the open case, for what the handler
  does not own. Exceptions are for bugs; every transport translates `AppError` itself. `[ProducesError]` declares
  only what a case cannot: an error the handler forwards by code from a service (`paging.sort_key_unknown`,
  `settings.pinned`), on the handler, and a failure a decorator adds, on the decorator. Never on a module or the
  assembly (`ELRPC022`). A decision is `[RequiresDecision]`, not a case.
- **Validation is two-tier.** Standard `System.ComponentModel.DataAnnotations` on the request DTO
  (enforced at runtime *and* exported to OpenAPI, the operation schema and Zod). Cross-field, async, or DB
  checks belong in the handler, inside its transaction. No FluentValidation, no pre-handler async
  validator — on .NET 11 that includes `AsyncValidationAttribute` and `IAsyncValidatableObject`: they run in
  Elarion's validation decorator, before the transaction, so a uniqueness or existence check there is a race
  (`ELVAL003`).
- **A host is one node unless `Elarion:SeveralNodes` is `true`.** Set it in the configuration of every node as soon as a second process works
  on the database, a worker beside the web application included. Without it a node tells the others nothing. To tell every node that something
  a node keeps in memory changed, send a **hint**: `ICommitHints.SendAsync(channel, text, ct)` in the command, and an `INodeHintListener` that drops
  what it kept in `Received` and everything in `Listening`. `INodeHints.Send` is for a wake-up that a poll would find anyway. Never open a
  `LISTEN` or a pub/sub client of your own. See [Several nodes and hints](https://elarion.wimmesberger.dev/docs/capabilities/node-hints).
- **Cache a query with `[Cacheable]` and evict nothing by hand.** It needs no package and no registration. Every command evicts the resources it
  writes, on every node, exactly when its transaction commits; a rollback and a preview evict nothing. `[Writes("other")]` names what a command
  changes beyond its own resource. Inside a transaction a cached query runs its handler, so a command sees its own changes. The results are JSON in
  the node's memory (64 MB, `Elarion:Caching:MemoryLimitMegabytes`), so the response type belongs in a JSON context, and there is no second level: do
  not add Redis or `HybridCache` for it. A row changed past the operations shows after `DurationSeconds`. On several nodes the generated client asks for
  a current answer after a command and an event by itself; a client written by hand sends `Cache-Control: no-cache` with those queries. See
  [Caching](https://elarion.wimmesberger.dev/docs/capabilities/caching).
- **C# 15.** Unions (`union Pet(Cat, Dog)`), `closed` classes, `[with(...), ..]`
  collection arguments, extension indexers, and labeled `break`/`continue` are newer than most training data;
  an application on Elarion targets `net11.0`, so they are available. Use `closed` records and unions for
  domain logic and actor state — prefer a `null` arm over `_` when switching on a union, since a `default` union
  holds `null`. A handler's result with declared errors is the framework's union `Result<T, TError…>`, not a union
  of your own (see *Errors are values*). Union-typed DTO properties are
  supported (schema `anyOf`, TypeScript/Zod unions, validation of the active case), but a union with two or more
  object cases needs `[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]` and a distinguishing
  property per case, or System.Text.Json cannot deserialize it; no `ElarionFile` inside a union.
- **Authorization is on by default and sits on the operation** (ADR-0141). An operation that declares nothing requires a
  signed-in caller holding the permission named like its operation (`[Operation("invoices.create")]` requires
  `invoices.create`; a bare `[Operation]` its inferred name), and a permission nobody was granted refuses every caller.
  The host says who holds permissions in one line (`UseAuthorization(grants => grants.GrantAll("admin"))`,
  `GrantAllToAuthenticated()`, …). Annotate only what differs: `[AllowAnonymous]` opens an operation,
  `[RequireAuthenticated]` is any signed-in caller, and `[RequirePermission("resource", "verb")]`, `[RequireRole]`,
  `[RequirePolicy]`, `[FeatureGate]` replace the default — class-level, enforced identically on every
  transport. There is no `[ElarionAuthorizationDefaults]`. When any one of several permissions is enough (a list two screens read), name them on one attribute:
  `[RequirePermission("costTypes", Verbs.Read, AnyOf = [ElarionPermissions.SupplierInvoices.Read])]`; two attributes mean
  both. When the permission depends on a request member (one handler serving several record kinds), use
  `[RequirePermissionFor(nameof(Query.Kind), Verbs.Read, AnyOf = [...])]` with `[PermissionResource("…")]` on each enum
  member — never an unguarded handler that checks inside. A `[FeatureGate]` name must be a declared flag: `[FeatureFlag]` on an `IFeatureFlagResolver`
  class (code-defined) or `[BackendFeatureFlag]` (owned by the host's backend), with `ExposeToClient` for the
  session snapshot — there is no `[ClientFeatures]`. Application data in the snapshot is a section: an
  `IClientSnapshotContributor<TSection>` with a static `SectionName`, registered with
  `AddElarionClientSnapshotContributor<TContributor, TSection>(resolver)` and read with the typed
  `capabilities.getSection('name')` of the generated client. ASP.NET `[Authorize]`/policies are host-level extras (middleware or
  `ConfigureEndpointGroup`), never the business gate. A cross-cutting rule that keys off a handler marker is an
  `IGlobalAuthorizationRule` reading `context.GetHandlerAttribute<T>()`, not an app decorator.
- **Who may call is checked at the entry only** (ADR-0245). The operation permission, every `[Require*]` but
  `[RequireResource]`, the global rules and an API token's permission ceiling are evaluated when a caller reaches the
  operation, never when the application sends a handler in process (from an admitted operation, a job, a consumer, a
  workflow, a timer). So a `[RequireRole]` on an inner handler does not stop the callers of an outer operation: put it on
  the operation they reach, or check `IPermissionChecker` in the handler. `[RequireResource]` holds on every call, against
  the scope's user; work without a user (jobs, consumers, schedules, workflows) is refused by it, and beside
  `[AllowAnonymous]` it is `ELAUTH020`. A transport is always a caller's entry: code that dispatches by name or through
  `OperationInvoker` resolves the way in and is checked as a caller wherever it runs; to act as the application, send
  with `IHandlerSender`.
- **The pipeline is fixed; decorators pick a slot.** The framework's stages (authorization, validation,
  idempotency, the transaction stage, …) need no declaration — there is no `[DecoratorList]`, no pipeline attribute and
  no `[assembly: DefaultPipeline]`, and you never list `TransactionDecorator`. An application decorator is an open
  generic `IHandler<,>` marked `[HandlerDecorator(PipelineSlot.Outer | Admitted | Inner)]`: it wraps every handler of its
  module (or of its assembly, outside a module), narrowed by generic constraints and `AppliesTo(HandlerMetadata)`.
  `HostWide = true`, only in the host assembly and without generic constraints, wraps the handlers of referenced
  assemblies too. A decorator of a referenced library is not picked up; compose it inside one of yours.
- **Row visibility is declared once.** `[ResourceFilter<T>]` (with `BypassPermission` for admins — it lifts owner and
  sharing rules, never the tenant scope) filters lists;
  data that belongs to a record (notes, files) splices its owner's `Allows` in an `Allow` method; extra rules are
  static members of the filter class named in `Allow` (grants) and `Require` (scopes, which a bypass does not lift):
  `static SqlStatement Name(SqlResourceRequest<T> request)`; a hidden record's point check is
  `[RequireResource(..., DenyAs = ResourceDenial.NotFound)]` — never a hand-copied visibility predicate per table.
  Over a `[SqlRecord]` the same attribute gives a predicate: splice
  `ContactAccess.Allows(user, ResourceOperation.Read)` into every list statement (nothing adds it for you); the point
  check of `[RequireResource]` is registered with the module. Who may see a row is
  `ContactAccess.AllowsPrincipal(principals, "u.id", operation)`, for a filter without those two and `TenantProperty`.
- **The UI reads requirements from the contract.** The schema exports each method's `requires`, `readOnly` and
  `[ClientTag]` hints; gate actions with `canCall(rpcMethodInfo[method], capabilities)` instead of repeating
  permission names at call sites (pass `{ params }` for a member-scoped permission).
- **Values the client needs are declared, never copied** (ADR-0100). Show limits from `rpcLimits` or, by member path,
  `rpcLimitsOf(method, path)` (it mirrors the DataAnnotations, pattern and not-blank included); declare an upload's size and types with `[UploadLimits]` on the `UploadedFile` member (the pipeline
  enforces them, the client checks before uploading); declare the largest whole request body with
  `[RequestLimits(MaxBytes = …)]` on the handler (HTTP answers `413` before it runs), not in a host endpoint hook; declare a list's quick filters as `[RequestPreset]` static
  readonly fields of the handler and count with the same field; export shared values with `[ClientConstants]` on a
  static class of the module. Never hand-write `UPLOAD_LIMIT = 50` in the frontend.
- **How often a caller may call is declared on the operation.** `[RateLimit("pairing")]` on the handler and
  `builder.Services.AddElarionRateLimit("pairing", permits: 10, window: TimeSpan.FromMinutes(1))` in the host (package
  `Elarion.RateLimiting`). It holds on every transport with one count, per user, device or network address, and answers
  `rate_limited`. Put it on every anonymous operation that checks a code or a password. Never use ASP.NET Core's
  `RequireRateLimiting` for one operation: it does not see connections, MCP or agents. For a limit by a value of the request,
  count in the handler and return `AppError.RateLimited(message, retryAfter)`. Several nodes count apart unless the policy gets a
  limiter that shares its count (<https://elarion.wimmesberger.dev/docs/capabilities/rate-limiting>).
- **Unexpected exceptions are the framework's.** Every transport catches them outside all decorators and answers
  `code: "internal"` with a support `reference`; word it with `ConfigureElarionUnexpectedErrors`, never with an
  exception decorator or `IExceptionHandler`. "Not blank" is `[Required]` on the string (exported as a not-blank
  pattern), not a custom attribute.
- **Inject the session, nothing in between.** `ISqlSession` with `[SqlRecord]` types is the way to data. No
  repository layer. Commands already run in a framework transaction — don't open your own. When a rule needs a lock,
  find the row with a mode, `db.FindAsync(Order.ByKey(id), RowLockMode…, ct)`, or take
  `db.AdvisoryLockAsync(scope, key, ct)` inside that transaction,
  never hand-written `FOR UPDATE`/`pg_advisory_xact_lock` SQL (one key scheme, `elarion.` scopes reserved). Always
  write the mode (`NoKeyUpdate` before changing the row, `Update` before deleting it); the locks work on PostgreSQL
  and SQLite.
- **EF Core is an adapter, for an application that has a `DbContext`.** It has a closed list of features and gets no new
  ones: <https://elarion.wimmesberger.dev/docs/capabilities/entity-framework>. Write new tables on the session, and move
  the old ones by <https://elarion.wimmesberger.dev/docs/capabilities/moving-from-ef-core>. Until then handlers inject the
  concrete context (no `IAppDbContext`), registered with `UseDbContext`, never with `AddDbContext` or a pool; entities pair
  an `IEntityTypeConfiguration<T>` marked `[EntityConfiguration]` with `[GenerateDbSets]` on the context, and
  `OnModelCreating` calls the generated `ConfigureElarion(modelBuilder)`. A context begins no transaction of its own, and
  a statement of the session does not see its unsaved changes: call `SaveChangesAsync` first. Hold a row with
  `context.LockRowAsync<TEntity>(id, RowLockMode…)`; row rules there are `IQueryAuthorizer<T>`s made with
  `QueryAuthorizers`.
- **A command that must not run beside another says so.** One that reads to keep a rule (the next number from a count, no
  overlap) or checks before it
  inserts declares what excludes it instead of locking by hand: `[Exclusive("settlement", nameof(Command.SettlementId))]`
  on the handler (several members are several keys; no member is one constant key). Commands with the same scope and
  key run one after another, the lock is taken before the handler runs, and a wait past the lock timeout answers
  `concurrency.locked`. Never `[Exclusive]` or a lock in a query or a `[NoTransaction]` handler (`ELTX004`, `ELTX009`).
  Don't catch `DbUpdateConcurrencyException`, a serialization failure, a deadlock or a lock timeout, and write no
  translator for them: the framework answers a command that lost to a concurrent one with a `Conflict` coded
  `concurrency.conflict` (reload first), `concurrency.contended` or `concurrency.locked` (send again), already in
  the command's declared errors. A serialization failure or deadlock first runs the whole command again (three runs
  by default), so never call another system (HTTP, mail) inside the transaction — use after-commit work or an
  integration event, or declare `[Transaction(Retries = 0)]`. Isolation level, lock timeout (five seconds by default)
  and runs are declared with `[Transaction(IsolationLevel.Serializable, LockTimeout = "2s", Retries = 5)]` on the
  outermost command; `[TransactionIsolation]` no longer exists.
- **One unit of work per request: the SQL session.** Name the database once in the composition entry
  (`UsePostgreSql`, `UseSqlite`). When a `[NoTransaction]` handler or a job needs its own transaction, begin it on the
  injected `IUnitOfWork`; when a job walks a list and each row needs its own, call
  `unitOfWork.RunEachInTransactionAsync(ids, work, logger, ct)`, not a loop of your own.
- **ASP.NET Core Identity needs no EF Core.** Declare `[SqlRecord("users")] public sealed partial class
  ApplicationUser : IdentityUser<Guid>` with `[SqlKey] public override Guid Id { get; set; }` (the role likewise on `roles`), and call
  `services.AddElarionIdentity<ApplicationUser, ApplicationRole>().AddElarionPostgreSqlStores<ApplicationUser, ApplicationRole, Guid>()`
  (`Elarion.Identity`). Its migration stream creates the tables; a property of yours is a column you add in a migration.
  `UserManager.Users` is not supported: query the record. A handler that signs in answers a wrong password with a successful
  `Result`, because a failed one rolls the lockout count back.
- **A store registers itself where you use it. Do not add a call for it.** A reference makes a package's default available;
  an attribute (`[Idempotent]`, `[Auditable]`, `[Job]`, a declared setting, a filter with `Shared = true`) or a constructor
  parameter (`IJobs`, `IQueue<T>`, `ISettingsManager`, `IAppPasswords`, `IDevices`) in a module, a kernel service or the host's
  project registers its store, tables and worker (ADR-0306). A minimal API, a middleware or a service asked for by name is not
  seen: state it with `elarion.DeclareUse(ElarionCapability.Jobs)` inside `builder.AddElarion(…)`. The package's own method is for
  its options (`AddElarionPostgreSqlAuditing(o => …)`), in either order; a section of the configuration wins over code. Host
  calls remain for Web Push (`AddElarionSqlWebPush(…)`), the DAV protocols, the PostgreSQL blob stores
  (`AddElarionPostgreSqlBlobLifecycle()`, `AddElarionPostgreSqlStagedUploads()`), role leases and Identity.
- **The framework's stores are written on the SQL session and are not in your model.** They name no context, work with or
  without EF Core, and bring their tables as migration streams of their own (ADR-0145): register `AddElarionMigrations()`
  before `AddElarion`, and map nothing of theirs on the context. Settings and Web Push run on
  PostgreSQL or SQLite, the others on PostgreSQL. A handler adds the changed fields to the audit record with
  `IAuditScope.AddChange`.
- **A history of a record reads the audit trail through `IAuditTrailReader`,** never from `elarion_audit_log`:
  `trail.ListAsync(new AuditTrailFilter { Resource = "invoices", ResourceId = id }, query, ct)` with a query that is an
  `IKeysetPageRequest`. It checks no permission, so the handler has its own. It reads the trail of the store it is called in. For people who operate the
  application, name the module instead of writing handlers: `[assembly: OptInModules("AuditTrail")]` and
  `ElarionPermissionSets.AuditTrail.Read`, and its page with `...auditTrail(rootRoute)` (`routes as auditTrail` of
  `@swimmesberger/elarion-audit-trail`, in the NuGet package).
  Name your records, operations and fields for it with the labels `audit.resource.invoices`, `audit.action.invoices.send` and
  `audit.field.Invoice.TotalCents`.
- **A value an administrator changes while the application runs is a setting, not a table and a form.** Declare it in a
  `[SettingDefinitions]` class of the module with a `Description` and its limits as validation attributes (`[Setting("mail:retries",
  Default = 5, Description = "…")]`, `[Range(0, 20)]`), and name the module that operates all of them:
  `[assembly: OptInModules("Settings")]` and `ElarionPermissionSets.Settings.Read` or `Operate`. Mount its
  page with `...settings(rootRoute)` (`routes as settings` of `@swimmesberger/elarion-settings`, in the NuGet package) and name the
  settings for it with the labels `settings.mail:retries.label` and `settings.mail:smtp.host.label`. Write an
  operation of your own only for a change that does more than store a value, and mark that setting `OperatorEditable = false`.
- **On the SQL tier (`Elarion.Sql`), load and save a row by its key, not by hand-written SQL.** Mark the key
  `[SqlKey]` and give a row that is loaded, changed and saved whole a `[SqlVersion]`; then
  `db.FindAsync(Order.ByKey(id), ct)`, `db.UpdateAsync(order with { … }, ct)` (a `Result<T>` — return a
  `concurrency.conflict` or not-found as it is) and `db.UpdateAsync(Order.ByKey(id), Order.Set.Status(s))` replace
  the statements. Carry the version a screen showed in the command and pass it to `FindAsync(key, version, ct)`. A
  record without a version has `OverwriteAsync`/`UpsertAsync`, not `UpdateAsync(row)`. Other predicates, joins and
  set-based updates are SQL you write (below). To hold a row while changing it, find it with a mode,
  `db.FindAsync(Order.ByKey(id), RowLockMode.NoKeyUpdate, ct)`; for a key no row holds, `db.AdvisoryLockAsync(scope,
  key, ct)` — never `FOR UPDATE` written into a statement.
- **On the SQL tier, declare a query whose text is fixed; interpolate only a shape that varies.** Next to the handler
  that runs it (never a repository), on a `static partial` method of the `partial` class:
  `[SqlQuery("SELECT id, name FROM clients WHERE owner_id = @ownerId ORDER BY name")] private static partial
  SqlQuery<List<Client>> OfOwner(string ownerId);`, run with `await db.RunAsync(OfOwner(user.UserId), ct)`. The method
  takes the values alone, never the session or a `CancellationToken`, and sends nothing by itself (`ELSQL079` when it is
  called and not run). Each `@name` binds the parameter of that name. What it answers follows what the statement returns: rows as `List<T>`, `T` (exactly
  one) or `T?` (one or none) of a SQL record, a single value (`SqlQuery<long>` over `SELECT count(*)`, `SqlQuery<OrderId>` over
  `INSERT … RETURNING id`) or the handler's own response type, read by column name; the rows changed as `int`; or no
  result (`SqlQuery`). Don't write a SQL record only to copy it into a response. The build checks the text and the answer
  against the snapshot like any statement (`ELSQL069`–`ELSQL078`). An
  optional filter is declared too, as `(@author IS NULL OR author = @author)` with a nullable parameter: the generator
  writes one text per combination, each planned with its index; don't interpolate it, and don't write it another way.
  On PostgreSQL a list of values is declared as well: take `IReadOnlyList<OrderId> ids` and write `id = ANY(@ids)`
  (`<> ALL(@ids)` to exclude, `unnest(@ids, @names)` to write rows), never `IN (@ids)` (`ELSQL078`) and without
  `SqlArray.Of`, which is for interpolated statements; a nullable collection makes an optional filter.
  Write the columns out; there is no `{T.Select}` in a declared query. Interpolate (`db.QueryAsync<T>($"… {value}")`)
  an `IN` list on SQLite, a sort a request names, filters over more than five parameters, or a stream.
- **On the SQL tier, answer a unique violation as a declared error, never by catching the exception.** Map the
  constraint or unique index on the record, `[SqlUnique("ux_clients_email", typeof(ClientEmailTaken))]`, where
  `ClientEmailTaken` is a `[DeclaredError]` whose members are named like the record's properties; then
  `db.InsertAsync(row, ct)` (and `UpsertAsync`, `UpdateAsync(row)`, `OverwriteAsync(row)`) answers
  `Result<Client, ClientEmailTaken>` and the handler returns it. On SQLite declare the index with
  `CREATE UNIQUE INDEX name`. To insert a row unless its key exists, `db.InsertOrGetAsync(row, ct)` answers the row as
  stored and whether it was inserted.
- **On the SQL tier, write many rows with `db.CopyInAsync(rows, ct)`, not a loop of inserts.** It is one binary
  `COPY` on PostgreSQL inside the unit of work (the batched insert on SQLite), written by the generator under
  `[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]`; keep the schema snapshot current so each value goes out
  with its column's type. A violation fails the whole copy, so copy rows that cannot conflict. When some are stored
  already, `db.UpsertManyAsync(rows, ct)` inserts or updates by `[SqlKey]` in one statement and refuses a key given
  twice; `db.UpsertManyAsync(rows, $"ON CONFLICT (…) DO UPDATE SET …", ct)` matches on other columns or sets chosen ones
  (PostgreSQL), and `InsertManyAsync(rows, " ON CONFLICT DO NOTHING", ct)` keeps the stored rows. Don't use
  `InsertManyAsync` with a `DO UPDATE` suffix for many rows: it runs one insert per row. Both `CopyInAsync` and
  `UpsertManyAsync` take an `IAsyncEnumerable<T>` as well: stream an upload instead of collecting it.
- **On the SQL tier, move rows from a query into a record's table with an insert from a query, not a hand-written
  `INSERT … SELECT`.** `db.InsertFromAsync<StockLevel>($"SELECT sku, quantity FROM {ImportLine.Table} WHERE import_id = {id}", ct)`
  matches columns by name and writes the current tenant; `InsertMissingFromAsync` keeps a stored key's row,
  `UpsertFromAsync` updates it, `InsertFromReturningAsync` answers the rows. For a large import, copy chunks into an import
  table and publish it with one such call
  ([Insert from a query](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#insert-from-a-query)).
- **On the SQL tier, read a large result with `db.QueryUnbufferedAsync<T>` when you only read, and with
  `db.QueryBatchesAsync<T>` when you also write.** The second hands out lists of 10,000 rows inside the unit of work, and
  the session can write between two of them; it is PostgreSQL only
  ([Read in batches](https://elarion.wimmesberger.dev/docs/capabilities/sql-mapping#read-in-batches)).
- **On the SQL tier, send unrelated statements together with a statement batch.** Two or more statements that do not need
  each other's answers go into `var batch = db.CreateBatch();`: `var open = batch.Query<Order>($"…");`,
  `var total = batch.QueryValue<long>($"…");`, `batch.Execute($"…");`, then `await batch.RunAsync(ct);` and only then
  `open.Value`, `total.Value`. The methods are the session's without `Async`; there is no generated key statement and no
  `InsertAsync`. A declared query joins with `var latest = batch.Add(LatestOrders(id));`; an array
  passed to it is not copied, so pass `ids.ToArray()` if it changes before the run. The batch joins the unit of work, and is all or nothing outside
  one; `batch.Failed` names the statement that failed. Not for a statement that needs an earlier answer, nor for many
  rows. An offset page does this by itself. A batch that is never run does nothing (`ELSQL079`).
- **On the SQL tier, write a selection with one call, never a loop of key statements.** `db.DeleteManyAsync(keys, ct)`,
  `db.UpdateManyAsync(keys, Order.Set.Status(…))`, `db.OverwriteManyAsync(rows, ct)`, and for a versioned record
  `db.UpdateManyAsync(rows, ct)`, which writes all rows at their versions or none and answers `concurrency.conflict`
  with `StaleRowsData` (the positions of the changed and missing rows) for the handler to return.
- **On the SQL tier, load related rows by keys, never one query per parent.** Several rows by key:
  `db.FindManyAsync(Order.ByKeys(ids), ct)`, and with a `RowLockMode` to lock a set (in key order, so never lock
  rows one by one in request order). For children, put `[SqlForeignKey(typeof(Order))]` on the child's column of the
  parent key (same type as the parent's key; a strongly typed id stays that id), then
  `var lines = await db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders, ct)` and read `lines.Of(order)`. A
  hand-written child query (another filter or order) groups with `OrderLine.ForeignKeys.Order.Group(rows)`. Do not
  add navigation properties or a `ToLookup` of your own.
- **On the SQL tier, delete softly by moving the row to an archive table, never with a flag.** Put
  `[SqlArchive]` (optionally `RetentionDays = n`) on the keyed record, create `orders_archive` in the same script as
  `orders` (on PostgreSQL `CREATE TABLE orders_archive (LIKE orders, archived_at timestamptz NOT NULL, archived_by
  text NULL)`) and run `db snapshot`. A handler calls `db.ArchiveAsync(Order.ByKey(id), SqlArchiveStamp.Of(time,
  currentUser), ct)` (or `ArchiveAsync(order, stamp)` to compare the version) and `db.RestoreAsync(Order.ByKey(id))`;
  it archives the children first, itself, with `db.ArchiveWhereAsync<OrderLine>($"order_id = {id}", stamp, ct)`.
  Queries of the live table need no predicate; a list of deleted rows queries `OrderArchived.Table`. A job with a
  `[Schedule]` calls `OrderArchived.PurgeExpiredAsync(db, now)`. A migration that changes `orders` changes `orders_archive` too.
- **Add tenancy only when one instance serves several tenants.** Most applications run an instance per tenant: each
  deployment has its own database, the code knows no tenant, and nothing of the next rule applies. Ask before you add the
  package `Elarion.Tenancy` ([both models](https://elarion.wimmesberger.dev/docs/capabilities/multi-tenancy)).
- **With several tenants in one instance, each has a store of its own; never add a tenant column.** Name the database with
  `UseTenantStores(PostgreSqlTenantStores.On(…))` or `UseTenantStores(SqliteTenantStores.In(…))` in place of `UsePostgreSql` or
  `UseSqlite`. Handlers, tables and statements name no tenant: `ISqlSession` is the store of the caller's tenant, and a statement in none
  throws. Data of the whole application goes through `ISqlOwnStoreSession`, with a migration stream of `Store = MigrationStore.Own`. Work for
  every tenant is a scheduled job, which runs in each by itself, or a `[OwnStore]` job that hands a command out with
  `ITenantJobs.EnqueueInEachAsync`; there is no SQL across tenants. A client event about a tenant's data is `[PerStore]`, published with
  `ClientEventScope.InStore(StoreScope.In(services))`. Accounts are in the tenants' stores, so a request says which one it is for:
  `AddElarionTenantOfRequest(TenantOfRequest.Subdomain("example.com"))` and `app.UseElarionTenants()` before `UseAuthentication`. Give the
  people who run the application `TenancyPermissions.WholeApplication` by name (`GrantAll` does not include it, and never give it to people of
  a tenant); without it a call in no tenant is refused with a code such as `jobs.store_required`. They manage the tenants with
  `[assembly: OptInModules("Tenants")]`, `ElarionPermissionSets.Tenants.Operate` and the page `...tenants(rootRoute)` (`routes as tenants` of
  `@swimmesberger/elarion-tenancy`, in the NuGet package). An EF Core context has one database and does not go with it.
- **On the SQL tier, page a list with the session, never with `ORDER BY`/`LIMIT`/`OFFSET` written by hand.** The
  request implements `IOffsetPageRequest` or `IKeysetPageRequest`; declare one `private static readonly
  SqlSortMap<Order>` built from the generated columns (`SqlSortMap<Order>.CreateBuilder("createdAt",
  Order.SortBy.CreatedAt, SortDirection.Descending).ThenBy(Order.SortBy.Id, SortDirection.Descending)…Build()`, ending
  every key's tiebreakers with the key), and return `await db.QueryOffsetPageAsync<Order>($"{Order.Select} WHERE …",
  query, Sort, maxSize: 100, ct)` or `QueryKeysetPageAsync` with the same statement. Put `[ProducesError(
  PagingErrorCodes.SortKeyUnknown, ErrorKind.Validation)]` on the class and `if (Sort.Validate(query.Sort) is { } bad)
  return bad;` first; answer a `MalformedCursorException` of a keyset page as a validation error. A nullable column has
  no `SortBy` member: select `coalesce(…)` into a record of its own. A generic page response needs a line in the
  module's JSON context (`ELRPC016`). Write the statement in the call as an interpolated string, so that it is
  described in the snapshot and checked at build time; a hand-written order over a nullable column outside a page
  passes `SqlNullOrder.First` or `Last` to `SqlOrderBy`, so both databases agree where NULLs go.
- **The migration script is the schema's truth; the snapshot follows it.** The host calls
  `if (await builder.RunElarionCommandAsync(args) is { } exitCode) return exitCode;` before `Build()`. A schema
  change is `dotnet run -- migration add <Name>`, the SQL, then `dotnet run -- db snapshot`, and the script and
  `elarion-sql-schema.json` are committed together; only then does a record use the new column. Never edit the
  snapshot by hand or write it from your own database. A `[SqlRecord]` that only mirrors a table is
  `[SqlRecord("t", FromSchema = true)] public sealed partial record T;`; declare a property only to change its type
  (an enum, a converter, `[SqlJson]` for `jsonb`) or its name. A projection of a joined read is a row record from a
  statement: `[SqlRecord(FromStatement = nameof(Query))] public sealed partial record Row { public static SqlStatement
  Query(Id id) => new($"SELECT … LEFT JOIN … WHERE x = {id}"); }`, read with `QueryAsync<Row>(Row.Query(id), ct)`;
  build, run `db snapshot`, and only then use its generated properties (`ELSQL064` until then). An `ELSQL021`–`ELSQL026` error is drift: fix the
  record or write a script, never suppress it. `ELSQL027` means the snapshot is stale: run `db snapshot`. CI runs
  `db status` against the migrated database.
- **Test what concurrent commands get.** Reference `Elarion.Testing` in the test project and, against a real
  database, `await ConcurrentCalls.SendAsync(host.Services, command, count: 8)`; assert that one result succeeds and
  the others are `concurrency.conflict`. A test that sends one request at a time proves nothing about races.
- **Test the published host as a process.** `ElarionHostProcess.Start(…)` (`Elarion.Testing`) starts the executable on a port
  of its own; `WaitForHealthAsync`, `Client.CallOperationAsync(name, input)`, `RunCommandAsync(["health"])` and `Log` do the
  rest, `TestIdentityProxy` signs people in for a host with proxy identity, and `PostgreSqlTestRelay`
  (`Elarion.Testing.PostgreSql`) cuts or freezes its database. Keep it to what only the executable shows; handlers are
  tested through the fixture.
- **Test against the application's database, through the fixture.** Reference `Elarion.Testing` (and
  `Elarion.Testing.PostgreSql` for PostgreSQL) in the test project, subclass `ElarionTestFixture` once per
  application, start the real host in `StartHostAsync` with `database.ConnectionString` (or `database.Redirect(services)`
  for a host built by hand), and share it as a class fixture. Run handlers in `await host.BeginScopeAsync(user)`, which
  rolls back: `scope.SendAsync` sends as a caller, so an operation checks `user`; a handler that is no operation (a
  job's, a consumer, a step) goes through `scope.SendAsApplicationAsync`, or it answers `forbidden`; a test that sends HTTP requests or waits for a background service calls `await host.ResetAsync()` first.
  Skip on `host.UnavailableReason`. Never write a container fixture, an in-memory database or a hand-rolled cleanup.
- **Required data is a plan step, seed data is not.** Rows the application cannot run without (roles, a first admin,
  reference data) are an `R__` script or an `IRequiredData` (`AddRequiredData<T>()`, bump `Revision` when the rows
  change), written to run again. Demo data is an `ISeedData` (`AddSeedData<T>()`), loaded by `dotnet run -- db seed`.
  Never seed in a start hook.
- **References between records stay in the database.** Modules that share the application's schema (no `Schema` on
  `[AppModule]`) keep a real foreign key from data owned by one module (notes, files) to another module's record,
  removed by `ON DELETE CASCADE`; a module with a schema of its own is referenced by ID, read through its read surface
  and announces deletions with an integration event. For data attached to
  several kinds of records, use an exclusive arc (one nullable FK per kind plus `CHECK (num_nonnulls(...) = 1)`) or a
  shared identity table, never an `(OwnerKind, OwnerId)` pair cleaned up in application code.
- **In-process calls are typed.** Inject `IHandler<TReq, Result<TRes>>` (or `IHandlerSender`) so a
  rename is a compile error; never dispatch by string name. For a handler with declared errors, inject its own result
  type (`IHandler<TReq, Result<TRes, ClientNotFound>>`) to get the case the handler returned and switch over it; the
  type must be exactly the handler's (`ELRPC034` otherwise, since no other is registered). A request declared with a self-typed marker
  (`Query : IQuery<Query, Response>`) gets fully inferred dispatch — `sender.SendAsync(new Query(id), ct)`
  with no generic arguments, and so does a plain `ICommand` that answers nothing (`IHandler<Command>`), which answers a
  `Result`. A plain `ICommand` whose handler answers a value must declare it (`ICommand<Command, Response>`) or be sent
  with both type arguments: sent alone it throws (`ELREQ004`). Cross-module calls go through a
  `[ModuleContract]` — the analyzer (ELMOD002) flags reaching into another module's internals.
- **A shared entity can name its writer.** `[WrittenBy("Companies")]` on a shared-kernel entity: other modules read and
  join it, and change it through a `[ModuleContract]` of that module (`ELMOD032`, `ELMOD033` report a write elsewhere,
  a static helper under no module included).
- **Two event planes.** Same-transaction reaction → domain event (inline, a failure rolls the
  command back). After-commit side effect → integration event. Pub/sub only — no request/reply over the bus.
  With `Elarion.Messaging.Journals` referenced and the database named, an integration event is one entry of a journal,
  written in the publisher's transaction, and each consumer gets it as a message of its own (queue `events`), retried
  alone and kept as a dead message when it fails for good. Write consumers as handlers (`[ConsumeEvent]` on an `IHandler<TEvent>`):
  their database work takes effect once, no inbox or `[AllowDuplicates]` needed. A `[NoTransaction]` or method
  consumer runs at least once. For a call to another system pass `IMessageContext.Id` as its idempotency key. Before you rename or
  move a consumer class, give it `[ConsumeEvent(Name = "…")]` or list its former name in `Aliases`: its position and waiting
  deliveries are kept under the name. Events whose order matters derive from a `[Journal]` type with a key; a
  `[ConsumeJournal]` handler reads them in order, `[ConsumeEvent]` consumers still get them one by one. In tests:
  `host.Events.PublishedAsync<TEvent>()` and `host.Events.DeliverAsync()`, with `Elarion:Journals:RunWorker` and
  `Elarion:Queues:RunWorker` off. `Order` works for domain events only (`ELEVT007`). `AddElarionInMemoryEventBus()` **replaces** the durable
  bus; for domain events beside it call `AddElarionDomainEventBus()`.
  See <https://elarion.wimmesberger.dev/docs/capabilities/events/backends>.
- **Work that must happen later is a durable job.** Which of job, schedule, node timer, after-commit work and
  integration event fits is on the page `concepts/background-work` ("Work that runs later"); read it before
  writing any of them.
  `[Job("invoices.handOver")]` on a command handler, then
  `await jobs.EnqueueAsync(new HandOverInvoice.Command { … }, ct)` (`IJobs`) inside the command that stores the data:
  the job commits with it or not at all, and a worker of any node runs it through the handler's pipeline, retries it
  and takes it over after a crash (`Elarion.Jobs`, on the host's SQL database, nothing to register). Never enqueue it
  on `IAfterCommit` and never write a queue table or a background service for it. `[JobKey("stack",
  nameof(Command.StackId))]` runs one job per key at a time; `WhenWaiting.Keep`/`Replace`/`Merge` leave one waiting
  job per key. `InOrder = true` on the `[JobKey]` runs the jobs of a key in the order of their enqueues; one that failed
  for good blocks those behind it until it is retried or cancelled, unless `ContinueAfterFailure = true`. Keep a
  transaction that enqueues for such a key short. `new JobOptions { Role = "gateway" }` lets only the holder of that role
  lease run the job. A transactional job's database work takes effect once; a `[NoTransaction]` job runs at least once, so
  pass `IJobContext.Id` to the other system as the idempotency key. When that system answers "busy, come back
  later", answer `AppError.RetryAfter(delay, reason)`: the job waits and uses up no attempt, for
  `[Job(MaxPostponed = "3d")]` in all (one day by default). With `holdQueue: true` its whole queue waits, so give the
  jobs that call the system a queue of their own. A job has no user: no `[RequireResource]`, no
  `[Idempotent]` on its handler (`ELJOB005`). Without `[Operation]` its handler is no way in, and a `[Require*]` on it is
  `ELAUTH019`; a user who should start the work gets an operation that enqueues the job, or `[Operation]` beside `[Job]`
  lets callers run it now (checked as at any operation) while the worker runs it later (not asked who may call). Send a job's handler in a test with `scope.SendAsApplicationAsync`. One piece of work with one handler → job; a fact several modules react
  to → integration event. In tests: `host.Jobs.EnqueuedAsync<TCommand>()` and
  `host.Jobs.RunDueAsync()`, with `Elarion:Queues:RunWorker` off.
- **A lot of small work nobody follows one by one is a queue.** `[Queue("media.make-thumbnail")]` on a record, then
  `await queue.EnqueueAsync(new MakeThumbnail(id, 320), ct)` (`IQueue<MakeThumbnail>`) in the command's transaction. Its
  one handler is an `IHandler<MakeThumbnail>`, or an `IHandler<Batch<MakeThumbnail>>` for many in one call and one
  transaction; nothing to register (`Elarion.Queues`, on the host's SQL database). The message ends with the handler's
  transaction and is deleted. `Key = nameof(…)` runs one message per key at a time, `InOrder = true` in the order of the
  commits, `OneWaiting = OneWaiting.Replace` keeps one waiting per key. An error that is no internal one makes the message
  dead at once; a handler of `DeadMessage<T>` learns of it, and of a message that did not begin before its `Expires = "15m"`. A message, job, event or journal
  entry a build cannot read (a new enum value after a rollback) waits up to an hour for a build that can: add optional members and
  values, never a required member. A `[NoTransaction]` handler calls the other system with
  `IMessageContext.Id` as idempotency key. Work with a state, progress, history or schedule somebody looks at is a job
  instead. In tests: `host.Queues.MessagesAsync<T>()` and `host.Queues.RunDueAsync()`, with `Elarion:Queues:RunWorker`
  off, which also runs the alarms of durable objects. See <https://elarion.wimmesberger.dev/docs/capabilities/queues>.
- **Mail is `Elarion.Mail`, never an email sender, an SMTP client or a mail job of your own.**
  `await mailer.EnqueueAsync(new OutgoingMail { To = …, Subject = …, Text = … }, new MailSendOptions { OnceKey = $"invoice/{id}" }, ct)`
  (`IMailer`) in the command's transaction, and return its error when it is not a success. It is sent once, over Resend or a relay
  (`Elarion:Mail:Service`, `ApiKey`, `From`), and tried again while that is away. One mail has one recipient. A link or code others must not
  read is `Confidential = true` with an `ExpiresAt`. A mail that did not arrive is the event `MailUndelivered`; `mailer.FindAsync([id])`
  answers the state. A spam complaint is `MailComplained`, which comes only with `Elarion:Mail:Receipts` set to `Webhook` and the package
  `Elarion.WebhookReceivers.AspNetCore`; write no receiver for Resend yourself. `AddElarionIdentity` sends the mails of ASP.NET Core Identity this way, so write no `IEmailSender` for them. Operators
  get `mail.list`, `mail.sendAgain` and `mail.settle` from the opt-in module `Mail`, with `ElarionPermissionSets.Mail`. In Development nothing is sent and the text is in the log. In tests set `Elarion:Mail:Service` to `Capture`, then
  `host.Queues.RunDueAsync()` and `host.Mail.ListAsync()`. See <https://elarion.wimmesberger.dev/docs/capabilities/mail>.
- **The servers of other companies get webhooks from `Elarion.Webhooks`, never from an `HttpClient` in a job or a consumer.** Declare
  `[WebhookEvent("invoice.paid", Description = …)]` with `[RequirePermission(…)]` on a record of its own that implements `IWebhookEvent`, never
  on an integration event, and call `await webhooks.PublishAsync(new InvoicePaidWebhook { … }, ct)` (`IWebhookPublisher`) in the command or in
  a consumer. Users enter the endpoints with `webhooks.endpoints.create` (`ElarionPermissionSets.Webhooks`). Signature, retries, replay and the
  check of the address are the package's. It needs PostgreSQL and `Elarion.DataProtection`. In tests `host.Webhooks.ListAsync("invoice.paid")`
  lists what was published, without an endpoint. See <https://elarion.wimmesberger.dev/docs/capabilities/webhooks>.
- **The webhooks of others are taken by a receiver of `Elarion.WebhookReceivers.AspNetCore`, never by a route of your own.** Declare
  `[WebhookReceiver("payments")] public sealed record PaymentWebhook : ReceivedWebhook;` and write `IHandler<PaymentWebhook>`, which reads
  `webhook.Type` and deserializes `webhook.Body`. The package maps `POST /webhooks/payments`, checks the signature, takes each webhook once,
  answers at once and runs the handler from the queue `webhooks.payments`. Set the secret in `Elarion:WebhookReceivers:payments:Secrets`. Let the
  handler work under a key of the business, such as the payment's id. A sender that does not follow Standard Webhooks needs a class with
  `IWebhookScheme` (`Scheme = typeof(…)`) that compares with `WebhookSignature.Of(key, content).MatchesHex(…)`, made once per secret; several accounts need an `IWebhookSources`. It needs
  PostgreSQL. In tests `host.SendWebhookAsync<PaymentWebhook>(json)` sends a signed one. See
  <https://elarion.wimmesberger.dev/docs/capabilities/receiving-webhooks>.
- **An agent that acts when nobody talks to it is an independent agent of `Elarion.Agents`, never a job that calls a model.** It is a service
  account without app passwords, and an administrator gives it permissions and instructions while the application runs: name no agent in code
  and write no prompt there. The host offers operations and declares what can wake one: `UseAgents(agents => agents.IndependentAgents(i =>
  i.Module("Mails").Occasion("mails.arrived", "A mail arrived", "mails.get")))` with `[assembly: OptInModules("AppPasswords",
  "IndependentAgents")]` for the pages. Announce from an `[ConsumeEvent]` handler: `await occasions.AnnounceAsync("mails.arrived", $"mail {id}",
  $"The mail {id} arrived.", ct)` (`IAgentOccasions`). The text holds ids, never what somebody else wrote, and the key names the kind of thing.
  Rights are the account's permissions: when they are too coarse for an agent, split the permission. What no agent may ever do has
  `Transports = OperationTransports.All & ~OperationTransports.Agent`. It needs PostgreSQL. See
  <https://elarion.wimmesberger.dev/docs/capabilities/independent-agents>.
- **Work for a program outside the application (a print server, an edge agent, a build machine) is a queue too.**
  `[ConsumedOutside]` beside `[Queue]` replaces the handler; the operations the program calls use `IOutsideConsumer<T>`:
  `TakeAsync(takenBy, new TakeOptions { Key = …, For = … }, ct)`, `ExtendAsync`, `CompleteAsync` and `FailAsync` in their own transaction.
  The program may get an id twice. Do not build a table of open work with a "claimed until" column. A device of `Elarion.Devices`
  has commands for this. See
  <https://elarion.wimmesberger.dev/docs/capabilities/queues#a-consumer-outside-the-application>.
- **Facts that several handlers read in order, or again, are a journal.** `[Journal("orders", Key = nameof(OrderId))]` on
  an abstract record, `[JournalEntry("paid")]` on each entry type that derives from it, then
  `await journal.AppendAsync(new OrderPaid(id), ct)` (`IJournal<OrderEntry>`) in the command's transaction. A reader is an
  `IHandler<Batch<OrderEntry>>`, or an `IHandler<OrderPaid>` for one entry type, with `[ConsumeJournal("order-totals")]`;
  nothing to register (`Elarion.Journals`, on the host's SQL database). Each has a position of its own, which moves in its
  transaction, and gets the entries of a key in the order of their commits. `Start = JournalStart.Beginning` reads the
  past that is kept (`KeepDays`, 7 by default); `IJournalControl.ResetAsync` reads it again. A journal is no store: the
  tables stay the truth. Slow work per entry goes to a queue from the consumer. "Other modules may react" without order is
  an integration event. A browser follows a journal through an `IStreamHandler<TQuery, JournalItem<TDto>>` that returns
  `reader.ReadAsync(new JournalReadOptions { Key = …, After = query.After }, entry => dto or null, ct)`
  (`IJournalReader<OrderEntry>`), mapped with `ElarionHttpResults.ToJournalStreamResult<TQuery, TDto>(after => new(…, after))`:
  any node serves it, and `EventSource` resumes by itself. In tests: `host.Journals.EntriesAsync<T>()` and `host.Journals.RunConsumersAsync()`, with
  `Elarion:Journals:RunWorker` and `Elarion:Queues:RunWorker` off. See
  <https://elarion.wimmesberger.dev/docs/capabilities/journals>.
- **Work on a clock is a schedule or a node timer, never `[ScheduledJob]`** (removed; a use fails the build). Work
  the application does once, whatever the number of nodes: `[Schedule(Cron = "0 8 * * *", TimeZone = "Europe/Vienna")]`
  or `[Schedule(Every = "15m")]` beside `[Job]`, on a handler whose command has no required member. It enqueues the
  job once per cluster, missed times lead to one run, and `IJobContext.PlannedFor` is the time the run stands for.
  Work each process does for itself, such as refreshing what it holds in memory: `[NodeTimer("5m")]` on a method of a
  class in a module, returning `Task` or `ValueTask`; it runs on every node and a crash loses the run. The class that keeps what it
  loads is a `[Service(Scope = ServiceScope.Singleton)]` (with `AsSelf = true` when it has an interface, ELJOB011), because any other instance ends
  with the run, and it loads from a parameter: `RefreshAsync([FromServices] IPriceLists lists, CancellationToken ct)`, from the scope of the run. Do not write a
  schedule that polls a table for work: the code that writes the row enqueues the job. Under a store per tenant a
  schedule runs once in each tenant; work of the whole application adds `[OwnStore]` and hands work out with
  `ITenantJobs.EnqueueInEachAsync`. In tests: `host.Jobs.AdvanceAsync(TimeSpan)` with a `FakeTimeProvider`.
- **One canonical serializer.** JSON comes from source-generated metadata: a module's is generated and its contexts are
  found under its namespace, anything else is composed via `ConfigureElarionJson`; never register a bare `JsonSerializerOptions` in DI. Reflection
  serialization is off by default — a "type not supported" JSON error means a type outside every module's contracts
  that needs a `[JsonSerializable]` context entry, not a reason to enable reflection.
- **Frontend calls the generated client.** `rpc-schema.json` (exported at build by `Elarion.AspNetCore.SchemaGeneration`
  with `<ElarionGenerateSchema>true</ElarionGenerateSchema>`; in code `OperationSchemaExporter` from `Elarion.Schema`) →
  `npx elarion-client-generator` (`@swimmesberger/elarion-client-generator`) → typed client with Zod validation. Don't
  hand-write fetch wrappers for operations, nor for `[HttpEndpoint]` operations off the operation wire
  (`[Operation(Transports = OperationTransports.None)]`, file downloads):
  the same run writes `http-client.ts` for them (`createHttpApi()`, ADR-0219). The old names (`JsonRpcSchemaExporter`, `ElarionJsonRpcGenerateSchema`,
  `@swimmesberger/elarion-jsonrpc-client-generator`) are gone (ADR-0169). A module's UI package generates with
  `--framework elarion-ui` and imports `use{Module}Client()` from `generated/module-client.js`; never bind the client by hand.
  To link a record of another module, render `RecordLink` with its resource and id, and `RelatedLinks` on a detail page for its
  audit entries; the module that owns the resource contributes its page to `shellRecordPages`.
  An answer may come from a server that is newer than the page (ADR-0316): an enum value or a kind the types do not name passes, so
  write `labels[status] ?? status` and give a `switch` over a kind a `default`. An answer with a known member missing or of another type
  throws `RpcResultValidationError`.
- **The operation wire is plain HTTP, not JSON-RPC** (ADR-0161). Each operation (`OperationTransports.Rpc`) has its own
  URL, `{prefix}/{operation}` with the name verbatim (`POST /rpc/invoices.create`); a query (`IQuery` request) is served
  under `QUERY` as well as `POST`, never `GET`. The body is the request DTO with `Content-Type: application/json` (else
  `415`); the answer is `200` with the response DTO, `204` without a value, or problem details with `code`, `data` and
  `reference` and the status of the error kind (`operation.not_found` 404, `request.method_not_allowed` 405,
  `request.unsupported_media_type` 415 when no handler ran). An `[Idempotent]` call's key is the `Idempotency-Key`
  header. Send independent calls in parallel: the wire has no envelope, no batch and no numeric error code, so code
  that posts to `/rpc` with a method name in the body, calls `$batch` or `MapElarionJsonRpc`, or reads `params._meta`
  is written for an Elarion that no longer exists. `MapElarion()`
  maps the operations at `/rpc`; to move them or add a rate limit, call `app.MapElarionOperations("/api")` (it returns
  the route group) before `MapElarion()`. The generated client's `RpcError` has `status`, `kind`, `code`, `data`,
  `reference` and `isNotFound`/`isConflict`/`isValidation`/… getters — branch on `code` or a getter, never on a
  number. JSON-RPC remains only in `Elarion.JsonRpc`, as MCP's format and `JsonRpcDispatcher` for a custom transport.

## Research the current API — don't guess

Before writing or reviewing Elarion code:

1. **Pin the version.** Check `Directory.Packages.props` / the `.csproj` for the referenced
   Elarion package versions. This skill ships inside the `Elarion` package, so it describes the version it was
   copied from. If `.dotnet-package-skills.json` beside the skill's folder records another version than the app
   references, the copy is stale: say so and suggest running `dotnet-package-skills install` again.
2. **Read the docs of that version.** Every release is tagged `v<version>`, and a page of the table below is
   `https://raw.githubusercontent.com/swimmesberger/Elarion/v<version>/docs/<path>.mdx`
   (`/index.mdx` for a path that ends in `/`).
3. **Use the website to find a page, or for a preview version, which has no tag.** It describes `main`, which may be
   ahead of the app's packages.
   - Index of all pages: <https://elarion.wimmesberger.dev/llms.txt>
   - Whole docs in one file: <https://elarion.wimmesberger.dev/llms-full.txt>
   - Single page as raw markdown: `https://elarion.wimmesberger.dev/llms.mdx/docs/<path>/content.md`,
     e.g. `/llms.mdx/docs/concepts/handlers/content.md`
4. **Let the installed package decide.** Where a page disagrees with it, the XML docs of the exact referenced version
   are right: `<package id in lower case>/<version>/lib/net11.0/*.xml` in the NuGet packages folder
   (`dotnet nuget locals global-packages --list`, `~/.nuget/packages` by default).
5. **Build early and trust the diagnostics.** `dotnet build` surfaces `EL*` diagnostics (ELHTTP*,
   ELRPC*, ELVAL*, ELAUTH*, ELMOD002, …) — the generators enforcing these conventions. Look the id
   up in `reference/diagnostics` and fix the cause; never suppress, except `ELMOD035` where the name the code
   completes is the module's own (with a reason, as above).

The ADR numbers in this skill say *why* something is the way it is; the records are in
<https://github.com/swimmesberger/Elarion/tree/main/docs/decisions>.

High-value pages (`<path>` in the URLs above):

| Topic | Page |
| --- | --- |
| Host wiring, first feature | `getting-started/quickstart`, `getting-started/project-structure` |
| Handlers, pipeline, services | `concepts/handlers`, `concepts/decorator-pipelines`, `concepts/services` |
| Modules, hooks, gating | `concepts/modules`, `capabilities/hosting` |
| REST / operations / MCP / OpenAPI | `capabilities/transports/` (the operation wire: `capabilities/transports/operations`) |
| Validation / authorization | `concepts/validation`, `concepts/authorization`, `concepts/resource-authorization` |
| Data: records, statements, rows by key, inserting and upserting many rows, the drift check, records from the schema | `capabilities/sql-mapping` |
| A search field, search by meaning, vectors (`SearchPageAsync`; not full-text search, not a search engine) | `capabilities/search` |
| Transactions, pagination | `concepts/persistence-and-transactions`, `capabilities/pagination` |
| An application on EF Core: the adapter, the way off it, row rules, business rules in queries, bulk verbs | `capabilities/entity-framework`, `capabilities/moving-from-ef-core`, `capabilities/row-rules-on-ef-core`, `concepts/rules`, `capabilities/bulk-operations` |
| Migrations, the schema snapshot, `db` commands | `capabilities/migrations`, `reference/commands` |
| Preview before commit (imports, bulk changes) | `concepts/previewable-commands` |
| Events and their delivery, idempotency | `capabilities/events/`, `concepts/idempotency` |
| Durable jobs (work that runs later and must not get lost) | `capabilities/jobs` |
| Client events (live browser updates / SSE) | `capabilities/events/client-events` |
| Web Push (notify closed apps / PWAs) | `capabilities/web-push` |
| Errors | `concepts/results-and-errors` |
| Actors (stateful in-memory) | `concepts/actors` |
| Attribute / diagnostic / package tables | `reference/attributes`, `reference/diagnostics`, `reference/packages` |
| TS client, frontend modules | `capabilities/transports/typescript-client`, `concepts/frontend-modules` |

## You're off the rails if…

- an `Endpoints/`/`Controllers/` folder or a fat `MapPost` lambda is growing in the host project;
- a handler a caller reaches (a route, gRPC, a stream the host maps, a DAV source) has no `[Operation]`, or host code
  that serves a caller resolves `IHandler<,>` or `IHandlerSender` instead of the operation's way in;
- you're writing `services.AddScoped<SomeHandler>()`, MediatR/`IRequestHandler`, or any manual
  handler registration;
- a repository interface, `IAppDbContext`, or hand-rolled unit-of-work is wrapping EF;
- an `ExpressionVisitor` that substitutes lambda parameters, `Expression.New(…GetConstructor…)` projections, or
  LINQKit appear in the application — a rule shared by queries and memory is a `Rule<,>` with `Expand()`;
- a `*.preview` handler repeats the decision of a commit handler instead of one `IPreviewableRequest` handler;
- a singleton service is growing locks/`SemaphoreSlim`/`Channel` plumbing around mutable state —
  that's an `[Actor]`;
- FluentValidation just appeared in a `.csproj`;
- a handler carries `[Authorize]` instead of `[RequirePermission]`;
- a `try/catch` returns an error DTO instead of a failed `Result<T>`;
- a migration script is committed without `elarion-sql-schema.json`, or a migration file is named by hand;
- a module's SQL names another module's private table, writes through its view, or copies its rows through events
  into a table of its own, instead of reading its read surface.

Each of these has a framework-intended counterpart described above — use it, and check the docs
page from the table when the exact signature matters.
