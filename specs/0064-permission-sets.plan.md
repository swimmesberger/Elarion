---
type: Plan
title: "Plan for spec 0064: permission sets"
description: "How permission sets are built: the attribute in Abstractions, discovery and checks in the permission catalog generator, set ids accepted by the grant options and expanded by the default checker, a grant view the SQL tier's permission gates and their inverse read, the schema export, the grant snapshot test, and the documentation."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-16T12:00:00Z }
status: draft
---
# Plan for spec 0064: permission sets

Spec: [0064-permission-sets.md](0064-permission-sets.md). Decision:
[ADR-0217](../docs/decisions/0217-modules-bundle-their-permissions-into-permission-sets-the-host-grants-to-roles.md).

## Order

The work lands in four pull requests, each green on its own:

1. **The SQL tier decides by the grants** (FR-013, FR-014). It is a fix of its own for hosts that grant permissions to
   roles today, and permission sets build on it.
2. **Declaring sets** (FR-001 to FR-008, FR-015, FR-017): attribute, generator, diagnostics, catalog, schema.
3. **Granting and expanding sets** (FR-009 to FR-012, FR-016): grant options, checker, start check, snapshot test.
4. **The sample and the documentation**: TimeTracking declares its sets, Billing grants them, the pages change.

## 1. The SQL tier decides by the grants

- `IQueryAuthorizer<TEntity>.GetFilter(ICurrentUser, ResourceOperation)` sees no grant. Replace its arguments with a
  `QueryAuthorizationContext` (user, operation, `IPermissionChecker`), the options bag the architecture rules prefer
  to widening signatures again. The callers (`WhereAuthorized`, the resource-rule decorators, `QuerySets`) already
  resolve services; they pass the scope's checker. Pre-1.0, so no overload is kept.
- `WhenPermission`'s gate asks `context.Permissions.Holds(permission)` instead of `user.HasClaim`; its `claimType`
  parameter goes, since the checker knows the claim type.
- The inverse: `ClaimGateRelation` becomes a permission relation that unions the directory's claim holders with the
  members of the roles a new read-only view of the grants (`IPermissionGrants`, in Abstractions, implemented by
  `AuthorizationOptions`) names for the permission, and with every principal when an authenticated grant covers it.
  `Relation.Build` takes the grant view next to the directory.
- `[ResourceFilter].BypassPermission`: `ResourceFilterGenerator` emits a call to the checker the filter's context
  resolves instead of `user.HasClaim(…)`; `PermissionClaimType` on the attribute goes.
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

  A module split over several assemblies (ADR-0140) is only whole in the host, so for such a module the three set
  checks run where the manifest aggregates it, in the host's build.
- `ELAUTH015` (a handler in a module requires a role): in the handler registration generator, which already sees
  `[RequireRole]` and the handler's module.
- The manifest carries the sets; the host-side `ElarionPermissionSets` static is generated beside `ElarionPermissions`,
  with const ids, so a grant compiles against them.
- `PermissionCatalogModule` gains `PermissionSets` (`PermissionSetEntry`: id, name, label, description, permissions);
  `IPermissionCatalog` gains `PermissionSets` over every composed module, enabled or not, with a flag for enablement,
  because the start check needs both.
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
- Benchmark: the authorization decorator's hot path with sets folded in, against today's, to show no cost per call.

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
