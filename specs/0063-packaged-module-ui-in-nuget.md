---
type: Specification
title: "Spec 0063: A packaged module's UI package in its NuGet package, and the application's placements"
description: "A packaged module's NuGet package carries its built UI package as static web assets; a host that references the package copies it into its web application, serves none of it and checks its schema, so one reference brings both halves at one version; and an application places modules' contributions, its sidebar items among them, by contribution id."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-14T18:00:00Z }
status: stable
---
# Spec 0063: A packaged module's UI package in its NuGet package, and the application's placements

## Intent

A packaged module ships two halves, its backend as NuGet packages and its UI package as an npm package, so an
application references it twice, from two registries, at two versions nothing ties together
([packaged UI modules](../docs/concepts/frontend-modules/packaged-ui-modules.mdx)). After this change the module's NuGet
package carries its built UI package, in the layout a Razor class library uses for its static web assets. An
application references the package from its host; the host's build copies the UI package into the web application,
which depends on the copy by path, and checks that the copy was generated from the schema of the module the host
composes. The application then decides where the module's navigation item goes in its sidebar, and every other
contribution's rank, fields and visibility, by contribution id, without editing the module. The design and its
rejected alternatives are in
[ADR-0215](../docs/decisions/0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md) and
[ADR-0216](../docs/decisions/0216-the-application-places-modules-contributions.md).

## User scenarios

### A module suite packs its UI package into its NuGet package (P1)

- Given a module project that declares the static web assets SDK and names its UI package with an `ElarionUiPackage`
  item, and a built UI package, when the project is packed, then the package holds `staticwebassets/elarion-ui/` with
  `package.json`, `rpc-schema.json` and `dist/` with its folders, and the static web assets manifest, and no content
  files.
- Given the same, then the packed `package.json` carries the NuGet package's version and has no `scripts` and no
  `devDependencies`, and every other member as written.
- Given a UI package with nothing in `dist/` when the project was built, when it is packed, then the pack fails and says
  to build the UI package first.
- Given a module library that names a UI package without the static web assets SDK, when it is built, then the build
  fails and names the SDK line to add.

### A host references the package and gets the UI package (P1)

- Given a web host that references the module's package and names `ElarionUiPackagesDirectory`, when it builds, then
  the UI package is copied to `<folder>/<PackageId>/`, and a web application inside whose folder tree that folder
  lies installs it with `"…": "file:.elarion/ui-packages/<PackageId>"` and imports it, resolving React from its own
  `node_modules`.
- Given the same host, when it builds or is published, then none of the UI package's files is among its static web
  assets, so it serves none under `/_content/` and publishes none.
- Given a file in the copied folder that the package no longer carries, when the host builds again, then the file is
  gone.
- Given `ElarionUiPackagesDirectory` naming a folder that holds files the build did not copy, when the host builds,
  then the build fails, names the folder and deletes nothing.
- Given a host that references the module as a project, when it builds, then nothing is copied and none of the UI
  package's files is among its static web assets.

### The host's schema export checks the copy (P1)

- Given a host that generates its schema and has copied a UI package whose `rpc-schema.json` equals its export of the
  module apart from the prefix, when it builds, then the build passes.
- Given a copy whose schema has an operation the module lacks, lacks one it has, or differs in an operation or the
  vocabulary, when the host builds, then the build fails, names the folder, the module and the first difference, and
  writes no schema, so the next build checks again.
- Given a copy without `rpc-schema.json`, or a module with both an application UI package and a copy, when the export
  runs, then it fails and says why.

### The application places modules' contributions (P1)

- Given the TimeTracking module ranks its navigation item 30 and Billing places it at 15, when the registry resolves,
  then the item is between Clients (10) and Invoices (20).
- Given a placement that sets a field of the point's payload (a navigation item's `section`), then the item carries it
  and keeps its other fields; given `hidden`, the item is left out for every caller.
- Given a placement naming an id no module contributes to the point, when the registry resolves, then it throws and
  lists the point's ids; a contribution the caller does not see counts.
- Given a placement with a field the point's payload does not have, then it does not compile.

## Requirements

- **FR-001**: A library project that references Elarion and has an `ElarionUiPackage` item MUST make the UI package's
  `package.json`, `rpc-schema.json` (when present) and `dist/**` static web assets under `elarion-ui/`, keeping
  `dist/`'s folders, and MUST NOT make them NuGet content files.
- **FR-002**: The packed `package.json` MUST carry `$(PackageVersion)` and MUST omit `scripts` and `devDependencies`.
  A pack MUST fail when the build took nothing from `dist/`, unless the project is not packable (`IsPackable` false),
  so it makes no package. A library that names a UI package without the static web
  assets SDK MUST fail its build naming the SDK.
- **FR-003**: A web host that names `ElarionUiPackagesDirectory` MUST copy each referenced package's UI package to
  `<folder>/<PackageId>/` and MUST delete files in that folder the packages no longer carry. It MUST fail, deleting
  nothing, when the folder holds files it did not copy.
- **FR-004**: A host MUST NOT copy the UI package of a module it references as a project.
- **FR-005**: A web host MUST remove every asset under `_content/<id>/elarion-ui/` from its static web assets and
  their endpoints, whether the module is referenced as a package or as a project.
- **FR-006**: The schema export MUST accept `--check-ui-package <folder>`, and `Elarion.AspNetCore.SchemaGeneration`
  MUST pass every copied UI package to it. The export MUST fail when the copy's `rpc-schema.json` is missing or differs
  from its module's export apart from `prefix`, naming the first difference, and MUST then write no file.
- **FR-007**: `dotnet msbuild -t:ElarionUiPackages` MUST copy without building.
- **FR-008**: `ContributionRegistryOptions` MUST accept `placements`, built with `place(point, { [id]: placement })`; a
  placement's `order` MUST replace the contribution's.
- **FR-009**: A placement MUST be typed as a partial of the point's payload plus `order` and `hidden`; its fields MUST
  replace the contribution's, which keeps its id and its `when`.
- **FR-010**: A placement with `hidden: true` MUST leave the contribution out for every caller.
- **FR-011**: Resolution MUST throw when a placement names an id no module contributes to its point, counting
  contributions the caller does not see, and when two placements name one id on one point.
- **FR-012**: The module template's `--ui` option MUST declare the static web assets SDK and the `ElarionUiPackage`
  item in the module's project.
- **FR-013**: The Billing sample's TimeTracking module MUST declare its UI package to pack, and the Billing web
  application MUST place TimeTracking's navigation item.

## Success criteria

- **SC-001**: An application composes a packaged module, backend and user interface, with one package reference in its
  host and one dependency line in its web application, and its versions cannot differ.
- **SC-002**: A module package built with a UI package generated from another schema of the module fails the build of
  a host that generates its schema.
- **SC-003**: An application changes where a packaged module's navigation item appears without editing the module.

## Out of scope

- Publishing the same UI package to an npm registry (ADR-0215, decision 8): possible, not built.
- Typed contribution ids in placements; an id is checked when the registry resolves.
- Composing the Billing sample's TimeTracking module from its package: the suite is part of the npm workspace, so the
  copy would be needed before the workspace's install that builds it.

## Decisions

- [ADR-0215](../docs/decisions/0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md)
- [ADR-0216](../docs/decisions/0216-the-application-places-modules-contributions.md)
- [ADR-0214](../docs/decisions/0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md),
  [ADR-0032](../docs/decisions/0032-frontend-contribution-model.md)
