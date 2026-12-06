---
type: Plan
title: "Plan 0018: stores on the SQL session"
description: "How spec 0018 is built: per store an internal [SqlRecord] row, a store on ISqlSession, a migration stream with a create-if-missing first step, the registration call, the removal of the EF Core package, and tests parameterised over an EF host and an EF-free host. Part 1 (outbox, idempotency, scheduling claims) is built."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: draft
---
# Plan 0018: stores on the SQL session

How [spec 0018](0018-stores-on-the-sql-session.md) is built. The decision and its rejected alternatives are in
[ADR-0145](../docs/decisions/0145-framework-stores-are-written-once-against-the-sql-session.md). Part 1 built on
2026-12-06.

## The shape of a moved store

| Part | What it is |
| --- | --- |
| Row | an `internal sealed partial record` with `[SqlRecord("table")]` and `[SqlKey]`; the generated mapper and key statements stay in the package |
| Store | an `internal` class on `ISqlSession` (scoped, request path) or on a scope or an owned session of its own (workers, singletons) |
| Stream | a static `MigrationStream` with a name, a history table and the package's `Migrations` namespace as its scope |
| First step | an `ICodeMigration`, version `1`, that checks the provider and runs `CREATE TABLE IF NOT EXISTS` / `CREATE INDEX IF NOT EXISTS` with the removed mapping's default names |
| Registration | the public `Add…` call: the store, its workers, the stream (once, by instance) and the step (`AddCodeMigration`) |
| Shared code | `src/Shared/SqlStores/StoreDatabase.cs`, compiled into each store package: the provider check and the stream registration |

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

## Part 2

The audit trail and settings next, then blobs, actor snapshots, role leases and the rest, each one change with the
same shape: its row, its store, its stream and first step, its registration, its EF package removed, its suite over
both hosts. Change capture for `[Audited]` entities stays in an EF package; it is about EF itself.
