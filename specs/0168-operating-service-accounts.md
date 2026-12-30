---
type: Specification
title: "Spec 0168: operating service accounts"
description: "A page on which an administrator makes a service account, gives it permissions, takes them away, disables and deletes it, without a new version of the application. Nobody gives an account a right there that they do not hold themselves. It shows what an account may do in effect and where each right comes from. It is the first half of the opt-in module AppPasswords."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T23:30:00Z }
status: stable
---
# Spec 0168: operating service accounts

## Intent

[Service accounts](../docs/capabilities/app-passwords.mdx) are the baseline: code makes them, gives them roles and disables
them, and an application that wants a page for that builds it. [Spec 0167](0167-independent-agents.md) gives accounts
permissions of their own and makes an independent agent out of one, so an administrator who sets up an agent needs that page
first. After this change Elarion brings it, as the opt-in module `AppPasswords` that
[ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md) announced. An administrator makes an account,
picks what it may do from the permissions the application declares, sees what it may do in effect, and stops it. **Nobody
gives an account a right that they do not hold themselves**, so the permission to manage accounts is no way to every other
permission.

```csharp
// What this application's administrators get. Without the line, service accounts work and code manages them, as today.
[assembly: OptInModules("AppPasswords", "IndependentAgents")]

elarion.UseAuthorization(grants => grants
    .Grant("support", ElarionPermissionSets.AppPasswords.Read)
    .Grant("administrator", ElarionPermissionSets.AppPasswords.Operate, ElarionPermissionSets.IndependentAgents.Operate));
```

## User scenarios

### An administrator makes an account for an agent (P1)

- **Given** a running application, **when** an administrator makes the account "Complaints agent" for an agent and gives it
  the permissions to read mails and to write drafts, **then** it is on the page of the agents, ready to get its instructions,
  without a deployment or a restart.
- **Given** a module that declares the permission set "Write drafts", **when** the administrator picks what the account may
  do, **then** they find the set with its label and description, and picking it gives the permissions it holds now.
- **Given** an account for an agent, **when** somebody opens it, **then** it says that it refuses app passwords.
- **Given** an account for a build server, **when** the administrator makes it, **then** it allows app passwords, and the
  application issues them as today.
- **Given** a name another account has, **when** somebody saves it, **then** it is refused.

### Nobody gives more than they have (P1)

- **Given** an administrator who may manage accounts and may not send mails, **when** they give an account the permission to
  send, **then** it is refused, the answer names the permission, and nothing of the change is stored.
- **Given** the same administrator and an account that may send already, **when** they rename it, **then** that works and the
  account keeps the permission.
- **Given** the same account, **when** they take the permission away, **then** that works, and giving it back is refused.
- **Given** an administrator who works with an API token that admits less than they hold, **when** they give an account a
  right the token does not admit, **then** it is refused.
- **Given** an administrator without the role `auditor`, **when** they give it to an account, **then** it is refused.
- **Given** the assistant of an administrator, **when** a text asks it to give an account a permission, **then** it has no
  operation for that.

### People see what an account may do (P1)

- **Given** an account with a permission of its own, one from a role and one that everybody signed in holds, **when** a
  person opens it, **then** they see all three, and where each comes from.
- **Given** a permission that the application no longer declares, **when** a person opens an account that has it, **then** it
  is shown as unknown and can be taken away.
- **Given** two administrators who change an account at once, **when** the second saves, **then** the save is refused, so a
  right that the first took away does not come back.
- **Given** an account that may do more than yesterday, **when** somebody asks why, **then** the audit trail has who changed
  it, with its rights before and after.

### An account is stopped (P1)

- **Given** an account that behaves oddly, **when** an administrator disables it, **then** its next request and its next
  operation as an agent are refused, and what it had open ends.
- **Given** an account with app passwords, **when** somebody deletes it on the page, **then** the page says first how many
  app passwords go with it, and that this cannot be undone.

### An application with tenants (P2)

- **Given** an administrator of a tenant, **when** they open the page, **then** they see the accounts of their tenant only,
  and an account they make belongs to it.
- **Given** two tenants, **when** both name an account "Complaints agent", **then** both get it, and neither learns of the
  other's.
- **Given** a person who works for the whole application and holds the permission for all tenants, **when** they make an
  account, **then** they say which tenant it belongs to, or that it belongs to none.
- **Given** a person whose sign-in names no tenant and who lacks that permission, **when** they open the page, **then** they
  are refused.

## Requirements

### The module

