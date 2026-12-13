---
type: Architecture Decision Record
title: "ADR-0199: The repository's npm packages and samples share one npm workspace"
description: "The npm packages under src/elarion-* and the samples' web apps and UI packages are the members of one npm workspace declared by a root package.json, with one package-lock.json at the root, so every dependency they share resolves to one copy; tools/check_repo.py fails when a member keeps its own lockfile, when a package links a repository package with file: from outside the workspace, or when the lockfile holds two copies of a package a member declares. Per-package installs with aligned versions and a check, exact pins in each sample, and pnpm are rejected."
status: stable
---
# ADR-0199: The repository's npm packages and samples share one npm workspace

- Status: Accepted
- Date: 2026-12-12
- Related: [ADR-0112](0112-elarion-ships-ui-components.md) (the UI packages), [ADR-0165](0165-ui-module-discovery-and-route-factories.md)
  (packaged UI modules and their route factories), [spec 0001](../../specs/0001-repository-check.md) (FR-017),
  [spec 0046](../../specs/0046-billing-template-sample.md) (the sample that found it)

## Context

Each npm package under `src/elarion-*` had its own `package-lock.json` and its own `node_modules`, and so did the
Billing sample's web app and the TimeTracking module's UI package. The samples link the packages with `file:`, which
npm installs as a symlink, so the TypeScript compiler reads each linked package's types from that package's own
`node_modules`. The installs drifted: `elarion-ui` resolved `@types/react` 19.3.3, TanStack Query 5.108.6 and Zod
4.6.7; `elarion-ui-headless` the router 1.171.0 over `router-core` 1.172.0; `elarion-contributions` the router
1.170.39; the Billing web app TanStack Query 5.103.2 and Zod 4.6.5.

TypeScript treats two copies of a package's declarations as one only when the package's name and version match. A
packaged UI module's `routes satisfies RouteFactory` failed with "Two different types with this name exist, but they
are unrelated" until its development dependencies were pinned to the web app's exact router version. Vite hid the
same split at run time with `resolve.dedupe`. Published installs do not have the problem: an application installs the
peers once. Only the repository's linked setup does.

## Decision

1. **One npm workspace.** The root `package.json` (private, never published) lists the members in `workspaces`: the
   six packages under `src/elarion-*`, the TimeTracking module's UI package, the Billing web app's help package and the
   Billing web app. There is one `package-lock.json`, at the root; `npm ci` there installs every member, and npm hoists
   each shared dependency to one copy in the root `node_modules`. A `file:` link between members stays as it is
   written; npm links the member.
2. **Members are listed explicitly, in build order.** `npm run build` at the root runs each member's build in the
   order of `workspaces`: a package after the packages it links, the web app last. The web app's own `build` and
   `dev` still build its two UI module packages first, so that it runs on its own (and under Aspire); after the root
   build that is a second, cheap `tsc` run. The root `test` script runs every member's tests.
3. **Ranges that one copy can satisfy.** The members state shared dependencies as caret ranges on a common floor
   (`^19.3.1` for React, `^1.171.0` for the router, and so on) instead of exact pins; the lockfile pins the version.
   An exact pin in one member that differs from another member's range would make npm nest a second copy. The Billing
   web app's `@types/node` follows the packages' `^25.9.8`, down from 26.
4. **The check keeps it.** `tools/check_repo.py` (spec 0001, FR-017) fails when a member keeps a `package-lock.json`
   of its own, when a `package.json` outside the workspace links a repository package with `file:` (a new sample web
   app that has not joined), or when the root lockfile resolves a package that a member declares as a dependency,
   development dependency or peer to more than one copy. A second copy of a package no member declares (an optional
   WebAssembly build's own `tslib`) is not reported.
5. **The packages no longer build on install.** Their `prepare` script ran their build whenever a `file:` install
   linked them; inside the workspace it would run in no particular order. `prepack` still builds a package before it
   is packed or published. CI installs once at the root and builds; the publish workflow installs at the root and
   builds a package's linked packages before it, and sets the version with `--no-workspaces-update`, so that npm does
   not look the new, unpublished version up while updating the lockfile.
6. **Outside the workspace.** The website keeps its own install (it shares nothing with the packages), and so does
   the module template's UI package under `src/Elarion.Templates`, which CI type-checks against a packed
   `elarion-contributions` as a consumer would.

## Consequences

- One `npm ci` at the root installs everything; a member's folder has no `node_modules` of its own unless npm must
  nest a copy there, and the check fails if that copy is of a declared package.
- The TimeTracking UI package no longer pins the web app's exact versions to make its route factory type-check.
- CI builds the Billing web app and the TimeTracking UI package on every pull request, so a package change that
  breaks the sample fails there, not in the next sample session.
- Every member resolves the same versions. A package cannot test against an older React than the sample runs; the
  floor in its `peerDependencies` is what it promises consumers, and is not tested by this setup.
- The `.csproj` wrappers' opt-in `BuildJsClient` build no longer installs: several projects of one solution build
  would race on the one install, so it fails with a message to run `npm ci` and `npm run build` at the root.
- Vite's `resolve.dedupe` in the Billing web app stays: it also covers a published install, where Vite's dependency
  optimizer can pre-bundle a second React.

## Rejected alternatives

- **Per-package installs with aligned versions and a check.** Each `package.json` states the same range, and a check
  compares the resolved versions across the eight lockfiles. Every dependency update then touches eight lockfiles that
  must be refreshed at the same moment, and a member still type-checks against its own copies; the workspace removes
  the copies instead of comparing them.
- **Exact pins in each sample and UI package.** What the TimeTracking UI package did: pin its development
  dependencies to the web app's exact versions. It fixes one pair and leaves the packages' own installs free to drift,
  and every update must be repeated in every pin.
- **pnpm or Yarn workspaces.** They do the same with stricter isolation, but add a package manager that contributors,
  CI and the publish workflow (npm's trusted publishing) must install, for no gain at this size.
- **A `prepare` script at the root that builds every package on install.** It would keep "install, then run" to one
  command, but makes every install a full build and lets a broken package block installing the rest.
