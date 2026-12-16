---
type: Architecture Decision Record
title: "ADR-0215: A packaged module carries its UI package in its NuGet package, as static web assets"
description: "A packaged module ships its built UI package inside its NuGet package as static web assets, the layout and manifest Razor class libraries use; the application's build copies it into the web application, which depends on it by path, so a module's backend and frontend have one version and one reference, and the schema export checks that the copied package was built against the operations the host composes."
status: stable
---
# ADR-0215: A packaged module carries its UI package in its NuGet package, as static web assets

- Status: Accepted
- Date: 2026-12-14
- Related: [ADR-0214](0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md),
  [ADR-0165](0165-ui-module-discovery-and-route-factories.md),
  [ADR-0199](0199-the-repository-s-npm-packages-and-samples-share-one-npm-workspace.md),
  [ADR-0202](0202-a-module-s-reference-host-exports-its-schema-in-a-test.md),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md)
- Amends: ADR-0214, decision 4 (stage 4: how the UI package is published), and
  [Packaged modules](../packaged-modules.md), section 8.1
- Implemented by: [spec 0063](../../specs/0063-packaged-module-ui-in-nuget.md)

## Context

A packaged module has two halves: its backend, published as NuGet packages, and its UI package, which today would
be published as an npm package ([Packaged modules](../packaged-modules.md), section 8.1; ADR-0214, stage 4). An
application then references the module twice, once in its host and once in its web application, through two
registries, two version numbers and two lockfiles. Nothing ties them together: an application can take version 1.3
of the backend and 1.2 of the UI package, and the first sign is a call that fails at run time because an operation's
request changed.

A module suite releases all its packages under one version (section 9), so the versions exist; what is missing is
one reference that brings both halves. Three carriers were considered:

- **Two registries, one version.** Native to each ecosystem, but the application must keep two lines in step, and a
  private module needs a private npm registry besides the private NuGet feed.
- **A container image as a package** (an OCI artifact holding the backend's packages and the UI package, extracted at
  build time). One artifact, but it replaces what both package managers already do: version ranges, dependency
  resolution, lockfiles with integrity, restore caches and IDE support. The extracted halves still have to be handed
  back to NuGet and npm.
- **The UI package inside the NuGet package.** One reference brings both halves, at one version, from one feed.

.NET already has a standard for the third: a Razor class library ships its `wwwroot` as **static web assets**. A
spike on SDK 11.0.100 (2026-12-14) established what that standard gives a module without any Elarion code:

1. **Any project can produce them.** A plain `Microsoft.NET.Sdk` project that adds
   `<Sdk Name="Microsoft.NET.Sdk.StaticWebAssets" />` makes every `Content` item under `wwwroot/**` a static web
   asset, including linked items (`Link="wwwroot/…"`) whose files live outside the project, such as the module's
   `web/` folder.
2. **`dotnet pack` packs them in a standard layout.** The files go to `staticwebassets/`, with
   `build/<PackageId>.PackageAssets.json`, a manifest that gives each asset its base path (`_content/<PackageId>`),
   relative path, fingerprint and integrity hash, and `build/`, `buildMultiTargeting/` and `buildTransitive/`
   `<PackageId>.targets` that declare the manifest to a consuming build (`StaticWebAssetPackageManifest`).
3. **A consuming web host enumerates them.** A `Microsoft.NET.Sdk.Web` project that references the package sees each
   file as a `StaticWebAsset` item with `SourceId` the package id, `SourceType` `Package` and its content root in the
   NuGet package folder. A `ProjectReference` to the module yields the same items with `SourceType` `Project`,
   plus compressed alternatives (`AssetRole` `Alternative`).
4. **They are served by default.** A host that maps static assets (`MapStaticAssets`) serves them at
   `/_content/<PackageId>/…` and publishes them.

## Decision

