---
type: Specification
title: "Spec 0089: module roles without a role switch"
description: "A PostgreSQL host keeps a role per module that owns the module's schema and runs its migrations, and stops switching roles while it serves: UseModuleRoles() replaces EnforceModuleBoundaries(), a host of several modules sends no role statement, a host can run as one module so the database refuses whatever lies outside it, ELMOD035 warns where the build cannot read a relation name, and ModuleCode with everything built on it is removed."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T09:40:00Z }
status: stable
---
# Spec 0089: module roles without a role switch

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): `EnforceTenantRows()` and tenant-scoped records are gone, and with them every scenario and requirement here that names them.

## Intent

The baseline is [spec 0039](0039-module-read-surfaces.md) and the published pages
[Modules](../docs/concepts/modules.mdx) and [Migrations](../docs/capabilities/migrations.mdx): on PostgreSQL a host
may give each module a module role, and today every statement of the application runs under the role of the module
whose code issues it. This spec keeps the module roles and removes the switch. A developer still gets a role per
module that owns the module's schema, runs its migration stream and reads only the other modules' read surfaces. A
host of several modules no longer pays a statement per transaction for it, a module contract is the implementation
again, and a runtime has nothing to enter. The refusal by the database moves to where a module's author needs it: a
host that runs as one module, such as the module's own test host, is refused whatever lies outside the module. Where
the build cannot read a relation name it now says so.

## User scenarios

### Serve several modules without a role statement (P1)

A developer turns module roles on for an application of several modules and the request path stays as it was.

- Given a PostgreSQL host with `UseModuleRoles()` and two modules with a schema each, when an operation of each
  module runs, in a transaction and outside one, then the application sends no statement that sets or resets a role,
  and each operation reads and writes its module's tables.
- Given that host, when a module calls another module's contract, then the instance it resolved is the implementation
  the other module registered, and a read of that module's read surface returns its rows.
- Given that host and a module's `[Service]` that is a hosted service, when the host starts, then the host runs the
  service itself and a `BackgroundService` stays one to the host.
- Given a host without `UseModuleRoles()`, when `db migrate` runs and the host serves, then no role is created and
  nothing else changes.
- Given a host that names SQLite, when it calls `UseModuleRoles()`, then it throws and names SQLite.

### Give each module its role in `db migrate` (P1)

The roles, their grants and the streams that run under them stay; the membership of the login changes.

- Given a PostgreSQL host with `UseModuleRoles()`, when `db migrate` runs, then every module with a schema has a role
  that owns its objects, every other role may read its read surface, the login is a member of every role and
  inherits it, and a second run changes nothing.
- Given a database that was migrated under `EnforceModuleBoundaries()`, where the login did not inherit the modules'
  roles, when `db migrate` runs with `UseModuleRoles()`, then the login inherits every role and the roles keep their
  names.
- Given a migration script of a module that reads or writes another module's private relation by a name the build
  could not read, when `db migrate` runs, then the database refuses the statement with SQLSTATE `42501` and the
  migration stops.
- Given a code migration step that creates a table in its module's schema through a session it resolves itself, when
  its stream completes, then the module's role owns the table and the other roles hold on it what they hold on any
  table of that schema.

### Run a host as one module (P1)

The author of a module runs the module's tests on a host whose connections all have the module's role.

- Given a migrated database and a host with `UseModuleRoles(roles => roles.RunAs = "Statistics")`, when code of that
  host reads a relation on another module's read surface, reads and writes a table of `Statistics`, or the framework
  writes one of its stores, then the statement succeeds.
- Given that host, when a statement reads or writes a private relation of another module, whatever built its text,
  then the database refuses it with SQLSTATE `42501`.
- Given that host and a login that is a superuser, when a statement reads a private relation of another module, then
  the database refuses it all the same.
- Given that host, when a connection has gone back to the pool and is taken again, in a transaction and outside one,
  then its statements run under the module's role and the application has sent no role statement.
- Given that host on a database that has no roles yet, when `db migrate` runs, then it migrates as on any host, and
  `db drop-stream` works there too.
- Given `RunAs` names a module the host does not compose, or a module that declares no schema, when the host starts,
  then it stops and its message names the module.
- Given `RunAs` and a data source the application built and handed over itself, when the host starts, then it stops
  and its message says that the role is set on a data source the framework builds.
- Given a store per tenant with `UseModuleRoles(roles => roles.RunAs = "Statistics")`, when a statement runs in a
  tenant's database, then it runs under the module's role there too.
- Given an `ElarionTestFixture` over a host that runs as a module, when it initializes on a new database and on one
  an earlier fixture used, then it migrates and resets the database and the tests run.

### See where the build cannot read a relation name (P2)

