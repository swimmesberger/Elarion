---
description: 'Package layout and framework invariants: what must stay true when the framework changes'
applyTo: 'src/**,tests/**,samples/**'
---

# Package layout and framework invariants

The rules an agent needs while changing the framework's packages, their tests or the samples. This file is
their source; `AGENTS.md` holds the rules that apply to every task (among them the architecture boundaries) and
points here. Use the owning page for detail: package selection in `docs/reference/packages.mdx`, current
behavior and public API in `docs/concepts/` and `docs/capabilities/`, rationale in `docs/decisions/`.

## Package layout

[`docs/reference/packages.mdx`](../../docs/reference/packages.mdx) is the canonical grouped public-package
reference. Start an application/module assembly with `Elarion`, then add only the provider and host adapters
it uses. Add `Elarion.Abstractions` only to contract-only assemblies that cannot take runtime behavior.

- Core packages stay independent of ASP.NET Core, EF Core, and concrete providers. Provider/host packages
  are opt-in siblings, not dependencies pulled into `Elarion` or `Elarion.Abstractions`. `Elarion` references
  `Elarion.Abstractions` alone, and `Elarion.Sql` does not reference `Elarion`; `PackageGraphTests` holds both.
- A package is a battery with everything it needs, a store included, or one of core. It is split only for a third-party
  dependency or an ASP.NET Core half that others should not get, or for somebody who references a part alone (ADR-0305). "It is
  a store" is no reason. A namespace may be older than its package: a move keeps namespaces, migration streams, table names and
  stored values.
- No package opens its internals to another one; `tools/check_repo.py` refuses it. What another package needs is public (with
  `[EditorBrowsable(EditorBrowsableState.Never)]` and a sentence when only framework packages and generated code call it), or
  shared source under `src/Shared/` when it is mechanics without shared state.
- The SQL session is the way to data: a host pairs `Elarion.Sql` with exactly one provider. EF
  Core is an adapter with a closed list of features (ADR-0303), for an application that has a `DbContext`. Do not add a
  feature, member, option, attribute or diagnostic to it, nor a reference to EF Core, `IQueryable` or an expression tree
  anywhere else, without a decision record that changes the list; `tools/check_repo.py` and `AdapterSurfaceTests` hold
  it. An attribute both read (`[ResourceFilter]`) that gains a setting is implemented by the adapter or refused at build
  time, never ignored.
- SQL scripts, C# code steps, and EF migrations share one version sequence, history, and lock (ADR-0081). EF migrations
  are the steps an application on EF Core still has (`Elarion.Migrations.EntityFrameworkCore`).
- `Elarion` bundles `Elarion.Generators`, `Elarion.Abstractions` the generator of declared errors, and
  `Elarion.EntityFrameworkCore` its EF generator. A bundled generator runs in every assembly that has its package in
  the restore graph: NuGet hands the compiler the analyzers and the `buildTransitive` files of the whole graph,
  through packages and projects alike (measured for ADR-0210). Do not write that analyzer assets are not transitive.
  Documentation and samples still reference the package directly in each assembly that uses its attributes, to state
  the dependency where it is used. Inside this repository a generator project referenced as an analyzer reaches only
  the project that references it, and a build property (`ElarionGeneration`) never travels with a reference.
- Generator implementation projects are bundled implementation details, not independently selectable
  packages. Do not reconstruct a second package catalog here.
- Runtime packages build for `net11.0` only (`Directory.Build.props`, ADR-0136); `*.Generators` projects stay
  `netstandard2.0`. Packages on the .NET release train are at the 11.x major (`Directory.Packages.props`); the EF
  Core stack stays on 10.x until the Npgsql EF Core 11 provider ships. Do not reference a Microsoft.Extensions
  abstractions package (dependency injection, logging, hosting, options, configuration): the framework provides
  them, and the build fails with `NU1510`. There is one target framework, so no `#if` on a framework symbol and no
  generator that probes which shape the compilation references. Generated code compiles against the consumer's
  framework, which is `net11.0` or later. Keep the generators' Roslyn floor at the oldest consumer SDK band, not
  at `global.json`.