1. **A packaged module's NuGet package carries its built UI package as static web assets.** The module's
   implementation project (the one a host references, `Acme.TimeTracking`) declares the static web assets SDK,
   `<Sdk Name="Microsoft.NET.Sdk.StaticWebAssets" />`, as a Razor class library does, and names its UI package with an
   `ElarionUiPackage` item, the item that already names a UI package to the schema export (spec 0062). Elarion's
   `buildTransitive/Elarion.targets`, which every module project imports through the `Elarion` package, then links the
   UI package's `package.json`, `rpc-schema.json` and `dist/` (the built JavaScript and its declarations, the published
   shape of ADR-0214, stage 4) as `Content` under `wwwroot/elarion-ui/`, and `dotnet pack` packs them in the SDK's
   layout. The UI package's source stays where ADR-0214 puts it, in `web/`; nothing is copied into the module project.
   A package cannot add an SDK to the project that references it, so the SDK line is the module's; a library that names
   a UI package without it fails its build and is told what to add. In a host, which is no library, `ElarionUiPackage`
   keeps its meaning of spec 0062.
2. **The packed `package.json` is the published shape.** Packing writes `$(PackageVersion)` into it, as
   `Elarion.Templates` writes its version into the packed `template.json`, so the UI package has no version of its own
   to keep in step, and leaves out `scripts` and `devDependencies`, which belong to the source tree: npm installs the
   development dependencies of a package it links by path, and theirs point at paths that only resolve in the suite.
   A pack whose build took nothing from `dist/` fails: the package would carry a `package.json` without its code.
3. **The application's host copies each referenced module's UI package into the web application.**
   `Elarion.AspNetCore`'s `buildTransitive/Elarion.AspNetCore.targets` reads, after the SDK has resolved the package
   assets, the `StaticWebAsset` items whose source is a package and whose path starts with `elarion-ui/`, and copies
   them to `$(ElarionUiPackagesDirectory)<PackageId>/`. The host names that folder once, inside the web application
   (`<ElarionUiPackagesDirectory>../Billing.Web/.elarion/ui-packages/</ElarionUiPackagesDirectory>`), and the folder is
   git-ignored. It is named after the NuGet package, which the asset carries, so MSBuild reads no JSON; a host
   references a package once. Inside the web application's folder tree, the copy resolves React, the router and
   Elarion's npm packages from the web application's own `node_modules`, as the npm workspace requires (ADR-0199). The
   folder is the build's: it deletes files the packages no longer carry, and refuses, deleting nothing, a folder that
   holds files it did not copy (it marks its own with a file). The copy runs in the host's build;
   `dotnet msbuild -restore -t:ElarionUiPackages` runs it alone, for a pipeline that builds the web application first.
4. **The web application depends on the copy by path.**
   `"@acme/time-tracking": "file:.elarion/ui-packages/Acme.TimeTracking"` in its `package.json`. From there nothing
   changes: the Vite plugin finds the package among the dependencies by its marker, the application registers its
   route factory with one line (ADR-0165), and Tailwind scans it. A package the web application declares and no
   referenced module carries any longer is deleted from the folder, so npm fails on it; a module whose UI package the
   web application does not declare is the application's choice (it may use the backend alone).
5. **The UI packages are neither served nor published by the host.** The host's build file removes every asset under
   `elarion-ui/` that is not the host's own from its static web assets, with its endpoints, before the SDK compresses
   them and writes its manifests, whether the module is referenced as a package or as a project. `MapStaticAssets` does
   not serve `/_content/<PackageId>/elarion-ui/…`, and `dotnet publish` does not copy them. They are build input of the
   web application, not content of the host.
6. **The schema export checks a copied UI package.** A copied package's `rpc-schema.json` is the schema its client was
   generated from. When the host generates its schema (`ElarionGenerateSchema`), it exports the module's schema and
   compares it with the copy's, operations, their requests and results, their requirements and the vocabulary, but
   not the prefix, which the client takes from the shell's transport. A difference fails the build, naming the
   module and the first operation that differs. For an application module's UI package, which the application owns,
   the export keeps writing the schema (spec 0062); for a copied one, which it does not own, it checks.
7. **Project references stay workspace members.** At stages 1 to 3 (ADR-0214) the module's UI package is a member of
   the npm workspace, referenced by path, with its sources and hot reload. Decisions 3, 4 and 6 apply to modules a host
   references as packages; a module referenced as a project is never copied, and decision 5 holds for it too.
8. **npm stays possible, not required.** A suite may also publish the same built package to an npm registry, for a
   frontend that has no Elarion host to copy it. Elarion's tools do not depend on it.

## Consequences

- An application references a packaged module with one line in its host and one dependency line, by path, in its
  web application. The versions of the backend and the UI package cannot differ: both come from the same `.nupkg`.
