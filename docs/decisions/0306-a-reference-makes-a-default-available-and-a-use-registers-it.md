---
type: Architecture Decision Record
title: "ADR-0306: A reference makes a default available, and a use registers it"
description: "A package default registers nothing that has a table, a worker or a connection of its own unless a module, a type of the host or another used package uses the capability, or the host names it. The generator reads the use from what a type declares or injects. The key ring is the one exception."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# ADR-0306: A reference makes a default available, and a use registers it

- Status: Accepted (2026-12-28)
- Date: 2026-12-28
- Amends: [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md), "Package defaults", and
  [ADR-0261](0261-the-key-ring-lives-in-the-database-under-one-master-key.md), point 5 (a host without a master key)
- Related: [ADR-0143](0143-module-migration-streams.md) (point 7: the tables follow the build, not the
  configuration), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (a stream per store),
  [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (the merges that need this),
  [Consolidation](../consolidation.md), section 3.3,
  [spec 0155](../../specs/0155-a-store-registers-when-it-is-used.md)

## Context

A package publishes a default (`IElarionPackageDefaults`), and the composition entry calls it because the host references the
package. The contract says a default "registers what the composition needs and nothing beside it". 29 packages have one. Six hold
nothing of their own (validation, OpenAPI, Copilot's runtime, EF Core's two, and the check of protected settings). The others read
that sentence in three ways:

- **Eight ask whether something uses the capability**: the audit trail, the handler cache and its PostgreSQL store,
  resilience, rate limits, column protection, the operation wire, MCP.
- **Thirteen do not ask, although they bring a table, a worker or a connection**: actor snapshots, agents and their sessions,
  client events, calls to clients, the key ring, durable objects, idempotency, jobs, queues, journals, integration events and
  workflows. `Elarion.ClientCommands`, merged while this was written, is the fourteenth, although `ElarionCapability` has a
  value for it.
- **Two know that something is missing and tell the host to call a method** they could call themselves: devices and their
  updates. The stores of settings, app passwords, resource grants, WebDAV and Web Push have no default at all.

So a reference switches a store on: with every package referenced and no module, ten defaults add tables and nine start a
worker. That is bearable while a store is a package of its own, because the reference says "I want this table". After ADR-0305
it says nothing: every host on PostgreSQL would get the table and the purge worker of idempotency.

The means exist. The generator records what a module uses (`ElarionCapabilityUse`), and one generator already reads a use from
a constructor: a type that injects `IColumnProtector` uses protected columns. `Elarion.Jobs` lists its 18 operations by hand
because what their handlers inject (`IJobs`, `ISchedules`, `IQueueStore`, internal readers) is recorded nowhere.

## Decision

1. **A reference makes a default available; a use registers it.** A default registers nothing with a table, a worker or a
   connection of its own unless something uses the capability. What only answers when it is asked (a validator, an endpoint, an
   options object) may register by reference.

2. **A use is said in one of three ways:**
   - **In code of the application.** A type of a composed module, a kernel service or a class of the host's own assembly declares
     it (`[Auditable]`, a job, a queue consumer, a setting, a resource filter with shares) or injects the contract.
     The module of a battery is a composed module like any other. Where a reference composes it, the reference is a use:
     `Elarion.Agents` exists for its module and stays so. The operator modules of the other batteries are opt-in (ADR-0317).
   - **By another package that is used.** Jobs register the queue they build on, with the queue's own idempotent method. No
     default asks who is above it.
   - **By the host**: its `Use…` or `Add…` method, or `elarion.DeclareUse(ElarionCapability.Settings)` for a use the build
     cannot see.

3. **The contract names its capability.** An attribute on the type, `[UsesCapability(ElarionCapability.Jobs)]` on `IJobs`, replaces a
   generator per contract. It goes on every interface or class of a battery that a constructor outside the battery's own services
   may take, `AgentSessions` as well as `IDeviceCommands`. The generator reads the constructor parameters of the types above. It
   looks through `IEnumerable<T>`, which would be empty without a word. A parameter that may be missing (nullable, or with a
   default value) is an **optional use**: it registers what is referenced and refuses no host, as an audit that does not require
   a trail does today.
   A capability gets a value when its gate is built, and the value is never reused, because packaged modules compile it in.

4. **The answer is that of the build.** `Uses` is true for a module that is composed and switched off by configuration, because
   two nodes of one database may be configured differently and the tables must follow the build (ADR-0143). Today every use is
   written inside the module's own registration, which does not run when the module is off. The uses therefore move into a method
   of their own, which the composition calls for every composed module. A refusal is about what runs: a missing provider refuses the
   host only for a module that is on, so the record says when its module is switched off.

5. **A default does what it can, and says what only the host knows.**
   - It never answers "call `AddElarionPostgreSqlDevices()`" when the capability is used and the database is named; it
     registers the store. It still refuses, with a sentence, for what it cannot know: a signing key, a tenant catalog, a database
     that does not support the capability.
   - Registering a store and checking the host's options are two things. A method that throws for a missing option, as
     `AddElarionDeviceUpdates` does without a public key, leaves that to the start check, which asks only for a module that is on.
   - What the host registered itself stays. For a store the host brought, before `AddElarion` or in its callback, the default adds no
     table and no worker. Only a stand-in of the framework, such as the in-memory idempotency store, is replaced. A store registered after
     `AddElarion` still wins, and leaves the tables and the worker of the default behind; the page says so.

6. **The order never matters.** Defaults run by name, and a layer may register the queue before or after the queue's own default. So a
   default does not ask what another one registered, and a store reads its section of the configuration itself when its options are
   resolved, whoever registered it. Today devices register the queue without the configuration, and jobs pass it only when they come
   first.

7. **One exception, by name: the key ring** (`Elarion.DataProtection`). ASP.NET Core's cookies and antiforgery tokens use Data
   Protection without Elarion seeing it, and keys in the file system of a container are lost with it. On PostgreSQL the
   reference registers the key ring's table, and the keys go there once the host sets a master key. Outside Development a host needs
   either that key or another place of its own choice, or it does not start. A second exception needs an ADR.

8. **Two tests hold it.** One composes a host that references every package, names PostgreSQL and declares no module. It has no
   migration stream, no hosted service and no connection besides those on a written list, which starts with the key ring, the
   migrations' own history, the sessions of agents and what `UsePostgreSql` itself brings. The other registers each battery in an
   empty collection and compares the contracts that appear with those that carry the attribute.

### What it changes for each default

| Default | Today | After |
|---|---|---|
| Audit trail, handler cache, resilience, rate limits, column protection, operation wire, MCP | by use of a module that is on | by use, also of a module that is off |
| Validation, OpenAPI, protected settings, EF Core | by reference | the same: they hold nothing |
| Jobs, queues, journals, workflows, durable objects, client commands | by reference and a database | by use; a layer registers what it builds on |
| Idempotency | by reference and PostgreSQL | by use: an `[Idempotent]` handler, or any consumer of integration events |
| Integration events | by reference and a database | by use: a consumer, or a type that injects `IIntegrationEventBus` |
| Agents and their sessions, Copilot's runtime | by reference | by use, which the agents module is; so in effect the same |
| Calls to clients | by reference and PostgreSQL | by use of `IClientCalls`, or by devices |
| Settings | called by hand | by use: a module that declares a setting, or a type that injects one of the settings contracts |
| App passwords, resource grants | called by hand | by use of `IAppPasswords`, `IServiceAccounts`, `IResourceGrantStore`, or a resource filter with shares |
| Devices; device updates | refuse and name a method | by use of `IDevices`, `IDeviceCommands`, `IDeviceConfigurations`, `IDeviceCalls`, `IDeviceCredentials`; of `IDeviceReleases` |
| WebDAV, Web Push, blobs, role leases | called by hand | the host's one call, or the package that builds on them, brings the store too |
| Key ring | by reference and a database | the same (point 7); the keys move with the master key |

The defaults of client events between nodes, of the cache's PostgreSQL store and of actor snapshots go with their packages (ADR-0300,
ADR-0301, ADR-0309).