- Package-specific API shape, dependencies, supported providers, and typical references belong in the
  package reference. Read the relevant capability page before adding actors, connections, blobs, devices,
  migrations, a transport, or frontend tooling.

## Framework invariants

### Modules, handlers, and transports

- A handler is the framework's use-case boundary. The operation wire, MCP, and HTTP are parallel optional projections
  of one handler definition; HTTP is explicit because routing and binding are transport-specific. Keep
  handler behavior transport-neutral.
- The composition entry (`builder.AddElarion(…)`, `app.UseElarion()`, `app.MapElarion()`, ADR-0152) and the generated
  bootstrapper underneath it are the canonical registration/mapping path; a package that registers something
  publishes an `IElarionPackageDefaults` rather than asking the host for a call, and a capability a composed module
  uses without a provider refuses the host, never falls back silently. A default registers a store, a table, a worker or a
  connection only for a use (`IElarionBuilder.Uses`, ADR-0306), leaves a store and every single service the host registered
  before alone (`src/Shared/HostRegistrations`), and reads its section of the configuration itself; every contract an application injects names its capability with `[UsesCapability]`.
  The key ring is the one exception. `RegistrationByUseTests` holds the rule. Modules
  own handlers, services, validators, jobs, consumers, actors, and client-event topics by namespace. Do not
  add flat, ungated handler maps or manually duplicate generated default registrations.
- The operations with which a person looks at and changes what a package keeps (its jobs, its devices) are a module of
  that package, declared `[AppModule(…, OptIn = true)]`, because the package does its work without them; the host names
  it in `[assembly: OptInModules]` (ADR-0317). It has the permission sets `read` and `operate`, owns no tables, and is
  added to `tests/Elarion.OperatorHost`, from which the schema of its page is written and compared.
- Core modules map unconditionally; feature modules are enabled through configuration and must disappear
  consistently from registration, validation, HTTP, the operation wire, and MCP when disabled. A host still declares a
  core module even if it has no feature modules.
- In-process request/reply is always typed: inject `IHandler<TRequest, Result<TResponse>>`, use
  `IHandlerSender` or a typed generated module API. `OperationInvoker` and the named `OperationDispatcher` are
  transport seams (by type, and by wire name), not an application mediator: they serve a caller. Event buses are
  pub/sub only and never implement request/reply.
- Who calls is decided by what code resolves (ADR-0246, spec 0088): a transport, and every framework path that serves a
  caller (a dispatcher, the operation gates, an invoker, `IOperationSender`, a DAV source, the Web Push endpoints),
  resolves the operation's way in (`IOperation<,>`, `IStreamOperation<,>`), which checks who may call; code that
  resolves the handler (`IHandler<,>`, `IStreamHandler<,>`, `IHandlerSender`) is the application, and its pipeline
  checks only resource rules. No mark travels on the execution flow. A framework path that serves a caller never
  resolves the handler. A timer or a loop the framework starts for itself is started with the execution context's flow
  suppressed (`OwnFlow`). A scope serves one flow at a time; code that sends two handlers at once gives each its own
  scope.
- HTTP routes resolve the typed way in directly (`IOperation<,>`, or `IOperationSender` in a route written by hand) and
  translate `Result` through framework HTTP helpers.
  Keep endpoint conventions in the host; do not infer host authorization policy from handler attributes.
- Small, in-memory files use `ElarionFile`; large exports/uploads use the staged-blob tier, where a handler takes an
  upload as an `UploadedFile` and reads, keeps or discards it only through `IUploadedFiles` (owner, pending state
  and container checked, fail closed), never by handing its id to `IBlobStore` (ADR-0105); an operation
  carried by its `[HttpEndpoint]` may stream a file with `ElarionStreamedFile` (ADR-0098), never a host-mapped
  route that loses the handler's authorization and feature gate. Every framework file response carries
  `X-Content-Type-Options: nosniff`. Consult the file and blob capability docs before changing envelope,
  ownership, lifecycle, or resumable-upload behavior.
