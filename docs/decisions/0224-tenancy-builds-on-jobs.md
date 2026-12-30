---
type: Architecture Decision Record
title: "ADR-0224: Tenancy builds on jobs, and jobs know nothing about tenancy"
description: "Tenancy may use the contracts of jobs, never the other way round: work of the whole application is declared with tenancy's own [AcrossTenants] beside [Job], a job for every tenant is handed out by ITenantJobs in the tenancy package, and both rest on a general enqueue-once; a job only knows the store it is in and the context it restores."
status: stable
---
# ADR-0224: Tenancy builds on jobs, and jobs know nothing about tenancy

- Status: Accepted
- Date: 2026-12-17
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (no row names a tenant)
- Related: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (the catalog and its session),
  [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (work in every store),
  [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (enqueue once)
- Amends: [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md)
- Supersedes: [ADR-0222](0222-a-job-across-tenants-lives-in-the-catalog.md)

## Context

ADR-0222 answered where work of the whole application runs under a store per tenant, and how work reaches every tenant
without a loop that starts over after a crash. Both answers hold. Their place does not: they put a tenancy option on
`[Job]`, a tenancy method on `IJobs` and a special identity for jobs of tenants into the job store. An application
without tenants would read about them in the API of its jobs, and the next thing that is stored and run later, a
workflow or a durable object, would have to repeat all three.

Jobs and tenancy are two building blocks. Nothing of ADR-0222 is built, so moving the line costs nothing now.

What the two really share is small. A job has to know **which database it is in** and **which context it restores**
when it runs. Both questions exist without tenants: the second one already covers the trace and the user who enqueued.

## Decision

**Tenancy may use the contracts of jobs. Jobs name no tenancy: no option, no method and no rule.**

1. **`[AcrossTenants]` is tenancy's attribute**, in `Elarion.Abstractions.MultiTenancy`, and stands beside `[Job]`. It
   says whose work this is: the application's, and no tenant's. The job runs once and in no tenant, on every host.
   Without it a job belongs to the tenant it was enqueued in, and under a store per tenant a schedule runs in each.

2. **Under a store per tenant such a job is kept in the catalog**, with its schedule. Tenancy supplies the catalog as
   one more store that the job worker visits; the worker learns a store, not what it stands for.

3. **It must be a `[NoTransaction]` handler**; anything else is a build error (`ELTEN002`). There is no transaction it
   could run in. The attribute is required and not implied, so a reader of the handler sees that a crash starts it
   again.

4. **An enqueue from an open unit of work of a tenant is refused** under a store per tenant: the job could not become
   visible exactly when the tenant's data commits, which is the promise of `IJobs`.

5. **Work in every tenant is handed out by tenancy.**
   `tenantJobs.EnqueueInEachAsync(new RecalculateTenant.Command(id), ct)` (`ITenantJobs` in `Elarion.Sql.Tenancy`)
   enqueues the command once in every active tenant. What runs there is an ordinary job.
   - **Once, also when the handing-out job starts again**, through the general `JobOptions.OnceKey` of ADR-0225, made
     from the id of the handing-out job and the command. The job store has no special case.
   - A tenant that cannot be reached does not stop the others. The call then throws and names it, so the retry adds
     only what is missing.
   - Outside a job across tenants the call throws: without a job that starts again, a crash would leave some tenants
     without their work.

6. **A loop over tenants in a job is a warning** (`ELTEN003`) that names the call above. A loop that only reads, for a
   result that is written once, suppresses it with a reason.

7. **The context is a label.** What tenancy puts into it is carried by one piece of code that jobs, the outbox and
   later workflows share: it reads the ambient tenant when a row is written and enters it when the row runs. The column
   stays `tenant_id`, because erasing a tenant and an operator's filter need it.

8. **The label separates.** `IJobs` called in a tenant answers "not found" for a job with another label, also when both
   tenants share one database. Called in no tenant it sees all jobs of its store. The one-waiting-job rule compares the
   label as before. `[JobKey]` still excludes across tenants, because it names a thing and not its owner.

## Consequences

- The API of jobs reads the same with and without tenants. Workflows and durable objects get the tenant from the same
  code and need no version of points 1 to 6 of their own until somebody needs one.
- A job across tenants carries one more attribute line than under ADR-0222.
- Point 8 closes a gap: on a shared database a caller who had the id of another tenant's job could read, cancel or retry
  it. An application that looked up jobs across tenants from inside a tenant has to do it outside of one.
- Nobody has to check whether a tenant was already done; in each tenant the changes and the end of the job commit
  together.
- Handing out compares commands. A command that holds the current time is a new one in every attempt and is handed out
  twice; take the time from the command of the handing-out job.
- A key excludes jobs within one store. A job in the catalog and one in a tenant's store do not exclude each other.
- Every node polls one more store under a store per tenant.
- The removal of `[ScheduledJob]` waits until this is built.

## Rejected alternatives

- **The option on `[Job]`** (ADR-0222). One line shorter, and every reader of `[Job]` has to learn about tenants.
- **An opaque context that jobs cannot read**, as a text only tenancy understands. Purer, but erasing a tenant's jobs
  and filtering by tenant would need to parse it.
- **Deriving the store from the caller**: no tenant, hence the catalog. A schedule has no caller, and a forgotten tenant
  would turn a tenant's job into one of the application without a word.
- **Implying `[NoTransaction]`.** The most important property of such a job would be invisible.
- **One tenant chosen to hold such jobs.** Suspending that tenant would stop the application's work.
- **All jobs in the catalog.** No job could be enqueued or marked done in the tenant's transaction, which is the core
  of ADR-0221.
- **Keeping `[ScheduledJob]` for this case, or a `[NodeTimer]` under a role lease.** The first is a second kind of job
  with a store of its own; the second loses a run that is cut off.
- **Recognising a repeated hand-out by its position** in the handler instead of by its command. When the data changes
  between two attempts, a tenant silently loses its work.

## Links

- [Spec 0070](../../specs/0070-jobs-across-tenants.md), jobs across tenants, and its
  [plan](../../specs/0070-jobs-across-tenants.plan.md).
