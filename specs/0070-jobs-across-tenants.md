---
type: Specification
title: "Spec 0070: jobs across tenants"
description: "[Job(AcrossTenants = true)] runs work of the whole application once and in no tenant, on every host, also under a store per tenant, where the job and its schedule are kept in the tenant catalog."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T10:10:00Z }
status: stable
---
# Spec 0070: jobs across tenants

## Intent

[Spec 0068](0068-durable-jobs.md) and [spec 0069](0069-schedules-and-node-timers.md) are the baseline. Under a store per
tenant a job lives in its tenant's store, and a schedule runs once in each. Work that belongs to the application and not
to a tenant, such as a report over all tenants, has no place there, while `[ScheduledJob]` can do it today. After this
change such a job says what it is, and runs once for the whole application. When it has work for every tenant, it hands
it out, and each tenant gets an ordinary job. Nobody has to write a check whether a tenant was already done.

```csharp
[Job("prices.recalculateAll", AcrossTenants = true)]      // once, for the application
[NoTransaction]
public sealed class RecalculateAll(IJobs jobs) : IHandler<RecalculateAll.Command> {
    // await jobs.EnqueueInEachTenantAsync(new RecalculateTenant.Command(priceListId), ct);
}

[Job("prices.recalculateTenant")]                         // once in each tenant, in its transaction
public sealed class RecalculateTenant(ISqlSession sql) : IHandler<RecalculateTenant.Command> { … }
```

## User scenarios

### Work for the whole application runs once (P1)

- Given a host with a store per tenant, ten tenants and three nodes, when the time of a scheduled job across tenants
  comes, then it runs once.
- Given the same job, when its process dies during the run, then it runs again as a job does.
- Given the same job without `AcrossTenants`, when its time comes, then it runs ten times, once in each tenant.
- Given a tenant that is suspended or erased, then the job across tenants runs as before.

### Work for every tenant is handed out once (P1)

- Given ten tenants, when a job across tenants hands out a command, then each tenant gets one job with its own retries.
- Given a job that dies after it handed out to six of ten tenants, when it runs again, then the other four get their job
  and the six get none, also when theirs has already ended.
- Given a tenant's job that dies, when it runs again, then no other tenant's work is repeated.
- Given a tenant whose store cannot be reached, when a job hands out, then the others get their job, and the job is
  retried for the one that is missing.
- Given a job across tenants that loops over the tenants itself, then the build warns and names the call that hands out.

### The same job on a host with one database (P1)

- Given a host with one database, when a job across tenants is enqueued in a tenant, then it runs in no tenant.

### A wrong use is caught (P1)

- Given `AcrossTenants` on a handler without `[NoTransaction]`, then the build fails and says that such a job has no
  transaction to run in.
- Given a store per tenant, when a tenant's command enqueues a job across tenants, then the enqueue throws and says why.
- Given a job that runs in a tenant, when it uses `ITenantLoop`, then the error names `AcrossTenants`.

### A tenant sees only its own jobs (P1)

- Given a store per tenant and the id of a job across tenants, when a tenant's request reads or cancels it, then it is
  not found.

## Requirements

- **FR-001**: A job with `AcrossTenants = true` MUST run in no tenant, whatever tenant it was enqueued in.
- **FR-002**: Under a store per tenant such a job MUST run once for the application and MUST NOT depend on the state of
  any tenant.
- **FR-003**: Under a store per tenant the schedule of such a job MUST enqueue it once per occurrence across all nodes
  and tenants.
- **FR-004**: The build MUST reject `AcrossTenants` on a handler that runs in a transaction (`ELJOB012`).
- **FR-005**: Under a store per tenant an enqueue of such a job in an open unit of work of a tenant MUST throw, naming
  the job and the reason.
- **FR-006**: Under a store per tenant `IJobs` and `ISchedules` MUST answer, in a tenant, only for the jobs of that
  tenant, and in no tenant only for jobs across tenants.
- **FR-007**: The requirements of spec 0068 on retries, crashes, keys, limits and retention and those of spec 0069 on
  schedules MUST hold for such a job, except that keys exclude only jobs kept in the same store.
- **FR-008**: `ITenantLoop` MUST work in such a job, and its refusal in a job that runs in a tenant MUST name
  `AcrossTenants`.
- **FR-009**: The migration commands MUST create what such jobs need in the catalog, without a step by the application.
- **FR-010**: The guide on when to use what MUST show a pattern each for work in every tenant by the clock, work in
  every tenant that something triggers, and one result over all tenants, and say which of them needs a check of its
  own.

- **FR-011**: `IJobs.EnqueueInEachTenantAsync` in a job across tenants MUST enqueue the command as a job in every active
  tenant, and MUST go on with the others when one tenant fails, then throw and name the ones that failed.
- **FR-012**: The same command handed out again by the same job, in any attempt, MUST NOT add a second job in a tenant
  while the tenant's store keeps the first, whatever state that one is in.
- **FR-013**: `EnqueueInEachTenantAsync` MUST throw outside a job across tenants and on a host without a tenant
  catalog, and say why.
- **FR-014**: The build MUST warn when a handler with `[Job]` loops over the tenants with `ITenantLoop` (`ELJOB013`),
  and name `EnqueueInEachTenantAsync`.

## Success criteria

- **SC-001**: A recurring job that loops over tenants to change their data moves from `[ScheduledJob]` by removing the
  loop; one that only reads keeps it.
- **SC-002**: No host loses a kind of recurring work when `[ScheduledJob]` is removed.

- **SC-003**: None of the patterns in the guide that change a tenant's data contains a check whether it was already
  done.

## Out of scope

- A different command for each tenant in one call, and waiting until every tenant's job has ended. The second is a step
  of a workflow.
- An enqueue that commits in a tenant's store and the catalog together.
- `ITenantLoop` on a host with one database, which has none today.
- Keys and limits that hold across stores.

## Decisions

- [ADR-0222](../docs/decisions/0222-a-job-across-tenants-lives-in-the-catalog.md): a job across tenants says
  so, and under a store per tenant it lives in the catalog.