- The schema/client chain is `[Operation]` → `rpc-schema.json` → generated TypeScript. Do not hand-write a
  parallel fetch client for the operation wire or a second transport registry.

### Serialization and AOT

- All framework subsystems obtain canonical JSON through `IElarionJsonSerialization`, never a bare
  `JsonSerializerOptions` from DI. Configure framework JSON through `AddElarionJson`/
  `ConfigureElarionJson`; this prevents collisions with host JSON configuration.
- Source-generated metadata is the default and expected path. Fix a missing type by contributing its type
  info resolver/context. Do not casually enable reflection fallback to make a missing contract work.
- Resolver composition is ordered and first-match-wins. Transport envelope contexts, generated module
  contexts, and host contexts must use the established contributor seam; read the serialization capability
  page before changing resolver ordering or reflection behavior.
- A module's contract JSON metadata is generated (ADR-0149). A new kind of type the framework serializes for a
  module is a new root in `JsonMetadataPlanner.RootsOf`, so the generator describes it and `ELRPC016` checks it;
  do not make applications list it in a context.

### Authorization, feature gates, and validation

- Authorization is declarative, transport-neutral, provider-independent, and enforced in the handler
  pipeline. Hosts authenticate and populate `ICurrentUser`; handlers express authorization requirements.
  Never move a business authorization decision solely into an HTTP endpoint or frontend condition.
- Requirement kinds compose as documented. Unauthenticated and forbidden outcomes remain normal `Result`/
  `AppError` values, not exceptions. A provider replacement must not require changing `[Require*]` contracts.
- Feature gates are runtime handler gates, distinct from compile-time module enablement. A closed feature
  returns the documented generic not-found outcome so its name is not leaked. Use a feature variant when
  selection differs between concurrent requests; use a configuration variant when one process-wide choice is
  configured. Prefer a strategy service over swapping a handler implementation.
- Client capability/session data and frontend contribution `when` conditions are read-only UX projections.
  They may hide or adapt UI, but never enforce a permission or feature decision; the handler gate remains the
  authority.
- Validation is two-tier. Standard DataAnnotations express wire-contract rules and flow to schema surfaces;
  nullability expresses requiredness (ADR-0082). Cross-field, conditional, asynchronous, and database/business
  rules live in the handler or a domain service and return `AppError.Validation`/`Conflict` **inside the
  transaction**. A pre-handler async check is a TOCTOU bug.
- The validation provider receives wire-named paths and produces structured errors. Do not reintroduce runtime
  attribute scanning where generated validation metadata exists. See the authorization, feature-flag,
  client-capability, and validation concepts for exact attribute/provider APIs.

### Events, modules, and cross-module communication

- Events have two transaction-defined planes. Domain events are inline in the caller's scope and transaction:
  consumers share the transaction and a failure fails the command. Integration events are recorded with the
  caller's unit of work and delivered after commit in an independent scope; they are the only broker-portable
  plane. An event belongs to exactly one plane.
- An event bus is pub/sub. A non-`Unit` result is request/reply and belongs behind a typed handler call,
  not a consumer. Prefer handler-form consumers when the full pipeline is needed; use method-form consumers
  only for lightweight side effects that do not require it.
- Durable integration delivery is the job store's: one job per consumer, written in the publisher's transaction
  (ADR-0232). A handler-form consumer's job ends in the consumer's own transaction, so its database work takes effect
  once and no inbox runs; `[NoTransaction]` and method-form consumers run at least once. The inbox and
  `[AllowDuplicates]` matter only on another bus (in-memory, a broker). External side effects still need explicit
  idempotency reasoning, around the job's id or the message id. A delivery is stored under its consumer's name:
  renaming a consumer without `Name` or `Aliases` strands the deliveries that wait.