- Given a module whose SQL text completes a relation name at run time (`$"… FROM billing.{table}"`,
  `"… FROM " + table`, a `{0}` or `%I` placeholder where a relation stands), when the module builds, then it warns
  `ELMOD035` at that text and the build still succeeds under `TreatWarningsAsErrors`.
- Given a module's migration script that completes a relation name the same way, when the module builds, then it
  warns `ELMOD035` for the script.
- Given a computed value where a value stands (`WHERE id = {id}`, a parameter, a literal), when the module builds,
  then `ELMOD035` is not reported.
- Given the same text in code that belongs to no module, when the application builds, then `ELMOD035` is not
  reported.

### Rows per tenant are set for every command (P2)

The hook that set the role before a statement also sets the tenant; it stays.

- Given a PostgreSQL host with `EnforceTenantRows()` and without `UseModuleRoles()`, when an EF Core query on a
  tenant-scoped table runs outside a transaction, then it returns the current tenant's rows.
- Given the same host with `UseModuleRoles()`, when that query runs, then it returns the same rows.

### An application moves from `EnforceModuleBoundaries()` (P3)

- Given an application that calls `EnforceModuleBoundaries()`, when it builds against this version, then the call
  does not compile, and `CHANGELOG.md` names `UseModuleRoles()` and what else went.
- Given a hosted service an application registered by hand that enters `ModuleCode`, when it builds, then the call
  does not compile, and the changelog says to delete it.
- Given the TimeTracking sample, when its tests run, then its hosts use `UseModuleRoles()`, and a host that runs as
  `Statistics` reads the earnings report and is refused a private table of `TimeTracking`.
- Given the module template and the packaged module of the Billing sample, when their tests run, then the reference
  host runs as its module.

## Requirements

### The switch

- **FR-001**: `UseModuleRoles()` MUST be opt-in on a PostgreSQL host, on the application's database and on a store
  per tenant, and a host without it MUST create no role and send no role statement.
- **FR-002**: `UseModuleRoles()` MUST throw on a host that names SQLite, and the message MUST name SQLite.
- **FR-003**: `RolePrefix` MUST keep its meaning, and the names of the module roles and of the application's role
  MUST stay what they are today.

### While the application serves

- **FR-004**: On a host with `UseModuleRoles()`, the application MUST NOT send a statement that sets or resets a role
  while it serves: in a handler, a stream handler, an event consumer, a job, a node timer, an actor, a durable
  object, a connection, a hosted service, a seed, a route a module maps itself or a call through a module contract,
  in a transaction or outside one, on the scoped session, a one-shot session or an EF Core context.
- **FR-005**: A module contract MUST resolve to an instance of the implementation its module registered.
- **FR-006**: A module's `[Service]` that is a hosted service MUST be started and stopped by the host as the service
  itself, and a `BackgroundService` MUST stay one to the host.

### `db migrate`

- **FR-007**: Under `UseModuleRoles()`, `db migrate` MUST make the login a member of every module's role and of the
  application's role that inherits the role, idempotently, also where an earlier membership did not inherit.
- **FR-008**: A migration script, and a statement a code migration step runs on the step's own connection, MUST run
  under the role of its stream.
- **FR-009**: An object that a code migration step created in a module's schema through a session it resolved itself
  MUST be owned by the module's role when its stream completes, before the read surface of the stream is granted.
- **FR-010**: What spec 0039 requires of the roles in `db migrate` and `db drop-stream` (its FR-026 and FR-029) MUST
  hold under `UseModuleRoles()` as it holds under `EnforceModuleBoundaries()` today.

### A host that runs as a module

- **FR-011**: With `RunAs` set to a module's name, every connection the application takes from its database, the
  application's and each tenant store's, MUST run its statements under that module's role from its first statement,
  in a transaction and outside one, also after it went back to the pool.
- **FR-012**: On a host that runs as a module, a statement that reads or writes a private relation of another module
  MUST be refused by the database with SQLSTATE `42501`, whatever privileges the login holds.
- **FR-013**: On a host that runs as a module, a read of a read surface the module may read, a read and a write of
  the module's own relations, and the framework's writes to its stores MUST succeed.
- **FR-014**: On a host that runs as a module, `db migrate` and `db drop-stream` MUST work as on a host that does
  not, also on a database that has no roles yet.
- **FR-015**: `RunAs` that names a module the host does not compose, or one that declares no schema, MUST stop the
  host at start with a message that names the module.
- **FR-016**: `RunAs` on a host whose data source the application built itself MUST stop the host at start with a
  message that says where the role is set.
- **FR-030**: `ElarionTestFixture` MUST migrate and reset its database on a host that runs as a module, on a new
  database and on a reused one.

### What the build reports

