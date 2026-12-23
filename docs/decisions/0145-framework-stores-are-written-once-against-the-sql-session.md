---
type: Architecture Decision Record
title: "ADR-0145: Framework stores are written once against the SQL session"
description: "A framework store is implemented once, on ISqlSession with generated row mappers, and works unchanged in a host with EF Core contexts and in a host without EF Core; its table is a step of a migration stream the package ships. First the outbox, idempotency and scheduling claims, then every other store (audit trail, settings, blobs, actor snapshots, role leases, app passwords, device identity, resource grants, Web Push, WebDAV); their EF Core packages, attributes and model-builder calls are removed."
status: stable
---
# ADR-0145: Framework stores are written once against the SQL session

> **Amended by [ADR-0232](0232-an-integration-event-is-delivered-as-one-job-per-consumer.md) (2026-12-23):** the outbox store
> is gone; the job store delivers integration events. The other stores stay as decided here.

- Status: Accepted
- Date: 2026-12-06
- Supersedes, for the outbox, idempotency and scheduling claims: the EF Core store of
  [ADR-0022](0022-inbox-idempotent-event-consumers.md) and [ADR-0025](0025-distributed-scheduler-coordination.md), and the outbox's
  place in the `DbContext` model; in part 2 (2026-12-07), the EF Core store of every other battery, the audit trail's
  EF sink of [ADR-0045](0045-handler-action-audit-trail.md), and in practice the blob store's EF connection handling
  of [ADR-0041](0041-blob-streaming-connections-clone-the-context-connection.md)
