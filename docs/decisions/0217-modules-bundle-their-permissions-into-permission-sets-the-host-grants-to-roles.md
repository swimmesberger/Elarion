---
type: Architecture Decision Record
title: "ADR-0217: Modules bundle their permissions into permission sets, which the host grants to roles"
description: "A module declares permission sets, described bundles of its own permissions for one task, with ids of the form module:task that cannot be mistaken for a permission; the host grants sets to roles like permissions; a role stays a name on the principal that Elarion never defines; the permission checker expands sets at run time, union only, no nesting, never in claims; the SQL tier decides by the grants too, so the gate, the filters and their inverse agree; a module's handler that requires a role warns; one word for the bag, renaming role, duties, nesting, sets as claims and default grants rejected."
status: stable
---
# ADR-0217: Modules bundle their permissions into permission sets, which the host grants to roles

- Status: Accepted (implemented 2026-12-16)
- Date: 2026-12-16
- Related: [ADR-0009](0009-authorization-building-blocks.md) (the authorization building blocks),
  [ADR-0013](0013-resource-and-data-level-authorization.md) and
  [ADR-0089](0089-resource-authorization-composes.md) (resource rules),
  [ADR-0103](0103-one-permission-decision-and-members-visible-by-permission.md) (one permission decision),
  [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md) (the operation permission and the grants),
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (the module role, a PostgreSQL role),
  [ADR-0204](0204-modules-ask-the-people-directory-for-names-and-groups.md) (groups in the people directory)
- Implemented by: [spec 0064](../../specs/0064-permission-sets.md)

## Context

Every operation requires the permission named like it (ADR-0141), and the host grants permissions to roles:
`grants.GrantAll("admin").Grant("viewer", ElarionPermissions.Queries)`. For an application's own modules this is
enough: the author of the grants wrote the operations. For a packaged module it is not. TimeTracking has five
permissions (`timeTracking.addTask`, `book`, `listEntries`, `listTasks`, `searchTargets`); an administrator wants to
say "employees may book time", and only the module's author knows that booking takes four of the five. When the
module's next version adds an operation, every host that granted single permissions must notice and grant it too.

The missing piece looks like a second kind of role: "booker", "planner". The vocabulary needs settling before the
API, because the words in use mislead:

- **Role** in .NET is what a person is: `ClaimTypes.Role`, `ClaimsPrincipal.IsInRole`, Entra's `roles` claim, the
  `AspNetRoles` table. In Elarion it is the value `GrantAll`, `[RequireRole]` and the principal directory read. Elarion
  never defines a role or its members; the identity provider or the user store does.
- **Cloud IAM** (Google Cloud, Azure, Kubernetes) uses "role" for the bag of permissions, and keeps the person's side
  in directory groups bound to the bag. The structure has three parts there too: bag, subject, binding.
- Elarion already uses **module role** for the PostgreSQL role per module (ADR-0172) and **group** for the people
  directory's groups (ADR-0204).
- Products that ship task-shaped bags keep them apart from job functions: Dynamics 365 Finance and Operations has
  privileges, duties (task-shaped bags of privileges) and roles; Salesforce has permission sets and permission set
  groups.

A first look ("a role is a bag defined by the organization, a permission set a bag defined by the module") put two
bags side by side. That is not what the code has: the organization's bag is the right-hand side of the host's grant,
and it needs no name. There is one bag, one name on the person, and the grant between them.

