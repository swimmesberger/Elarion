---
type: Specification
title: "Spec 0064: modules bundle their permissions into permission sets, which the host grants to roles"
description: "A module declares permission sets, described bundles of its permissions for one task; the host grants them to roles with the existing grant calls; the permission checker and the SQL tier's permission gates expand them by the running module version; the build checks the sets and warns about a module that requires a role; a host test snapshots each role's effective permissions."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-16T12:00:00Z }
status: stable
---
# Spec 0064: modules bundle their permissions into permission sets, which the host grants to roles

## Intent

The published page [authorization](../docs/concepts/authorization.mdx#granting-permissions) is the baseline: every
operation requires its operation permission, and the host's permission grants give permissions to roles. A host that
composes a packaged module has to know the module's operations to grant them, and has to follow every module version
by hand. With this change a module declares **permission sets**, described bundles of its own permissions for one
task ("Book time"), and the host grants a set to a **role** as it grants a permission. A role stays what the identity
provider says a person is; Elarion never defines one. The permission checker and the SQL tier's permission gates
decide by the same **effective permissions**, so a filter and its inverse agree with the gate without seeding claims,
and a host sees in review when a module upgrade widens what a role holds
([ADR-0217](../docs/decisions/0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md)).

## User scenarios

### A host grants a module's task to a role (P1)

A host composes TimeTracking, whose sets are "Book time" (`timeTracking:bookTime`: book, listEntries, listTasks,
searchTargets) and "Plan tasks" (`timeTracking:planTasks`: addTask, listTasks).

1. **Given** the grant `Grant("employee", ElarionPermissionSets.TimeTracking.BookTime)`, **when** a caller in the role
   `employee` calls `timeTracking.book`, **then** the call is admitted, and **when** it calls `timeTracking.addTask`,
   **then** it is refused as forbidden.
2. **Given** the same grant, **when** the caller loads the session snapshot, **then** its `permissions` list the four
   permissions of "Book time" and no set id.
3. **Given** the grant `Grant("lead", BookTime, PlanTasks)`, **when** a caller in `lead` calls `timeTracking.addTask`,
   **then** the call is admitted.
4. **Given** a grant that names `timeTracking:bookTimes`, which no module declares, **when** the host starts, **then**
   the start fails and the message names the id and the sets TimeTracking declares.
5. **Given** a grant that names a set of a module the host composes but has switched off, **when** the host starts,
   **then** it starts.

### A module upgrade that widens a set reaches the host and shows in review (P1)

1. **Given** the host grants "Book time" to `employee`, **when** the module's next version adds `timeTracking.editEntry`
   to "Book time" and the host takes the update, **then** a caller in `employee` may call `timeTracking.editEntry`
   without a change to the grants.
2. **Given** the host has the grant snapshot test and its committed file, **when** it takes that update, **then** the
   test fails, naming `timeTracking.editEntry` as added to `employee`, and rewrites the file, so the change is a diff to
   commit; **when** it runs again, **then** it passes.
3. **Given** the module's schema export, **when** the module's author adds the permission to the set, **then** the
   exported schema lists the set with the new permission.

### Resource filters agree with the grants (P2)

1. **Given** a rule `WhenPermission("timeTracking.reviewAll", Unrestricted<Entry>())` and a host that grants
   `timeTracking.reviewAll` to `lead` by a grant and not as a claim, **when** a caller in `lead` lists entries, **then**
   the rule admits every entry, as the gate admits the call.
2. **Given** the same rule and grant, **when** the application asks who may see an entry, **then** the members of
   `lead` are among the principals listed.
3. **Given** a `[ResourceFilter]` whose `BypassPermission` is in a set granted to `lead`, **when** a caller in `lead`
   queries, **then** the filter does not restrict it.

### A module's author is told what is wrong at build time (P2)

1. **Given** a set that lists a permission its module does not declare, **when** the module builds, **then** the build
   fails with `ELAUTH012`.
2. **Given** a module that declares sets and a permission in none of them, **when** it builds, **then** `ELAUTH014`
   warns and names the permission.
3. **Given** a handler in a module with `[RequireRole("approver")]`, **when** the module builds, **then** `ELAUTH015`
   warns.

### An administration screen lists what it can grant (P3)

1. **Given** the host composes TimeTracking, **when** code reads `IPermissionCatalog`, **then** it lists both sets with
   their id, module, label, description and permissions.

## Requirements

- **FR-001**: A module MUST be able to declare permission sets with `[PermissionSet(name, label)]` on its module
  declaration, with `Description` and `Permissions`; the attribute MAY be repeated.
- **FR-002**: A set's id MUST be `{module}:{name}`, the module's name in camel case, a colon and the declared name.
- **FR-003**: A set MUST list only permissions its own module declares, `[DeclarePermission]` ones included; a set that
  lists another MUST fail the build with `ELAUTH012`.
- **FR-004**: A set whose name is not a camel-case identifier, a set that lists no permission, and two sets of one module
  with one name MUST fail the build with `ELAUTH013`.
- **FR-005**: A module that declares at least one set and declares a permission in none of them MUST get the warning
  `ELAUTH014`, naming the permission.
- **FR-006**: A handler inside a module that requires a role MUST get the warning `ELAUTH015`; host code outside
  modules MUST NOT.
- **FR-007**: A permission whose name contains a colon MUST fail the build with `ELAUTH016`.
- **FR-008**: The generated catalog MUST offer the sets as typed accessors (`ElarionPermissionSets.<Module>.<Name>`),
  across referenced module assemblies, and `IPermissionCatalog` MUST list each set with its id, module, label,
  description and permissions.
- **FR-009**: `Grant(role, …)` and `GrantToAuthenticated(…)` MUST accept set ids and permissions in one call.
- **FR-010**: A host whose grants name a set id that no composed module declares MUST fail to start, naming the id and
  the declared sets; a set of a composed module that is switched off MUST NOT fail the start.
- **FR-011**: The default permission checker MUST hold a caller to every permission of every set granted to it, as the
  running module version defines the set, and MUST NOT treat a set id in a permission claim as a grant.
- **FR-012**: The session snapshot MUST list the expanded permissions and MUST NOT list set ids.
- **FR-013**: `QueryAuthorizers.WhenPermission` and `[ResourceFilter].BypassPermission` MUST hold a caller who holds the
  permission by a grant, sets expanded, as well as one who holds it as a claim.
- **FR-014**: The inverse of `WhenPermission` MUST list, besides the principals holding the permission as a claim, the
  members of every role whose grants cover it, and every principal when every authenticated caller holds it.
- **FR-015**: A module's schema export MUST list the module's sets with their permissions.
- **FR-016**: Elarion MUST offer the host a test that compares the effective permissions of every role its grants name
  with a committed file and, when they differ, rewrites the file and fails, naming what was added and removed.
- **FR-017**: A module's generated client vocabulary MUST NOT list permission sets.

## Success criteria

- **SC-001**: A host grants a packaged module's tasks to its roles without naming a single operation of the module.
- **SC-002**: A module version that adds an operation to a set reaches every role granted the set with no change to the
  host's grants, and shows as a diff in both the module's and the application's repositories.
- **SC-003**: For every caller, the gate, a permission rule's filter and its inverse give the same answer about a
  permission held by a grant, with no permission seeded as a claim.

## Out of scope

- Sets of sets, role hierarchies and roles defined by Elarion.
- Deny rules, and sets no person may hold together (separation of duties).
- Grants scoped to a tenant or a record.
- Grants a module declares for the host (default roles), and sets issued in claims.
- A store for grants an administrator edits at run time, and an administration screen.
- Localizing a set's label and description beyond the strings the module declares.

## Decisions

- [ADR-0217](../docs/decisions/0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md)
  (proposed): the vocabulary, the id format, expansion, the SQL tier and the rejected alternatives.
- [ADR-0141](../docs/decisions/0141-an-operation-requires-its-own-permission-by-default.md): the operation permission
  and the grants this spec extends.
- [ADR-0103](../docs/decisions/0103-one-permission-decision-and-members-visible-by-permission.md): one permission
  decision, which FR-013 and FR-014 extend to the SQL tier.
