---
type: Architecture Decision Record
title: "ADR-0172: Module boundaries are enforced by a role per module"
description: "On PostgreSQL a host may enforce its module boundaries in the database (EnforceModuleBoundaries): every module with a schema gets a NOLOGIN role that owns its schema's objects and may read only the other modules' read surfaces, the application gets a role for its own stream and the framework's stores; db migrate provisions roles, membership and grants idempotently and runs each stream under its role; the SQL session takes on the role of the module code that runs now per transaction with SET LOCAL ROLE on the one pooled connection; every path that runs a module's code enters it (handlers, stream handlers, consumers, jobs, actors, connections, code migration steps, seeds, contract forwarders), the one-shot sessions of the database handles switch too, and code in no module runs as the application's role, never as the login. Opt-in, PostgreSQL only."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T22:00:00Z }
status: stable
---
# ADR-0172: Module boundaries are enforced by a role per module

- Status: Accepted (implemented 2026-12-08; amended by
  [ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md): the roles, their grants and
  the streams that migrate under them stay, the role switch per statement is withdrawn)
- Date: 2026-12-08
- Related: [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (read surfaces and the build-time checks
  this ADR backs), [ADR-0143](0143-module-migration-streams.md) (a schema and a stream per module),
  [ADR-0140](0140-the-module-model.md) (membership), [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the SQL
  session as the unit of work), [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (tenant stores),
  [ADR-0153](0153-required-ports-and-extension-points.md) (ports and extension points),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier), [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

ADR-0171 lets the build check what a module reads of another module's schema (`ELMOD020`, `ELMOD021`, `ELMOD025`). The
check reads SQL text, so it misses what no build can read: a statement composed at run time, an unqualified name that
relies on `search_path`, a keyword it does not anchor on, a module built without Elarion's generators. Every module
connects with the same login, which owns every schema, so the database allows all of it.

PostgreSQL has the mechanism: roles, ownership and grants. The questions are how a module gets a role without a login
and pool of its own, who creates the roles, and how a statement learns which module it acts for on a connection that
every module shares.

## Decision

**Opt-in per host.** `builder.AddElarion(e => e.UsePostgreSql(…).EnforceModuleBoundaries(o => o.RolePrefix = …))`, or
after `UsePostgreSqlTenantStores(…)`. Without it nothing changes, and a host pays a null check. On a host that names
SQLite, or no database yet, it throws: SQLite has no roles, and the build-time checks of ADR-0171 are the guard there.
The module template's reference host turns it on, so a packaged module's install test runs under its role.

**Role names.** A module's role is `{prefix}_{schema}`, the application's `{prefix}$app`; a schema is a plain identifier
and cannot contain `$`, so the two never collide. Roles belong to the cluster, not to a database, so the prefix
(`PostgreSqlModuleBoundaryOptions.RolePrefix`, by default the connection string's `Username`) keeps two applications
on one server apart. A name over PostgreSQL's 63 bytes keeps its first 54 bytes (whole characters), then `_` and eight
hex digits of the SHA-256 of the whole name, so it stays unique and stable. Names are always quoted.

**`db migrate` provisions, on every run, idempotently.**

1. It checks that the login may create roles (`CREATEROLE` or superuser) and stops with a `MigrationException` that says
   how to fix it.
2. It creates the missing roles, each `NOLOGIN`, and grants the login membership: `WITH INHERIT FALSE, SET TRUE` for a
   module role and `INHERIT TRUE` for the application's. The login may take on every role and inherits only the
   application's, so even a connection that takes on no role has the application's rights. The grant's options exist
   from PostgreSQL 16, the minimum (ADR-0177); an earlier draft granted plainly on 14 and 15, where the login inherits
   every role, and is gone with them.
3. Each module role gets `USAGE, CREATE` on its schema; every other role of the plan gets `USAGE`. Objects of the schema
   that the login owns (created before enforcement was on) are handed to the module's role, and the application schema's
   to the application's role.
4. Each stream's history and steps run under `SET ROLE` of the stream's role, so the objects its steps create are
   owned by its module.
5. After each module's stream: as the module's role, in one transaction, every other role loses whatever it held on the
   schema's tables and sequences, then gets `SELECT` on the surface relations that exist. A relation that left the
   surface is taken back that way; a surface relation the migrations did not create is a warning.
6. At the end, the application's schema: the module roles get `SELECT, INSERT, UPDATE, DELETE, REFERENCES` on its
   tables and use of its sequences, now and by default privileges for later ones, because the framework's stores (the
   outbox, idempotency records, the audit trail) are written inside every module's transaction. The application
   stream's history table is revoked from them.

Views run with their owner's rights, never `security_invoker`: the surface view reads its owner's private tables for
the reader, which holds no right on them.

**Composition changes.** A module added gets its role and becomes a reader of the others. A module switched off stays
in the plan: its stream runs, its role and grants stay, its data stays readable. A module removed is no longer
re-granted; `db drop-stream <schema>` drops its schema, then, as the role, `DROP OWNED BY`, then `DROP ROLE`. `DROP
OWNED BY` run as the role takes back only what the role itself could revoke, so before it each role that granted the
dropped role a right on a table or sequence (the application's role, on the tables of the application's schema) revokes
it as itself. A role
another database of the cluster still uses (another tenant's store) fails with `2BP01`, is kept with a warning and is
dropped by the last store that drops the stream. A surface change only changes the grants. A module composed again
gets its role re-created and its grants back. Under a store per tenant every tenant database is provisioned; the roles
are shared across them, and the role statements retry the races two databases of one cluster can have.

**The session takes on the role per transaction.** `ModuleCode` (in `Elarion.Abstractions`) holds the type of the module
code that runs now in an `AsyncLocal`. It is entered, only while the host registers `ModuleCodeTracking`, by:

- `ModuleCodeDecorator`, which the generated handler pipeline attaches just inside observability;
- the event consumers of the in-memory domain event bus, the outbox dispatcher and the dispatch pump;
- scheduled job runs;
- the generated stream handler pipeline, through `StreamModuleCodeDecorator` just inside observability, around the
  startup and each step of the sequence;
- an actor's run loop, as the actor's type, for its activation, every turn (sequential and reentrant) and its
  deactivation, so a turn never runs as the module of the caller that activated it;
- a connection, as the module of its handler: the WebSocket endpoint, the TCP listener and dialer, and each connection
  observer of `ClientConnectionRegistry`, as the observer's own type;
- the migration runner, as the step's owner type around a code step, and `db seed`, as the seed's type, so a session a
  step or a seed resolves from its scope runs as the stream's module;
- the generated contract forwarders: a module's `[Service]` registered under a module contract (a type of a module
  contract assembly, or an interface marked `[ModuleContract]`, `[ExtensionPoint]` or `[RequiredPort]`) is resolved
  through a forwarder (`{Service}ServiceRegistration.ContractCall_*`) that enters the implementation's type around
  every call, without an async state machine: a task carries the callee's module across its awaits, an
  `IAsyncEnumerable<T>` is wrapped by `ModuleCodeAsyncEnumerable<T>` so each step runs as the callee, and deferred work
  the caller runs later (a lazy `IEnumerable<T>`, a delegate, an `IQueryable<T>`) runs as the caller. A contract the
  forwarder cannot implement (a static abstract or virtual member, a non-public member, an `init` accessor, a pointer or
  `__arglist`) is the warning `ELSG021`, and is registered as before.

`PostgreSqlModuleRoles` maps the type to its module's role by the rule that assigns a step to a stream (the module's
assembly under its namespace, each part whole, the longest namespace winning). `SqlSession` applies it before each statement it hands the connection out for: inside a
transaction with `SET LOCAL ROLE`, so a rollback to a savepoint takes the switch back, a nested unit of work of another module (a contract call) puts the caller's role back when it commits, and
the end of the transaction ends it; outside a transaction with `SET ROLE`, reset before the connection goes back to the
pool. An EF Core context enlisted in the session follows through interceptors that switch before each command. The
one-shot session and transaction of a database handle (`ISqlDatabase.OpenSessionAsync`, `BeginTransactionAsync`, and the
same on `ISqlCatalogDatabase` and a tenant store's handle) switch the same way; the handle carries the roles, so a
handle the framework registers needs nothing from its caller. One connection, one pool: no login or pool per module,
which the scale tier does not need.

**Code in no module fails closed.** With enforcement on, `PostgreSqlModuleRoles.CurrentRole()` never answers "no role":
code in no module (the framework's stores, the application's code outside its modules, a test, a stream without a
schema) runs as `{prefix}$app`, set like a module's role. The login's inherited rights would be the application's only
for a login that holds nothing else; a superuser login, or one granted more by hand, would read every module's private
tables. Taking on the application's role explicitly makes the rule hold whatever the login is. The cost is the one a
module's statements already pay: one `SET LOCAL ROLE` per transaction (sent ahead of the first command, in the round
trip that also carries `BEGIN`), or one `SET ROLE` and one `RESET ROLE` per connection a scope holds outside a
transaction, which for an EF Core query outside a transaction is per query. It is accepted, not batched.

`ModuleCode` lives in `Elarion.Abstractions`, not in core, because `Elarion.Sql` reads it and may not reference
`Elarion` (ADR-0034). It is a small runtime type in a package meant for contracts; the alternative was a seam interface
in Abstractions with an implementation in core that `Elarion.Sql` resolves per statement, which costs a lookup on every
statement for the same value.

**Not covered.** Code the framework does not start enters nothing and runs as the application's role: a module's own
`BackgroundService` or timer, which enters its module by hand (`using var code = ModuleCode.Enter(typeof(Self));`).
Leased work and the in-memory TCP link of the connection tests run as their caller. A connection opened straight from
the `DbDataSource`, an EF Core context not enlisted in the session, and the one-shot session of a custom handle
(`AddElarionSqlDatabase<TDatabase>`, whose factory the framework does not see) take on no role and run with the login's
inherited rights, the application's for a login that holds nothing else. The plan's own migration connection takes on
each stream's role itself and provisions as the login. A `SECURITY DEFINER` function runs with its owner's rights, and a
function's `EXECUTE` is granted to `PUBLIC` by PostgreSQL's default: neither is held to a boundary.

*Amended by [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md):* a module's hosted service registered
through `[Service]` now runs as its module code; a connection or EF Core context a module opens past the session is the
build warning `ELMOD028`, a `SECURITY DEFINER` routine in a module's migration script `ELMOD029`, and a superuser or
`BYPASSRLS` login a warning at startup. The rest stays as said here, by decision: the boundary stops accidental coupling,
not code that goes around the framework on purpose.

## Consequences

- On PostgreSQL a read of another module's private table fails at run time with SQLSTATE `42501`, whatever the build
  saw; the build-time checks of ADR-0171 remain the first line and the only one on SQLite.
- Each module owns its objects in the database, so a migration of one module cannot alter another's tables either.
- The login that migrates needs `CREATEROLE`; an operator who cannot grant it leaves enforcement off.
- The forwarder in front of a contract implementation turns its registration into a factory
  (`ModuleContractServiceDescriptor`, which keeps the implementation's type for the composition document and the start
  check); code reading `ImplementationType` of such a contract sees `null`.
- `PostgreSqlMigrationDatabase`'s constructors gain a trailing optional parameter, binary-breaking for compiled callers.
- Code in no module pays the role switch a module's code pays, one statement per transaction; in exchange a superuser
  login, or a test that connects as one, is held to the boundary too.
- The framework's database handles carry the roles (an internal `ISqlDatabaseRoles`), so a custom handle registered
  with `AddElarionSqlDatabase<TDatabase>` opens its one-shot sessions without them.
- `PostgreSqlModuleBoundaryTests` exercises the whole path on a real server: a module that reads another's surface but
  not its tables and writes them through a contract call in one transaction, module code outside a transaction, a
  second migrate that changes nothing, `db drop-stream` dropping the role, a login without `CREATEROLE`, a superuser
  session in no module held to the application's role, a code step's own session creating objects its stream's role
  owns, and a stream handler reading every step as its module's role.

## Rejected alternatives

- **A login and a pool per module.** Connections multiply by modules and a transaction cannot span two modules, which a
  contract call inside one unit of work needs (ADR-0015).
- **Row-level security.** It filters rows within a table; the boundary is between relations, which grants express.
- **Transferring schema ownership** (`ALTER SCHEMA … OWNER TO`). It needs `CREATE` on the database for the new owner and
  gives the role more than its objects; handing over the objects, and `USAGE, CREATE` on the schema, is enough.
- **Granting a surface only to its derived readers.** The grants would depend on the composition and change whenever a
  reader appears; the build checks who reads what (ADR-0171), so every role of the plan gets every surface.
- **Contract interception with `DispatchProxy`.** Reflection emit, not trimming- or AOT-safe; the forwarder is
  generated.
- **Leaving code in no module as the login.** The first version did, to save the round trip, on the reasoning that
  the login inherits the application's rights. A superuser login inherits everything, so the rule held only for a
  correctly provisioned login, and code the framework forgot to enter read every module's tables. Failing closed costs
  one statement per transaction.
- **`ALTER ROLE login SET role` as the login's default role.** No round trip, but persistent: it outlives turning
  enforcement off, applies to the migration and the role provisioning that need the login, and a wrong value locks the
  login out.
- **`{prefix}_app` as the application's role name.** It collides with a module whose schema is `app`.
