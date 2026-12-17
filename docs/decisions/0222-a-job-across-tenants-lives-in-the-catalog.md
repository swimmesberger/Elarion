---
type: Architecture Decision Record
title: "ADR-0222: A job across tenants says so, and under a store per tenant it lives in the catalog"
description: "[Job(AcrossTenants = true)] declares work of the whole application: it runs once and in no tenant on every host; under a store per tenant its job and its schedule are kept in the tenant catalog, which the job worker visits as one more store. It must be a [NoTransaction] handler, it hands work out with EnqueueInEachTenantAsync, which gives each tenant one ordinary job also after a crash, and a loop over tenants in a job is a warning."
status: deprecated
superseded_by: 0224
---
# ADR-0222: A job across tenants says so, and under a store per tenant it lives in the catalog

> Superseded: a job across tenants still says so and still lives in the catalog, but what says so and what hands work to
> every tenant belong to tenancy and no longer to the contracts of jobs
> ([ADR-0224](0224-tenancy-builds-on-jobs.md)). Nothing described here was built.

- Status: Superseded by [ADR-0224](0224-tenancy-builds-on-jobs.md)
- Date: 2026-12-17
- Related: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the catalog and its session),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (work in every store),
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (actor snapshots in the catalog)
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (its consequence that work for the whole
  application has no durable place under a store per tenant)

## Context

ADR-0221 keeps a job in the store of the caller's data. Under a store per tenant that is the tenant's database, and a
schedule runs once in each. This is right for most recurring work, and it makes the loop across tenants that such jobs
contain today unnecessary.

Some work belongs to no tenant: a report over all of them, the invoices for the tenants themselves, a cleanup of the
application's own tables in the catalog. Today it is a `[ScheduledJob]`, claimed once per cluster in the catalog.
ADR-0221 removes that attribute, and `[NodeTimer]` is no substitute, because it runs on every node. The removal would
take away something that works.

Two facts of ADR-0160 limit every solution. The catalog session is outside the unit of work: each of its statements
commits by itself. And a scope without a tenant has no `ISqlSession` at all.

## Decision

1. **The job says whose work it is**: `[Job("tenants.billAll", AcrossTenants = true)]`. It means the same on every host:
   the job runs once for the application and in no tenant. Without it a job belongs to the tenant it was enqueued in,
   and under a store per tenant a schedule runs in each.

2. **Under a store per tenant such a job is kept in the catalog**, and so is its schedule. The catalog gets the same
   tables in a migration stream of its own (`Elarion.Jobs.Catalog`, under table names of its own, because the database
   commands run both sets of steps on one database). The worker visits the catalog as one more store, with a worker row
   and a lease there. A host with one database has one set of tables, as before.

3. **It must be a `[NoTransaction]` handler**; anything else is a build error (`ELJOB012`). There is no transaction it
   could run in, so a crash starts it again from the beginning. The attribute is required and not implied, because
   `AcrossTenants` says nothing about that and a reader of the handler should see it.

4. **An enqueue from an open unit of work of a tenant is refused** under a store per tenant. The job could not become
   visible exactly when the tenant's data commits, and that is the promise of `IJobs`. A schedule, an operator's run-now
   and a `[NoTransaction]` handler can enqueue it.

5. **`IJobs` and `ISchedules` look where the caller stands**: in a tenant they see the tenant's jobs, in no tenant
   those of the catalog. A tenant cannot see or cancel a job of the application.

6. **Work in every tenant is handed out, not done in a loop.**
   `jobs.EnqueueInEachTenantAsync(new RecalculateTenant.Command(id), ct)` in a job across tenants enqueues the command
   once in every active tenant. What runs there is an ordinary job with the tenant's transaction, retries and history.
   - **A tenant gets it once, also when the job that hands out starts again.** The id of the tenant's job is derived
     from the id of the handing-out job, the tenant, the job name and the command, so a second enqueue finds the first.
     This holds for as long as the tenant's store keeps the job.
   - A tenant whose store cannot be reached does not stop the others. The call then throws and names it, so the job is
     retried and only that tenant is still missing.
   - Outside a job across tenants the call throws: without a job that starts again, a crash would leave some tenants
     without their work.

7. **A loop over tenants in a job is a warning** (`ELJOB013`) that names the call above. A loop that only reads, for a
   report that is then written once, is right and suppresses the warning with a reason. In a job that runs in a tenant
   `ITenantLoop` stays refused, and the message names `AcrossTenants`.

## Consequences

- Nobody has to check whether a tenant was already done. A recurring job per tenant is a plain `[Schedule]`, triggered
  work per tenant is handed out, and in both the tenant's changes and the end of its job commit together.
- A loop that changes data still works and repeats tenants after a crash; the build says so and cannot prevent it. It
  cannot tell either whether a loop only reads, so a report has one line more.
- Handing out compares commands. A command that holds the current time is a new one in every attempt and would be handed
  out twice; its values come from the command of the handing-out job or from `IJobContext.PlannedFor`.
- Running the handing-out job again by hand does not repeat tenants that were done. A new job does.
- `EnqueueInEachTenantAsync` needs the tenant catalog, as `ITenantLoop` does, and throws on a host without one.
- A key excludes jobs within one store. A job in the catalog and one in a tenant's store do not exclude each other.
- Every node polls one more store.
- The removal of `[ScheduledJob]` waits until this is built.
- Enqueueing such a job from a tenant's command works on a host with one database and is refused under a store per
  tenant. A module meant for both must not do it.

## Rejected alternatives

- **Implying `[NoTransaction]`.** One line less, on a rare kind of job, and its most important property would be
  invisible.
- **The loop as the documented way**, with a check per tenant in the application. Whoever forgets the check learns it
  from the first crash.
- **Recognising a repeated enqueue by its position** in the handler instead of by its command. When the data changes
  between two attempts, the positions shift and a tenant silently loses its work. With the command the mistake is a run
  too many.
- **A warning that only fires on loops that write.** The build cannot see what the services of a loop do.
- **Leaving the gap.** The application would have to build the cluster-wide lock, the retry and the history itself, for
  the one kind of job where running twice is most expensive.
- **Deriving the store from the caller**: no tenant, hence the catalog. A schedule has no caller, so it would need the
  declaration anyway, and a forgotten tenant would turn a tenant's job into one of the application without a word.
- **One tenant chosen to hold such jobs.** Suspending or erasing that tenant would stop the application's work.
- **Keeping `[ScheduledJob]` for this case.** A second kind of job with a store, states and tests of its own, which
  ADR-0221 removes for good reasons.
- **A `[NodeTimer]` under a role lease.** Once per cluster, but a run that is cut off is lost, and nobody sees it.
- **The enqueue after the commit** instead of the refusal. A crash between the two loses the job, and the caller was
  told that it exists.
- **All jobs in the catalog**, with the tenant as a column. Then no job could be enqueued or marked done in the tenant's
  transaction, which is the core of ADR-0221.

## Links

- [Spec 0070](../../specs/0070-jobs-across-tenants.md), jobs across tenants, and its
  [plan](../../specs/0070-jobs-across-tenants.plan.md).
