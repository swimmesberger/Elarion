---
type: Plan
title: "Plan 0168: operating service accounts"
description: "How spec 0168 is built: an opt-in module in Elarion.AppPasswords over IServiceAccounts, one check of added rights against the caller, effective rights read from the grants, a version on the account, names unique within a tenant, and a UI package; with the choices made, the slices, the tests and what still has to be checked."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T23:30:00Z }
status: stable
---
# Plan 0168: operating service accounts

Builds [spec 0168](0168-operating-service-accounts.md) as
[ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md) and
[ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md) decide it. Nothing here is built, and
nobody has reviewed it.

It starts after slice 1 of [plan 0167](0167-independent-agents.plan.md), which gives an account permissions and the
refusal of app passwords.

What it says of tenants was written before [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md), by which a tenant
is a store and no table names one. It is written anew, with FR-016 and FR-017, before the module is built.

## Decided, and open to change

1. **The rule on added rights is in the module and not in `IServiceAccounts`.** Code has no caller to ask: a start-up that
   makes an account, a job, a test. *Instead:* a caller in the service, which every existing call would have to name.
2. **Added is what the stored account does not have.** The operation reads the account and its version, compares, asks
   `IPermissionChecker` for each added permission and `ICurrentUser.IsInRole` for each added role, and writes on that
   version. A change in between makes the write fail and not the check. The checker already takes the ceiling of an app
   password into account. *Instead:* the caller must hold everything the account has, which would stop them from renaming it
   or taking a right away.
3. **Effective rights are read from the grants** (`IPermissionGrants` with the roles of the account and the default roles),
   because they have to say where a right comes from. An application that replaced `IPermissionChecker` may decide
   differently. For an agent the page of the agents shows what that checker answers.
4. **A set is stored as its permissions**, as plan 0167 stores them. The page shows an account's permissions under the sets
   that they fill.
5. **The module is named after the package's battery, its operations after what they work on**, as `Jobs` has `queues.*` and
   `schedules.*`. The other half adds `appPasswords.*` to the same module.

## What changes

### `Elarion.AppPasswords`

- `Operations/AppPasswordsModule`: `[AppModule("AppPasswords", OptIn = true)]` with the operations of FR-001, the sets of
  FR-002 and FR-017, and `NoTenantCaller` for a caller in no tenant.
- A version on `ServiceAccount`, raised by each change, and an update that names it. Code that does not care passes none.
- `IServiceAccounts.ListAsync` gets a query with the tenant, the name, disabled and app passwords allowed, and the list is
  read in pages.
- `web/`: the UI package `@swimmesberger/elarion-app-passwords`, a workspace member, with a record page for the resource of
  the accounts, so an audit entry and the page of an agent lead there. `AGENTS.md` lists the packages that carry one.

### `Elarion.Agents`

- The page of the agents links an agent's account with `RecordLink` and offers "New agent", which opens the form of an
  account that refuses app passwords. Without the module `AppPasswords` neither is shown, and an empty list says that the
  application makes the accounts.

## Slices

Each is a pull request that is green by itself.

| Slice | Holds | Requirements |
| --- | --- | --- |
| 1 | The module with its operations, the version, the rule on added rights, tenants | FR-001 to FR-012, FR-016 to FR-018 |
| 2 | The page, the published page, the links with the page of the agents | FR-013 to FR-015, FR-019 |

The links of FR-015 need the page of the agents, slice 7 of plan 0167. Whichever of the two pages comes second adds them.

## Tests

- **Nobody gives more than they have** (FR-009, SC-002): for every permission of the test application, a caller who holds all
  others tries to give it by a create and by an update. The same with a role, with a permission that comes from a claim, from
  a role and from everybody signed in, and with an API token whose ceiling leaves one out. Nothing of a refused call is
  stored.
- **What stays possible** (FR-009, FR-010): renaming an account with more rights than the caller, taking one away, and an
  account with an unknown permission.
- **Two at once** (FR-008): a right taken away by one and saved again by the other.
- **Effective rights** (FR-006): from each source, an account without a role with the default roles, and a role that holds
  everything.
- **No agent has them** (FR-003): a selection that names the module for an agent of a user and for an independent one.
- **Not named** (FR-004): the schema, the permissions and the statements of a host without the module.
- **Sets** (FR-011): a set that a later version of a module widens.
- **Audit** (FR-012): the rights before and after, for each change.
- **Tenants** (FR-016 to FR-018): without tenants, with rows per tenant and with a store per tenant, where the accounts are
  in the catalog. Every operation in no tenant, with and without the permission, and with the id of an account of another
  tenant. One name in two tenants, and twice in none.

## To check first

1. Whether a link to a new record can go through `shellRecordPages`, which takes an id, or whether the page of the agents
   needs a point of its own for it.
2. What an application's own `IServiceAccountStore` has to do for the version and the tenant, and whether it can be refused
   at start by name when it does not.
3. Whether [#460](https://github.com/swimmesberger/Elarion/pull/460), which moves tenancy into a package, changes where
   `NoTenantCaller` comes from.

## Decisions

Relies on [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md),
[ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md),
[ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md) and
[ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md).
