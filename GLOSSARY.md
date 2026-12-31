---
type: Glossary
title: "Glossary"
description: "Elarion's own terms, opinionated, with the words to avoid."
generated: { by: claude-code/claude-fable-5-2, at: 2026-11-21T11:30:00Z }
status: draft
---
# Elarion

A reusable .NET application framework: an application writes handlers inside modules, source generators emit
the wiring, and opt-in packages project the handlers onto transports and add persistence, events and actors.

This file is the glossary and nothing else: the framework's own terms, one or two sentences each, opinionated,
with the words to avoid. No general programming concepts, project facts, instructions or decisions; those live
in `AGENTS.md`, `docs/`, `specs/` and `docs/decisions/`. A term is defined here in the meaning the guidance and
the published documentation already use; the page that describes its behavior is under `docs/concepts/` or
`docs/capabilities/`. The name `GLOSSARY.md` is the one public domain-modeling skills look for.

## Language

### Application model

**Handler**:
The framework's use-case boundary: one request in, one `Result` out, with no transport concern. A handler is code the
application runs; one that a caller may reach carries `[Operation]` and is an operation, and every transport is a
projection of that one definition (ADR-0245).
_Avoid_: endpoint, controller, command handler, use-case class

**Result**:
The value a handler returns, a success or an `AppError`. Unauthenticated, forbidden, not-found, validation and
conflict outcomes are results, not exceptions.
_Avoid_: response wrapper, envelope, exception (for an expected outcome)

**Declared error**:
An error a handler owns, named in its result: a partial type (a struct or a sealed class) marked
`[DeclaredError(code, kind)]` and one of the cases
of `Result<T, TError1, …>`, beside the value and `AppError`. The operation's error contract publishes it with the type
as its payload (ADR-0170). The pipeline carries the handler's result with the case in it; a stage or a transport that
asks for the failure reads it as an `AppError` carrying the case (ADR-0210). An error the handler forwards by code, or
a decorator adds, is declared with `[ProducesError]` instead.
_Avoid_: error case (for the type), typed error, domain exception, produced error

**Handler pipeline**:
The ordered decorators a generated factory wraps around a handler: the framework's pipeline stages at fixed
positions, with the application decorators in their pipeline slots between them. It is transport-neutral and lives
in core.
_Avoid_: middleware, filter chain, behaviors

**Pipeline stage**:
A fixed position of the handler pipeline that the framework fills when the handler needs it: observability,
authorization, feature gate, validation, idempotency, preview, the transaction stage and others. An application
neither lists nor orders the stages.
_Avoid_: built-in decorator, default pipeline

**Transaction stage**:
The pipeline stage that wraps a command, or an integration-event consumer, in one unit of work.
It stays off for `[NoTransaction]`, and where an outer stage (idempotency, the inbox) already owns the unit of work.
_Avoid_: transaction decorator (for the stage; `TransactionDecorator` is the class that implements it)

**Exclusive stage**:
The pipeline stage that takes the advisory locks of an exclusive command, directly inside the stage that owns the
command's unit of work (the transaction or the idempotency stage), before the handler runs (ADR-0156).
_Avoid_: lock decorator, mutex stage

**Pipeline slot**:
A named place between the pipeline stages where application decorators run: `Outer`, `Admitted` or `Inner`
(`PipelineSlot`).
_Avoid_: pipeline position, hook

**Application decorator**:
A decorator class marked `[HandlerDecorator(slot)]`. It wraps every handler in its scope (its module, otherwise its
assembly) at its slot, narrowed by its generic constraints and its `AppliesTo` predicate.
_Avoid_: decorator list, named pipeline, middleware

**Host-wide decorator**:
An application decorator of the host assembly with `HostWide = true`. It wraps every handler the host composes,
those of referenced assemblies included, through the host's pipeline contributor.
_Avoid_: global decorator, global filter

**Pipeline contributor**:
The `IHandlerPipelineContributor` the bootstrapper generates for the host's host-wide decorators. A handler built
outside the host's assembly asks it, once per handler, which decorators to add at each slot.
_Avoid_: pipeline provider, decorator registry

**Module**:
An application boundary: an `[AppModule]` class at the root of a namespace that owns the handlers, services,
jobs, consumers, actors and client-event topics under it in its assembly, together with its module parts and its
module contract assembly. Everything in it is module-internal except its contracts.
_Avoid_: bounded context, area, slice, plugin (as a name for the code unit)

**Module part**:
An assembly marked `[assembly: ModulePart("Name")]`: more of a module, in an assembly that does not declare it,
whatever its namespace. Its registrations go with the module and behind the module's switch.
_Avoid_: module extension, plugin, satellite assembly

**Database part**:
The module part that holds a module's store and migration scripts for one database, which the module declares with
`[ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Suite.TimeTracking.Sqlite")]` on its module class. It implements the
module's internal store, whose internals the module's generated manifest grants it; a host on a SQL database composes
the module's database part for its database, at the module's version (ADR-0209).
_Avoid_: database variant, provider part, dialect package

**Module contract assembly**:
An assembly marked `[assembly: ModuleContracts("Name")]` that references only `Elarion.Abstractions`: every type in
it belongs to the module and is its export across assemblies, which other modules may inject.
_Avoid_: contract package (which names its NuGet package), API assembly, abstractions assembly

**Module dependency**:
That one module needs another, derived from the types its types (and its parts' types) inject through constructors;
it orders the modules, ties their switches together and is never declared. A read dependency is the other kind.
_Avoid_: DependsOn, module reference

**Switchable module**:
A module the host names in `[assembly: SwitchableModules]`, which configuration can switch off with
`Modules:{Name}:Enabled`; when it is off it disappears from registration, validation and every transport together.
_Avoid_: feature module, optional module, plugin module

**Opt-in module**:
A module whose package does its work without it, which its author declares with `[AppModule("Jobs", OptIn = true)]`; a host
composes it only when it names it in `[assembly: OptInModules]`. Whether configuration may switch it off is another
question, which `[assembly: SwitchableModules]` answers. ADR-0317.
_Avoid_: optional module, feature module, add-on

**Operator module**:
The opt-in module in a battery's package with the operations and the page a person operates that battery with (`Jobs`,
`Workflows`, `Settings`, `AuditTrail`), and the permission sets `Read` and `Operate`. ADR-0317.
_Avoid_: admin module, dashboard, console, management module

**Foundation module**:
A module the host keeps always on, holding a foundation capability other modules assume is present. Every module
the host does not name switchable is always on.
_Avoid_: core module, base module, system module, kernel module

**Module contract**:
The published `[ModuleContract]` interface through which one module calls another synchronously; the
implementation stays internal to the owning module.
_Avoid_: public API of a module, module interface, facade

**Module API**:
The generated, typed, in-process facade over one module's handlers. It is neither a transport nor a way to
publish a module's internals.
_Avoid_: client, SDK, module contract (a different thing)

**Required port**:
A public interface marked `[RequiredPort]` through which a module states that it needs exactly one implementation,
supplied by the host or another module. The host refuses to start while a composed module that is switched on has a
required port with none or with several, and names the module and the port (ADR-0153).
_Avoid_: dependency (which names a module dependency), host service, required service, driven port (outside a
translation)

**Shared port**:
A required port that belongs to no module: a `[RequiredPort]` interface declared in an assembly that is no module's,
such as `IPeopleDirectory` in `Elarion.Abstractions`. Every module that injects it requires it, and the host is
checked for it as for a module's own port (ADR-0204).
_Avoid_: framework service, global port, host service
**Host requirement**:
A service a composed module needs from every host that composes it: one of its required ports, the provider of a
capability its handlers use, such as the audit trail of an `[Auditable]` handler, the settings subsystem when it
declares settings, or the database it is written for, or its part per database (ADR-0209). `ElarionHostRequirements` lists a
module's host requirements from the host's registrations before start, and the start check refuses the host while one
is not provided (spec 0055).
_Avoid_: prerequisite, host dependency, module dependency (which is another module)

**Extension point**:
A typed place that a module or the shell owns and other modules contribute to, any number, none included. On the
backend a public interface marked `[ExtensionPoint]` that the owner consumes as `IEnumerable<T>` (ADR-0153); on the
frontend a token from `defineExtensionPoint`. The owner fixes the payload, the order and what several mean; a
contributor depends on the owner, and no contribution is a designed state.
_Avoid_: slot (which names a pipeline slot), seam (a framework-level replaceable contract), hook, plugin, plug-in point

**Read surface**:
The relations of a module's schema, usually views, that other modules may read and join in the application's one
database, published with `[ReadSurface("schema.name", …)]` on the module class or its contract assembly; every other
relation of the schema is private. The read half of the module's public API: read-only, without a version suffix,
without authorization of its own (ADR-0171).
_Avoid_: public view, shared table, export view, versioned view, data contract

**Read dependency**:
That one module reads another module's read surface, derived at build time from the relations its SQL text and its
`[SqlRecord]` tables name, a name without a schema resolved against the schema snapshot (ADR-0182). It orders the modules and their migration streams but never ties their switches
together, since a switched-off module keeps its tables; a read dependency on a module the host does not compose is a
build error unless it is an optional source (ADR-0171).
_Avoid_: ReadsFrom, data dependency, SQL dependency, module dependency (which comes from what a module injects)

**Optional source**:
A module whose read surface a handler reads under `[OptionalSource("Name")]`: the application may not compose it, and
then the handler answers the generic not-found without running. A module that is composed but switched off still counts
as composed (ADR-0171).
_Avoid_: optional dependency, optional module, soft dependency

**External schema**:
A schema of the application's database that no module owns and that modules may name in their SQL, an extension's
(`cron`) or the application's own when it is not `public`, declared with `[assembly: ExternalSchema("cron")]` on the
host or on the module that relies on it. A relation in a schema that no module owns and that is not declared, `public`
or a system schema is a build error of the host (`ELMOD027`, ADR-0171).
_Avoid_: shared schema, extension schema (for the declaration), unowned schema

**Composing module**:
A module that reads and joins other modules' read surfaces to answer what none of them owns alone, a report or a
statistics page, with views of its own over its required sources at most.
_Avoid_: reporting module, aggregate module, gold layer, read model (for the module)

**Shared kernel**:
The types declared under no module, entities above all, which every module may reference freely.
_Avoid_: common, shared library, core (which names the `Elarion` package)

**Writing module**:
The one module whose code creates, changes and deletes the rows of a shared-kernel entity, named by the entity's
`[WrittenBy]`; every other module only reads it (ADR-0107).
_Avoid_: owner (which is the module a type belongs to), master, data steward

**Kernel service**:
A `[Service]` class declared under no module. The composition entry registers the kernel services of the host and of
every referenced Elarion assembly, through each assembly's generated service registration; no module switch gates
them (ADR-0152).
_Avoid_: shared service, global service, module-less service

**Platform capability**:
A domain-blind mechanism the host offers to all modules through a port declared outside every module.
Domain-aware behavior that is always on is a foundation module instead.
_Avoid_: foundation capability (which is a foundation module), infrastructure service, cross-cutting service

**Host**:
The executable that composes modules and packages, authenticates the caller and binds transports to a wire.
_Avoid_: app (ambiguous), server, startup project

**Public base URL**:
The absolute URL clients reach the application at: scheme, host, port and path base. A module combines it with an
application-relative path to build an absolute URL, through `IPublicBaseUrl`; the host states it as `PublicBaseUrl`
(ADR-0205).
_Avoid_: public origin (an origin has no path), external URL, site URL, base address, instance address (a node's own
internal address)

**Composition entry**:
The one generated `builder.AddElarion(elarion => …)` call through which a host composes Elarion: its modules, the
defaults of the packages it references, and the checks that refuse a host that lacks what a composed module uses. On
the application, `app.UseElarion()` and `app.MapElarion()` complete it (ADR-0152).
_Avoid_: bootstrapper (the generated code underneath), startup, registration call

**Health**:
A host's answer to whether it can do its work, its database included, given at `/healthz` and to the command `health`
(ADR-0272). It decides whether a host gets requests, not whether it is started again.
_Avoid_: liveness (whether the process runs at all), readiness probe, status page