- Related: [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session every store writes on),
  [ADR-0143](0143-module-migration-streams.md) (the stream each store ships),
  [ADR-0058](0058-aot-sql-row-mapping.md) and [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the
  generated mappers and key statements), [ADR-0073](0073-leased-work-rows.md) (the lease rules the outbox keeps),
  [ADR-0087](0087-transaction-scoped-locks-and-one-advisory-key-scheme.md) (the scheduler's advisory-lock keys),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale tier),
  [Next generation](../next-gen.md) (decision 14, slice G),
  [spec 0018](../../specs/0018-stores-on-the-sql-session.md)

## Context

A framework store is the table and the code behind a battery: the outbox's messages, the idempotency keys and the
event inbox's claims, the scheduler's occurrence claims, the audit trail, settings, blobs, actor snapshots, role
leases. Until now each was written on EF Core: an entity the application mapped into its own `DbContext`
(`modelBuilder.UseElarionOutbox()`, `[GenerateElarionIdempotencyKeys]`, `UseElarionSchedulerClaims()`), a store
generic over that context, and a `*.EntityFrameworkCore` package around it. An EF-free host, the NativeAOT tier, had
none of them: it could not publish an integration event durably, deduplicate a command, or run a recurring job once
across nodes.

ADR-0142 made the SQL session the unit of work on both host tiers: an EF Core context is created on the session's
connection and enlists in its transaction. A store that writes on the session therefore commits with whatever the
handler wrote, through the session or through a context. ADR-0143 gave a package a way to ship its tables: a
migration stream of its own, with its own versions and history, run by the application's one plan.

The three stores of this decision ran on PostgreSQL only in practice. The scheduler's window claim takes
`pg_advisory_xact_lock`, the idempotency claim relies on `lock_timeout` and `ON CONFLICT DO NOTHING`. The outbox's
claim was provider-neutral LINQ, but it orders and compares `DateTimeOffset` columns, which the EF Core SQLite
provider does not translate, and no test ran it anywhere but on PostgreSQL.

## Decision

**A framework store is implemented once, against `ISqlSession`, with generated row mappers, and works unchanged in a
host with EF Core contexts and in a host without EF Core. Its table is a step of a migration stream the package
ships. The outbox, idempotency (with the event inbox) and the scheduling claims are the first; the EF Core store
packages, their attributes and their model-builder calls are removed.**

1. **One implementation per store.** The store's row is an `internal` `[SqlRecord]` with its key (`[SqlKey]`), so
   the mapper and the key statements are generated into the package and nothing about the row is public. A request
   store (the outbox's append, the idempotency claim) is scoped and writes on the scope's session, inside the unit of
   work's transaction when one is open. A worker (the outbox's delivery and purge, the idempotency and claims purges)
   works on a scope of its own, one autocommitted statement at a time; the scheduler's coordinator, a singleton,
   opens a session of its own per claim (`ISqlDatabase.OpenSessionAsync`), so a claim never joins a request's
   transaction.
2. **A package of store records registers no mappers.** The SQL generator emits the public `AddElarionSqlMappers`
   registration only for an assembly with a public record. A store package has none, so a host that references
   several store packages and calls `AddElarionSqlMappers` for its own records sees one method, not an ambiguous
   call. The store packages use the generated mapper statically and never resolve `ISqlRowMapper<T>`.
3. **PostgreSQL.** The three stores keep their table on PostgreSQL. The outbox claims with
   `SELECT … FOR UPDATE SKIP LOCKED` inside one `UPDATE … RETURNING`, so concurrent workers take disjoint batches
   without waiting; the finalizers stay guarded on the lease id (ADR-0073). Idempotency keeps
   `INSERT … ON CONFLICT DO NOTHING` under the unit of work's `lock_timeout` and resets it with
   `SET LOCAL lock_timeout TO DEFAULT` after the claim. The window claim keeps both advisory locks of ADR-0087, the
   scoped key and the bare job name. A store's migration step refuses any other database with a message that names
   the store, so the host fails at its first start and not at its first claim.
4. **A stream per store, in the connection's schema.** Each store has a hand-registered stream (ADR-0143) with a
   history table of its own and no schema: `Elarion.Outbox` (`elarion_outbox_schema_history`),
   `Elarion.Idempotency` (`elarion_idempotency_schema_history`) and `Elarion.Scheduling`
   (`elarion_scheduler_schema_history`). The tables keep the names the EF mappings gave them by default,
   `elarion_outbox_messages`, `elarion_idempotency_keys` and `elarion_scheduler_claims`, where the connection
   points. Hand-registered streams run before the application's, so an application script may refer to a store
   table. The registration call (`AddElarionOutbox`, `AddElarionPostgreSqlIdempotency`,
   `AddElarionPostgreSqlSchedulerClaims`) adds the stream and its steps; the host runs the plan with
   `AddElarionMigrations`.
5. **Version 1 takes over what EF Core created.** Each store's first step is `CREATE TABLE IF NOT EXISTS` and
   `CREATE INDEX IF NOT EXISTS`, with the columns of the removed EF mapping's defaults. A database whose context
   created the table keeps it and its rows; the step records version 1 and adds an index the old mapping did not
   have. An application that had renamed the table, moved it to a schema or switched to PascalCase names renames it
   to the default before the first start.
6. **The packages.** The outbox stays `Elarion.Messaging.Outbox`, registered by `AddElarionOutbox()`, no longer
   generic over a context. Idempotency moves to `Elarion.Idempotency.PostgreSql`
   (`AddElarionPostgreSqlIdempotency`), the scheduling claims to `Elarion.Scheduling.PostgreSql`
   (`AddElarionPostgreSqlSchedulerClaims`). `Elarion.Idempotency.EntityFrameworkCore`,
   `Elarion.Scheduling.EntityFrameworkCore`, their generator packages, `Elarion.Messaging.Outbox.Generators`,
   `[GenerateElarionOutbox]`, `[GenerateElarionIdempotencyKeys]`, `[GenerateElarionSchedulerClaims]`,
   `UseElarionOutbox`, `ApplyElarionIdempotencyKeys`, `UseElarionSchedulerClaims`, `EfCoreOutboxStore<T>`,
   `EfCoreIdempotencyStore<T>` and `EfCoreScheduledOccurrenceCoordinator<T>` are removed, with no alias.
7. **The outbox's seam is internal.** `IOutboxStore`, `OutboxMessage`, the bus, the dispatcher and the worker
   become `internal`: the seam existed for the EF store and for tests, and an application replaces the integration
   bus, not the outbox's table. The append is an `INSERT` on the session at publish time, not a tracked entity
   flushed by `SaveChanges`.
8. **No reflection in the outbox.** The worker knows a stored event's type only at runtime, so it passes an untyped
   `IEventContext`; the generated consumer registration takes the typed view with
   `EventContextExtensions.AsTyped<TEvent>` where it used to cast. The outbox is AOT-compatible, and the NativeAOT
   sample publishes it without a warning.

## Decided in part 2

Part 2 moved the remaining stores with the same shape. These choices were new:

1. **Two stores keep SQLite.** Settings and Web Push had SQLite tests before they moved, so their packages are
   `Elarion.Settings.Sql` and `Elarion.WebPush.Sql`, with one set of statements per provider chosen by
   `StoreDatabase.PostgreSqlOrSqlite`; every other store stays on PostgreSQL. A create is
   `INSERT … ON CONFLICT DO NOTHING`, which both providers understand.
2. **A store that is not part of a request opens sessions of its own.** The role leases, the actor snapshots, app
   passwords, device identity and the VAPID key store are singletons or are used outside a request, so each opens a
   session per operation (`ISqlDatabase.OpenSessionAsync`) and never joins a request's transaction. The request stores
   (resource grants, settings, push subscriptions, WebDAV, the blob stores, the audit trail) are scoped and write on the
   scope's session.
3. **What used to hang on an EF Core interceptor is a session participant.** The settings change notification is
   deferred while a transaction is open, announced after the commit, dropped on rollback and truncated on a rollback
   to an earlier savepoint. The audit trail learns that its success record became durable the same way.
4. **The audit trail flushes the session before it builds a record.** Change capture for `[Audited]` entities stays an
   EF Core interceptor in `Elarion.Auditing.EntityFrameworkCore` (it reads the change tracker); the trail moves to
   `Elarion.Auditing.PostgreSql`. Because the record is built before the commit's own flush, the trail calls the new
   `ISqlSessionEnlistment.FlushAsync`, which asks every participant to write back, so a context saves the changes a
   handler left for the commit and capture contributes them. The registration was renamed to
   `AddElarionAuditChangeCapture<TDbContext>()` so that a host still calling the old one fails to compile instead of
   silently losing its trail. The trail never reads its table; an application's audit screen reads it with a
   statement or an entity of its own, and the framework maps nothing for it.
5. **The grants keep a read mapping.** The `[ResourceFilter] Shared` rule composes the grants table into an EF Core
   query, so `ApplyElarionResourceGrants()` stays: parameterless, the fixed table, excluded from EF migrations,
   registered with `AddElarionResourceGrantFilters<TDbContext>()`. The writes and the point check are the store's.
6. **Blob writes outside a unit of work begin one.** A save or a staged-upload completion needs its metadata and its
   content in one transaction, so outside a unit of work it begins one through the scope's `IUnitOfWork`; a commit or
   a delete takes effect at once. Streaming reads open a connection from the session's data source, so a long read
   does not hold the request's connection.
7. **Actor snapshots have no `[SqlVersion]`.** Their version is random and unique per lineage, which already guards
   against an ABA overwrite; a counter would add nothing.
8. **The takeover relies on the removed mapping's default names.** Each version 1 creates the table, its key and its
   indexes under the names EF Core gave them by default (`PK_…`, `IX_…`, or the mapping's explicit index names), so
   `IF NOT EXISTS` finds what an EF migration created and adds no second copy.

## Consequences

- An EF-free host has a durable outbox, a durable inbox and idempotency, and cluster-wide scheduling. An EF host
  wires the same calls; the context loses the store tables from its model.
- An EF host that created the tables with EF migrations removes them from its model in the same release: the next
  EF migration it adds would otherwise drop them. It deletes the `DropTable` calls (and the index drops) of the
  store tables from that migration, and the store's stream takes the tables over at the next start.
- The outbox no longer needs `SaveChanges` after a publish: the row is written when the event is published, in the
  unit of work's transaction. Published outside a transaction, it is written at once.
- The stores are PostgreSQL-only, except settings and Web Push. An application on SQLite or SQL Server that wired
  the outbox through EF Core has no outbox until a store for its database exists; that application was outside the
  tier ADR-0025 targets, and its claim did not run on SQLite.
- A store's table is in the connection's schema, not in a schema of its own, and its history beside it; a
  database holds one history table per store stream plus the application's.
- Part 2 moved every other store the same way, each removing its EF package or generator. What stays on EF Core is
  EF Core's own: the `DbContext` generator, change capture, query filters and paging over `IQueryable`, EF migrations
  as plan steps, Identity's model and the grants' read mapping. Leased work (`Elarion.EntityFrameworkCore.LeasedWork`)
  stays for applications' own queue tables.
- The application's `DbContext` maps no framework table except Identity's. An audit screen, which used to query the
  mapped `AuditLogEntry`, reads `elarion_audit_log` with its own statement or entity.

## Rejected alternatives

- **A store per host tier** (an EF store and a SQL store of each battery). Rejected: two implementations of every
  claim and lease to keep equal, two test suites, and the matrix decision 14 of [Next generation](../next-gen.md)
  set out to remove. The session already makes one implementation serve both tiers.
- **Stores on EF Core only.** Rejected: the tier the framework is moving away from, and it leaves the NativeAOT host
  without the batteries.
- **The store tables in the application's stream.** Rejected: the application owns that version sequence; a
  framework upgrade would have to place its versions between the application's, the problem ADR-0143 solved for
  modules.
- **One stream for all framework stores.** Rejected: a host wires a subset of the stores, each package upgrades on
  its own, and one stream would have to know which packages are present.
- **A schema of their own (`elarion`).** Rejected for now: the existing tables are in the application's schema, and
  moving them would make the takeover a data migration instead of `IF NOT EXISTS`. A later version of a store's
  stream may move its table; the stream already has its own history.
- **Keep the table name, schema and casing configurable.** Rejected: a configurable name makes the stream's steps
  depend on options and makes every statement dynamic; the defaults were what applications used. An application
  with another name renames once.
- **SQLite and SQL Server now.** Rejected: each needs its own claim statement (no `SKIP LOCKED`, no advisory locks)
  and the scale tier is one PostgreSQL. A store for another database is a new implementation behind the same seam
  when an application needs it.
- **Keep `IOutboxStore` public.** Rejected: an extension point nobody implements, shaped by the EF store, that would
  have to stay stable for the next stores.
- **Build the typed event context with `MakeGenericType`.** Rejected: reflection the AOT analyzer rejects; the typed
  view is one small allocation for a consumer that declares `IEventContext<TEvent>`, and none for the others.