- All generated event consumers, jobs with their schedules, node timers, and other discovered module content
  remain module-scoped and feature-gated. Do not bypass generated catalog/registration paths to make a consumer
  run in a disabled module.
- Synchronous cross-module calls use a published `[ModuleContract]`; implementations remain internal. Solve
  a boundary violation with a genuine contract, a platform capability port outside modules, or a shared-kernel
  type outside modules—never another module's internal handler/service type. `ELMOD002` is location-based;
  track any new analyzer diagnostics in `AnalyzerReleases.Unshipped.md`.
- A generated module API is an in-process, typed facade over a module's handlers, not a transport or a way
  to make an internal module surface public. Mapping from a published contract to a module's handler DTOs is
  the module's responsibility.

### Actors, connections, and live updates
- **An actor lives in one process and keeps nothing** (ADR-0309). `Get` answers the actor of the process that asks. Do not add
  a home, a shard, a snapshot, a proxy or any other setting for where an actor lives: one owner in the whole application is a
  worker with a role lease, state every node reads is a table or a durable object, and one actor per key for the callers of
  all nodes is another actor system.
- **Default to the database.** Optimistic concurrency, constraints, `[Idempotent]`, jobs, and normal
  request/reply solve classical web-app concurrency. An actor is justified only when the consistency unit is
  alive in memory: a live resource such as a connection, or hot values that may be lost. A decision after a series of events
  is a durable object. If it sketches as a table with a version column, use the table.
- What an actor takes in its constructor lives as long as the actor (ADR-0323, `ELACT015`). A method takes a scoped service as a
  `[FromServices]` parameter, from the scope of its call. A public service that a package registers per scope gets its line in
  `ServiceLifetimeKnowledge`; `ServiceLifetimeKnowledgeTests` compares the two.
- The class that keeps what its `[NodeTimer]` method loads is a singleton, and the method takes the scoped service it loads from as a
  `[FromServices]` parameter, from the scope of the run (ADR-0324). Nothing else takes services in a method: a handler and a durable
  object are created for each call and use their constructor.
- An actor consumes neither events nor a journal: a delivery reaches one node, and each node has an actor of its own for the key
  (ADR-0309, `ELACT014`). What follows from an event is kept in a row or in a durable object, and what must run on one node is a
  message or a job for a role; it never assumes the node that reads a journal.
- Default to request/reply plus client events. A bidirectional connection is justified only for interactive
  command rates, a connection that is itself state (such as a device link), or server-to-client RPC. The
  registry is node-local, and a client call asks a client on any node.
- A role lease elects one process and routes nothing (ADR-0310). Work for the holder is a message or a job with `Role`. Do not add
  a proxy between nodes, the address of a node or a partition of roles; a request only the holder can answer is a rule of the ingress.
- Client events are at-most-once, latest-wins re-query hints. Keep their payloads light and make clients
  converge by re-querying; they are not a durable event plane. Use an ordered stream only when losing a
  message makes the consumer wrong: from a journal when the items are committed facts, from an actor's `StreamHub`
  when they come too often for a write each and a single live sequencer exists for that key. If a missed update only
  makes the consumer stale, use a client event instead.
- Connection adapters own framing and transport lifecycle; codecs own protocol encoding/decoding. Socket-less
  simulated connections are first-class. Use the simulation package for gateway behavior tests; reserve real
  sockets for adapter integration tests.
- Device pairing/authentication, role leases, and cross-node client-event fan-out are
  security/correctness-sensitive seams. Preserve fail-closed behavior; consult the capability and ADR docs
  before changing identity, leases, or the role of a message.

### Persistence, blobs, and SQL

- Application handlers inject `ISqlSession`; an application on EF Core injects its `DbContext`. Do not introduce
  repositories or an `IAppDbContext` abstraction on either. In the adapter, the generator owns discovered `DbSet`s and
  entity configuration application.
