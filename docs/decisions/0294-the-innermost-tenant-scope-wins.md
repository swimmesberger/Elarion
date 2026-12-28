---
type: Architecture Decision Record
title: "ADR-0294: The innermost tenant scope wins"
description: "ITenantContext.Scope(id) inside SystemScope() is work of that one tenant until the handle is disposed, and SystemScope() inside Scope(id) spans every tenant: the scope entered last is the one in force, for reads, writes, events, messages and cached results, on both data paths. A handle ends its own scope only, whatever the order of disposal."
status: stable
---
# ADR-0294: The innermost tenant scope wins

- Status: Accepted (implemented 2026-12-28)
- Date: 2026-12-28
- Amends: [ADR-0075](0075-ambient-tenant-scoping.md) (the declared system scope) and
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md), point 2 ("The system scope wins over a tenant")
- Related: [ADR-0186](0186-the-tenant-context-keeps-only-a-tenant-it-found.md) (what the context keeps),
  [ADR-0224](0224-tenancy-builds-on-jobs.md) (the label of a row that runs later),
  [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (store per tenant)

## Context

`TenantContext` kept two things apart: the tenant entered last, and how often the system scope was entered. `Scope(id)`
inside `SystemScope()` therefore changed `TenantId` and left `IsSystemScope` true, and everything that reads the context
asks for the system scope first. ADR-0190 says that the system scope wins over a tenant. It speaks of a system scope
declared in a request that has a tenant; a tenant entered inside a system scope was not discussed.

In that nesting, entering the tenant did nothing:

- `TenantScopeViolationException` advises work in the system scope to enter a tenant with `Scope(id)`, and the same
  call failed again after that.
- A query of EF Core read every tenant's rows, and `ExecuteDelete` deleted them, in a block that names one tenant.
- The framework itself enters the tenant of a row it works on, whoever calls. Called in the system scope, it lost the
  tenant: a job that was retried ran in no tenant, a signal woke its workflow run in none, and the event of a device
  command that was cancelled reached its consumers without one. `SqlJobs` says "The job waits in its own tenant, whoever
  retries it".

## Decision

1. **The scope entered last is in force.** `Scope(id)` inside `SystemScope()` is work of that tenant: `IsSystemScope` is
   false, and the query filter, the predicate, the stamp, row-level security, events, messages, jobs and the handler
   cache see the tenant. `SystemScope()` inside `Scope(id)` spans every tenant, as before. A system scope declared in a
   request that has a tenant still wins over it, which is what ADR-0190 meant.
2. **A handle ends its own scope and no other.** The context keeps the entered scopes as a chain. One that is disposed
   before those inside it is passed over until they are left too. Remembering the state before and restoring it would
   be simpler, and would bring a system scope back after it ended: the rest of the DI scope would span every tenant
   without a word.
3. **What the caller has not saved stays the caller's.** An EF Core context stamps and checks a row when it saves, and
   every commit on the session saves, the nested one of a framework call included. A call of the framework that enters
   the tenant of a row while its caller is in the system scope and in a unit of work writes the unsaved rows first, before
   it begins a unit of work of its own: a refused call rolls that one back, and the context would hold rows for saved that
   are gone. Outside a unit of work it does not write them, because that write would stand even where the call
   then fails; another tenant's row is then refused with `TenantScopeViolationException`, and one without a tenant gets the
   one entered. An application that enters a tenant itself saves before it enters and before it leaves.
4. **A label is compared with what rows get now.** The framework used to skip entering when `TenantId` was the row's
   tenant already. An operator whose own tenant is the row's, in the system scope, was skipped too.

## Consequences

- Code that enters a tenant inside the system scope and relied on still spanning every tenant now sees that tenant's rows
  only. It is a breaking change that no compiler reports. It fails towards seeing too little; before, it failed towards
  reading and deleting too much. The way to span every tenant there is to leave `Scope(id)` out, or to declare
  `SystemScope()` inside it.
- On a store per tenant, work in the system scope reaches one tenant's store by entering that tenant. A DI scope stays
  with the first tenant whose store it used (ADR-0160), so a second one needs a scope of its own, as everywhere.
- With `EnforceTenantRows()` the session sets `elarion.tenant` when it differs, before a statement of its own or of a
  library enlisted in it, and before a savepoint is taken: a setting made after the savepoint goes when it is rolled back,
  and what stood before may now be the system scope's. SQL sent to a `DbConnection` taken from the session earlier runs
  with the value set last.
- Not covered: a call in a tenant that writes for no tenant (a job of the application's own store on one database, a
  schedule) enters the system scope the other way round, and a commit there saves the caller's unsaved rows neither stamped
  nor checked. That was so before this decision.
- `ITenantContext` implementations of an application follow the same rule; the interface says so.

## Rejected alternatives

- **Keep the rule and name the exceptions.** It changes nothing for applications, but the exceptions are every place
  where the framework enters a tenant, and the advice of its own exceptions stays wrong.
- **Carry the tenant with the event.** It repairs the event of a command. Its consumer still runs in no tenant, and jobs
  and workflows need the same again.
- **An explicit tenant on the bus and on the queue.** Every path that writes for later needs the parameter, and one
  that is forgotten fails without a sign.
- **A way to enter a tenant for the framework alone.** Two meanings of "in a tenant", and a bulk delete in an
  application's `Scope(id)` still reaches every tenant.
- **Refuse `Scope(id)` inside the system scope.** Loud and safe, but an operator's call could not cancel or retry a
  tenant's work without leaving the system scope it was found in.
