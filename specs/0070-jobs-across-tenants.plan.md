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
`JobOptions.OnceKey` of [plan 0073](0073-durable-primitives.plan.md), and comes before the removal of `[ScheduledJob]`.

## Who knows what

| | Knows | Does not know |
|---|---|---|
| `Elarion.Jobs` | the stores it is given, the label of a row, whether a job belongs to the application's own store | what a tenant is, that there is a catalog |
| `Elarion.Sql.Tenancy` | the catalog, the active tenants, `IJobs` | tables and statements of the job store |

A test over the assemblies holds FR-015: no public member of the job contracts has "Tenant" in its name but those of the
operator module's permission, and `Elarion.Jobs` references no tenancy package.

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

## Decided while building the store

- **Table names.** One internal object per set of tables (`JobTables`): every hand-written statement takes the names
  from it, and the default set sends the text it sent before. Insert and find by id use the generated statements of
  the record on the default set and hand-written text on the catalog's. Rejected: a second record for
  `elarion_catalog_jobs`, which is a second mapper of the same row to keep in step, and a schema of its own for the
  catalog's tables, which SQLite does not have.
- **The second question** is one property, `IStoreLoop.OwnStore`, a scope factory whose scopes are on the application's
  own store and in no tenant. The tenancy package answers it with scopes whose database is the catalog. Rejected: a
  method that runs work in the own store, which is more surface for the same capability, and making the session of
  every scope without a tenant the catalog, which would end the refusal of such a scope for all other code.
- **A catalog scope stays on the catalog** when its code enters a tenant. The enqueue of a job across tenants from a
  request opens such a scope, and the request's tenant can be visible in it, so the scope cannot refuse a tenant.
- **The stream is decided at registration.** `AddElarionJobs` registers `Elarion.Jobs.Catalog` when a loop across
  stores is registered by then. The generated composition registers the stores first. A host that adds the jobs first
  gets no tables; with a job across tenants its worker refuses to start and an enqueue of such a job throws, both
  naming the order. Rejected: deciding at run time, which cannot register a migration step. A host with a store per
  tenant and no job across tenants has the tables and does not poll them.
- **The catalog's store has a claim lock of its own**, so its claims never wait for those of a tenant's store on the
  same database (the throwaway database of `db snapshot`, an instance per tenant).
- **A tenant's job enqueued in no tenant** under a store per tenant now throws from `IJobs` and names the job. Before,
  the session refused it with `TenantStoreUnavailableException`.
- **FR-008's refusal** stays where spec 0069 put it: `ITenantLoop` refuses in a scheduled job that runs in a tenant's
  store, and that message names `[AcrossTenants]`. A job a tenant enqueued may still use the loop.
- **The wake-up.** The catalog's store has the empty key, which no tenant id is, so its hint is `/{queue}` and a woken
  worker looks into that store only.
- **The outbox uses the shared label** too. Its delivery now skips entering the tenant when the consumer's scope is
  already inside it, as the jobs do.
- **An instance per tenant** registers no loop across stores: a job across tenants is stored without a label and runs
  in the instance's one tenant, since every scope there is inside it.

## Handing out (FR-011 to FR-013)

- `ITenantJobs` and its implementation live in `Elarion.Sql.Tenancy` beside `ITenantLoop`. It goes through the tenants
  a few at a time, each in a scope of its own, and calls `IJobs.EnqueueAsync` there with a `OnceKey` made of the
  handing-out job's id and a hash of the serialized command.
- The serialization must be stable between attempts. The canonical options write members in declaration order; a set or
  a dictionary in the command is the case to test.
- The parent's id comes from `IJobContext`, which is also how the call knows that it runs in a job.

`ELTEN003` is an analyzer on the call of `ITenantLoop.ForEachTenantAsync` in a class with `[Job]`. A loop in a service
the handler calls is not seen.


**Decided while building the hand-out.**

- **How the call knows its job.** `ITenantJobs` is scoped and asks the scope's job context for the running command's
  type, and the job catalog whether that job is one of the application's own store. The core got one internal member
  for it; no job contract changed. Rejected: asking whether the scope is on the catalog, which is wrong on an instance
  per tenant, and a mark set by the worker, which is more machinery.
- **The once-key** is `elarion.handout:{id of the job}:{SHA-256 of the command}`. The command is serialized as the
  job store writes it and written again with every object's members in ordinal order and every declared set's elements
  sorted. The metadata of the canonical options says which collection is a set; nothing scans by reflection.
- **A collection that could be a list or a set is refused** (`IEnumerable<T>`, `ICollection<T>`,
  `IReadOnlyCollection<T>`), naming the member. A second hand-out without a word is worse than a refusal. Not seen: a
  set behind a member of type `object`, behind a polymorphic base type, or in a class that implements `ISet<T>` itself.
- **A changed command type between attempts** (a deployment that adds a member) gives another hash, so a job that
  started before the deployment and runs again after it hands out again.
- **The failure** is `TenantJobsException` with the tenants that failed and those that got their job. Its message
  names each failed tenant with the reason, because the job store keeps the message as the attempt's error. Rejected:
  an `AggregateException`, whose message says nothing, and `TenantStoreUnavailableException`, which is one tenant's.
- **Shape.** One call with an options bag: tenants at a time, `DueAt`, `Delay`. It answers each tenant's job and
  whether this call or an earlier one enqueued it. A tenant that is not active gets none, and one whose store is
  behind the plan fails and is retried.
- **Where it is offered.** Beside `ITenantLoop`: under a store per tenant and on an instance per tenant, not on a host
  with one database.
- **`ELTEN003`** also sees a call in a class nested in the `[Job]` class, and does nothing in a compilation without
  the tenancy package.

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

After the store was built, still open: the statements of a tenant's store were compared by reading the code, not by a
capture, because no capture of them existed before the change. The cost of the claim on the catalog's store is not
measured. No NativeAOT publish was run.

After the hand-out was built, still open: the crash in the tests is a cancelled hand-out followed by the job's retry,
not a dead process, and the failing tenant is injected, not a store that cannot be reached. A full hand-out on an
instance per tenant was not run, only its registration.