- `Guid` keys are client-assigned and use the repository's v7 GUID convention. In the adapter, preserve the model's
  `ValueGeneratedNever` behavior; explicit configuration or a store-generated default wins where designed.
- SQL mapping, migrations, settings, blobs, and auditing each have deliberate transaction and
  provider seams. The bulk verbs of the adapter (`Elarion.EntityFrameworkCore.BulkOperations`, ADR-0249; on the session
  it is the copy-in and `UpsertManyAsync`) are no longer extended, have no provider
  seam and reference no other Elarion package: they run on the context's connection and transaction, on PostgreSQL
  only, and their API names no database. Preserve ambient-transaction behavior and connection ownership; do not add a second
  connection/data source merely for convenience.
- A concurrency failure (stale row, serialization failure, deadlock, lock not available) is classified and answered by
  the framework, never by each application (ADR-0138): the database's code before the exception's type, translators
  first, then a `Conflict` with `concurrency.conflict`, `concurrency.contended` or `concurrency.locked`, never stored
  and never run again. A new owner of a command's unit of work does the same through the shared helper in
  `Elarion.Pipeline`; a provider whose failures carry no SQLSTATE brings its `IConcurrencyFailureClassifier` with its
  registration.
- Blob contracts remain provider-neutral and streaming-first. Pending blobs are temporary until committed in
  the caller's transaction; owner checks fail closed; staged uploads are protocol-neutral. Listing is a
  browse/operations surface, not a substitute for an application query model.
- The AOT SQL tier is not an ORM: no change tracking, LINQ, reflection fallback, or query-builder DSL. SQL
  interpolation binds values; only explicit trusted identifier fragments are verbatim. The only predicate the
  generator writes is a record's key, with its version when it has one (the key statements, ADR-0137), a set of
  keys or of a declared `[SqlForeignKey]`'s values (rows and children by keys, ADR-0157), and an archive's own
  `archived_at` in its purge (ADR-0155). A resource filter over a record (`[ResourceFilter]`, ADR-0287) is data the generator writes
  and `SqlResourceRule` makes a predicate of, spliced by the application; it fails closed, qualifies every column, and its
  point check runs the same predicate. Any other predicate, a join or a set-based statement stays hand-written. No
  navigation properties or lazy loading: children are a second statement and a grouping. The set-based moves into an archive table take the caller's predicate as written, and the insert from a query (ADR-0250) the caller's query, between the record's column lists. Use real bulk COPY for
  bulk throughput rather than growing convenience batch APIs into a second bulk subsystem. A statement batch
  (`db.CreateBatch()`, ADR-0263) is for a handful of different statements that do not need each other's answers, never
  for many rows of one record. `batch.Add` takes a declared query. Which statement a result or an error belongs to is the
  provider's knowledge: `ISqlBatchDriver`, implemented in the provider's package and handed over by `ISqlDatabase`.
- The SQL tier runs each statement in its provider's fastest form (ADR-0193), measured, never assumed. Its texts stay
  named (`@name`) where they are written; tier code executes a command it built through `SqlCommandExecution`
  (`RunReaderAsync`, `RunNonQueryAsync`, `RunScalarAsync`), which sends it to PostgreSQL with positional parameters,
  and reads the rows of its own statements by position (`ReadInColumnOrder`). A tier path that runs a `SqlStatement` as
  it is uses `CreateCommandToRun`, or `AddToRun` in a batch. A generated binder adds its parameters in the order its
  text names them (what the tenant stamp binds comes last) and declares the type of a null, so no command is reordered and a prepared statement
  serves nulls too. A new provider brings the same: what its driver does per execution, and the form that avoids it.
