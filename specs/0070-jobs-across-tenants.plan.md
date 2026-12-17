---
type: Plan
title: "Plan 0070: jobs across tenants"
description: "How spec 0070 is built: tenancy's attribute read by the job generator into a neutral flag, a second migration stream with the job tables in the catalog, the catalog supplied to the job worker as one more store, and a hand-out in the tenancy package on top of the general enqueue-once."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T16:30:00Z }
status: stable
---
# Plan 0070: jobs across tenants

How [spec 0070](0070-jobs-across-tenants.md) is built, on
[ADR-0224](../docs/decisions/0224-tenancy-builds-on-jobs.md). It needs the store of
[plan 0068](0068-durable-jobs.plan.md), the schedules of [plan 0069](0069-schedules-and-node-timers.plan.md) and
`JobOptions.OnceKey` of [plan 0071](0071-durable-primitives.plan.md), and comes before the removal of `[ScheduledJob]`.

## Who knows what

| | Knows | Does not know |
|---|---|---|
| `Elarion.Jobs` | the stores it is given, the label of a row, whether a job belongs to the application's own store | what a tenant is, that there is a catalog |
| `Elarion.Sql.Tenancy` | the catalog, the active tenants, `IJobs` | tables and statements of the job store |

A test over the assemblies holds FR-015: no public member of the job contracts has "Tenant" in its name, and
`Elarion.Jobs` references no tenancy package.

## Contracts and generator (FR-001, FR-004)

`AcrossTenantsAttribute` in `Elarion.Abstractions/MultiTenancy`. `HandlerRegistrationGenerator.Jobs.cs` reads it and
sets `JobDescriptor.OwnStore`, the neutral flag "kept in the application's own store and run without a context".
`ELTEN002` is reported there, because the generator already knows the handler's transaction.

## Store (FR-002, FR-003, FR-009)

- **Stream** `Elarion.Jobs.Catalog` with `Store = MigrationStore.Catalog`, as the actor snapshots have it, registered
  only when the host has a store per tenant. Its tables have names of their own (`elarion_catalog_jobs` and so on),
  because `db snapshot` runs both sets of steps on one database. The statements take the table names from the store they
  run on.
- **Worker**: the loop across stores (`IStoreLoop`) gets a second question, the application's own store, which
  `Elarion.Sql.Tenancy` answers with scopes on the catalog and a host with one database does not answer. The worker runs
  the same claim, sweep, schedule step and purge on it. A claim considers only the jobs that belong in its store, so a
  wrong row is left alone and named by the overdue warning.
- The limit per node counts all stores of the node, as it does for the tenants' stores.

## The label

`src/Shared/AmbientTenant/` holds the two lines that `SqlJobs`, `JobWorker` and the outbox each have today: read the
tenant when a row is written (none in the system scope), enter it when the row runs. The comparison of spec 0068,
FR-051, is the third. Workflows and durable objects compile the same file.

## Enqueue and control (FR-005, FR-006)

- The store follows from the descriptor for an enqueue, and from the scope for reading, cancelling, retrying and for
  `ISchedules`.
- The refusal of FR-005 asks whether the scope's session has an open transaction.

## Handing out (FR-011 to FR-013)

- `ITenantJobs` and its implementation live in `Elarion.Sql.Tenancy` beside `ITenantLoop`. It goes through the tenants
  a few at a time, each in a scope of its own, and calls `IJobs.EnqueueAsync` there with a `OnceKey` made of the
  handing-out job's id and a hash of the serialized command.
- The serialization must be stable between attempts. The canonical options write members in declaration order; a set or
  a dictionary in the command is the case to test.
- The parent's id comes from `IJobContext`, which is also how the call knows that it runs in a job.

`ELTEN003` is an analyzer on the call of `ITenantLoop.ForEachTenantAsync` in a class with `[Job]`. A loop in a service
the handler calls is not seen.

## Tests

- `Sql/Tenancy/JobAcrossTenantsTests` on PostgreSQL and SQLite: once for ten tenants and two workers, a crash, a
  suspended tenant, the refusals, what a tenant sees, `ITenantLoop` inside.
- `Sql/Tenancy/HandOutTests`: a crash after each tenant in turn, a tenant's job that has ended before the second
  attempt, a tenant that fails, each waiting rule, two different commands of one job, the job run again by hand.
- `Generators/JobGeneratorTests`: `ELTEN002` and `ELTEN003` with their valid neighbours.
- `StoreMigrationStreamTests`: both streams on one database, as `db snapshot` runs them.

## Not checked yet

Nothing of this has been tried in code. Read there, not run: a hand-written statement takes a table name as a spliced
`SqlStatement`, as it takes the generated `Table` today, and the package has no schema snapshot that would lose a check.
The generated statements of a record (`InsertAsync`, `Select`) name one table, so the enqueue and the reads need a
second record or text of their own. That choice comes first, together with the shape of the second question to
`IStoreLoop`, which is a public contract.