A second fact shapes the decision. The SQL tier does not ask the permission checker. `QueryAuthorizers.WhenPermission`
and `[ResourceFilter].BypassPermission` read the permission claim, and the inverse of `WhenPermission` ("who may see
this record") reads the principal directory's stored claims. A permission a host grants to a role is therefore held at
the gate and not in the filter, and the documentation asks hosts to seed granted permissions as claims as well. Sets
would widen that gap with every set a host grants.

## Decision

1. **Three concepts, one bag.**
   - A **permission** is what code checks: the pipeline, a handler and the frontend's `can(…)`. A module's code
     declares it (unchanged).
   - A **permission set** is a described bundle of one module's permissions that together let someone do one task with
     the module ("Book time"). The module's author declares it. It is granted, never checked: no attribute, no handler
     code and no `when` takes a set.
   - A **role** is a name for what a person is to the organization, carried on the principal. Elarion reads it and
     never defines it or its members (unchanged; the glossary gets an entry for the bare word).
   - A **permission grant** binds them: the host grants permission sets and permissions to a role or to every
     authenticated caller. A caller's **effective permissions** are the union of its grants, with the sets expanded,
     and its permission claims.
   - One verb per relation: a module *declares* permissions and sets, the host *grants* them, the organization
     *assigns* roles to people, a caller *holds* a permission, the pipeline *checks* it.
2. **A set is declared on its module and named after a task.**
   `[PermissionSet("bookTime", "Book time", Description = "…", Permissions = [ … ])]` on the module's declaration. The
   name is an imperative verb phrase, because the test "X is a ___" names a role and "X may ___" names a set: "booker"
   is a role, "Book time" is a set. A set holds only its own module's permissions, `[DeclarePermission]` ones included;
   two sets may share a permission. A module that declares sets puts each of its permissions in at least one, so a host
   can grant everything the module does without knowing its operations; the build warns about a permission in no set.
3. **A set's id cannot be mistaken for a permission.** It is `{module}:{task}`, the module's name in camel case, a
   colon and the task (`timeTracking:bookTime`). A permission is `{resource}.{verb}` and may not contain a colon, so a
   value in a grant, a log line or a stored row says what it is without a type tag. The generated catalog gains typed
   accessors (`ElarionPermissionSets.TimeTracking.BookTime`) and `IPermissionCatalog` the sets with their labels,
   descriptions and permissions.
4. **The host grants sets where it grants permissions.** `Grant(role, …)` and `GrantToAuthenticated(…)` take set ids
   and permissions mixed: `grants.Grant("employee", ElarionPermissionSets.TimeTracking.BookTime)`. A grant that names a
   set no composed module declares fails the start and lists the known sets; a set of a module that is composed but
   switched off is not an error.
5. **The permission checker expands sets, at run time, union only.** A role granted a set holds the set's permissions
   as the running module version defines them. Nothing stores or issues an expansion: a token or a seeded claim would
   outlive the module upgrade in both directions. There is no nesting (no set of sets, no role hierarchy) and no deny.
   A set id in a permission claim grants nothing: one person gets a bag by getting a role.
6. **The SQL tier decides by the grants too.** `WhenPermission` and `[ResourceFilter].BypassPermission` hold a caller
   who holds the permission by a grant, as the gate does. Their inverse lists, besides the claim holders, the members
   of every role whose grants cover the permission, sets expanded, so the gate, the filter and "who may see this
   record" agree without seeding claims. A host whose replacement checker grants beyond the grants and the claims keeps
   the principal directory in step, as its contract already asks.
7. **A module names permissions, never roles.** A handler inside a module that requires a role (`[RequireRole]`)
   warns (`ELAUTH015`); roles come into the application through the host's grants. Host code outside modules may still
   require a role. A module's UI package then has no role to name, since its vocabulary lists the roles its module's
   handlers require.
8. **An upgrade that widens a set shows in review.** A set's contents are part of its module's public contract: the
   module's schema export lists them, so a changed set is a diff in the module's repository, and adding a permission
   that lifts a resource rule to an existing set is a breaking change of the module. Elarion offers the host a test
   that writes each granted role's effective permissions to a committed file, so a package update that widens a role
   is a diff in the application's pull request.

## Consequences

- A host grants a packaged module's tasks in its own terms: `employee` may book time, `lead` may also plan tasks. A
  module version that adds an operation to "Book time" reaches every host that granted it, and shows in both
  repositories' diffs.
- The names map one to one to ASP.NET Core: a role is a value of the role claim type, `ClaimsPrincipal.IsInRole` and
  `ICurrentUser.IsInRole` agree, and Entra app roles hold the organization's roles (`Accountant`), never set ids.
- Nothing is renamed: `Grant`, `GrantAll`, `[RequireRole]`, `IPermissionChecker` and `ElarionPermissions` stay. The
  additions are the attribute, the generated set accessors, the catalog's sets, five build diagnostics, the start check
  and the grant snapshot test.
- "Permission set" reads like plain English. The documentation stops calling `ElarionPermissions.Queries` or
  `ByResource[…]` groups or sets of permissions and calls them **catalog slices**, so "permission set" names only the
  declared thing and "group" only the people directory's.
- The SQL tier's change is a behavior change for hosts that grant by role and did not seed claims: a filter that
  hid rows from a granted role shows them now, as the gate already let the role call. It fixes the disagreement
  ADR-0103 set out to remove.
- Sets cannot express data scope. "A booker sees only their own entries" stays a resource rule (ADR-0013, ADR-0089); a
  set reaches it only through a permission the rule reads, named in the task (`timeTracking:reviewAllTime`).
- Separation of duties (sets no person may hold together) and grants scoped to a tenant or a record are not
  expressible. Neither is needed at the scale Elarion targets.

## Rejected alternatives

- **One word, "role", for the bag, with qualifiers** (Google Cloud's predefined and custom roles, Keycloak's client
  and composite roles). It follows cloud IAM but turns the .NET meaning of role around, collides with the module role,
  and invites administrators to assign a module's bag to people in the identity provider, where it outlives the
  module's version.
- **Renaming role to group, to free "role" for the bag.** It touches about a hundred source files and as many
  documentation pages, breaks the match with `ClaimTypes.Role` and Entra's `roles` claim, and collides with the people
  directory's group.
- **"Duty"** (Dynamics). The most precise word for a task-shaped bag, but unknown to most .NET developers, and it
  implies separation-of-duties rules Elarion will not build.
- **Two bags: module-declared sets and host-declared roles with contents.** The host's bag is the right-hand side of a
  grant; naming it adds a concept and a nesting level for what a C# variable already does.
- **Nesting** (sets of sets, composite roles). It makes "what does this role hold?" a graph walk and brings cycles; a
  host that reuses a combination writes a variable.
- **Sets as permission claims, for a grant to one person.** It reopens the "booker in the identity provider"
  confusion and makes the claims the second source of a set's contents. A person gets a bag through a role.
- **Expanding sets into claims at sign-in.** Smaller code, but a token or a seeded claim keeps the old contents after
  an upgrade, and a large module set inflates every token.
- **Default grants declared by the module** (Kubernetes' aggregated cluster roles, which an add-on labels into the
  built-in `view`, `edit` and `admin`). Convenient for a host with no grants, but it is the module naming roles by
  the back door. Reconsider if hosts ask for it.
- **Keeping single-permission grants and `ElarionPermissions.ByModule[…]`.** "Everything of a module" is too coarse
  for a role that should book time and not administer tasks, and single permissions leave every host to follow every
  module version by hand.
- **An analyzer for set names that are agent nouns** (`-er`, `Admin`, `Viewer`). A heuristic with false positives;
  the id format and the naming rule in the documentation are enough.