- A statement whose text never changes is a declared query (ADR-0194): plain SQL with `@name` placeholders in
  `[SqlQuery]` on a `static partial` method kept in the handler (or its module), never behind an interface or a
  repository. The method takes the values and answers a `SqlQuery<T>`; the caller runs it, `db.RunAsync(query, ct)` or
  `batch.Add(query)`, so neither a session nor a `CancellationToken` belongs in its signature. The generator writes the
  query's definition as data; binding and running are in `SqlQueryDefinition`, once. It fixes both texts at build time and binds each parameter as a binder binds a column of its
  type; a declared query is a described statement like any fixed text. An optional filter, `(@p IS NULL OR …)` over a
  nullable parameter, folds into one query variant per combination at build time (spec 0044); keep the fold exact
  (only that shape, never inside a string or comment) and every variant described. A collection is one array value,
  `= ANY(@ids)`, without `SqlArray` (spec 0102): the text never follows its length, `IN (@ids)` is a build error, and a
  provider without arrays refuses the query by name whatever the values. A query whose shape varies with the
  request otherwise stays an interpolated statement. The rule holds for the framework's own stores too. A store
  statement stays interpolated when it splices a fragment (a provider's clause, a row lock, one of two sets of tables:
  `Elarion.Jobs`, `Elarion.Workflows`), and a store uses the provider's command where it needs the driver (streamed
  blob content, `LISTEN`). A package has no schema snapshot, so nothing checks a store's declared query when the
  project builds: each one needs a PostgreSQL test that runs it and asserts the columns it writes.
- The migration core is database-neutral and roll-forward only. A provider is a new package, not a dialect
  configuration flag; keep no-transaction behavior explicit and fail closed on an unresolved migration.

### File formats, import and export

A package that reads or writes a file format (spreadsheets, PDFs, contacts, calendars, and any that follow) keeps one
design language, so an application learns it once. `Elarion.Spreadsheets` (ADR-0108) is the reference; `Elarion.Typst`
(ADR-0093) for rendering.

- **Shape.** An opt-in `Elarion.<Area>` package that depends on `Elarion.Abstractions`, `Microsoft.Extensions`
  abstractions and at most one outside library, kept behind an internal interface: no third-party type in the public
  API. `IsAotCompatible`; registration is `AddElarion<Area>(IConfiguration?, Action<<Area>Options>?)`, bound through
  the configuration-binding generator, with limits and read defaults in one options bag and per-call options of the
  same type.
- **Typed records.** An attribute on a `partial` class (`[<Area>Record]`) and a bundled generator that emits the
  mapping, an `I<Area>Record<TSelf>` with a static mapper, and constants per field, as `[SqlRecord]` does. An
  unsupported member is a build error with the package's own diagnostic prefix, never a reflection fallback. This is
  for formats whose fields the application chooses (worksheet columns). Where a standard fixes the fields (calendars,
  contacts), the package has a fixed public model instead, as a view over a public, lossless tree or list of the
  file's components and properties that keeps what the model does not cover (ADR-0109, ADR-0110); no generator, no
  `[ValidationRoot]`, no DataAnnotations run.
- **Entries.** Each item read is an entry with its index, its line or row, its value and its errors. For a fixed model
  an error need not invalidate the item: only what makes the item meaningless (a broken time, nothing usable left, a
  per-item limit) leaves it without a value. "Has a value" is `HasValue`, with the value in `Value`; `IsValid` keeps
  the meaning it has for generated records, a record and no errors. The application adds errors with
  `AddError(code, message, …)` under its own code prefix.
- **Files travel through the existing tiers.** Streams in and out; `ElarionFile` for small files,
  `ElarionStreamedFile` for large exports, `UploadedFile` read through `IUploadedFiles` for uploads. A format package
  adds no upload or download endpoints of its own.
- **A user's file is input, not infrastructure.** Reading returns a result and throws only on cancellation and
  misconfiguration. It keeps every item for a preview, says what the file states, and reports each problem as a
  located error with a stable `<area>.<snake_case>` code, its data and an English default message, so the
  application words it. The application can add its own errors; `ToAppError` converts with a formatter and a cap.