- A private module needs one private feed, the NuGet feed the suite already has.
- The host's build runs before the web application's `npm ci`. In an Elarion application both live in one
  repository and the web application already uses the host's schema, so the order is a step in the pipeline, not a
  new coupling; a pipeline that builds the web application first runs `ElarionUiPackages` alone.
- npm records a `file:` dependency with the version its `package.json` carries, the NuGet package's, but without an
  integrity hash. The integrity is NuGet's: the package hash in `packages.lock.json` when the application locks its
  NuGet dependencies, and the asset hashes in the static web asset manifest.
- The UI package's peer dependencies are still resolved by npm, from the web application's own lockfile. NuGet does
  not pin React or the router; the copied `package.json` states the ranges it accepts.
- Packing a module needs its UI package built first. The suite's pipeline builds the npm side before `dotnet pack`.
- The packaging follows a .NET standard that tools and people know: the layout, the manifest and the MSBuild items are
  the SDK's. What Elarion adds is small: the link of `web/` into the assets, the published `package.json` (an inline
  task, since MSBuild has no JSON reader), the copy into the web application, the removal from the served assets, and
  the schema check. The module's project adds one SDK line and one item.
- Static web assets are meant to be served; this use reads them at build time and then removes them from what the
  host serves. If a later SDK makes that removal hard, decision 5 is the part to revisit, not the carrier.

## Rejected alternatives

- **Two registries, kept in step by convention or by a check.** Each ecosystem used natively, but two references
  per module, a second private registry, and a skew that is caught, not prevented. Kept as decision 8, an option for
  a frontend without a host.
- **A container image as the package.** Reimplements version resolution, lockfiles and caching around two package
  managers that already have them, and needs registry tooling in every build. Reconsider only for an organization
  that distributes everything as OCI artifacts.
- **An Elarion layout of its own in the `.nupkg`** (a folder `elarion-ui/` beside `lib/` and a `build/<id>.props` that
  points at it). Works, but invents what the SDK already defines, without the manifest's hashes and without the
  `ProjectReference` path.
- **NuGet `contentFiles`.** NuGet's standard for content, but content files enter the item lists of every project that
  references the package, transitively, where globs and publishing pick them up, and they have no counterpart for a
  project reference.
- **Copying from the NuGet package folder by link instead of by copy.** A dependency on a folder in the global
  packages folder resolves its imports from there, outside the web application, so React and the router's types
  would come from a second copy or not at all.
- **Serving the UI package from the host** (as a Razor class library serves its scripts). The web application bundles
  its modules at build time (ADR-0032); loading a module's code at run time from the host is the run-time
  composition Elarion does not do.

## Implementation

[Spec 0063](../../specs/0063-packaged-module-ui-in-nuget.md) implements decisions 1 to 7. What the spike left open is
now tested (`OperationSchemaGenerationToolTests`, and the `Module template` job in CI, which packs a module created
from `dotnet new elarion-module --ui`, references it from a host created with `dotnet new web` and type-checks the
copy in a web application):

1. A module project packs `elarion-ui/package.json`, `rpc-schema.json` and `dist/**` with their folders kept, and no
   content files; the packed `package.json` carries the package version, without `scripts` and `devDependencies`.
2. A host referencing the package copies them into `$(ElarionUiPackagesDirectory)<PackageId>/`, and a web application
   builds with the copy as a `file:` dependency, one copy of React and of the router's types.
3. After the copy, the host's static web assets hold nothing under `elarion-ui/`, so `MapStaticAssets` serves none of
   it and `dotnet publish` copies none of it.
4. A copied package whose `rpc-schema.json` differs from the host's export of its module fails the host's build and
   names the operation, writing no schema.
5. A `ProjectReference` to the module copies nothing.

Not built: decision 8, publishing the same package to npm.

## References

- [Reusable Razor UI in class libraries](https://learn.microsoft.com/en-us/aspnet/core/razor-pages/ui-class),
  Microsoft Learn: static web assets of a Razor class library, packed and served under `_content/{PACKAGE ID}`.
- The spike of 2026-12-14 on SDK 11.0.100: the targets of `Sdks/Microsoft.NET.Sdk.StaticWebAssets/targets`
  (`ResolveProjectStaticWebAssets`, `ReadPackageStaticWebAssetManifests`), a packed module with linked `web/` files,
  and its assets as a web host's `StaticWebAsset` items by package and by project reference.