## Consequences

- An application has the tables of what it uses. That was the intent of a stream per store (ADR-0145).
- A database keeps the tables of a store that stops registering. A stream that is not registered is ignored: nothing is
  dropped, and its history is there when the store returns.
- A host that uses a battery only where the build cannot see it fails, where it worked before, and declares the use in one line.
  The page of the composition lists these places with what each looks like:
  - The container's exception at the first request: a parameter of a minimal API (also in a module's `MapEndpoints`), of an
    MVC action, of a middleware's `InvokeAsync`, a Razor `@inject`.
  - The container's exception at the first use, in Development at start: a class of a library without a module that the host
    registers by hand. Behind a factory it is the first use everywhere.
  - **No sign at all:** `GetService<T>()` answers `null`. This is the only silent case that is left.
- A host with consumers of integration events has the inbox of idempotency, also on the durable bus, which does not need it: one table
  that stays empty and a worker that purges it. Asking the bus would make the answer depend on the order (point 6).
- A class of the host that injects a contract and is never registered counts as a use. It costs a table that stays empty.
- ADR-0317 says that a battery's tables exist whether or not its operator module is composed. That holds for a battery that is used;
  for one that is only referenced there are none.
- A host without a bus is refused at start with a sentence that names the type that publishes, where it failed at the first
  publish.
- The hand-written list in `JobsPackageDefaults` goes, and so do the placeholders of the device modules and the separate requirement for
  settings in `ElarionHostRequirements`, which becomes a capability like the others.
- Reading attributes of constructor parameter types costs the generator a lookup per parameter. The parameters are read already
  to register the types.
- The operator modules of jobs, workflows, devices, device updates, mails, settings and the audit trail are opt-in (ADR-0317), so
  naming one is the use and a reference is none. `Elarion.Webhooks` has a module that a reference composes, so its reference is a use.
- A host that names such a module and cannot have its store has two ways out, and the start check says both: the database, or
  not to name the module. The build tells it which modules are opt-in, so no package words a refusal of its own.

## Rejected alternatives

- **The reference is the use,** made consistent the other way: every default registers. It is simple, and it rules out every
  merge of a store, or gives every host tables it never asked for.
- **The host names every store** (`UseIdempotency()`, `UseAuditTrail()`). Nothing is implicit, and ADR-0152 comes undone: the
  host again repeats what its modules already say, and a forgotten line is a start failure.
- **Tables are created on first use at run time.** A migration would run in a request, under the application's role, on
  whichever node came first.
- **Asking the service collection** ("is a type registered that takes `IJobs`?"). It reflects over constructors at start, which
  trimming and AOT forbid, and sees a factory as nothing.
- **The configuration decides**: a switched-off module takes its tables with it. Two nodes would disagree about the schema of
  one database; ADR-0143 rejected it.
- **A stand-in that throws a helpful sentence for every contract nobody uses.** It would turn the container's exception into an
  instruction. It would also answer `GetService<T>()` and optional parameters, which framework and applications use to ask whether
  something is there.
- **Idempotency asks the bus whether it needs an inbox.** The bus may be registered later, by its own default or by the host.
- **A capability per contract type instead of an enum.** The remedy sentences and the defaults compare values; an open set of
  types gives up the closed list, and gains nothing before a third party writes a battery.