- **Hostile input is bounded.** Size, item and nesting limits as `Max…` options, DTDs and external entities refused,
  the outside library's exceptions caught and mapped. A per-item limit (a line's length, the properties of one item)
  costs at most that item and the read continues; a file limit (the bytes, the number of items) stops the read with one
  error and keeps what was read before it.
- **Text formats share one decoding ladder and one content-line layer.** A byte-order mark, or a BOM-less UTF-16
  sniff, decides the whole file; otherwise each logical line is decoded by its `CHARSET` where the grammar has one,
  then as strict UTF-8, then with the `FallbackEncoding` option (Windows-1252 by default), and the result's
  `UsedFallbackEncoding` says when it was used. Code pages are held by the package, never registered process-wide. The
  content-line formats (iCalendar, vCard) compile one internal, source-shared folder, `src/Shared/ContentLines/`, for
  the reader, the writer, the ladder and the code-page cache; what differs between them is a rule set, not a copy.
- **Writers have one shape.** An instance created over a stream that items are added to, plus static `WriteAsync`,
  `ToFileAsync(items, fileName, …)`, `ToStreamedFile(items, fileName, …)` and `ToStreamedFile(fileName, write, …)`; a
  write exception names the item; the `ContentType` constant carries no charset, and text files are served with
  `charset=utf-8`.
- **Validation fails closed.** Generated records use DataAnnotations through `IRequestValidator`; the record attribute carries
  `[ValidationRoot]`, and reading a validated record without metadata throws.
- **Writing is deterministic and reading lenient by one documented rule**, the same for every application.

### TypeScript client and frontend contributions

- Generated TypeScript output is deterministic and portable: keep the ergonomic direct API and generic
  transport primitive, tuple-aware batching, Zod validation, browser support, and NodeNext support. Generated
  runtime code must not import React, TanStack, Vite, or an application framework.
- The contributions package supplies typed extension points and capability-aware UX composition, not a UI kit,
  route system, or security model. Applications own point payloads, the discovery of their own modules, shell
  composition, and route composition. Duplicate co-visible contribution ids are an error because they are render keys.
- Packaged UI modules are found at build time, never at run time: the `/vite` plugin of the contributions package
  takes the application's direct dependencies marked `"elarion": { "module": … }`, and a module mounts its pages
  through a route factory generic in the parent and the path, registered by the application with one typed line
  (ADR-0165). Do not add a runtime module loader or a route factory typed `AnyRoute`.
- A module's UI package (`web/` in its module folder, ADR-0214) calls only its own module's operations, through its own
  client generated from its module's `rpc-schema.json` with `--framework elarion-ui`, which writes the hook over the
  shell's transport (`generated/module-client.ts`); never bind it by hand. Never import another module's
  client or files, and never spell another module's URL: render the owner's UI entry, meet at an extension point, or
  call an operation of the module's own; link through the owner's link component (`ShellLink` with `module`, a
  module-relative `to` and `params`). A public entry never exports its client, a data hook or a page path. A route
  factory guards with `createRouteFactoryGuards`, and a page gets its params as props from its route. A UI package's
  `tsconfig.json` is `composite` with `bundler` resolution, never `NodeNext`.
- The UI packages (ADR-0112, ADR-0148) are the one place Elarion ships UI. `@swimmesberger/elarion-ui-headless`
  holds the state of the framework's contracts and the shell contract, and its framework-free entry imports no UI
  framework; `@swimmesberger/elarion-ui` holds primitives and components bound to a framework contract. Elarion
  owns behaviour, structure and token names; the application owns token values, the shell's layout and its brand.
  A component enters the styled package only when a bound component uses it, when it binds a framework contract, or
  when two consumers (applications, packaged modules) wrote it already and it needs no new dependency (ADR-0271); no
  application-domain component, no brand, no shell layout. The packages never import generated code: the
  application binds its client with `defineElarionClient`.
- Frontend `when` axes remain strict against the application's declared vocabulary and fail closed for omitted
  axes. They are still UX projections; server-side authorization and feature gates protect the action.