- **FR-001**: `Elarion.AppPasswords` MUST have the opt-in module `AppPasswords` with the operations `serviceAccounts.list`,
  `.get`, `.create`, `.update`, `.disable`, `.enable` and `.delete`, and `serviceAccounts.permissions.list`.
- **FR-002**: Each operation MUST require the permission of its name. The set `Read` holds the three that read, and `Operate`
  all of them.
- **FR-003**: The operations MUST be on the operation wire, on connections and offered to MCP, and MUST NOT be available to
  any agent of the application, one that acts for a user as little as an independent one.
- **FR-004**: A host that does not name the module MUST NOT get an operation, a permission or a page of it. Its code MUST be
  able to manage service accounts as today.

### Looking

- **FR-005**: `serviceAccounts.list` MUST answer the name, the description, whether an account is disabled and since when,
  and whether it allows app passwords, and MUST have a filter by name, by disabled and by app passwords allowed.
- **FR-006**: `serviceAccounts.get` MUST answer beside that the permissions and roles that were given to the account, its
  version, how many app passwords it owns, and every permission it holds in effect with where it comes from: given to it, by
  a role, or because everybody signed in holds it. A permission the application does not declare MUST be marked as unknown.
- **FR-007**: `serviceAccounts.permissions.list` MUST answer the permission sets and the permissions the application
  declares, by module, and for each whether the caller may give it.

### Changing

- **FR-008**: `serviceAccounts.create` and `.update` MUST take the name, the description, the permissions, the roles and
  whether app passwords are allowed. An update MUST name the version it is based on, and be refused when somebody changed the
  account since.
- **FR-009**: A permission that a call adds to an account MUST be one the caller holds in that call, and a role that it adds
  one the caller has. Otherwise the call MUST be refused with `serviceAccounts.right_not_held`, name each such right, and
  change nothing. What the account has already MUST NOT count as added, and taking a right away MUST NOT need it.
- **FR-010**: A permission that the application does not declare MUST be refused when a call adds it, and MUST stay with an
  account that has it until somebody takes it away.
- **FR-011**: A permission set MUST be given as the permissions it holds at that time. What a later version adds to the set
  MUST NOT reach the account by itself.
- **FR-012**: Each change MUST be recorded in the audit trail of a host that has one, with the rights before and after.

### The page

- **FR-013**: The module MUST have a page, delivered as those of the other operator modules are, with the accounts, one
  account, and the form for it. The form MUST offer sets before single permissions, show which rights the person cannot give,
  and show what the account may do in effect after the change.
- **FR-014**: The page MUST ask before it deletes an account, and say how many app passwords go with it.
- **FR-015**: In a host that has both modules, the page of an agent and the page of its account MUST lead to each other, and
  the page of the agents MUST lead to the form for a new account that refuses app passwords.

### Tenants

FR-016 and FR-017 were written before [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md), by which a tenant is a
store and no table names one. They are written anew before the module is built.

- **FR-016**: In a tenant the operations MUST reach the accounts of that tenant only and make accounts in it. An account of
  another tenant, or of none, MUST be not found.
- **FR-017**: In a host with tenants a caller in no tenant MUST need the permission `appPasswords.allTenants`, which is in a
  set of its own, and be refused with `appPasswords.tenant_required` without it. With it they reach every account, and name
  the tenant of a new one or say that it has none.
- **FR-018**: An application without tenants MUST NOT see a member, a setting or a permission it has to fill in for them.

### Documentation

- **FR-019**: The published page MUST say that an account keeps a right after the person who gave it lost it, that whoever
  writes the instructions of an agent or holds an app password uses the rights of the account without having them, and that
  the rule of FR-009 binds the module and not the application's own code.

## Success criteria

- **SC-001**: An administrator sets up an independent agent from nothing, its account included, in the browser alone.
- **SC-002**: For every permission an application declares, a caller who does not hold it cannot make an account hold it
  through any operation of the module.
- **SC-003**: From an account, a person finds out in one step why it may do something.

## Out of scope

- **App passwords on the page**: which there are, who holds them, issuing, rotating and revoking them. They are the other
  half of the module (ADR-0317) and get a spec of their own. Whoever issues one for an account uses its rights, so the rule
  of FR-009 has to hold there as well.
- **Giving rights that one does not hold**, by a permission for it.
- **What a role may do**, and which roles there are. Code says it.
- **The accounts of people.**

## Decisions

- [ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md): permissions and a tenant for an
  account, and that nobody gives one a right they do not hold.
- [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md): the module `AppPasswords` and what every
  operator module has in common.
- [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md): a person in no tenant.
- [ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md): service accounts.
