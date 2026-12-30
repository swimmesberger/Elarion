---
type: Architecture Decision Record
title: "ADR-0326: A person in no tenant needs a permission per operator module"
description: "In a host whose tenants share a store, the operations of the modules Jobs, Workflows, Mail and Webhooks refuse a person in no tenant with <module>.tenant_required, unless they hold the module's permission allTenants beside that of the operation. A sign-in that names no tenant, or two, looks the same as an operator of the whole application, and only that permission tells them apart. A host without tenants asks nobody, and the contracts that code calls stay as they are."
status: deprecated
superseded_by: 0327
---
# ADR-0326: A person in no tenant needs a permission per operator module

> Superseded: one permission, `TenancyPermissions.WholeApplication`, says who works for the whole application; the `allTenants` ones are gone
> ([ADR-0327](0327-tenancy-is-a-package-over-stores.md)).

- Status: Superseded by [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
- Date: 2026-12-29
- Amends: [ADR-0317](0317-a-battery-s-operator-module-is-opt-in.md) (the row on tenants in what every operator module has in common),
  [ADR-0240](0240-a-client-event-topic-can-be-cut-per-tenant.md) (who is told what is published for no tenant)
- Related: [ADR-0318](0318-the-audit-trail-names-the-tenant-and-has-a-reader.md) (the audit trail decided this first),
  [ADR-0075](0075-ambient-tenant-scoping.md) (a tenant that is not clear is no tenant),
  [ADR-0217](0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md) (permission sets),
  [spec 0082](../../specs/0082-operating-jobs.md), [spec 0085](../../specs/0085-client-events-per-tenant.md),
  [spec 0158](../../specs/0158-mail.md), [spec 0159](../../specs/0159-outgoing-webhooks.md),
  [spec 0165](../../specs/0165-operating-workflows.md)

## Context

The operator modules follow one rule for tenants: a caller in a tenant reaches that tenant's records, and a caller in no tenant
reaches every record of the store. The second half was meant for the people who run the whole application.

"In no tenant" is also what a failed sign-in looks like. The tenant comes from a claim, and `ClaimsTenantResolver` answers none
when the claim is missing and when there are two, because an isolation boundary must not depend on the order of claims (ADR-0075).
A person of one tenant whose sign-in is set up wrongly is then in no tenant. With a role meant for their own tenant they could
read every tenant's jobs with their stored commands, workflow runs with their inputs, mails with their text and webhook endpoints
with their addresses, and cancel, repeat or delete them. An independent review found it. It was closed for the audit trail alone,
with the permission `auditTrail.allTenants` (ADR-0318).

A statement of a tenant's rows throws in no tenant, so the application's own data was never open this way. The batteries' tables are not
tenant-scoped rows: background work has to read them in no tenant.

Most applications run one instance per tenant and have no tenants in them. Whatever closes this must cost them nothing.

## Decision

1. **Each module has a permission for all tenants:** `jobs.allTenants`, `workflows.allTenants`, `mail.allTenants` and
   `webhooks.allTenants`. It goes beside the permission of an operation, which says whether the person looks or also changes, and
   allows none by itself. Each is alone in a set, `ElarionPermissionSets.Jobs.AllTenants` and so on. Neither `Read` nor `Operate`
   holds it, so nobody gets it without a line that names it, except a role with every permission.
2. **In a host with tenants a person in no tenant is refused without it**, as `Forbidden` with `<module>.tenant_required`. With it they
   see and change what they did before. An operation decides this before it reads or changes a record.
3. **In a tenant the permission changes nothing.** Pausing a queue or a schedule stays refused there with `jobs.application_wide`.
4. **What is the application's own is answered to everybody the operation is granted to:** `workflows.list` names the workflows without
   the numbers of their runs, as it did under a store per tenant, and `jobs.schedules.list` and `webhooks.eventTypes.list` answer as before.
5. **Under a store per tenant** the runs, mails and webhooks are in the tenants' stores, and a call in no tenant stays refused with or
   without the permission. The jobs of the tenant catalog belong to no tenant and need `jobs.allTenants`.
6. **A live update follows the operation, and is silent instead of refused.** `[PerTenant(AllTenantsPermission = "…")]` names the permission on
   the contract of a client event. A subscriber in no tenant who does not hold it is not told what is published for no tenant. The
   subscription itself succeeds: one stream carries every topic of a page, and refusing one topic ends all of them.
7. **Code is not asked.** `IJobs`, `IWorkflows`, `ISchedules` and `IMailer` answer in no tenant as before. Their caller is the
   application, whose background work is in no tenant. The system scope, which only code can declare, is not asked either.
8. **A host without tenants is never asked.** It registers no `ITenantContext`, and that is what the check looks at.

`mail.tenant_required` and `webhooks.tenant_required` were of the kind `BusinessRule`. They are `Forbidden` now, as ADR-0317 says and
the other modules do.

The check is one class, `NoTenantCaller`, compiled into the packages that need it, so that no package opens its internals to another
one (ADR-0305). A test per module calls every operation of the package in no tenant, so a new operation that forgets the check fails it.

## Consequences

- **Whoever runs the whole application needs a new grant**, in a host with tenants only: people and service accounts whose sign-in
  names no tenant lose the four modules until their role holds the sets `AllTenants`. They are told which permission is missing.
- **A role with every permission (`GrantAll`) holds these permissions as well.** A tenant's administrator with such a role and a sign-in that
  names no tenant still reaches everything. A host with tenants should give that role to its own staff only; the pages say so.
- **A new operator module follows this too.** `Devices` and its event `devices.changed` have the same gap and are not changed here.
  `DeviceUpdates` has none: releases are the application's, and it refuses every caller in a tenant, so a role for people of a tenant has
  no use for its permissions.
- The pages of the modules show the refusal as what it is: enter a tenant, or ask for the permission.

## Rejected alternatives

- **A warning in the documentation or on the page.** Whoever misses it opens every tenant's records, and nothing shows it.
- **One permission for all operator modules** (`operations.allTenants`). It is one line for a host. The grants of a person's roles add up,
  though: somebody who may read every tenant's jobs would read every tenant's mails as soon as another role lets them read those
  of their own. It would also make `auditTrail.allTenants` pointless a day after it was decided.
- **Refusing a sign-in without a clear tenant at the door.** Two claims could be refused there. A missing one cannot, because that is how the
  sign-in of an operator of the whole application looks too. The host would have to tell them apart, which is what the permission does.
- **A setting of the host**, such as "outside a tenant nobody may operate". The question is who may, and a setting answers it for all.
- **Making an operator choose a tenant for each call.** Then nobody sees the queue of the whole application, and a failed night would be looked at
  tenant by tenant.
- **The permission inside `Read` or `Operate`.** A host would grant it to the people of a tenant without a word.
- **`[RequirePolicy]` on the client events.** It exists and needs nothing new. It refuses the subscription, and with it the whole stream of a
  page, the other modules' topics included.
- **Tenant-scoped rows for the batteries' tables.** Their statements in no tenant would throw, and the worker that claims jobs, the timer that
  purges mails and `jobs status` are in no tenant.
