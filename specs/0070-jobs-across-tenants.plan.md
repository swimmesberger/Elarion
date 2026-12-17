---
type: Plan
title: "Plan 0070: jobs across tenants"
description: "How spec 0070 is built: one property on [Job], a second migration stream with the job tables in the catalog, the job worker visiting the catalog as one more store, and the store chosen by the caller's scope."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:10:00Z }
status: stable
---
# Plan 0070: jobs across tenants

How [spec 0070](0070-jobs-across-tenants.md) is built, on
[ADR-0222](../docs/decisions/0222-a-job-across-tenants-lives-in-the-catalog.md). It needs the store of
[plan 0068](0068-durable-jobs.plan.md) and the schedules of [plan 0069](0069-schedules-and-node-timers.plan.md), and
comes before the removal of `[ScheduledJob]`.

## Contracts and generator (FR-001, FR-004)

`JobAttribute.AcrossTenants` and the same on `JobDescriptor`. `HandlerRegistrationGenerator.Jobs.cs` reports `ELJOB012`
when it stands on a handler with a transaction. The worker opens the run's scope without entering a tenant.

## Store (FR-002, FR-003, FR-009)

- **Stream** `Elarion.Jobs.Catalog` with `Store = MigrationStore.Catalog`, registered only when the host has a store per
  tenant. Its tables are the three of `Elarion.Jobs` under names of their own (`elarion_catalog_jobs` and so on),
  because `db snapshot` runs both sets of steps on one database. The statements take the table names from the store
  they run on.
- **Worker**: after `EveryStore` it runs the same claim, sweep, schedule step and purge on `ISqlCatalogDatabase`. The
  claim in a store considers only the jobs that belong there, so a wrong row is left alone and named by the overdue
  warning.
- The limit per node counts all stores of the node, as it does for the tenants' stores.

## Enqueue and control (FR-005, FR-006)

- The store follows from the descriptor for an enqueue, and from the scope's tenant for reading, cancelling, retrying
  and for `ISchedules`.
- The refusal of FR-005 asks whether the scope's session has an open transaction.

## Handing out (FR-011 to FR-013)

- The tenants are those of `ITenantLoop`, a few at a time, each in a scope of its own and a transaction of its store.
- The job's id is a name-based UUID of the handing-out job's id, the tenant, the job name and the serialized command.
  The insert does nothing when the id exists, so no table and no lock across stores is needed.
- **With `Keep`, `Replace` or `Merge`** the command can end up in a job that already waited and has another id. The same
  transaction then also writes a row with the derived id that has already ended as superseded, so the next attempt finds
  it.
- The serialization must be stable between attempts. The canonical options write members in declaration order; a set or
  a dictionary in the command is the case to test.
- The parent's id comes from `IJobContext`, which is also how the call knows that it is in a job across tenants.

`ELJOB013` is an analyzer on the call of `ITenantLoop.ForEachTenantAsync` in a class with `[Job]`. A loop in a service
the handler calls is not seen.

## Tests

- `Sql/Tenancy/JobAcrossTenantsTests` on PostgreSQL and SQLite: once for ten tenants and two workers, a crash, a
  suspended tenant, the refusals, what a tenant sees, the same id in both places, `ITenantLoop` inside.
- `Sql/Tenancy/HandOutTests`: a crash after each tenant in turn, a tenant's job that has ended before the second
  attempt, a tenant that fails, each waiting rule, two different commands of one job, the job run again by hand.
- `Generators/JobGeneratorTests`: `ELJOB012` and `ELJOB013` with their valid neighbours.
- `StoreMigrationStreamTests`: both streams on one database, as `db snapshot` runs them.

## Not checked yet

Nothing of this has been tried in code. Read there, not run: a hand-written statement takes a table name as a spliced
`SqlStatement`, as it takes the generated `Table` today, and the package has no schema snapshot that would lose a check.
The generated statements of a record (`InsertAsync`, `Select`) name one table, so the enqueue and the reads need a
second record or text of their own. That choice comes first.