- **FR-017**: A relation name that the SQL text of a module's code or of its migration script completes at run time
  (beside an interpolated or a concatenated value or a format placeholder, or before a dot that leads nowhere) MUST
  be warned as `ELMOD035` at that text, and the warning MUST stay one under `TreatWarningsAsErrors`.
- **FR-018**: `ELMOD035` MUST NOT be reported for a computed value where a value stands, nor for code that belongs to
  no module.
- **FR-019**: `ELMOD029` and the checks of spec 0039 on the names the build can read (`ELMOD020` to `ELMOD027`,
  `ELMOD030`) MUST report what they report today.

### Rows per tenant

- **FR-020**: On a host with `EnforceTenantRows()`, an EF Core command MUST run with the current tenant's setting, in
  a transaction and outside one, with `UseModuleRoles()` and without it.

### Removed

- **FR-021**: `EnforceModuleBoundaries()` and its options type MUST be removed, without a stub that points to
  `UseModuleRoles()`.
- **FR-022**: `ModuleCode`, the pipeline stages that entered it, the generated forwarder of a module contract and the
  wrapper of a module's hosted service MUST be removed, and so MUST `ISqlSessionRoles`, by which the session asked for
  the role of the code that runs.
- **FR-023**: `ELMOD028`, `ELSG021` and the warning at start for a login that skips roles
  (`ModuleBoundaryLoginSkipsRoles`) MUST no longer be reported.

### Samples, pages and records

- **FR-024**: The hosts of the TimeTracking sample MUST call `UseModuleRoles()`, and its tests MUST show a host that
  runs as `Statistics` reading the earnings report and being refused a private table of `TimeTracking`.
- **FR-025**: The reference host of the module template and of the packaged module in the Billing sample MUST run as
  its module.
- **FR-026**: The published pages that describe module roles, the reference of configuration, attributes and
  diagnostics, and the `elarion` skill MUST describe this behaviour, and MUST say that a host of several modules is
  not refused by the database, that a host that runs as a module is, and that such a host needs `db migrate` first.
- **FR-027**: `CHANGELOG.md` MUST name every removed type, method and diagnostic of FR-021 to FR-023 and what an
  application writes instead, and MUST say that `db migrate` runs before the new version serves.
- **FR-028**: `GLOSSARY.md` MUST define the module role and the module boundary as this spec leaves them, and the
  term for module code MUST be removed from it.
- **FR-029**: Spec 0039 MUST be changed with the code, so that it requires nothing this spec removes.

## Success criteria

- **SC-001**: A request on a host with module roles costs the database no more statements than the same request on a
  host without them.
- **SC-002**: A module's tests, run on a host that runs as the module, fail on every read or write outside the
  module's own data and the read surfaces it may read, whether or not the build could see it.
- **SC-003**: Adding a kind of runtime that runs a module's code takes no step for the module boundary.
- **SC-004**: One value fewer travels on the execution flow in the packages.

## Out of scope

- Refusing a statement across a module boundary in a host of several modules while it serves: given up, and ADR-0248
  says why.
- A session bound to its module: the alternative ADR-0248 leaves open for a host that needs that refusal.
- Holding the session a code migration step resolves itself to the role of the step's stream. A database command
  connects as the login throughout, so on a host that runs as a module `db migrate`, `db seed` and `db reset` run such
  a step, required data and a seed as the login. Where services that serve migrate (a migration at start, the test
  fixture's migration and the repeatable steps of its reset, a store per tenant that a serving host migrates at run
  time), the migration
  connection is the login's and a step, required data or a seed that resolves a session of its own runs under the
  host's module role.
- SQL that is assembled outside the text the build reads, such as a string builder or a text from configuration: no
  diagnostic is added for it.
- A way for a test to arrange another module's data on a host that runs as a module: the test uses a second host or a
  connection of its own.
- Read surfaces, the checks on names the build reads, `ELMOD029` and `db drop-stream`: unchanged.
- SQLite, which has no roles.

## Decisions

- [ADR-0248](../docs/decisions/0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md): the roles
  stay, the switch goes, a host can run as one module; and what was rejected.
- [ADR-0172](../docs/decisions/0172-module-boundaries-are-enforced-by-a-role-per-module.md) and
  [ADR-0181](../docs/decisions/0181-the-module-boundary-stops-accidental-coupling.md): amended by ADR-0248.
- [ADR-0171](../docs/decisions/0171-modules-read-each-other-through-read-surfaces.md) and
  [ADR-0182](../docs/decisions/0182-the-read-scan-resolves-a-name-without-a-schema-as-the-application-would.md): what
  the build reads, which `ELMOD035` completes.
- [ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md): the tenant setting FR-020 keeps.
- [ADR-0247](../docs/decisions/0247-ambient-state-needs-a-reason-no-object-can-meet.md): the rule SC-004 serves.