**Database probe**:
The one question whether the host's database answers (`IDatabaseProbe`), behind the health and the wait at the start. Its
answer says whether a failure may pass. The wait asks before the migrations ran, so what they create is not missing.
_Avoid_: ping, connection test, health check (ASP.NET Core's, of which it is one)

**Consuming application**:
An application built on Elarion. The framework never names one and never optimizes for one.
_Avoid_: the app, customer project, downstream (as a noun for a specific application)

### Packages and boundaries

**Abstractions**:
The `Elarion.Abstractions` package: implementation-neutral contracts (interfaces, attributes, markers, data
records) with no runtime-integration dependency.
_Avoid_: contracts package, interfaces project

**Core**:
The `Elarion` package: the dependency-light, transport-neutral runtime behavior over Abstractions.
_Avoid_: kernel, base, the framework (when the one package is meant)

**Seam**:
A replaceable contract with a fixed shape: the contract and its attribute in Abstractions, the
transport-neutral decorator in core, the default implementation in an opt-in package. It is designed for its
strongest intended implementation.
_Avoid_: extension point (a module-owned place others contribute to), hook, plug-in point, abstraction layer

**Ambient state**:
A value that travels on the execution flow (an `AsyncLocal`, a `ThreadLocal`, a `[ThreadStatic]` field) and not on an
object the code holds, so no constructor and no signature shows who depends on it. The packages avoid it: a fact
reaches code as a parameter, a field, a scoped service or the registration it resolves, and a new ambient value needs
a decision record (`AGENTS.md`). ADR-0247 lists the ones that exist.
_Avoid_: ambient context, call context, flow state

**Provider**:
A package that implements a seam for one concrete technology. Replacing it changes no handler attribute and no
DTO.
_Avoid_: driver, backend (except in "feature-flag backend"), adapter (which names a connection adapter)

**Opt-in sibling**:
A package next to core that an application adds only when it uses it; core never depends on it.
_Avoid_: plugin, extension package, add-on

**Battery**:
A capability an application picks by name and can do without: jobs, web push, agents. It is the unit of a package: one battery
is one package, split only for a dependency its other users should not get or for a referencer that must not get the rest. What every
application is built from (modules, handlers and their pipeline, events, the SQL session, role leases) is core and no battery
(ADR-0305).
_Avoid_: feature package, plugin, integration

**Package default**:
The registration a package publishes for the composition entry to call (`IElarionPackageDefaults`): what a host
gets without a call of its own (ADR-0152). The reference makes it available, and a **capability use** registers it
(ADR-0306).
_Avoid_: auto-registration, convention (which names a generator convention), package module

**Capability use**:
The recorded fact that something needs a capability (`ElarionCapabilityUse`): a composed module, a kernel service or a class of the host,
by a declaration such as `[Auditable]` or by a constructor that takes the capability's contract, or the host itself, by saying so.
The package defaults read it, and so does the refusal of a host with a gap.
_Avoid_: capability requirement, dependency (which is a package or module reference)

**Protocol package**:
A package that defines a wire format and its dispatcher without binding a wire (`Elarion.JsonRpc`,
`Elarion.Grpc`).
_Avoid_: transport package (too broad), wire package

**Host package**:
A package that binds a protocol or a subsystem to ASP.NET Core, sockets or another hosting environment. It may
depend on a protocol package, never the reverse.
_Avoid_: integration package, web package

**Transport**:
A projection of operations onto a wire: the operation wire, an `[HttpEndpoint]` route, MCP or gRPC. Transports are
parallel and optional, and none of them carries business behavior. A transport is always a caller's entry: it resolves
the operation's way in, wherever it is started from (ADR-0246).
_Avoid_: API, protocol (which names the format alone), channel

**Operation**:
A handler a caller may reach, exposed under a name (`invoices.create`) that the operation wire, MCP, connections and
agents share. Declared with `[Operation]`, the only declaration that lets a caller in: a handler with a route and a
stream handler need it too, and one on no transport that routes by name (`OperationTransports.None`) is still reached
by its type or its route. A handler without it is no operation: it has no permission and no way in, and the
application sends it through `IHandlerSender` (ADR-0245, ADR-0246).
_Avoid_: RPC method, command (a kind of request), endpoint (which has a route of its own)

**Stream operation**:
A stream handler (`IStreamHandler<TRequest, TItem>`) that carries `[Operation]`: an operation whose answer is a stream
of items, served by the host's mapping (gRPC, server-sent events, a connection) and by none of the transports that
route by name. A transport checks its caller once, at its start, through its way in, `IStreamOperation<TRequest, TItem>`
(ADR-0245, ADR-0246).
_Avoid_: streaming handler, stream endpoint

**Way in**:
The `IOperation<TRequest, TResponse>` registration of an operation (`IStreamOperation<TRequest, TItem>` for a stream
operation), which a transport resolves: the operation's handler pipeline, built a second time with the check of who
may call. A transport, and code that serves a caller through `IOperationSender`, resolves the way in; the application
resolves the handler (`IHandler`, `IHandlerSender`), which checks only resource rules. So what code resolves says who
is calling, and nothing marks a call; a handler without `[Operation]` has no way in (ADR-0246).
_Avoid_: entry point, door, endpoint, application call (there is no such mark)

**Operation wire**:
The transport that serves each operation of a host at its own URL, `POST {prefix}/{operation}` with the request as a
JSON body and `QUERY` beside it for a query, answering with an HTTP status and problem details (ADR-0161). Mapped by
`MapElarionOperations`, at `/rpc` by default; `OperationTransports.Rpc` names it.
_Avoid_: JSON-RPC endpoint (removed; JSON-RPC is MCP's format), RPC endpoint, `/rpc` (which is only its default prefix)

**Tool selection**:
The operations a host offers a model as tools, on MCP or to one agent: those of the modules, client tags and names it
chooses, minus the ones it excludes, among the operations whose transports allow the surface (ADR-0234). The transport
flag says that an operation may be a tool, the selection that it is. Without one an agent gets no tool, and a host that
serves MCP fails its start.
_Avoid_: tool filter, allow list, exposure (which the transport flag decides)

**HTTP API**:
A named set of `[HttpEndpoint]` routes, declared by their handlers or their module with `[HttpApi("name")]`, that the host
maps under a prefix of its own with `MapElarionHttpApi`, with its own conventions and its own OpenAPI document
(ADR-0233).
_Avoid_: API surface, surface (a read surface is another thing), endpoint group (a module's route group)

**EF Core adapter**:
What Elarion offers an application that has an EF Core `DbContext`: a closed list of features that puts the context on the
SQL session and gives a table that has not moved the guarantees of one that has (ADR-0303). The way to data is the SQL
session; an extension of the list needs a decision record.
_Avoid_: EF tier, host tier, EF Core support, EF integration

**Scale tier**:
The size Elarion is built for: one to ten nodes, vertical first, on the one PostgreSQL the application already runs. One
node is the default, and what only several need is opt-in. Beyond it a seam is replaced; a default does not grow.
_Avoid_: small scale, enterprise scale, supported scale

### Source generation

**Generator**:
An incremental Roslyn source generator bundled by a public package. It discovers through syntax providers and
emits deterministic, AOT-safe code and compile-time diagnostics.
_Avoid_: codegen, scaffolder, template

**Bootstrapper**:
The registration and transport-mapping code a host gets generated, an executable that is no test project unless
`ElarionBootstrapper` says otherwise; the one canonical path by which modules reach the container and the transports,
called through the composition entry.
_Avoid_: startup code, registration helper, composition root (for the generated part)

**Manifest**:
The assembly metadata a generator emits so a generator in a referencing assembly can discover what the
assembly declares, without scanning its symbols.
_Avoid_: registry, catalog (which names a runtime list), index

**Build-time export**:
The build step of `Elarion.AspNetCore.SchemaGeneration` that runs the application until its host has started, inert
(no hosted service runs but the web host's own), and writes the host's contracts from it: the schema, each UI
package's schema and each OpenAPI document. `BuildTimeExport.IsRunning` tells startup code that it runs under a
build-time export, Elarion's or Microsoft's (ADR-0236).
_Avoid_: schema generation (the old name), document generation, design-time host

**Schema**:
`rpc-schema.json`, exported from the handlers by `OperationSchemaExporter` (`Elarion.Schema`); the single input of the
generated TypeScript client, which `@swimmesberger/elarion-client-generator` writes. It names the operation wire's
prefix and each operation's module, and can be exported for one module, whose client it then is (ADR-0162, ADR-0169).
_Avoid_: OpenAPI document (a different artefact), contract file, IDL, JSON-RPC schema

**Module JSON context**:
A `JsonSerializerContext` that belongs to a module by the membership rule (under its namespace, or in one of its
parts), written by hand for a contract shape the generated JSON metadata does not describe. The module's generated
registration contributes it to the canonical JSON options; nothing names it by hand.
_Avoid_: module resolver, JSON hook, `GetJsonTypeInfoResolver`

**Generated JSON metadata**:
`{ModuleClass}ElarionJsonMetadata`, the `JsonTypeInfo` metadata Elarion's generator writes for the types the
framework serializes for a module (handler contracts, events, durable object states, `[SqlJson]` properties) and every type
they reach. Contributed after the module's JSON contexts.
_Avoid_: generated context (System.Text.Json's generator writes contexts), module serializer, reflection metadata

**Shared JSON context**:
A `JsonSerializerContext` an assembly announces with `[assembly: SharedJsonContext]`, whose types every module leaves
out of its generated JSON metadata and contributes the context for instead, once. Either the shared JSON metadata or a
hand-written context of a shared library (ADR-0180).
_Avoid_: shared resolver, common context, kernel context

**Shared JSON metadata**:
`ElarionSharedJsonMetadata`, the shared JSON context Elarion's generator writes in an assembly marked
`[assembly: SharedJsonMetadata]`, for its shared roots and every type they reach, so a type many modules reach is
described once. The roots are the types under no module that the assembly's own modules reach, or, in an assembly
without modules, its public types under no module that can be contracts (ADR-0180, ADR-0187).
_Avoid_: shared generated metadata, assembly metadata (the manifest's word)

### Authorization, gating and validation

**Requirement**:
A declarative condition of who may call an operation: `[RequirePermission]`, `[RequirePermissionFor]`,
`[RequireRole]`, `[RequireClaim]`, `[RequirePolicy]` or `[RequireAuthenticated]`, declared on the operation in place of
its operation permission. The handler pipeline checks it where a caller enters, whatever the transport and the
provider, and never when the application sends the handler in process (ADR-0245). `[RequireResource]` declares a
resource rule instead.
_Avoid_: policy (an ASP.NET host concept), guard, permission check

**Statement about callers**:
An attribute that offers a handler to callers or says who may call it: `[HttpEndpoint]`, `[McpTool]`, a requirement
or `[AllowAnonymous]`. It concerns an operation only, so on a handler that is no operation, carried or inherited, it is
the build error `ELAUTH019` (ADR-0245).
_Avoid_: caller attribute, exposure attribute

**Resource rule**:
The rule that decides which records of a type a principal may access for a resource operation, one per entity
or SQL record, declared with `[ResourceFilter<T>]`: the list filter composes it into a query, and
`[RequireResource]` asks it about the one record a request names (the point check), on every call of the handler that
declares it, against the scope's user (ADR-0095, ADR-0245, ADR-0287). It is made of grants, of which a row needs one, and
scopes, of which it needs all.
_Avoid_: record rule, row rule, resource policy

**Operation permission**:
The permission an operation that declares no requirement takes: an authenticated caller must hold the permission named
like its operation (`invoices.create`). A declared requirement replaces it and `[AllowAnonymous]` removes it. Only an
operation has it; a handler that is no operation, a job's or an event consumer's, has none, unless it carries
`[Operation]` too (ADR-0245).
_Avoid_: default permission, implicit role, derived verb (`invoices.write`)

**Permission grant**:
The host's statement of who holds permissions, given to `UseAuthorization` (`GrantAll("admin")`,
`Grant(role, …)`, `GrantAllToAuthenticated()`, `GrantFromClaims()`). The default permission checker combines the
grants with the caller's permission claims. A grant names permissions and permission sets, and the SQL tier's
permission gates decide by it too (ADR-0217).
_Avoid_: role mapping, permission seed (seeding writes claims to a store)

**Permission ceiling**:
The permissions and permission sets a principal names in `elarion:permission-ceiling` claims, beyond which it holds
nothing: a caller with a ceiling holds a permission only when its user holds it and the ceiling names it, and passes
only operations that require a permission. It cuts a caller only, never a handler the application sends in process.
An API token sets one (ADR-0237, ADR-0245).
_Avoid_: scope (the app password's), token permissions, permission filter, restriction

**Permission set**:
A described bundle of one module's permissions that together let a caller do one task with the module ("Book time",
`timeTracking:bookTime`). The module's author declares it with `[PermissionSet]`, and its contents follow the module's
version. The host grants it to roles as it grants a permission; code never checks it. Named after a task, never a
person (ADR-0217).
_Avoid_: role (what a person is), module role (the PostgreSQL role), permission group, bundle, duty, policy, scope,
super-claim, and "set of permissions" for a catalog slice

**Role**:
A name for what a person is to the organization (`accountant`, `teamLead`), carried on the principal as a role claim
(`IsInRole`). The identity provider or the user store defines it and its members; Elarion reads it and never defines
one. The host grants permission sets and permissions to it, and a module never names one (ADR-0217).
_Avoid_: group (the people directory's), permission set (the module's), profile, persona

**Effective permissions**:
The permissions a caller holds: the union of the host's grants to the caller's roles and to every authenticated
caller, with permission sets expanded, and the caller's permission claims, as the permission checker answers
(ADR-0217).
_Avoid_: entitlements, rights, granted claims

**Catalog slice**:
A view of the generated permission catalog that a grant can name: `ElarionPermissions.Queries`, `.Commands`, a
resource's permissions (`ElarionPermissions.Invoices.Commands`), `ByResource`, `ByVerb`, `ByModule`. It is cut from
what exists, so it grows with every new operation; a permission set states a task instead (ADR-0217).
_Avoid_: permission set, permission group

**Grant snapshot**:
The committed file, `elarion-grants.json`, that lists the effective permissions of every role a host's grants name and
of every authenticated caller, sets expanded. `ElarionGrantSnapshot.VerifyAsync` rewrites it and fails when it
differs, naming what each role gained and lost, so a module update that widens a role is a reviewed diff
(ADR-0217).
_Avoid_: permission snapshot, role export

**Resource (invalidation)**:
What an operation reads (a query, `[Reads]`) or writes (a command, `[Writes]`), as a plain lower-case string; by default
the operation name's prefix up to the last dot. A successful command invalidates, in the generated client, every query
that reads a resource it writes, and on the server the cache entries tagged with it. It is the default cache tag of a
`[Cacheable]` query and the default resource type of an audit record; an explicit cache tag may still name something
else.
_Avoid_: invalidation tag, query tag, cache key (for this)

**Permission checker**:
The one synchronous decision whether the current caller holds a permission (`IPermissionChecker`). The permission
gate, handler code, members visible by permission and the client snapshot all ask it, so a host changes what a caller
holds in one place; the default answers from the permission grants and the caller's permission claims.
_Avoid_: `HasClaim` on the permission claim type, permission service

**Member-scoped permission**:
A requirement whose permission depends on a request member (`[RequirePermissionFor]`): the member's enum value names
the resource (`[PermissionResource]`), the handler names the verb, and `AnyOf` permissions may satisfy it instead.
_Avoid_: dynamic permission, conditional permission, resource permission (a resource check is `[RequireResource]`)

**Member visible by permission**:
A response member marked `[VisibleWith]`: the handler fills it for everybody, and the handler pipeline answers it as
null for a caller who does not hold the permission.
_Avoid_: field-level security (a database concept), masked field

**Decision**:
A question a valid command asks its caller before it runs ("import this possible duplicate?"), declared with
`[RequiresDecision]`, asked with `AppError.DecisionRequired` and answered through the request's `Decisions`, once or
per item.
_Avoid_: confirmation flag, confirm conflict

**Rate limit policy**:
The name under which a host says how often one caller may call, and which an operation names with `[RateLimit]`. Every transport
asks it before it reads the arguments of a call, and all of them share one count (ADR-0286).
_Avoid_: throttle, quota, rate limit decorator

**Feature gate**:
A runtime gate on a handler, keyed by a declared feature flag. A closed gate answers with the generic
not-found outcome so the flag's name is not leaked. It is not module enablement.
_Avoid_: feature toggle, feature switch, module flag

**Feature variant**:
A service implementation selected per request by a feature flag's variant.
_Avoid_: A/B implementation, strategy flag

**Configuration variant**:
A service implementation selected once per process by configuration.
_Avoid_: feature variant (a different thing), environment switch

**Principal directory**:
The stored side of who a principal is: which roles and which effective claims each principal holds, as
queries (`IPrincipalDirectory<TKey>`) or statements (`ISqlPrincipalDirectory<TKey>`). It lets a resource rule list the principals a record is visible to, and it must agree with the
principal the host builds at sign-in.
_Avoid_: user directory, permission holders, role store

**People directory**:
`IPeopleDirectory`, the host's answers about the people and groups a module knows by id: their display names, and
the groups each person is in, for many ids in one call, in the scope's tenant. A person is any principal the host
names, a service account included; an id the host does not know is left out. A shared port (ADR-0204).
_Avoid_: user directory, principal directory (the roles and claims as queries), member directory, address book

**Client capability**:
The read-only projection of modules, flags and grants a frontend receives to adapt its user interface. It
hides and adapts; it never enforces.
_Avoid_: permission (on the client), client-side authorization

**Validation root**:
A type the validator checks as a whole: a handler request, or a type marked `[ValidationRoot]` that is validated
outside a handler request. Its module's generated metadata covers it and everything reachable from it.
_Avoid_: validated type, validation target

**Value field**:
What a form asks for to get a value whose type it does not know, such as a setting: the kind of the value, the limits its
declaration states, its choices, and the members of a record (`ValueField`).
_Avoid_: form schema, input descriptor, setting metadata

**Omitted member**:
A request member the caller did not send at all, as opposed to one sent as `null`. A nullable member that is omitted
binds `null` unless the request requires its presence (`[PresenceRequired]`).
_Avoid_: missing value, undefined member

**Set placeholder**:
A stand-in for a set of the store a query runs against (`QuerySets.Of<T>()`), which a rule can be composed over
without holding the store; the store's query provider puts its own set in its place when the query is compiled.
_Avoid_: lazy set, deferred DbSet

**Refused body**:
A request body the canonical serializer could not read as the request type: a required member is missing, a member
is `null` that does not admit it, or a value does not fit its member. Answered as invalid params with the members
named, before the handler pipeline runs.
_Avoid_: deserialization error, malformed params

**Decimal scale**:
The number of decimal places a decimal value may carry, the `s` of a `numeric(p, s)` column, declared with
`[MaxDecimalPlaces]` and exported as `multipleOf`.
_Avoid_: precision (the total digit count), decimals

### Events and live updates

**Domain event**:
An event delivered inline, in the caller's scope and transaction. Its consumers share the transaction, and a
failing consumer fails the command.
_Avoid_: internal event, in-process event, notification

**Integration event**:
An event recorded with the caller's unit of work and delivered after commit in an independent scope; the only
broker-portable plane. The durable bus keeps it as an entry of a journal and
delivers it to each consumer (ADR-0275).
_Avoid_: external event, message (alone), domain event (a different plane)

**Event plane**:
One of the two transaction-defined ways an event travels, domain or integration. An event belongs to exactly
one.
_Avoid_: channel, bus (which names the pub/sub mechanism), tier

**Consumer**:
Code that reacts to an event, or a handler that reads a journal from a position of its own (`[ConsumeJournal]`). The
handler form runs the full handler pipeline; the method form is for a lightweight side effect of an event that does not
need it. A consumer never returns a reply, and an actor is never one (ADR-0309).
_Avoid_: subscriber, listener, event handler (which reads as a handler)

**Delivery**:
One integration event on its way to one consumer: a message of the queue `events`, written when the consumer's position in
the journal passes the event, named after the consumer, retried and dead on its own.
_Avoid_: outbox message, outbox row, dispatch, subscription

**Inbox**:
The idempotency store as it dedupes the handler-form integration consumers of a bus other than the journal (the
in-memory bus, a broker). A delivery of the journal needs none: its message ends in the consumer's transaction.
_Avoid_: dedupe table, processed-messages table

**Client event**:
An after-commit, at-most-once, latest-wins hint sent to the browser, telling it to query again. It carries a
light payload and is not a durable event plane.
_Avoid_: push notification (which names Web Push), real-time event, live update, message

**Topic per store**:
A client-event topic (`[PerStore]`) whose subscribers receive only what was published for the store their stream was opened in; the
server takes the store from the request (ADR-0240, ADR-0327).
_Avoid_: per-tenant topic, tenant channel

**Message**:
One piece of work in a queue: claimed by one worker or taken by one outside consumer, tried again when it fails, and deleted
when it is done (ADR-0275, ADR-0291). It is sent under a **name**, which its one consumer is found by.
_Avoid_: task, item, envelope

**Dead message**:
A message that is not tried again, because its attempts are used up or its error allows no retry. It is kept with its
error until an operator sends it again or takes it out (ADR-0275).
_Avoid_: poison message, dead letter

**Outside consumer**:
A program or device outside the application that is the consumer of a queue's messages. The application takes a message for it, for
a time, and ends the message when it reports (ADR-0291).
_Avoid_: remote worker, pull consumer, subscriber, poller

**Journal**:
Entries of one kind in the order of their commits, kept for a time and read by any number of consumers, each with a
position of its own. Reading takes nothing out (ADR-0275). The change journal of a calendar collection is
not one.
_Avoid_: log, topic, event store, stream

**Entry**:
One fact in a journal. It gets its number after its commit and is never changed (ADR-0275).
_Avoid_: record, event (an integration event becomes an entry)

**Position**:
The number of the last entry a consumer of a journal is done with. It moves in the transaction of the consumer's writes
(ADR-0275).
_Avoid_: offset, cursor, checkpoint

**Private queue**:
The queue of one consumer of a journal, `journal:{consumer}`: an entry it failed for waits there, and the later ones of its
key behind it, while the consumer goes on with the others (ADR-0275).
_Avoid_: retry queue, dead letter queue, error topic

**Ordered stream**:
A stream whose items carry a number, so a reader sees each one in order and goes on where it was; used only when a lost
message makes the consumer wrong and not merely stale. The numbers come from one live sequencer per key (`StreamHub`),
whose positions name it because every hub counts from 1 (ADR-0309), or from a journal (`IJournalReader<T>`).
_Avoid_: event stream, feed, client event (a different guarantee)

**Webhook event**:
An event a module declares for systems outside the application, with a name and a body written for them. It is never an
integration event sent as it is (ADR-0312).
_Avoid_: external event, public event, webhook (alone, which leaves the direction open)

**Webhook endpoint**:
A URL a user registered to receive webhook events, with the event types it chose and a secret. It belongs to the application, or to
a tenant where one instance serves several (ADR-0312).
_Avoid_: webhook subscription, target, callback URL, hook

**Webhook delivery**:
One webhook event on its way to one webhook endpoint: a record that stays, and a message with the same id (ADR-0312).
_Avoid_: webhook call, notification, attempt (which is one request of it)

**Webhook receiver**:
The type by which a module takes the webhooks of one sender outside the application. Each is checked by its signature, stored
once and handled from a queue (ADR-0313).
_Avoid_: webhook handler (the handler is what works on it), incoming endpoint, listener

### Mail

**Mail**:
An e-mail the application sends to one person: a record of what is sent and of what became of it, and a message of the queue
with the same id (ADR-0311).
_Avoid_: message (which names a queue's), e-mail message, notification

**Mail service**:
The system outside the application that takes a mail over HTTP and passes it on, such as Resend or a relay that speaks its
request shape (ADR-0311).
_Avoid_: mail provider (a provider is a package), mail gateway, SMTP server

**Mail account**:
What the application sends with: the mail service, its address, a name for the account and its API key, the sender and the
reply address. Where one instance serves several tenants, each can have its own (ADR-0311).
_Avoid_: mailbox, mail settings, sender identity

**Mail receipt**:
What the mail service knows about a mail it took. "Taken" is not "sent", so the receipt is followed until it is final
(ADR-0311).
_Avoid_: delivery status, read receipt, acknowledgment

**Uncertain mail**:
A mail for which nobody can know whether it was sent: a call had no answer, and the mail service no longer remembers its key
or says so itself. Nothing sends it again; a person who learned what happened settles it (ADR-0311).
_Avoid_: failed mail (which is certain), unknown, lost mail

**Captured mail**:
A mail that a host without a mail service, in Development or in a test, kept and did not send (ADR-0311).
_Avoid_: fake mail, sandbox mail, preview

### Actors and connections

**Actor**:
A class with a key per instance whose calls run one after the other in the memory of one process, behind a generated typed
facade. Each process has its own for a key, and it keeps nothing that outlives the process. It is justified only when what it
guards is alive in memory (a live resource, or hot values that may be lost), never as a substitute for a table with a
version column (ADR-0309).
_Avoid_: grain, agent, worker, service

**Job**:
A command whose handler declares `[Job("name")]`, stored in the caller's unit of work and run later by a worker of any
node, whoever enqueued it: a command, a schedule or an operator (ADR-0221). It is a message of a queue and a record with
the same id, which keeps what people see of it (ADR-0275). Its handler is no operation unless it also
carries `[Operation]`, which lets callers run it now (ADR-0245).
_Avoid_: task, background job, message, ticker

**Worker lease**:
The row one running process renews to show that it lives; its messages go to others when the renewal stops. A message has
no lease of its own: the worker and the attempt it was claimed with keep a worker that was given up from finishing it.
_Avoid_: heartbeat, visibility timeout, job lease

**Resting worker**:
A worker of queues or journals that is alone on a host of one node. It asks the database when something is due, when a commit of its process tells it to,
and twice a minute in any case, and leaves out what only finds other workers (ADR-0322). Its lease goes on.
_Avoid_: idle worker (which has nothing to do, on any host), sleeping worker, single-node mode

**Job across tenants**:
A job of the whole application (`[OwnStore]` beside `[Job]`), which runs once, in the application's own store. Every other job
is in the store it was enqueued in (ADR-0224).
_Avoid_: global job, system job, host job

**Schedule**:
A cron expression or an interval beside a job (`[Schedule]`) that enqueues it by the clock, once per cluster. It only
enqueues; what runs is a job (ADR-0221). An independent agent can have one as well, set by an administrator while the
application runs, which gives the agent a task (ADR-0328).
_Avoid_: scheduled job (as a kind of its own), recurring job, trigger, timer

**Planned time**:
The time of its schedule that a run stands for (`IJobContext.PlannedFor`). A run that covers several times, such as the
one run after a downtime, is planned for the latest of them; a job enqueued otherwise has none.
_Avoid_: fire time, scheduled time, due time (a job's due time is when it may start)

**Node timer**:
A method that repeats the work of one process in memory, on every node (`[NodeTimer]`). It is not a job: it has no name,
retry or history.
_Avoid_: background job, scheduled job, local schedule

**Queue**:
Where messages wait (ADR-0275): each name has one of its own unless its handler shares one. A job waits in a queue as
well: the `Queue` of its `[Job]` (`"default"` otherwise), or one of its `OtherQueues` that the enqueue names in
`JobOptions.Queue`. A queue has limits per node and across nodes, a priority and a weight, and an operator can pause it:
no node starts anything of a paused queue until it is resumed, while sends are accepted.
_Avoid_: topic, channel, lane

**Blocked job**:
A job that waits behind an earlier one of its key, whose jobs run in order (`[JobKey(…, InOrder = true)]`), and is not due
until that one gives its place up: when it succeeds, is cancelled or is skipped (`JobInfo.Blocked`, ADR-0260).
_Avoid_: pending job, stuck job, queued job

**Queue priority**:
A whole number in the configuration of a queue (`Elarion:Queues:ByName:{name}:Priority`, `0` when unset). A node offers
its free places to the queue of the highest priority first; a queue below gets what the queues above did not take.
It belongs to the queue, never to a single job.
_Avoid_: job priority, weight (which shares places among queues of one priority), share

**Queue weight**:
A whole number in the configuration of a queue (`Elarion:Queues:ByName:{name}:Weight`, `1` when unset). The queues of one
priority share the jobs a node starts in proportion to their weights while they have due work; a queue alone takes every
place. It counts starts, not running time, and belongs to the queue, never to a single job (ADR-0253).
_Avoid_: share, quota, tier priority, job weight

**Overdue job**:
A waiting job whose due time has passed. The worker's warning names an overdue job only after a minute, and never one of
a paused queue.
_Avoid_: late job, stuck job

**Postponed job**:
A waiting job whose handler answered `AppError.RetryAfter(delay)`: nothing failed, so it waits for the delay and uses up
none of its attempts. The delays add up to its postponed time, and a postponement past the bound `[Job(MaxPostponed)]`
(a day by default) ends the job as failed (ADR-0252).
_Avoid_: snoozed job, busy wait (which spins), rescheduled job, deferred job

**Queue hold**:
A time until which no node starts a job of one queue in one store, set by a job that postpones itself with
`holdQueue: true`, so that the queue's other jobs do not call a busy service meanwhile. It ends by itself, or when an
operator resumes the queue; a pause, by contrast, holds until it is resumed (ADR-0252). The same for one key of a queue is a
**key hold**: the messages of that key wait and all others go on (ADR-0314).
_Avoid_: rate limit, backoff, throttle, pause (which is an operator's and has no end of its own)

**Job key**:
A scope and a value of the command, declared with `[JobKey]`: no two running jobs share one, on any node. It promises no
order (ADR-0221).
_Avoid_: partition key, concurrency key, lock

**Once-key**:
A text a caller gives an enqueue so that the same enqueue again adds no second job, for as long as the first one is kept.
It says nothing about two jobs running at a time; that is the job key. The once-key of a mail is free again when that mail
certainly did not arrive (ADR-0311).
_Avoid_: idempotency key (which belongs to a command), deduplication id

**Hint**:
A short text without a guarantee by which a node tells every node of the host, itself included, that something changed (`INodeHints`, ADR-0300).
It is sent after the commit when a poll would find the change anyway, and with the commit when nothing else would (`ICommitHints`). It says where to
look and not what is there (only a client event travels whole), and a node knows when it may have missed one. It leaves the process only on a host with several nodes, there as a `NOTIFY` of PostgreSQL.
_Avoid_: signal (a workflow's), notification, event, message

**Eviction**:
Taking the cached results of a tag out of the memory of every node, by a hint that goes with the commit of the command that made them old. A
rollback evicts nothing (`[CacheInvalidate]`, ADR-0301).
_Avoid_: purge, flush, cache clear

**Current answer**:
An answer that contains every change committed before the question, on whatever node. A request asks for it with `Cache-Control: no-cache`; work that
is no request always gets it. It still comes from the cache when nothing changed (`ICacheFreshness`, ADR-0301).
_Avoid_: fresh read, cache bypass, strong consistency

**Durable object**:
A class with a key per instance, typed methods, a small state and one alarm. Each call is a **turn**; one that may change
the object is a database transaction under its lock, on any node. It keeps nothing in memory between turns, which is what
an actor does (ADR-0231).
_Avoid_: grain, entity, virtual object, persistent actor, durable state (as a thing of its own)

**Alarm**:
The one moment at which a durable object acts by itself. It is stored with the object's state, setting it again replaces
it, and a message merely wakes the object for it.
_Avoid_: timer, reminder, schedule

**Job progress**:
How far a running job says it is: a percentage or none, a short text or none, and the time of the report
(`IJobContext.ReportAsync`). Every node answers the latest one in `JobInfo.Progress`. It is not part of the job's
transaction, so it stays when the attempt fails.
_Avoid_: job status (the state is `Running`, `Failed` and so on), completion

**Saved state** (of a job):
The one value a job keeps across its attempts with `IJobContext.SaveAsync` and reads with `LoadAsync`: a cursor that
says where the work stands, so the next attempt, a takeover after a crash and a retry by an operator go on from there.
_Avoid_: checkpoint, job data, result

**Superseded job**:
A job that ended without success because a newer one of the same name and key waits in its place.
_Avoid_: replaced job, skipped job

**Interrupted job**:
A job that a dead process or a shutdown cut off and that does not start again unasked, because it declares so or because
its worker died three times. It is not failed, and it
has nothing to do with an agent's interrupt.
_Avoid_: stale job, orphan, zombie

**Workflow**:
A class whose one method calls handlers as named steps, sleeps and waits for signals, and goes on after a crash from
the steps already recorded. One execution of it is a **workflow run**.
_Avoid_: saga, orchestration, process manager, pipeline

**Workflow step**:
One command or query a workflow run sends under a name; its result is recorded once and returned on every replay.
_Avoid_: activity, stage

**Undo**:
The command a workflow step names to take itself back, sent when the run ends with an error, the last step's first.
_Avoid_: rollback (which is a transaction's), compensation handler, saga

**Signal**:
A value sent to one workflow run under a name and type the workflow declares, kept when it arrives before the run waits
for it. A fact for any number of
listeners is an integration event.
_Avoid_: external event, message, callback

**Stalled run**:
A workflow run whose recorded steps no longer fit the code. It waits for code that fits or for an operator, and is not
failed.
_Avoid_: broken run, non-deterministic run

**Role lease**:
A PostgreSQL lease that makes exactly one instance hold a long-lived application role: a row of
`elarion_role_leases`, renewed on the SQL session with or without EF Core. It elects a holder, tells it when its hold ends (`HoldEnded`), and routes
nothing: work reaches the holder as a message or a job with the role (ADR-0310). It is not a distributed-lock API.
_Avoid_: leader lock, distributed lock, mutex

**Connection**:
A bidirectional client link managed by the connection seam. It is justified only for interactive command
rates, a link that is itself state (a device link), or server-to-client calls.
_Avoid_: socket, session (a per-connection state object), channel

**Client call**:
Something the application asks one connected client and waits for: sent once, answered within seconds or not at all, and never kept
for a client that is away (ADR-0282).
_Avoid_: client command (which is stored and waits), client event (which nobody answers), push, reverse RPC

**Client command**:
Something a principal's client is to do once, stored until the client gets it or it expires, and ended with an outcome that can be read
(ADR-0293). It belongs to a principal in a tenant. A device command follows the same rules and is sent through `IDeviceCommands`,
which checks the device first.
_Avoid_: client call (which is never kept), job (which any worker may run), message (which only carries it), downlink

**Close reason**:
Why the server ended a connection: `Requested`, `Replaced`, `Revoked` or `ServerStopping`. A connection the client left or
that failed has none (ADR-0268).
_Avoid_: close code (the status of a WebSocket, which an adapter derives from it), disconnect reason

**Sign-in check**:
What says, for principals with an open connection or stream, whose sign-in no longer holds because the credential or the account was
withdrawn. There is one per kind of credential, and it is asked again for as long as something is open (ADR-0290).
_Avoid_: session validation, access check (whether a principal may do something is authorization), revocation list

**Open sign-in**:
An entry in a node's list of what it holds open for signed-in principals, a connection or a stream, which ends when a sign-in check
says so (ADR-0290).
_Avoid_: session, open connection (a stream is none), presence (which is about a device being there)

**Adapter**:
The part of a connection that owns framing and the transport lifecycle (WebSocket, TCP, simulated).
_Avoid_: transport (which names a handler projection), driver

**Codec**:
The part of a connection that encodes and decodes its protocol.
_Avoid_: serializer, parser, framer (which is the adapter's job)

### Persistence and files

**SQL session**:
The scoped `ISqlSession` of a request scope: it owns the scope's one connection and its transaction, on both host
tiers, and it is the scope's unit of work (`IUnitOfWork`). Registering the database registers it. Statements on it
join its transaction; an EF Core context enlists in it (ADR-0142).
_Avoid_: SQL unit of work, EF unit of work, DbSession, connection (the session owns one)

**Statement batch** (SQL tier):
Several different statements, written by hand or declared, that are sent to the database in one round trip and answer one
typed result each, `db.CreateBatch()` on a session. It runs in the session's transaction, or is all or nothing on its own (ADR-0263).
Not for many rows of one record, which is an insert of many rows or a copy-in.
_Avoid_: multi-query, query futures, pipeline, bulk operation

**Batch driver** (SQL tier):
What a provider's package tells a statement batch: which of its statements the database has completed
(`ISqlBatchDriver`, on PostgreSQL `PostgreSqlBatchDriver`). A session has the one of its database; without one a batch
runs its statements one after another (ADR-0263).
_Avoid_: batch service, batch provider, batch strategy

**Protected column**:
A column that only ever holds a payload encrypted at rest, never a plaintext: on a SQL record and on an entity of the EF Core
adapter a property of type `ProtectedValue`, stored as text. The application protects and unprotects through the column
protector; neither encrypts or decrypts (ADR-0206, spec 0056).
_Avoid_: encrypted column, secret column, [Protected] property

**Protected value**:
`ProtectedValue`, the stored payload of a protected column, scheme and ciphertext. No member answers the plaintext,
and it prints and serializes as nothing.
_Avoid_: ciphertext (it carries the scheme too), encrypted string

**Column protector**:
`IColumnProtector`, which protects a plaintext into a protected value for a purpose and unprotects one back, saying
whether to write it again under the current key. `Elarion.DataProtection` implements it over the Data Protection key
ring secret settings use, under a root purpose of its own.
_Avoid_: column encryptor, cipher, setting value protector (the settings seam)

**Key ring**:
The keys ASP.NET Core Data Protection encrypts with, and their revocations. It protects secret settings, protected
columns, device keys, the VAPID private key and sign-in cookies. Whoever loses it loses them (ADR-0227).
`Elarion.DataProtection` keeps it in the application's database, under the master key (ADR-0261).
_Avoid_: key store, keychain, DataProtection keys

**Master key**:
The one secret an application keeps outside its database: 32 random bytes, made by the application's own command, under
which the key ring in the database is encrypted. While it is being changed, a host also holds the previous master key
(ADR-0261).
_Avoid_: root key, passphrase, password, encryption key

**Master key id**:
The name of a master key, derived from it one way. It stands beside each entry of the key ring and in messages, and
says nothing about the key (ADR-0261).
_Avoid_: fingerprint, key hash

**Device**:
A piece of an application's own hardware that Elarion knows as a row: with an id, a kind, a name and a state (`Pending`,
`Active`, `Blocked`, `Retired`). It exists before it is paired (ADR-0269).
_Avoid_: thing, node, client, terminal

**Device kind**:
What sort of device a device is, a name in the application's words such as `greenhouse.valve`. It decides the device's role
(ADR-0269).
_Avoid_: device type, model (which is a version of its hardware), class

**Hardware id**:
What a device says identifies its chip, such as a MAC address. It is a claim and never signs anybody in (ADR-0269).
_Avoid_: serial number, device id (which Elarion or the application assigns)

**Device key**:
The symmetric key a paired device proves itself with: made when the device redeems its pairing code, held by the device
and by the server, and replaced by pairing again. It signs a challenge and never travels after pairing (ADR-0054).
_Avoid_: device secret, device token (which is sent, and stored as a hash), API key

**Device token**:
The bearer credential of a paired device, `{deviceId}.{secret}`, made by the device or by Elarion when it pairs and stored
as a hash. It signs the device in on every endpoint and needs TLS (ADR-0269).
_Avoid_: device key (which signs a challenge), API token (an app password's), access token

**Contact**:
Any sign that a device is there: a request it signed in for, a message on its connection, a report, or an open connection
whose endpoint demands an answer to its pings. The time of the last one is kept in its row (ADR-0270), on a host of one node
minutes late, because the node answers it from memory (ADR-0322).
_Avoid_: heartbeat (one way a device makes contact), ping

**Presence**:
Whether a device is there, as the application shows it: `Online`, `Offline` or `Unknown`. A device is offline when its last
contact is longer ago than its kind allows; that is marked once, by whichever node notices (ADR-0270).
_Avoid_: connection state (a device that polls has none), device state (which says whether it may sign in)

**Device report**:
What a device says about itself, all of it optional: the versions it runs, how long it has been up, its device status and
entries for its device history (ADR-0270).
_Avoid_: telemetry (measurements, which are the application's), hello

**Device status**:
The newest document a device reported about how it is, in the type its kind declares. Each one replaces the one before
(ADR-0270).
_Avoid_: device state (which people change), shadow, twin

**Device history**:
What happened to one device, as entries by the device and by Elarion, kept for a limited time. It is no audit trail
(ADR-0270).
_Avoid_: device log, event log

**Device configuration**:
How the application wants a device to be, a document the application keeps and answers when a device needs it. Elarion stores
only its versions: the one wanted, the one applied and the one that failed (ADR-0280).
_Avoid_: settings (which belong to people and the application), desired properties, shadow

**Device command**:
Something a device is to do once (ADR-0280). It follows the rules of a client command and is kept beside those, but it is for one device
of the registry and one kind, and is sent through `IDeviceCommands` (ADR-0293).
_Avoid_: job (which any worker may run), message (which only carries it), downlink

**Device protocol**:
What a device and an application say to each other: JSON-RPC 2.0 at one address, over a device link or by `POST` (ADR-0280).
_Avoid_: device API

**Device link**:
The one connection of a device, a WebSocket with the subprotocol `elarion.device.v1`. A device that sleeps has none (ADR-0280).
_Avoid_: session, channel, tunnel

**Device release**:
An image of new device software with its manifest, which says for which kind and hardware it is, and the signature the
build made of the manifest. Its number rises with each release of the kind, and it never changes (ADR-0281).
_Avoid_: firmware file, package, version (which is one member of its manifest)

**Device rollout**:
A device release being offered to the devices it fits: a few first, then a number at once, until too many fail or somebody
stops it. It has no list of devices (ADR-0281).
_Avoid_: campaign, deployment, update job

**SQL record**:
A `partial` type marked `[SqlRecord]`, one row of a table or view: the SQL tier's generator writes its mapper and,
when a property is marked `[SqlKey]`, its key statements, at build time and without reflection (ADR-0058, ADR-0137).
The SQL tier's counterpart of an EF Core entity.
_Avoid_: row record, entity (EF Core's term), row DTO, model

**Search column**:
A stored generated column that holds what people may look for in a record, folded by `elarion_search_text`: lower case, without
accents, with one space for whatever is no letter or digit. `SearchPageAsync` compares it with what a person typed (ADR-0319,
spec 0166).
_Avoid_: search index (an index over it is optional), full-text column (that is a `tsvector`)

**Similar hit**:
A record that a search answers because its words resemble the typed ones, after no record contained them. The whole page is
marked (`SearchPage<T>.Similar`); it needs `pg_trgm` (ADR-0319, spec 0166).
_Avoid_: fuzzy match, suggestion (which offers other words)

**Vector column**:
A column of pgvector's type `vector` or `halfvec` that holds an embedding: the numbers a model computes from a text so that texts
of similar meaning are near each other. A SQL record maps it as `float[]` (ADR-0319, spec 0166).
_Avoid_: embedding field, vector store (a separate database)

**Instance per tenant**:
The usual model of tenancy: every tenant has a deployment of its own, with its process, configuration and database, and the
application knows no tenant. It uses no tenancy feature (ADR-0160).
_Avoid_: single-tenant mode, dedicated tenant

**Store per tenant**:
How one instance serves several tenants, with the package `Elarion.Tenancy`: each tenant's data in a store of its own, a database on
PostgreSQL or a file on SQLite, with one schema and no tenant column (ADR-0160, ADR-0327).
_Avoid_: database per tenant (for the model, which is a file on SQLite), silo, shard, tenant database

**Store of a scope**:
The answer of `StoreScope.In(services)`: the only store of a host with one database, the application's own, the one with a key (a
tenant's id), or none. Core asks for it and never for a tenant (`IScopeStore`, ADR-0327).
_Avoid_: current tenant (in core), ambient store, partition

**Store index**:
Which store has a thing that arrives with nothing but a name, such as a device that signs in (`IStoreIndex`, ADR-0327). It is in the
application's own store and holds the name and the store's key only.
_Avoid_: tenant lookup, device registry, routing table

**Store claim**:
The claim of a signed-in caller that names their store (`StoreClaim`): `tenant` with `Elarion.Tenancy`, unless
`TenantStoreOptions.TenantClaim` says otherwise (ADR-0327).
_Avoid_: tenant header, scope claim

**Work for the whole application**:
Work in the application's own store, and in the tenant a request names, by somebody who is in no tenant. It takes the permission
`TenancyPermissions.WholeApplication`, which is held by name only: `GrantAll` does not include it (ADR-0327).
_Avoid_: system scope, super admin, host mode, all tenants

**Tenant store**:
One tenant's store under a store per tenant: the database or file the scope's SQL session opens inside that tenant,
holding the tenant's set of migration steps and the framework stores that commit with its data (ADR-0160).
_Avoid_: tenant database, tenant schema, shard

**Tenant catalog**:
The list of tenants in the application's own store: which exist, their state (provisioning, active, suspended, erased), where each
tenant store is and where it stands in the plan, and which tenants a login may enter. `ITenantCatalog` reads it (ADR-0160). "The
catalog" also stands for that whole store where only tenancy is meant.
_Avoid_: master database, control database, tenant registry, landlord

**Own store's session**:
The scoped `ISqlOwnStoreSession`, the session on the application's own store: a type of its own beside the SQL session, so a
statement for one cannot be sent to the other. On a host with one database it is the SQL session itself; under a store
per tenant it is a session of its own whose statements commit one by one (ADR-0160).
_Avoid_: catalog session, admin session, master session, global session

**Provisioning**:
Making a tenant's store as one operation that resumes: record the tenant as provisioning, create the database or the
file, run the tenant's steps of the plan with its required data, record the position, mark the tenant active
(`ITenantStores.ProvisionAsync`, ADR-0160).
_Avoid_: onboarding (the application's whole flow), tenant creation, setup

**Loop across tenants**:
`ITenantLoop.ForEachTenantAsync`: work run once in every active tenant, each in a scope inside it, a few at a time,
with one result per tenant; how a job works across tenant stores, since there is no SQL across them (ADR-0160).
_Avoid_: tenant iterator, fan-out, cross-tenant query

**Hand-out**:
`ITenantJobs.EnqueueInEachAsync`: a job across tenants enqueues one command as an ordinary job in every active tenant,
once per tenant however often the call runs again (ADR-0224). The loop across tenants runs work in each tenant
directly and repeats it after a crash.
_Avoid_: fan-out, broadcast, tenant dispatch

**Loop across stores**:
`IStoreLoop.ForEachStoreAsync`: how a framework background worker (the job worker, a purge, a sweep) reaches the
store its data lives in. A host with one database has none, and the worker runs once; under a store per tenant the work
runs in every tenant store the node serves, a few at a time, given a scope factory whose scopes are inside the tenant,
with one result per tenant (ADR-0164). An application's job uses the loop across tenants instead. Its second question,
`IStoreLoop.OwnStore`, answers the application's own store.
_Avoid_: store iterator, tenant fan-out, per-tenant worker

**Application's own store**:
The store that belongs to no tenant: the one database of a host with one, and the configured database under a store per tenant, with the
tenant catalog. Role leases, app passwords, the key ring, software releases of devices and the jobs across tenants are kept there (ADR-0224,
ADR-0327).
_Avoid_: global store, system store, host store

**Audit seal**:
An entry in the chain that makes a change to the durable audit trail show (ADR-0229): it covers the audit records
written since the seal before it, holds their count and digest and that seal's signature, and is signed with a key
that is not in the database. A **sealed audit trail** is one whose records are gathered into seals by the sealing
worker; a record is **unsealed** until the next cycle. Retention removes the records of whole seals and adds an entry
that records the purge.
_Avoid_: audit hash chain, tamper-proof log, audit block, checkpoint

**Framework store**:
A table-backed store a framework package ships (the idempotency keys, the jobs with the events they deliver, the audit
trail, the role leases, app passwords, the Identity accounts, device identity, the resource grants,
settings, the key ring, Web Push, WebDAV, the PostgreSQL blob and staged-upload stores), written once against the SQL session so it works with or without EF Core,
its tables a migration stream of its own and nothing of it in the application's `DbContext` (ADR-0145).
_Avoid_: EF store, framework table, built-in repository

**Enlist**:
To take part in the SQL session's transaction as an `ISqlSessionParticipant`: join each transaction the session
begins, write what it buffered before every commit (or when a store asks the session to flush), and learn of the end
and of every savepoint. An EF Core context
registered with `UseDbContext` enlists (ADR-0142).
_Avoid_: attach, register (a context with the session), subscribe

**After-commit work**:
Best-effort, in-process work a handler enqueues on `IAfterCommit`; it runs once the outermost handler of the scope
succeeded, so after every unit of work inside it committed, and never on a failure, a preview or an idempotent replay.
Work that must survive a crash is durable work instead (a job, an integration event, a message of a queue).
_Avoid_: post-commit hook, on-committed callback, transactional listener

**Bring forward**:
To make the waiting messages of a key due earlier on request (`BringForwardAsync`), in the caller's transaction and never
later than they were.
_Avoid_: reschedule, trigger now, wake, kick, poke

**Key statement**:
A statement the SQL tier generates for a SQL record whose only predicate is the record's key, with its version
when it has one: find, update, delete, overwrite, upsert and the partial update. They run on the SQL session as
typed extension methods, one set per record with a `[SqlKey]`. Every other statement is hand-written SQL
(ADR-0137).
_Avoid_: CRUD method, repository method, generated query

**Mapped constraint**:
A unique constraint or unique index of a SQL record's table that `[SqlUnique]` maps to a declared error: the writes
that send the whole row answer its violation as that error's case, built from the row, instead of throwing (ADR-0173).
_Avoid_: unique error mapping, constraint handler, duplicate-key exception

**Insert-or-get**:
The key statement that inserts a row unless one with its key exists and answers the row as stored with whether it
was inserted: `InsertOrGetAsync`, `ON CONFLICT (key) DO NOTHING` and then the find by key (ADR-0173). Unlike an
upsert, it never changes the existing row.
_Avoid_: get-or-create, find-or-insert, insert-ignore

**Copy-in**:
The write of many rows of a SQL record, a list or a stream, as one PostgreSQL binary `COPY … FROM STDIN` statement, `CopyInAsync(rows)` on
the SQL session, through a writer the generator emits under the Npgsql provider; on another database it is `InsertManyAsync`
(ADR-0174). On a table whose row-level security applies to the login, where PostgreSQL refuses `COPY FROM`, it is staged:
the same copy into a temporary table, then one `INSERT … SELECT` the policy checks. It has no conflict handling: one
violation fails the whole copy.
_Avoid_: bulk insert (the EF Core adapter's `ExecuteInsertAsync`), bulk copy, import

**Bulk insert**:
The write of many entities of one `DbSet` in one call that tracks none of them: `ExecuteInsertAsync(entities)` from
`Elarion.EntityFrameworkCore.BulkOperations`. A violated constraint fails the whole call. The SQL tier's counterpart
is the copy-in (ADR-0249).
_Avoid_: bulk copy, batch insert, import, bulk save

**Bulk upsert**:
The bulk insert that updates or leaves the stored rows its match key finds, and inserts the others:
`ExecuteUpsertAsync(entities, u => …)`, whose builder says the match key, the columns that change
(`SetProperties`, `SetAllExcept`, `SetProperty`), a condition (`Where`), or `DoNothing`. It keeps the primary key of
a stored row (ADR-0249).
_Avoid_: merge, insert-or-update, bulk merge, synchronize

**Upsert of many rows**:
The bulk upsert's counterpart on the SQL session: `UpsertManyAsync(rows)` inserts or updates the rows of a SQL record by
key in one set-based write and refuses a key given twice; `UpsertManyAsync(rows, clause)` takes the caller's `ON CONFLICT`
clause (ADR-0289).
_Avoid_: bulk upsert (the EF Core adapter's `ExecuteUpsertAsync`), merge, batch upsert

**Match key**:
The properties by which a bulk upsert decides that an incoming row is a stored one: the primary key, or the key or
unique index of the model that `Match` names (ADR-0249).
_Avoid_: conflict target, conflict properties, upsert key, merge key

**Read-back**:
The assignment of what the database stored to the instances a bulk verb was given: the primary key of each row and
the values the database generated for it, matched by key or by an ordinal the statement carries, never by position:
`ExecuteInsertReadBackAsync`, `ExecuteUpsertReadBackAsync` (ADR-0249).
_Avoid_: set output identity, write-back, output mapping, returning

**Read in batches**:
`QueryBatchesAsync<T>` on the SQL session: the rows of a query in batches of a count of rows, read through a
server-side cursor in the caller's transaction, each batch read to its end before it is handed out, so the loop body
can write on the same connection between two batches; PostgreSQL only (ADR-0251). The third read mode, beside
`QueryAsync` (buffered) and `QueryUnbufferedAsync` (streamed).
_Avoid_: fetch size, chunked query, paging (keyset pages are another read), server-side cursor (the mechanism)

**Insert from a query**:
The statement family of a SQL record that inserts the rows of the caller's query into the record's table in one
statement, each column taken from the query's output column of the same name: `InsertFromAsync<T>`,
`InsertFromReturningAsync<T>`, and, where the key statements allow them, `InsertMissingFromAsync<T>` (a key the table
holds is skipped) and `UpsertFromAsync<T>`. The tier writes the column lists and the conflict clause from the key; the query stays the caller's SQL (ADR-0250).
_Avoid_: INSERT … SELECT helper, insert-select, copy from query, bulk move, merge

**Stale rows**:
The rows of a versioned write of many rows that another writer changed or deleted since they were read:
`UpdateManyAsync(rows)` then writes none and answers `concurrency.conflict` whose data, `StaleRowsData`, names their
positions as `Changed` and `Missing` (ADR-0175).
_Avoid_: conflicting rows, failed rows, partial update

**Archive table**:
The table a row of a SQL record moves into when it is deleted softly, declared with `[SqlArchive]`: the live table's
columns, plus `archived_at` and `archived_by`, and no primary, unique or foreign key. The live table holds live rows
only, so no query of it needs a predicate. `ArchiveAsync` moves a row in, `RestoreAsync` moves it back, and
`{Type}Archived` reads it (ADR-0155). Not the archived state of an entity in the EF Core adapter, which is a nullable timestamp on the row.
_Avoid_: soft-delete table, history table, deleted flag, tombstone

**Archive stamp**:
The time and the caller of an archiving, written into `archived_at` and `archived_by` of every row a move archives:
`SqlArchiveStamp`, given by the caller of the move, or taken from `TimeProvider` and the current user with
`SqlArchiveStamp.Of`.
_Avoid_: deletion timestamp, audit stamp, tombstone

**Rows by keys**:
The rows of a SQL record whose key is one of a set of keys, loaded in one statement in ascending key order with
`FindManyAsync`; with a row lock mode, the same rows held in that order. A missing key is left out, no key sends no
statement (ADR-0157).
_Avoid_: batch find, bulk get, find all by ids, multi-get

**Foreign key** (SQL tier):
The column, or columns, of a child SQL record that hold the key of a parent record, declared with
`[SqlForeignKey(typeof(Parent))]` and generated as `{Child}.ForeignKeys.{Name}`. It must store the parent key's
type, and it loads and groups the children by keys; it is not a navigation, and the database's `REFERENCES`
constraint is the migration's (ADR-0157).
_Avoid_: relation, navigation, association, reference property

**Children by keys**:
The children of a set of parent rows, loaded in one statement by the parents' keys through a foreign key
(`FindChildrenAsync`) and returned grouped by parent (`SqlChildren`, `Of(parent)`). The default of Rails
`includes` and Django `prefetch_related`; never loaded lazily (ADR-0157).
_Avoid_: eager loading, include, preload, lazy loading, join fetch
**Sort map**:
The fixed list of sort keys a list handler allows, each bound to what it orders by, with one default key and a cap
on how many keys a sort may combine: `SqlSortMap<T>` (sortable columns, SQL tier) or `SortMap<T>` (typed selectors,
EF Core adapter), both a `SortKeySet` that parses and validates the request's sort the same way. The schema exports the keys
of a handler's one static sort map (ADR-0100, ADR-0158). A map may also declare sort key families.
_Avoid_: sort whitelist, order map, sort config

**Sort key family**:
A prefix a sort map declares next to its keys, for keys known only at run time: a requested key that is no declared key
and starts with the prefix belongs to the family, and the rest of it is its name (`field:built`). The handler binds a
resolver per request (`WithFamily`) that answers what a name orders by, or nothing; an unbound family and an unknown
name are refused like any unknown key. The schema exports a map's families as `sortKeyFamilies` (ADR-0122).
_Avoid_: dynamic sort key, sort prefix, wildcard key

**Sortable column**:
A column of a SQL record that can order a page and carry a keyset cursor, written by the generator as
`Record.SortBy.Column` (`SqlSortColumn<Record>`): not nullable, not JSON or an array, of a type the cursor codec
carries. A `SqlSortMap` is built from these only, so a sort key reaches a statement only as a column name the generator
wrote (ADR-0158). Unlike a column token, it also reads the column's value from a row, which a keyset cursor carries.
_Avoid_: sort column string, order-by fragment

**Row version**:
The column of a SQL record, marked `[SqlVersion]`, that makes a lost update visible: a number the key statements
increment, or a value the database maintains (`xmin` on PostgreSQL). Update and delete of a row compare it and
answer a conflict with the code `concurrency.conflict` when the stored row has another one (ADR-0137).
_Avoid_: concurrency token, rowversion, timestamp, ETag (the HTTP header that may carry it)

**Overwrite**:
The whole-row update by key of a SQL record without a row version (`OverwriteAsync`). It writes every column with
the values the handler holds, so whatever was written since the row was read is lost; the name says so. A record
with a row version is updated instead (ADR-0137).
_Avoid_: save, force update, update (for a record without a version)

**Assignment**:
One column and the value a partial update writes to it, made by the record's generated `Set` class
(`Order.Set.Status(value)`). It carries a value, never an SQL expression (ADR-0137).
_Avoid_: setter, patch, column update, set clause

**SQL converter**:
A pair of static methods, `ISqlConverter<TValue, TProvider>`, that the generated code of the SQL tier calls to store
a type the application owns (a strongly typed id, a value object of one value) as a column type and to read it back.
Declared on a property, once for an assembly, or by the type itself; a hand-written statement binds the same
conversion, and reads a single value of the type through it (ADR-0144, ADR-0198).
_Avoid_: value converter, type handler (EF Core's and Dapper's registered services)

**Flattened value object**:
A value object of several values that a SQL record stores in one column per member, marked `[SqlEmbedded]`
(`Money` as `total_amount` and `total_currency`). Null in every column is a null value object; one level only
(ADR-0144).
_Avoid_: owned type, complex type, embedded entity, component

**Concurrency failure**:
An exception that ends a unit of work because another transaction ran at the same time. There are four kinds: a
stale row, a serialization failure, a deadlock, and a lock that was not available in time. The framework
classifies it and answers it as a conflict (ADR-0138).
_Avoid_: transient error, retryable error, race error

**Concurrency failure classifier**:
An `IConcurrencyFailureClassifier`: it names the kind of a concurrency failure from an exception, or nothing. The
framework reads the SQLSTATE of PostgreSQL itself; a provider whose failures carry no SQLSTATE (EF Core's stale row,
a busy SQLite database, another database) registers one (ADR-0138).
_Avoid_: exception mapper, error detector, failure translator (a translator answers; a classifier only names)

**Repeated run**:
A second or later run of a command's handler and commit after the database aborted its transaction with a
serialization failure or a deadlock. Only the owner of the transaction repeats it, from a clean start, up to the
declared or the host's number of runs (ADR-0147).
_Avoid_: retry (for this; `[Resilient]` retries exceptions outside the transaction), replay (an idempotent replay
returns a stored outcome)

**Lock timeout**:
How long a statement of a command's transaction waits for a lock before the command answers `concurrency.locked`:
five seconds by default, set by the host and by `[Transaction(LockTimeout = …)]` (ADR-0147).
_Avoid_: statement timeout (that bounds a statement's whole run), command timeout

**Row lock**:
A lock on one row, held until the current transaction ends, with a `RowLockMode` that is always written: on the
SQL session a mode of the find by key, on an EF Core context `LockRowAsync`. On SQLite it is the transaction's write
lock (ADR-0087, ADR-0151).
_Avoid_: pessimistic lock, select for update, row latch

**Advisory lock**:
A transaction-scoped lock on a `(scope, key)` pair rather than a row, for what no row holds yet; one key scheme
(`AdvisoryLockKey`) for the framework and applications, taken on the SQL session. On SQLite it is the transaction's
write lock (ADR-0087, ADR-0151).
_Avoid_: named lock, mutex, distributed lock (it ends with the transaction and spans one database)

**Exclusive command**:
A command whose handler declares `[Exclusive(scope, keyMembers…)]`: commands that name the same scope and carry the
same key values run one after another, each holding the advisory locks on `scope:key` for its transaction; commands
on other keys do not wait (ADR-0156).
_Avoid_: serialized command, locked command, singleton command, critical section

**Concurrent test call**:
`ConcurrentCalls` in `Elarion.Testing`: sends a command, or runs any call, many times at once, each copy in its own
scope and released together, and returns every result in order, so a test states what concurrent writers get in
one assertion (ADR-0151).
_Avoid_: load test, stress test, parallel test helper

**Test fixture**:
`ElarionTestFixture` in `Elarion.Testing`: an application's host started against a test database it leased and
migrated, shared by the tests of a class, with a clean state per test — a test scope, or a reset for a test whose
code commits (ADR-0154).
_Avoid_: test host (the application's host inside it), test harness, database fixture, test server (which supplies
the databases)

**Web test fixture**:
`ElarionWebTestFixture` in `Elarion.Testing.AspNetCore`: the test fixture of a host the test composes on a
`WebApplicationBuilder`, served in memory with every Elarion route mapped, whose HTTP clients call it as a given caller.
A packaged module's reference host is one (spec 0055).
_Avoid_: test server (which supplies the databases), web application factory (ASP.NET's, over an entry point)

**Test database**:
A database a test fixture leases from a test server (`PostgreSqlTestServer`, `SqliteTestServer`) for as long as it
lives: one per parallel test worker, kept in a pool per application, migrated once and reset when it is leased
again (ADR-0154). Not the throwaway database of `db snapshot`.
_Avoid_: scratch database, throwaway database, template database, per-test database

**Test scope**:
A scope of the host under test whose SQL session began a transaction that is rolled back when the scope is disposed;
the handlers a test sends in it run their own units of work as savepoints inside it (ADR-0154).
_Avoid_: transactional test, rollback scope, test transaction

**Test reset**:
Emptying every table of a test database but the plan's histories and the kept tables, and running the plan's
repeatable steps again, so that the required data is back: the clean state of a test whose code commits (ADR-0154).
_Avoid_: truncate, database cleaner, refresh database, db reset (the command that drops the database)

**Statement log**:
The test fixture's count of the statements the SQL tier sent to its database, per connection; a statement text run
many times on one connection is a query per row (ADR-0154).
_Avoid_: query counter, N+1 detector, SQL log

**Staged upload**:
A blob written in parts through the protocol-neutral staged-upload seam. Completing it stores the blob, at a place named
when it was created or only then, temporary (pending) until the caller's transaction commits it unless the completion
asks for a committed one (ADR-0258).
_Avoid_: multipart upload, tus upload (one protocol over the seam), temp file

**Content row**:
One piece of a blob's or a staged upload's content in the PostgreSQL blob store: a `bytea` row of at most the
configured row size, keyed by its owner and the byte offset it starts at. Completing an upload hands its rows to the
blob without copying them (ADR-0254).
_Avoid_: chunk (a piece a client sends), block, page, segment

**Byte range**:
A run of bytes inside content whose size is known, by its offset and length (`ByteRange`): what an opened part of a blob
holds, and what a streamed file is asked to open. It lies within the content, and may hold no bytes (ADR-0257).
_Avoid_: chunk, slice, segment, window

**ElarionFile**:
The small, in-memory file payload of a handler. Large exports and uploads use the staged-blob tier instead.
_Avoid_: attachment, stream (for a small file), form file

**Uploaded file**:
A handler parameter (`UploadedFile`) naming a file the caller staged through an upload endpoint; a blob-id string on
the wire. The handler reads, keeps or discards it only through `IUploadedFiles`, which answers the caller's own
pending upload and nothing else.
_Avoid_: blob ref, file id, attachment id (for the parameter), upload token

**Upload limits**:
The size, content-type and file-extension limits an uploaded-file member declares (`[UploadLimits]`). The pipeline
applies them to every read and keep of that file, the schema exports them, and the generated client checks a file
against them before uploading it. A file that breaks one is refused with the limit as typed error data. Constraints
passed when reading the file apply on top. What may be staged at all is the endpoint's, or the upload policy's.
_Avoid_: upload validation, file rules

**Upload policy**:
A named set of staging limits and an optional check that a client names when it stages a file (`?policy=` on the
direct endpoint, the `policy` key of the tus metadata). Its limits replace the endpoint's for that upload, and its
check runs before the body is read. It decides what may be staged; a handler's upload limits still decide what it
accepts.
_Avoid_: upload target (the generated client's method and member pair), upload profile, staging route

**Streamed file**:
The file response of an operation carried by its route (`ElarionStreamedFile`): content written to the response body after
the handler pipeline has run, never buffered. A deferred streamed file decides after the pipeline, before its first
byte, which file it is or that it is refused. A ranged streamed file opens only the byte range an answer sends. Only HTTP carries it; JSON surfaces use an ElarionFile or a
pending blob.
_Avoid_: file stream, push stream, download result

**Spreadsheet record**:
A `partial` type marked `[SpreadsheetRecord]` whose generated mapping writes it as a worksheet row of an `.xlsx` file
(or, with no records, a fill-in template) and reads it back from an uploaded workbook, matching columns by header or
alias. A property the mapping cannot handle is a build error. Reading keeps every row, says which columns the file
carries, and reports a problem in the file as a coded, located error in the result, never as an exception.
_Avoid_: Excel model, sheet DTO, export row, import row

**Sheet definition**:
A worksheet declared at run time (`SpreadsheetSheetDefinition`): its name and its columns (header, kind, format, width,
dropdown labels), written from rows of values in column order, each value a cell of its own type. It serves schemas
composed from data, where a spreadsheet record would repeat the schema; it only writes, and is read back as plain rows.
_Avoid_: dynamic record, untyped sheet, schema sheet

**Published calendar**:
A calendar whose objects an application publishes into Elarion's store (`ICalDavPublisher`) in the transaction that
changed its own data, and which Elarion serves to calendar apps over CalDAV and as an ICS feed, with exact sync. It
is a projection of the application's data, read-only to the apps; the application stays the source.
_Avoid_: shared calendar (sharing is the calendar source's decision), calendar export, CalDAV collection (in
application code)

**Calendar source**:
A query request implementing `ICalDavSource<TSelf>` whose handler returns the published calendars of that source
the current user may see. It decides access per calendar through the handler pipeline, so authorization, resource
rules, feature gates and module enablement apply to calendar apps as to the application.
_Avoid_: calendar provider, calendar backend, calendar collection

**Published address book**:
An address book whose contacts an application publishes into Elarion's store (`ICardDavPublisher`) in the transaction
that changed its own data, and which Elarion serves to contacts apps over CardDAV, with exact sync. It is a projection
of the application's data, read-only to the apps; the application stays the source.
_Avoid_: shared address book, contact export, CardDAV collection (in application code)

**Address-book source**:
A query request implementing `ICardDavSource<TSelf>` whose handler returns the published (or, for a live source, live)
address books of that source the current user may see, deciding access per address book through the handler pipeline, as a calendar source does
for calendars.
_Avoid_: contact provider, address-book backend

**Live address book**:
An address book whose contacts Elarion reads per request, as the current user, from the application's
`ICardDavLiveAddressBooks` instead of from the store, so each viewer sees the contacts the application's row rules allow
at that moment. It is answered by a CTag only, without sync tokens; its address-book source is registered with
`AddElarionCardDavLiveSource`. In the WebDAV core, a collection read this way is a *live collection*.
_Avoid_: dynamic address book, virtual address book, unpublished address book

**App password**:
A credential Elarion issues to a person or a service account for one device or client: a random secret returned once,
stored as a hash, revocable on its own, and accepted only by the routes of its scope (a calendar app over HTTP Basic, or
one feed). Only one with the `api` scope, an API token, signs in to the application's operations (ADR-0237).
_Avoid_: API key, token (for the Basic credential), device password

**API token**:
An app password with the `api` scope, which names the permissions and permission sets it may use and may expire. A
script sends it as a Bearer credential, or as the host allows over HTTP Basic or in a named header, and runs the
application's operations as the token's owner, under a permission ceiling of the names in its scope (ADR-0237, ADR-0256).
_Avoid_: API key, personal access token (PAT), service token, bearer password

**Service account**:
A principal that is not a person, stored by Elarion for a machine that calls the application: a name, the roles it holds
and permissions of its own, and whether it is disabled. It is never a user of the application. It signs in only with an app password it owns, and an account can refuse those (ADR-0256, ADR-0328).
_Avoid_: technical user, bot user, machine user, robot account, client (for the principal)

**App password holder**:
What uses an app password for its owner, such as an agent session or a build job: a kind and an id in the application's
words, set at creation. It says who made a request and grants nothing; the owner stays the person or service account the
request runs as (ADR-0266).
_Avoid_: agent, delegate, subject, actor (an actor is something else here), on behalf of

**Rotation**:
Replacing an app password by a successor with the same owner, name, scope and holder, while the replaced one keeps working
for the **overlap**. Revoking is the other act: it ends an app password at once, without a successor (ADR-0256).
_Avoid_: renewal, regeneration, rollover; grace period (for the overlap)

**Application scope**:
An app password scope the application defines (`registry:pull=acme/web`), accepted by a scheme only when the host names
it with a check, whose answer also says which permissions its caller may use (ADR-0256).
_Avoid_: custom scope, other scope, OAuth scope

**Feed token**:
An app password scoped to one published calendar and carried in the path of its ICS feed URL, for calendar apps that
can subscribe to a URL but cannot send a password.
_Avoid_: secret link, calendar token, webcal password

**Calendar item**:
An event or to-do of an `.ics` calendar as `Elarion.Calendars` models it: a typed view over the item's component that
keeps every property it does not model, so other programs' properties survive a round trip. Items with one `UID` form
a series (a master and its overrides), which expansion turns into occurrences within a window. Reading keeps every item
with its coded, located errors; only a broken time or time zone, or a per-item limit, leaves an item without its typed
view.
_Avoid_: appointment, entry (for the typed item), calendar record, task (for a to-do), VEVENT (for the model type)

**Component tree**:
The lossless layer of `Elarion.Calendars`: every component, property and parameter of an `.ics` file in order, with
values as written and line numbers, including unknown and `X-` ones (`CalendarComponent`). The typed calendar items
are views over it; CalDAV filters and partial retrieval walk it, and code can build, prune or rewrite it.
_Avoid_: raw calendar, iCalendar DOM, property bag

**Calendar object**:
The components of one `UID` in a calendar, a master and its overrides, written as one `VCALENDAR` with the time zones
they use (`CalendarObject`). It is the unit an application publishes and a CalDAV server stores as one resource.
_Avoid_: calendar entry, ics file (for one object), series (which is what expansion reads from it)

**Occurrence**:
One instance of a calendar item in time, produced by expanding a series within a window: its recurrence id, its start
and end as the file states them and in UTC, how its end was found, and the item it comes from (`CalendarOccurrence`).
_Avoid_: instance (in API names), event (for an occurrence), recurrence

**Contact**:
A contact in the fixed model of `Elarion.Contacts` (`Contact`), the same for reading and writing: names, organization,
typed phone numbers, e-mail, postal and web addresses, dates that may lack a year, a photo, and the properties the
model does not map. It is a view over the lossless list of the card's properties as read. Reading an uploaded `.vcf`
of any version keeps every contact and reports each problem in the file as a coded, located error (by contact and
line), never as an exception; an error does not take the contact away. The application maps it to its own entity in
code.
_Avoid_: vCard contact, vCard record, contact DTO, card (for the model)

**Contact group**:
A contact of kind group (`ContactKind.Group`) whose members are references to other contacts, usually
`urn:uuid:{uid}`; written as Apple's `X-ADDRESSBOOKSERVER-KIND:group` in vCard 3.0 and as `KIND:group` with `MEMBER` in
4.0, and published over CardDAV like any contact.
_Avoid_: distribution list, contact list, mailing list (for the card)

**Migration plan**:
The one ordered sequence in which SQL scripts, C# code steps and EF migrations run, under one lock; roll-forward
only. It is made of migration streams, each with one version sequence and one history.
_Avoid_: migration set, changelog, schema history (which is one part of it)

**Step lock timeout**:
How long a step of the migration plan waits for each lock its statements request, on PostgreSQL: two seconds by default
(`MigrationOptions.StepLockTimeout`). A step that waits longer is rolled back and runs again after a pause (ADR-0264).
`MigrationOptions.LockTimeout` is another wait, the one for the migration lock.
_Avoid_: lock timeout (that is a command's), table lock timeout (it covers row locks too), DDL timeout

**Migration stream**:
The steps of the migration plan that share a version sequence and a history. A module that declares its schema
(`[AppModule("TimeTracking", Schema = "time_tracking")]`) has one, with its history in that schema; every step
that belongs to no stream is in the application's stream, which runs last. A framework store registers one for its
tables, with a history table of its own name. Streams run in module dependency order on the application's one
connection (ADR-0143).
_Avoid_: module migrations (for the stream itself), migration set, sub-plan, schema history (which is one part of it)

**Step set**:
Which store a migration stream's steps run on under a store per tenant: the application's own or every tenant's
(`MigrationStream.Store`, `Every` by default and for the application's stream). A host with one database runs
both sets there; under a store per tenant the plan runs the own set on the application's own store and then the other
set on every tenant store, and records each tenant's **position**, the highest version applied per stream (ADR-0160).
_Avoid_: migration target, tenant migrations (for the set), shard migrations

**Module role**:
The PostgreSQL role, `{prefix}_{schema}`, that a host with `UseModuleRoles()` gives each module with a schema: it owns
the module's objects, runs the module's migration stream, and may read only the other modules' read surfaces. The
application's role, `{prefix}$app`, owns the application's stream and the framework's stores. `db migrate` creates and
grants them all, and the login is a member of every role and inherits it, so a host of several modules serves as the
login; only a host that runs as a module serves under one (ADR-0172, ADR-0248).
_Avoid_: module user, module login, schema owner (the login owns the schema)

**Host that runs as a module**:
A PostgreSQL host with module roles whose connections all carry one module's role from the moment they open
(`UseModuleRoles(roles => roles.RunAs = "Name")`): a module's own test host, the reference host of a packaged module,
or a process that serves one module. The database refuses it whatever lies outside that module's schema, the read
surfaces it may read and the application's schema, and no statement switches roles (ADR-0248).
_Avoid_: module sandbox, single-module mode, enforcing host

**Module boundary**:
The line between one module's data and another's that a module may cross only through a read surface or a module
contract: checked at build time in the SQL text the build can read (ADR-0171), with `ELMOD035` where the text completes
a name at run time, and, on PostgreSQL with `UseModuleRoles()`, held by the module roles in the module's migrations and
on a host that runs as a module (ADR-0172, ADR-0248). A host of several modules is not refused by the database between
its modules; there the build is the boundary. It stops accidental coupling, not code that goes around the framework on
purpose (ADR-0181).
_Avoid_: module sandbox, module isolation, tenant boundary (a different line)

**Baseline script**:
A script of the migration plan, `B{version}__{description}.sql`, that holds the schema as it is after the step of
its version. It runs only on a database whose history is empty, and the steps at or below its version are then
skipped; a database with history never runs it (ADR-0139). It can name the EF Core migrations it stands for; a database
that only EF Core migrated, to exactly these, is then recorded as being at its version (ADR-0330). Not `BaselineAsync`, which
marks an existing schema as being at a version and creates nothing.
_Avoid_: squashed migration, schema file, initial migration

**Create script**:
The script `migration add <name> --from-dbcontext <context>` writes from an EF Core context's model: the statements
`EnsureCreated` runs on an empty database, as the first versioned script of a stream (or, with `--kind B`, as a
baseline script that stands for the stream's steps). It is how an application whose schema `EnsureCreated` made starts
a migration stream; a database whose tables exist already is marked with `db baseline <version>` instead of running
it (ADR-0188).
_Avoid_: initial migration, schema export, EnsureCreated script

**Baselining**:
Marking a database whose schema exists as being at a version of a stream, `db baseline <version>` or `BaselineAsync`:
the steps at or below it are recorded as applied and never run there. Allowed only while the stream's history is
empty; it creates nothing (ADR-0057, ADR-0188). Not a baseline script, which creates the schema on a new database.
_Avoid_: baseline on migrate, marking applied, stamping

**Schema snapshot**:
The committed file `elarion-sql-schema.json` that describes the schema the migration plan produces: tables and views
with their columns and keys, enum types, and the steps it was written from. `db snapshot` writes it by running the
whole plan on a throwaway database; the SQL generator reads it. It is **stale** when the project holds a migration
script it does not record (ADR-0150).
_Avoid_: schema dump (that is the baseline script `db dump` writes), model snapshot (EF Core's), metamodel, schema file

**Drift check**:
The comparison of SQL records, or of a live database, with the schema snapshot: at build time every record's
columns, types, nullability, key and enum names (`ELSQL021`–`ELSQL026`), at run time the database's tables in
`db status` and `SchemaDrift.CheckAsync`. A stale snapshot switches the build's drift check off. A record with an archive table also has its archive table
compared with its live table (`ELSQL032`–`ELSQL034`). `db status` also compares every registered EF Core context's
model with the snapshot, for the tables both describe (`EntityFrameworkSchemaDrift.Compare` in a test; ADR-0192).
_Avoid_: schema validation, schema verification, migration validation (which checks the plan's checksums)

**Record from the schema**:
A SQL record declared with `FromSchema = true` whose properties the generator writes from its table in the schema
snapshot, together with its key, generated columns and version; a property the record declares itself is not
written and is checked instead.
_Avoid_: generated entity, scaffolded record, schema-first model, reverse-engineered record

**Row record from a statement**:
A SQL record declared with `FromStatement = nameof(Member)`, whose member builds one fixed-text statement, and whose
properties the generator writes from that statement's description in the schema snapshot; it maps no table and has no
key, and a property it declares itself is not written and is checked instead (ADR-0176).
_Avoid_: projection type, query result class, view model, DTO

**Fixed-text statement**:
A SQL statement whose text the build knows: an interpolated string passed directly to a query or execute method of
the SQL tier whose holes are values, collections, array parameters, a record's `Table`, `Select` and column tokens, or
constant fragments. Only a fixed-text statement is described; one with a `SqlWhere`, a `SqlOrderBy` or a fragment held
in a variable is composed at run time (ADR-0159).
_Avoid_: static query, constant query, prepared statement (which is a database's run-time concept)

**Described statement**:
A fixed-text statement as `db snapshot` recorded it in the schema snapshot, on PostgreSQL: its parameter types and
its result columns, or the error the database answered. The build checks the statement and the record it reads
against it (`ELSQL037`–`ELSQL041`, ADR-0159). A paging call's statement is described as the derived-table read the
call runs, its page read checked against the record the page reads (ADR-0168).
_Avoid_: prepared query, checked query, typed query, query metadata

**Array parameter**:
A parameter of a SQL statement that carries a whole collection as one PostgreSQL array value, for `= ANY`, `<> ALL`,
the array operators and `unnest`; the statement's text does not depend on its length. A declared query's parameter of a
collection type is one (spec 0102); an interpolated statement wraps the collection in `SqlArray.Of` (ADR-0077), because
a bare collection there becomes an `IN` list of single values.
_Avoid_: list parameter, table-valued parameter, collection binding, bulk parameter

**Declared query**:
A hand-written SQL statement declared as plain SQL with `@name` placeholders in `[SqlQuery]` on a `static partial`
method, kept in the handler that runs it, whose body the generator writes: its text fixed at build time, its
parameters bound by type, a collection as an array parameter. The method takes the values and answers a `SqlQuery<T>`,
which the caller runs on a session or adds to a statement batch; `T` follows what the statement returns: rows read into a
SQL record, a single value or a plain row type, the rows changed as `int`, or nothing. It is a fixed-text statement for
the descriptions and their checks (ADR-0194, ADR-0197, spec 0043, spec 0047). Not a repository method: no interface, no query derived from a
name.
_Avoid_: repository method, named query, compiled query, query method, generated query

**Single value**:
The answer of a declared query that reads one result column: a scalar the tier maps, an enum or a type with a SQL
converter, nullable or not, read as a SQL record's property of that type is read; from one row, or one per row in a
list (spec 0047, ADR-0197).
_Avoid_: scalar result, scalar query, projection

**Plain row type**:
A class, record or struct a declared query reads its rows into that is neither a SQL record nor a single value: a
handler's response type, from any assembly, with no attribute. Its members match the result columns by name or
snake_case, strictly both ways, and its reader is generated into the declared query's method (spec 0047, ADR-0197).
_Avoid_: DTO, projection, POJO, view model

**Optional filter**:
A parenthesised group `(@p IS NULL OR condition)` in a declared query's SQL, where `p` is a nullable parameter: it
holds when `p` is null and applies the condition when it is not. The generator folds it into query variants (ADR-0194,
spec 0044).
_Avoid_: catch-all predicate, conditional SQL, dynamic filter, optional parameter

**Query variant**:
One of the fixed texts the generator writes for a declared query with optional filters: the declared SQL with each
optional filter replaced by `(TRUE)` or by its condition, for one combination of their parameters being null or not.
The variant that matches the bound values runs; each is described and checked like a fixed-text statement
(ADR-0194, spec 0044).
_Avoid_: query permutation, SQL template, dynamic SQL, plan variant

**Null order**:
Where a term of a `SqlOrderBy` puts the column's NULLs: `SqlNullOrder.First` (`NULLS FIRST`), `Last` (`NULLS LAST`),
or `Default`, the database's placement (PostgreSQL last when ascending, SQLite first). An explicit null order sorts
alike on both; a keyset sort key is never nullable, so it has none (ADR-0168).
_Avoid_: null sorting, nulls position, null handling

**Column token**:
A `SqlColumn<TRecord>` the generator writes for each mapped column of a SQL record (`Order.SqlColumns.CreatedAt`):
it splices into a statement as the column's name, never as a parameter, and is the only thing a `SqlOrderBy` takes
(ADR-0159).
_Avoid_: column constant (that is the mapper's `const string`), column name string, column reference, field

**Database commands**:
The commands `Elarion.Sql` adds to the application command line: `db migrate`, `db status`, `db snapshot`,
`db dump`, `db reset`, `db seed` and `migration add`. They live in the application, not in a tool outside it
(ADR-0150).
_Avoid_: CLI tool, dotnet tool, migration tool, design-time tool

**Application command line**:
The commands an application answers with `dotnet run --` (or its published executable) once its host calls
`builder.RunElarionCommandAsync(args)` before it builds: `composition` from Elarion core, the database commands from
`Elarion.Sql`, and any `IElarionCommand` a package registers. Other arguments start the application (ADR-0163).
_Avoid_: CLI, dotnet tool, command-line tool, console commands

**Required data**:
The rows an application cannot run without — a first administrator, roles, reference data — written by a repeatable
step of the migration plan: a repeatable script, or an `IRequiredData` class that runs again when its `Revision`
changes. It runs under the plan's lock, never as a hook at start, and a test reset writes it again (ADR-0154).
_Avoid_: seed data (that is development data), reference seed, startup seed, data migration (a versioned step)

**Seed data**:
Development and demo data, an `ISeedData` that `db seed` and `db reset --seed` load and a test loads with the
fixture's `SeedAsync`. No step of the migration plan; it never runs at start (ADR-0154).
_Avoid_: required data, fixtures (Rails' word for test data), sample data, demo seed

**Throwaway database**:
The database `db snapshot` and `db dump` create beside the configured one, migrate with the whole plan, describe and
drop, so that a developer's own database never leaks into the schema snapshot or a baseline script. The provider's
API calls it the scratch database (`IMigrationDatabaseTools.CreateScratchDatabaseAsync`).
_Avoid_: shadow database, temporary schema, test database

**Rule**:
A domain derivation or condition written once as an expression (`Rule<TInput, TResult>`): invoked inside a
query, where `Expand()` inlines it for the provider to translate, and run in memory, compiled. Business rules
that decide a command still live in the handler; a rule is how the handler and its queries share a definition.
_Avoid_: specification, computed property, predicate helper, expression snippet

**Exception outline**:
What an exception says about a failure without any of its text (`exception.Outline()`): the types of the exception
and its inner exceptions, the error codes a provider attaches, and on request the stack traces. It is what a log
line says about a failure of an operation that handled personal data.
_Avoid_: redacted exception, sanitized exception, safe message, exception summary

**Previewable command**:
A command whose request implements `IPreviewableRequest`: the same handler previews (runs, reports its outcome
stamped with a preview fingerprint, rolls back) and commits, and a commit sent with the fingerprint commits only if
its outcome is unchanged, otherwise it fails with `preview.changed`.
_Avoid_: dry-run handler, preview endpoint, simulate mode, separate preview and commit operations

### Frontend

**Contribution**:
An entry a frontend module adds to a typed extension point (a sidebar item, an action). It composes the user
interface; it is neither a route system nor a security model.
_Avoid_: plugin, widget, slot content

**Placement**:
The application's decision about one module's contribution to a point, by contribution id: its rank (`order`), any
field of the point's payload, and whether it shows (`hidden`). It is passed to the contribution registry with
`place(point, { [id]: placement })`; the contribution's id and `when` stay the module's (ADR-0216).
_Avoid_: override (which says nothing of who decides), slot mapping, reorder, layout

**Record page**:
The page a user interface module names as the one that shows a record of a resource, contributed to `shellRecordPages` as an
address with the record's id in it. `RecordLink` renders a record as a link to it where the caller may open it, and as
text otherwise. ADR-0317.
_Avoid_: detail route, deep link, permalink

**Related link**:
A link a user interface module contributes to `shellRelatedLinks` for any record or trace ("Audit entries", "Jobs of this
trace"), which `RelatedLinks` renders on the page of a record, an application's own included. ADR-0317.
_Avoid_: cross-link, reference, quick action (which acts and does not lead to a record)

**Capability vocabulary**:
The module, flag, permission and role names a schema declares, which the client generator writes as constants and
literal unions so that a `when` clause and a capability check name only what the server knows: an application's in
`session-client.ts`, a module's in `vocabulary.ts`, where its `ModuleVocabulary` binds a packaged UI module's
contribution kit (ADR-0032, ADR-0200).
_Avoid_: capability catalog, permission list, typed names

**Bound component**:
A styled component of `@swimmesberger/elarion-ui` whose behaviour follows from a framework contract: the data
table over a list, the command form, the confirmation, decision and preview dialogs, the error state. It renders
headless state it is handed. Elarion owns its behaviour and structure; the application owns its look through
design tokens (ADR-0112).
_Avoid_: smart component, widget, framework component

**Headless state**:
The state of a list, a command or a form over one method of a generated client, held by
`@swimmesberger/elarion-ui-headless` without markup: what is sent, what came back, what is valid, what the caller
may do. A hook returns it as a handle that a bound component, or a component of the application's own, renders.
_Avoid_: view model, store, controller

**Design token**:
One of shadcn/ui's semantic CSS variables (`--primary`, `--muted`, `--radius`, …) that Elarion's components read.
Elarion owns the names and neutral defaults; the application sets the values.
_Avoid_: theme variable, brand colour, CSS var

**Web UI**:
The files the web application's build writes for the browser: the start page, scripts, styles and images. A host carries
them in its own executable when its project names their folder (`ElarionWebUiDirectory`), or serves them from a folder
(ADR-0259). It is the application's, unlike a module's UI package, which is input of that build.
_Avoid_: frontend (the source and the build), static web assets (ASP.NET's), SPA bundle

**Start page**:
The web UI's `index.html`, which the host also answers for an address the web application resolves in the browser.
_Avoid_: fallback page, app shell (the PWA package's cached files), root document

### Packaged modules

**Packaged module**:
A module that owns its data in a schema of its own and ships as versioned packages (a contract, the module,
optional providers, a UI package) from a module suite, so several consuming applications compose it. It meets the
application only through its contract package. Proposed in `docs/packaged-modules.md`.
_Avoid_: reusable module, portable module, plugin, building block, micro-frontend

**Module suite**:
One repository that holds packaged modules with the foundation they share (a shared kernel, components several
of its modules use) and releases all of them as one version.
_Avoid_: toolbox, catalog (which names a runtime list), marketplace, module library

**Shell contract**:
What every application's shell gives user interface modules and Elarion's components: the shell's extension
points (`shellNavigation`, …) and the services they may use (navigation, capabilities, notifications,
confirmation, labels, the client transport, an error boundary). It lives in `@swimmesberger/elarion-ui-headless`,
the application implements it once with `ShellProvider`, and it fixes what a module counts on, not how the shell
looks (ADR-0112).
_Avoid_: shell library, app context, host API

**Application module**:
A module that lives in one application's source tree and is written for that application, over its shared data layer
or on a schema of its own. Its folder holds its backend and its UI package, in the shape a packaged module has
(ADR-0214).
_Avoid_: feature module (which says nothing about where it lives), app module (which reads as `[AppModule]`), local
module, internal module

**UI package**:
The npm package that holds a module's user interface, the folder `web/` in the module's folder: its manifest, route
factory, labels, the client of its own module's operations and its UI entry. An application module's is a private
workspace package; a packaged module's is a packaged UI module (ADR-0214).
_Avoid_: frontend module (the model's general word, whatever the folder), web project, client package

**UI entry**:
The components a module's UI package exports from its public entry for other modules to render: a picker, a panel or
a sheet, each calling the module's own operations, and a link component for each page others may link to. It is how
one module shows another module's data and reaches its pages; it never exports the module's client, a hook that
returns an operation's result, or a path of its pages as a string literal (ADR-0214).
_Avoid_: public API (of a UI package), shared components (which belong to no module), widget

**Packaged UI module**:
The UI package of a packaged module: an npm package whose entry exports the module's manifest and its route factory,
with React, the router and Elarion's packages as peers. It travels built in the module's NuGet package, and the
application's host copies it into the web application, which adds the copy as a dependency by path; the
`elarionUiModules()` Vite plugin finds it by its UI module marker (ADR-0165, ADR-0215).
_Avoid_: remote module, micro-frontend, plugin bundle, frontend package (which says nothing about the marker)

**UI module marker**:
The field `"elarion": { "module": "<name>" }` in a packaged UI module's `package.json`, naming its module, by which
the application's Vite plugin tells it apart from every other dependency (ADR-0165).
_Avoid_: module flag, keyword, plugin manifest, manifest (which is the module's contribution data)

**Route factory**:
The `routes(parent, path?)` a packaged UI module exports instead of importing the application's root route: generic in
the parent and the path, it hangs the module's routes where the application chooses and keeps their types, so the
application registers them with one typed line (ADR-0165).
_Avoid_: route plugin, route registration function, mount function, sub-router

**Module mount**:
The full path where the application hung a packaged UI module's routes, such as `/hours` after
`...timeTracking(rootRoute, "hours")`. The route factory marks the route it hangs under the parent with
`staticData: { elarion: { module: "<name>" } }`; `moduleMounts(router)` reads every module's mount from the created
router, and the contribution registry resolves the module's module-relative paths against it (ADR-0201).
_Avoid_: base path, module prefix, mount point (which names a filesystem), route base

**Module-relative path**:
A path in a contribution written relative to its module's routes: `~/` for the module's top route, `~/entries` below
it. The registry resolves it against the module mount in the fields an extension point declares as paths
(`defineExtensionPoint(id, { paths: ["to"] })`), so a packaged module's navigation follows where the application
mounts it (ADR-0201).
_Avoid_: relative path (the router's own `./`, `..`, resolved against the current page), module path, tilde path

**Install test**:
The check that a packaged module, composed alone into a reference host with a stub of every required port, migrates a
fresh PostgreSQL database in its own stream, starts and passes its own tests, through its handlers and over HTTP. The
module template creates one with every module (ADR-0163, spec 0055).
_Avoid_: move test, smoke test, integration test (which is broader)

**Requirements test**:
The test of a packaged module's reference host that writes the module's host requirements into its `README.md`,
between the markers `<!-- elarion:host-requirements -->` and `<!-- /elarion:host-requirements -->`, from the composed,
unbuilt host: it rewrites a block that differs and fails once. The module template creates it with every module
(spec 0055).
_Avoid_: README test, documentation test

**Missing-port test**:
The install test's counterpart: the same reference host with one required port taken away refuses to start, with one
sentence that names the module and the port.
_Avoid_: negative install test, port check (which is the start check itself)

**Schema test**:
The test of a packaged module's reference host that exports the module's schema from the built, unstarted host and
compares it with the file its UI package's client is generated from (`web/rpc-schema.json`): it writes a missing file,
and rewrites and fails on one that differs. The module template creates it with the UI package (ADR-0202).
_Avoid_: snapshot test (which says nothing of what is compared), drift check (the SQL tier's comparison with its schema
snapshot)

**Reference host**:
A host that composes packaged modules with a stub of every required port, for their tests: the module suite's
composes any set of its modules, and a module's own test project, with `ElarionBootstrapper` set, composes that module
alone, as a web test fixture.
_Avoid_: test host (any host a test starts), sample host, fake host

**Module template**:
The `dotnet new elarion-module` template of `Elarion.Templates`: a packaged module in the shape the framework checks,
its contract assembly, its implementation with a schema and migration stream of its own, and a test project that is its
reference host with the install test, the missing-port test and the requirements test, and optionally its UI package
with the schema test (ADR-0163, ADR-0202, spec 0055).
_Avoid_: scaffold, starter, boilerplate, project template (which names the kind, not this one)

**Composition document**:
The file `elarion-composition.json` an application writes with `dotnet run -- composition`: what its host composes, for
the tool that deploys it. The modules in order with their assemblies and versions, dependencies, switch, schema,
required ports and their implementations, extension points and their contributions, the capabilities their handlers
use and whether the host provides them, permissions and flags, and the host's schedules and node timers. An output of the build, never committed (ADR-0163).
_Avoid_: manifest (which is the Elarion manifest an assembly carries), deployment descriptor, composition file,
lock file

**Request preset**:
A named value of a handler's request type (`[RequestPreset]` on a static readonly field of the handler), exported
under its method and offered to the client as typed params: a list's quick filter that the server counts with and the
client opens with the same instance.
_Avoid_: saved filter, quick filter (for the declaration), view, chip (the UI that shows it)

**Client constants**:
The constants a module exports to clients (`[ClientConstants]` on a static class): values both sides read from one
declaration, exported per module and given to the generated client as literal types. Export is a declaration, never
every public constant.
_Avoid_: shared constants, config values, enums (for the export)

### Agents

**Agent**:
A conversation partner an application defines: instructions, the operations it may call (its tool selection), the
remote MCP tools and skills it may use, and a model. It acts for the signed-in user. The kind that acts as
itself is always called an independent agent.
_Avoid_: bot, assistant (for the definition), copilot

**Independent agent**:
The other kind of agent, which acts as itself when nobody talks to it: a service account that refuses app passwords, to which
an administrator gives instructions. Its calls are authorized as those of every caller, and its rights also decide which
occasions it hears. An administrator can also give it a schedule. ADR-0328.
_Avoid_: autonomous agent, background agent (elsewhere one that works for a person), bot, teammate, worker, agent account

**Occasion**:
Something that can wake independent agents, such as a customer's mail that arrived: a name, a title and a permission the
application declares. A handler announces it without knowing who listens. An agent hears it when it is on, its account holds
the permission, and no administrator muted the occasion for it. ADR-0328.
_Avoid_: trigger, agent event, topic, subscription, webhook event (one sent to a server outside)

**Agent task**:
One piece of work an independent agent gets: from an occasion (what happened, and the key of what it is about), from its
schedule, or from a person who runs it once (the last two without a key). It is a trace of its own, starts without a memory
of earlier ones and records each operation the agent called. ADR-0328.
_Avoid_: agent run (an AG-UI run on a session), assignment (a column and its value), job (it is none), ticket

**Agent session**:
One conversation of one user with one agent, owned by that user (and tenant) and kept in the agent session store; it
outlives a runtime crash and moves between nodes with the database store.
_Avoid_: chat, thread, conversation id

**Agent tool**:
An operation an agent may call, chosen by the agent's tool selection among the operations whose transports include
`OperationTransports.Agent`. It runs through the handler pipeline as the signed-in user.
_Avoid_: function, skill (a skill is a folder of instructions, not an operation)

**Agent runtime**:
The process that runs an agent's loop (model requests, tool calls, compaction) behind the `IAgentRuntime` seam; the
Copilot runtime is the one adapter.
_Avoid_: engine, harness, CLI

**Model endpoint**:
The HTTP endpoint an application configures for its agents' model requests, with its key and headers; Elarion speaks
the Anthropic Messages API to it.
_Avoid_: provider (except for the runtime's own provider setting), LLM, backend

**Approval**:
The signed-in user's yes or no to one tool call an agent wants to make, asked by the approval policy before the call
runs. It reaches the user as an interrupt; unanswered, it ends with the turn, or at its expiry, which cancels the turn.
_Avoid_: permission (that is authorization), consent, confirmation

**Agent turn**:
The agent's work on one user message: from the message until the model has nothing more to do. A turn that waits on
the user spans several agent runs.
_Avoid_: request, exchange

**Agent run**:
One AG-UI run on an agent session, from its `RunAgentInput` to `RUN_FINISHED` or `RUN_ERROR`. It starts a turn with a
user message or resumes a parked one; the run's thread id is the session id.
_Avoid_: call, stream (for the run as a whole)

**Interrupt**:
What a run ends with when its turn waits on the user: an approval, a decision or a question, each answered by an
entry of the next run's resume. It is AG-UI's term.
_Avoid_: prompt, pending item, approval request (for the general case)

**Parked turn**:
A turn whose run ended on interrupts, held in memory by `AgentRuns` until a resume continues it, its interrupts
expire or the host stops; the latter two cancel it.
_Avoid_: suspended turn, paused run

**Transcript**:
An agent session's conversation as the user saw it, the AG-UI messages Elarion appends to the session's store as runs
stream; reading the session answers it. It is not what the model reads after compaction.
_Avoid_: history (ambiguous with the runtime's event log), chat log

**Access mode**:
How much an agent may do in one agent session, chosen by the session's owner under the most its agent allows:
read-only (the application's queries, and remote MCP tools that declare themselves read-only or that the agent lists)
or read/write (commands too, each still approved). Read-only is the default.
_Avoid_: permission level (permissions are the user's), write mode, agent role

### Repository

**Spec**:
The file in `specs/` that states what a feature must do: user scenarios, numbered requirements, success
criteria. The source the code is built from.
_Avoid_: requirements doc, story, ticket

**Plan**:
The `.plan.md` file next to a spec that states how the feature is built.
_Avoid_: design, technical spec

**ADR**:
One record in `docs/decisions/` of one architecturally significant decision. It is rationale, and not
necessarily the current API.
_Avoid_: design doc, RFC, decision log entry

**Published page**:
An `.mdx` file under `docs/` that the documentation website renders; the description of record for shipped
behavior.
_Avoid_: doc (ambiguous), wiki page, article

**Bundle**:
The `.md` pages of `docs/` as an Open Knowledge Format bundle: every page with frontmatter, an index, a log.
_Avoid_: wiki, knowledge base

**Router**:
A `CLAUDE.md` whose only content is `@AGENTS.md`.
_Avoid_: stub, link file

**Pattern rule**:
A file in `.github/instructions/` holding the rules for the files its `applyTo` globs match. It is the source;
the file of the same topic in `.claude/rules/` is its mirror and only points at it.
_Avoid_: instruction file, scoped prompt, rule copy
