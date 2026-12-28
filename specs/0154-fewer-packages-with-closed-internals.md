---
type: Specification
title: "Spec 0154: Fewer packages, with closed internals"
description: "An application references one package per battery it uses. The packages without a dependency or a referencer of their own move into the battery they serve, with unchanged namespaces, streams and tables, and no package uses the internals of another."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# Spec 0154: Fewer packages, with closed internals

## Intent

The baseline is [the package page](../docs/reference/packages.mdx). A person who adds app passwords, WebDAV or the audit
trail today looks for two to four packages, and learns from a refused start which one was missing. After this change they
reference the battery. A package exists only where it keeps a dependency away from those who do not want it, or serves someone
who must not get the rest. What one package needs of another is public, so an application can build the same.

## User scenarios

### Adding a battery (P1)

Given a host on PostgreSQL that references `Elarion.AspNetCore` and `Elarion.Sql.PostgreSql`:

- When a handler becomes `[Idempotent]`, or a filter reads shares, then the host works without a further package.
- When the application adds `Elarion.WebDav`, then WebDAV, CalDAV and CardDAV and their store are there, and only the ASP.NET
  Core half is a second package.
- When it adds `Elarion.Settings`, then the store and the settings as configuration come with it.
- When a worker without ASP.NET Core serves gRPC, then it limits and validates its operations with packages that bring no ASP.NET Core.

### Updating from the last release (P1)

Given an application on 0.5.2 or on a build of `main`:

- When it replaces the removed package references by the ones the changelog names, then its code compiles without another
  change.
- When its host starts on its existing database, then no migration runs because of the move, and no row or table changes.
- When it still references a removed package at an old version beside new ones, then the package page and the package on
  nuget.org say which package took it in.

### A package keeps a dependency away (P1)

- When an application references a battery and not its split-off package, then the third-party library or the ASP.NET Core
  framework of the split-off package is not in its output.
- When a contract assembly references `Elarion.Abstractions`, or a device `Elarion.Devices.Client`, then it gets no database
  package and no ASP.NET Core.
- When a module declares a resource filter with shares, then its assembly references `Elarion.Sql` and gets no Npgsql.
- When a library references `Elarion.Sql`, then it does not get `Elarion`; when one references `Elarion`, then it gets
  `Elarion.Abstractions` and no other Elarion package.
- When an application is published, then no package for tests is in its output.

### A contributor adds a store (P2)

- When a contributor adds a project for a store without a dependency of its own, then the review finds the rule that places it
  in the battery.
- When a project opens its internals to another package that did not have them, then `make check` fails and names both.
- When a pair on the list no longer has its grant, then `make check` fails until the entry is gone.
- When a contributor adds a package without a row on the package page, then `make check` fails and names it.
- When a refusal or a diagnostic names a package that does not exist, then a test fails and names the text.

## Requirements

- FR-001: Every package MUST be a battery, a package of core, or split from one of them for a dependency or a referencer, as
  ADR-0305 defines them. Its row in the map MUST name the reason.
- FR-002: The packages listed as removed in the map MUST go, and their public types MUST be in the package the map names, under
  the same namespace and name.
- FR-003: Registration methods, migration streams, table names, configuration keys and logical names MUST NOT change because of a
  move.
- FR-004: Referencing a package that took in a store MUST NOT register that store (spec 0155).
- FR-005: No package MUST gain ASP.NET Core, Entity Framework Core or a cloud SDK by a move. A battery that gains Npgsql is named in
  the changelog. A module's assembly MUST NOT need a database provider for what it declares.
- FR-006: `Elarion.Sql` MUST NOT depend on `Elarion`, and `Elarion` MUST NOT depend on an Elarion package but `Elarion.Abstractions`.
- FR-007: No package MUST get access to the internals of another one anew. A pair that has it when this is built MAY keep it until
  its code is worked on. Tests and benchmarks are excepted.
- FR-008: `make check` MUST fail for a project that violates FR-007, and for a listed pair whose grant is gone.
- FR-009: Every sentence with which a host is refused, every diagnostic and every published page MUST name the package that exists
  after the move.
- FR-010: The changelog MUST list each removed package and the one to reference instead.
- FR-011: A package that serves only test projects MUST NOT be needed by an application to run.
- FR-012: `make check` MUST fail for a package of `src/` without a row on the package page.

## Success criteria

- SC-001: Of the 96 packages of today, 62 are left once the accepted designs the map names are built as well. New batteries come
  on top.
- SC-002: The Billing sample and the project template change in their package references only.
- SC-003: The grants of internals from one package to another only become fewer: 35 today, at most 20 after the moves.
- SC-004: A database of the last release starts under the new packages with no pending migration that the move caused.

## Out of scope

- Which features exist, and which of them the EF Core packages, actors, signals between nodes and the UI packages keep.
- Making one contract of the two that protect a stored value (settings and columns).
- Renaming namespaces to match the package they are in now.
- Packages that forward to the new ones, and packages of different versions in one application (ADR-0307).

## Decisions

[ADR-0305](../docs/decisions/0305-a-package-is-a-battery-and-keeps-its-internals.md).
