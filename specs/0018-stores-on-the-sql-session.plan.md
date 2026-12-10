---
type: Plan
title: "Plan 0018: stores on the SQL session"
description: "How spec 0018 is built: per store an internal [SqlRecord] row, a store on ISqlSession, a migration stream with a create-if-missing first step, the registration call, the removal of the EF Core package, and tests parameterised over an EF host and an EF-free host. Part 1 (outbox, idempotency, scheduling claims) and part 2 (the remaining stores) are built."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: draft
---
# Plan 0018: stores on the SQL session

How [spec 0018](0018-stores-on-the-sql-session.md) is built. The decision and its rejected alternatives are in
[ADR-0145](../docs/decisions/0145-framework-stores-are-written-once-against-the-sql-session.md). Part 1 built on
2026-12-06, part 2 on 2026-12-07.

## The shape of a moved store

| Part | What it is |
| --- | --- |
| Row | an `internal sealed partial record` with `[SqlRecord("table")]` and `[SqlKey]`; the generated mapper and key statements stay in the package |
| Store | an `internal` class on `ISqlSession` (scoped, request path) or on a scope or an owned session of its own (workers, singletons) |
| Stream | a static `MigrationStream` with a name, a history table and the package's `Migrations` namespace as its scope |
| First step | an `ICodeMigration`, version `1`, that checks the provider and runs `CREATE TABLE IF NOT EXISTS` / `CREATE INDEX IF NOT EXISTS` with the removed mapping's default names |
| Registration | the public `Add…` call: the store, its workers, the stream (once, by instance) and the step (`AddCodeMigration`) |
| Shared code | `src/Shared/SqlStores/StoreDatabase.cs`, compiled into each store package: the provider checks (`ThrowUnlessPostgreSql` with the store's reason, `PostgreSqlOrSqlite` for a store on both) and the stream registration |

The SQL generator emits `AddElarionSqlMappers` only for an assembly with a public `[SqlRecord]`, so the store
packages add no ambiguous registration (FR-011); `SqlRecordMapperGeneratorTests` covers it.

## Part 1: what changed where

| Project | Change |
| --- | --- |
| `Elarion.Messaging.Outbox` | `OutboxMessage` is the row of `elarion_outbox_messages`; `OutboxStore` appends with an `INSERT`, claims with `FOR UPDATE SKIP LOCKED` inside `UPDATE … RETURNING`, finalizes guarded on `lock_id`, purges in batches; `IOutboxStore`, the bus, the dispatcher and the worker are internal; the worker's backoff is its own (`OutboxDeliveryService.RetryDelay`), no Leased Work dependency; the dispatcher passes an untyped `OutboxEventContext`; stream `Elarion.Outbox`; `AddElarionOutbox()`; `IsAotCompatible` |
| `Elarion.Idempotency.PostgreSql` (new) | `IdempotencyKeyRow`, `PostgreSqlIdempotencyStore` (claim `INSERT … ON CONFLICT DO NOTHING`, `55P03` as in progress, `SET LOCAL lock_timeout TO DEFAULT`, replay by key), the purge worker, stream `Elarion.Idempotency`, `AddElarionPostgreSqlIdempotency()` |
| `Elarion.Scheduling.PostgreSql` (new) | `SchedulerClaimRow`, `PostgreSqlScheduledOccurrenceCoordinator` (an owned session per claim; exact claim `ON CONFLICT DO NOTHING`; window claim in a transaction with both advisory locks), the purge worker, stream `Elarion.Scheduling`, `AddElarionPostgreSqlSchedulerClaims()` |
| `Elarion.Abstractions` | `EventContextExtensions.AsTyped<TEvent>` |
| `Elarion.Generators` | the event consumer registration takes `AsTyped<TEvent>(context)` for an `IEventContext<TEvent>` parameter |
| `Elarion.Sql.Generators` | no mapper registration for an assembly without a public record |
| removed | `Elarion.Messaging.Outbox.Generators`, `Elarion.Idempotency.EntityFrameworkCore` (+ `.Generators`), `Elarion.Scheduling.EntityFrameworkCore` (+ `.Generators`), the EF stores, attributes and model-builder extensions |
| `samples/Billing` | `BillingDbContext` loses `[GenerateElarionOutbox]`; the host calls `AddElarionMigrations()` before `AddElarionOutbox()` |
| `samples/EdgeTelemetry` | `RegisterDevice` publishes `DeviceRegistered`; `ProvisionDevice` consumes it into `device_provisioning`; the host adds the outbox and the PostgreSQL idempotency store |

## Tests

- `Infrastructure/PostgreSqlStoreFixture`: one container; per `StoreHost` (`EntityFrameworkCore`, `Sql`) a database
  of its own whose store tables were created by running the host's migration plan, so every store test also runs
  the shipped steps; `CreatePeer` builds another node on the same database.
- `Messaging/OutboxStoreIntegrationTests`, `Idempotency/IdempotencyStoreIntegrationTests`,
  `Services/SchedulerClaimsIntegrationTests`: the former EF suites, each scenario a theory over both hosts, plus the
  unit-of-work commit and rollback of an append, a publish through the bus, concurrent claimers, claim order, a
  failed handler's rollback and the scheduler purge.
- `Pipeline/PreviewIdempotencyIntegrationTests`: the preview savepoint over the EF host.
- `Migrations/StoreMigrationStreamTests`: a fresh database (three streams, three histories, nothing in the
  application's), a second run, the takeover of tables created as the EF mappings created them, and the refusal on
  SQLite for each store.
- Registration tests per package: the store, the workers, the stream and the step registered once.
- `Messaging/EventContextExtensionsTests`, `Generators/EventConsumerRegistrationGeneratorTests`: the typed view.
- `samples/EdgeTelemetry`: the registration's event reaches its consumer through the outbox; CI's NativeAOT publish
  fails on any warning.

## Part 2: what changed where

Each store is one commit with the same shape: its row, its store, its stream and first step, its registration, its EF
package or generator removed, its suite over both hosts.

| Project | Change |
| --- | --- |
| `Elarion.Coordination.PostgreSql` | `RoleLeaseRow` (`elarion_role_leases`); the lease and the partition renew on a session of their own per operation; stream `Elarion.Coordination`; `AddElarionPostgreSqlRoleLease`, `AddElarionPostgreSqlRolePartition` lose `<TDbContext>`; generator, `[GenerateElarionRoleLeases]`, `UseElarionRoleLeases`, `ELROLE001` removed |
| `Elarion.Actors.PostgreSql` | `ActorSnapshotRow` (`elarion_actor_snapshots`) on a session of its own per write; no `[SqlVersion]`, the lineage-unique random version is the guard; stream `Elarion.Actors`; `AddElarionPostgreSqlActorSnapshots()`, `AddElarionPostgreSqlActorHome`, `AddElarionPostgreSqlActorSharding` lose `<TDbContext>`; generator, `[GenerateElarionActorSnapshots]`, `UseElarionActorSnapshots`, `ELASN001` removed |
| `Elarion.AppPasswords.PostgreSql` (new) | the app-password store on a session of its own per call; stream `Elarion.AppPasswords`; `AddElarionPostgreSqlAppPasswords(configuration, configure)`; the EF store, its generator and `ELAPW001` removed |
| `Elarion.Devices.PostgreSql` (new) | the device key and pairing-code stores on a session of their own; redeem is `DELETE … RETURNING`; the ADR-0087 bridge lock kept; stream `Elarion.Devices`; `AddElarionPostgreSqlDeviceIdentity(configure)`; the EF store, its generator and `ELDEV001` removed |
| `Elarion.Authorization.PostgreSql` (new) | the grants store and the grants-backed `IResourceAuthorizer` on the request's session (a point check is one `SELECT EXISTS`); stream `Elarion.ResourceGrants`; `AddElarionPostgreSqlResourceGrants()` |
| `Elarion.Authorization.EntityFrameworkCore` | keeps `AddElarionResourceFilterCheck` and the `[ResourceFilter] Shared` rule: `ApplyElarionResourceGrants()` is a parameterless read mapping excluded from EF migrations, registered with `AddElarionResourceGrantFilters<TDbContext>()`; `[GenerateElarionResourceGrants]`, its generator and `ELRG001` removed |
| `Elarion.WebDav.PostgreSql` (new) | the collection, object and change rows on the request's session; a publish outside a unit of work opens its own; stream `Elarion.WebDav`; `AddElarionPostgreSqlWebDav(configuration?, configure?)`; `[GenerateElarionDavStore]`, `UseElarionDavStore`, `ELDAV001` removed |
| `Elarion.Blobs.PostgreSql` | EF-free and `IsAotCompatible`: blob metadata and `bytea` content on the session, streaming reads on a connection from the session's data source; outside a unit of work a save or a staged-upload completion begins one through `IUnitOfWork`; streams `Elarion.Blobs` and `Elarion.Blobs.StagedUploads`; non-generic `AddElarionPostgreSqlBlobStore()`, `AddElarionPostgreSqlBlobLifecycle()`, `AddElarionPostgreSqlStagedUploads()`; `Elarion.Blobs.PostgreSql.Generators`, both attributes and model-builder calls, `ELBLB001`/`ELBLB002` removed; the lifecycle state stays a number (`[SqlEnum(SqlEnumStorage.Number)]`) |
| `Elarion.Settings.Sql` (new) | the settings store on the session, on PostgreSQL and SQLite (`StoreDatabase.PostgreSqlOrSqlite`); creates are `INSERT … ON CONFLICT DO NOTHING`; the change notification is a session participant (after commit, dropped on rollback and on a rollback to an earlier savepoint); `ISqlSettingsChangeNotifier` replaces `IEfCoreSettingsChangeNotifier`; stream `Elarion.Settings`; `AddElarionSqlSettings()`; `Elarion.Settings.EntityFrameworkCore` (+ generator, `ELSET001`) removed; `Elarion.Settings.PostgreSql` issues `pg_notify` on the write's session |
| `Elarion.WebPush.Sql` (new) | the subscription store on the request's session, the VAPID key store on sessions of its own, PostgreSQL and SQLite; stream `Elarion.WebPush`; `AddElarionSqlWebPush(…)`; `Elarion.WebPush.EntityFrameworkCore` (+ generator, `ELWP001`) removed |
| `Elarion.Auditing.PostgreSql` (new) | `AuditLogRow` (`elarion_audit_log`); the trail flushes the session's participants, inserts on the session, and takes part in the session to learn of the commit; failure records on a session of their own; the retention worker; stream `Elarion.Auditing`; `AddElarionPostgreSqlAuditing(configure?)` |
| `Elarion.Auditing.EntityFrameworkCore` | change capture only: `AddElarionAuditChangeCapture<TDbContext>()`, the interceptor and `IAuditChangeContributor`; the EF trail, `AuditLogEntry`, `[GenerateElarionAuditing]`, its generator, `UseElarionAuditing` and `ELAUD001` removed |
| `Elarion.Sql` | `ISqlSessionEnlistment.FlushAsync`, which the audit trail calls |
| `samples/Billing` | `BillingDbContext` maps no framework table; the host adds `AddElarionPostgreSqlAuditing()`, `AddElarionAuditChangeCapture<BillingDbContext>()` and `AddElarionPostgreSqlActorSnapshots()` |

What stays on EF Core: the `DbContext` generator, change capture, query filters and paging over `IQueryable`, EF
migrations as plan steps, Identity's model, the in-memory event bus (an EF transaction interceptor gates it, it stores
nothing), Leased Work and bulk operations, which serve the application's own tables.

### Part 2 tests

- Per store a suite over `StoreHost` (`EntityFrameworkCore`, `Sql`): `Coordination`, `Actors`, `AppPasswords`,
  `Devices`, `Authorization`, `WebDav`/`CalDav`/`CardDav`, `Blobs`, `Settings`, `WebPush`, `Auditing`
  (`PostgreSqlAuditTrailTests`: commit with the business write, rollback with a surviving failure record, a failed
  commit, a failure after commit, durable outside a transaction, retention; `EfCoreAuditChangeCaptureTests`: changes
  left for the commit are captured, a flushed write that rolled back, an added entity's key).
- `Infrastructure/SqliteStoreFixture` for the stores that run on SQLite too (settings, Web Push).
- Per store a `Migrations/*MigrationStreamTests`: a fresh database, a second run, the takeover of the table as the
  removed EF mapping created it with rows, and the refusal on a database the store does not support.
- `SqlSessionFlushTests`: the enlistment's flush reaches every participant without ending its part.
