---
type: Plan
title: "Plan for spec 0064: permission sets"
description: "How permission sets are built: the attribute in Abstractions, discovery and checks in the permission catalog generator, set ids accepted by the grant options and expanded by the default checker, a grant view the SQL tier's permission gates and their inverse read, the schema export, the grant snapshot test, and the documentation."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-16T12:00:00Z }
status: stable
---
# Plan for spec 0064: permission sets

Spec: [0064-permission-sets.md](0064-permission-sets.md). Decision:
[ADR-0217](../docs/decisions/0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md).

## Order

The work lands in one pull request (#301, with the module UI packages), built in four parts. Parts 1 to 3 and their
documentation are one commit, because the SQL tier's grants and the sets share one view of the grants and a split
would need a registration that only lives between the two; the sample is a commit of its own:

1. **The SQL tier decides by the grants** (FR-013, FR-014). It is a fix of its own for hosts that grant permissions to
   roles today, and permission sets build on it.
2. **Declaring sets** (FR-001 to FR-008, FR-015, FR-017): attribute, generator, diagnostics, catalog, schema.
3. **Granting and expanding sets** (FR-009 to FR-012, FR-016): grant options, checker, start check, snapshot test.
4. **The sample and the documentation**: TimeTracking declares its sets, Billing grants them, the pages change.

## 1. The SQL tier decides by the grants

- `IQueryAuthorizer<TEntity>.GetFilter(ICurrentUser, ResourceOperation)` keeps its signature: the grants are data, and
  the user that the filter already receives answers for them. `ICurrentUser` gains `HoldsPermission(permission)`, a
  default interface member that reads the default permission claim; the default `ClaimsPrincipalCurrentUser` takes the
  registered grants and answers as the default checker does. Rejected: a `QueryAuthorizationContext` replacing
  `GetFilter`'s arguments. It would change every authorizer and every caller of `GetFilter` for data the user can carry, and
  rules held in `static readonly` fields have no DI to resolve a checker from.
- The grants are a read-only view in Abstractions, `IPermissionGrants` (claim type, `IsGranted(permission, isInRole)`,
  `IsGrantedToAuthenticated`, `RolesGranted`), with `Holds(user, permission)` as the one decision. `AuthorizationOptions`
  implements it as configured; the registered one, `HostPermissionGrants` in core, expands the sets once when the
  container is built, and the default checker, the default current user and the principal directory read it.
- `WhenPermission`'s gate asks `user.HoldsPermission(permission)`; its `claimType` parameter goes.
- The inverse: `IPrincipalDirectory<TKey>` gains `Grants`. The permission relation unions the directory's claim holders
  with the members of `Grants.RolesGranted(permission)`, and is every principal when an authenticated grant covers it.
  `HoldersOf` shares the helper, so both agree; it throws when every principal holds the permission. The role list is
  matched with `Enumerable.Contains` spelled out, since an array's `Contains` binds to the span overload in an
  expression tree, which EF cannot translate.
- `[ResourceFilter].BypassPermission`: `ResourceFilterGenerator` emits `user.HoldsPermission(…)` forward and reads
  `directory.Grants` in the inverse; `PermissionClaimType` on the attribute goes.
- `ELAUTH011` (spec 0061) stays as it is: the permission gate stays invertible.
- Tests: the resource-authorization tests gain a host that grants by role without claims, for the filter, the bypass
  and `WhereAuthorizedFor` (spec scenarios "Resource filters agree with the grants").

## 2. Declaring sets

- `PermissionSetAttribute` in `Elarion.Abstractions.Authorization`: `(string name, string label)`, `Description`,
  `string[] Permissions`, `AllowMultiple`, on the class that carries `[AppModule]`.
- `PermissionCatalogGenerator` discovers the sets with the module's permissions, and reports:
  - `ELAUTH012`: a set lists a permission the module does not declare;
  - `ELAUTH013`: an invalid name, an empty set, or a duplicate name;
  - `ELAUTH014`: a module with sets has a permission in none of them (warning);
  - `ELAUTH016`: a permission name with a colon.

  The checks run in the assembly that declares the module, against the permissions it sees. A module split over several
  assemblies (ADR-0140) lists a part's permission in a set after declaring it with `[DeclarePermission]` in the
  module's own assembly. Rejected: checking in the host's build, which sees the whole module, because a module's author
  would learn of a mistake only when a host builds.
- `ELAUTH015` (a handler in a module requires a role): in the permission catalog generator, which already sees
  `[RequireRole]` and the handler's module.
- The manifest carries the sets; the host-side `ElarionPermissionSets` static is generated beside `ElarionPermissions`,
  with const ids, so a grant compiles against them.
- `PermissionCatalogModule` gains `PermissionSets` (`PermissionSetEntry`: id, name, label, description, permissions);
  `IPermissionCatalog` gains `PermissionSets` over the enabled modules, as the rest of the catalog. The start check
  tells a set of a switched-off module from an unknown one by the module switch, `Modules:{module}:Enabled`, of the
  module the id names.
- `OperationSchemaExporter` writes `permissionSets` into the module's schema; the client generator ignores the key
  (FR-017), and its golden tests prove the generated vocabulary unchanged.
- Generator tests under `tests/Elarion.Tests/Generators` for each diagnostic and for the generated statics; record the
  diagnostics in `AnalyzerReleases.Unshipped.md`.

## 3. Granting and expanding sets

- `AuthorizationOptions.Grant` and `GrantToAuthenticated` keep their signatures; a value with a colon is a set id.
  The options keep sets apart from permissions so `IsGranted` stays a set lookup.
- The expansion happens once, when the container is built: the options read the catalog's sets and fold them into
  each role's permission set, so `IsGranted` costs what it costs today. The folded view is what `IPermissionGrants`
  answers the SQL tier.
- `PermissionGrantStartupCheck` fails the start for an unknown set id (FR-010), with the message ADR-0216's unknown
  placement uses as its model: the id and the declared sets.
- `ClaimsPermissionChecker` needs no change for claims: a set id in a claim never equals a permission (FR-011). A test
  pins it.
- The session snapshot already lists the catalog permissions the checker grants (FR-012); a test pins that set ids are
  absent.
- The grant snapshot (FR-016): `ElarionGrantSnapshot.VerifyAsync(services, path)` in `Elarion.Testing` compares
  `elarion-grants.json` (role → sorted effective permissions, plus the authenticated grants) with the grants and, on a
  difference, rewrites it and fails naming what was added and removed: the convention of the module template's
  requirements test, which rewrites the README and fails with "commit it".
- No benchmark: the sets are folded into each role's permissions when the container is built, so a check runs the
  same lookup as before (`HostPermissionGrants.IsGranted` is the loop `AuthorizationOptions.IsGranted` ran).

## 4. Sample and documentation

- TimeTracking (`samples/Billing/suite/time-tracking`) declares "Book time" and "Plan tasks"; its composition test
  asserts every permission is in a set. Billing grants them in `Program.cs` next to `GrantAll("admin")` and commits
  its grant snapshot.
- `docs/concepts/authorization.mdx`: a section on permission sets and the three words, the grant examples, and
  "catalog slices" for `ElarionPermissions.Queries`, `ByResource` and the other catalog views. The "Permissions are
  read from the claims" paragraph in `resource-authorization.mdx` and the seeding advice in `authorization.mdx` are
  replaced by the new behavior.
- `docs/packaged-modules.md`, the authorization bullet of section 8: a module ships sets.
- `docs/reference/diagnostics.mdx`: `ELAUTH012` to `ELAUTH016`.
- `GLOSSARY.md`: the entries this change adds turn from proposed to built; "Permission grant" names sets.
- `CHANGELOG.md`: the SQL tier's behavior change as a breaking change in its pull request (`WhenPermission`'s
  `claimType` and `[ResourceFilter].PermissionClaimType` go); sets as an addition.
