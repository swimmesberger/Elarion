---
type: Architecture Decision Record
title: "ADR-0305: A package is a battery, and keeps its internals to itself"
description: "One NuGet package per battery, split only for a dependency its other users should not get or for a referencer that must not get the rest. Core is a closed list and lives in the core packages; everything else lives with the battery it serves. No package opens its internals to another package. 96 packages become 62."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# ADR-0305: A package is a battery, and keeps its internals to itself

- Status: Accepted (2026-12-28)
- Date: 2026-12-28
- Amended by: [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
  (tenant stores are a battery, not core)
- Amends: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 2 (its rule
  about internals becomes general)
- Related: [ADR-0017](0017-dependency-light-core.md) and [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md) (what core
  may depend on), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the stores, and one stream
  each), [ADR-0306](0306-a-reference-makes-a-default-available-and-a-use-registers-it.md) (must land first),
  [ADR-0307](0307-no-promise-before-1-0-and-one-way-in-for-a-battery.md) (no promise before 1.0, and how a battery gets in),
  [Consolidation](../consolidation.md), section 3, [spec 0154](../../specs/0154-fewer-packages-with-closed-internals.md)

## Context

`src/` has 96 NuGet packages, against 74 in 0.5.2. 32 of the 96 have fewer than 500 lines. Most of the growth is no new
capability: each store moved from an EF Core package into one named after the database. Every package costs a project, a row
on the package page, a registration, a remedy sentence, and a name to know. The user
of a battery has to find out which three packages it consists of.

The packages are not as separate as their number says. 31 pairs of them reach into each other's internals, at 112 places
(counted from the metadata of the built assemblies). `Elarion.CalDav` and `Elarion.CardDav` use 11 internal members of
`Elarion.WebDav` each: they are one battery in three packages. ADR-0275 forbids such uses for the durable layers, because a layer
that cannot be built from the public API of the one below shows a gap, which an application meets as well. `Elarion.Jobs` and
`Elarion.Workflows` still use nine internal members of `Elarion` each.

Before 1.0 a package may be renamed at any time (ADR-0307). Every application has to follow each time, so the moves are cheaper
in one release than in five. Of the 36 names that go with this map, 13 have never been released.

## Decision

1. **One package per battery.** A battery is a capability an application picks by name and can do without: jobs, web push, agents,
   spreadsheets, the audit trail. The operations and the page with which a person runs a battery are a module in the battery's
   own package.

2. **Core is no battery, and it is a closed list:** the composition of modules; handlers with what the pipeline applies to them
   (validation, authorization with its grants, transactions, idempotency, caching, rate limits, resilience, feature gates); events
   between modules; the SQL session with paging, migrations and tenant stores; role leases. An ADR adds to the list.

   The implementation of core lives in `Elarion`, or in `Elarion.Sql` or `Elarion.Sql.PostgreSql` when it needs the session or the
   database. It has a package of its own in two cases: it needs a dependency these three must not bring (ADR-0017), or it is built
   on a battery, which core cannot reference. `Elarion.AspNetCore` holds what serves HTTP, and nothing that a host without
   ASP.NET Core needs as well.

3. **A battery is split for two reasons only:**
   - **A dependency** its other users should not get: a third-party library, a shared framework (ASP.NET Core), a native
     binary, a build tool. The building blocks that every host has (`Microsoft.Extensions` for dependency injection,
     configuration, logging and hosting) are no such dependency, and neither is another Elarion package.
   - **A referencer that must not get the rest**: a contract assembly, a module's assembly, a device, a test project, the build.

   "It is a store", "it is a provider" and "it is small" are no reasons, in either direction. A store, a provider or a protocol
   without one of the two is a folder and a namespace of the battery it serves. What only a test project references lives in
   `Elarion.Testing` or, with its dependency, in `Elarion.Testing.*`.

4. **An ASP.NET Core half stays a package of its own,** however small. It is not folded into `Elarion.AspNetCore`, which would
   then bring every battery to every host.

5. **A package name says the battery, then the dependency that split it off:** `Elarion.Jobs`, `Elarion.Blobs.Azure`,
   `Elarion.WebPush.AspNetCore`. `PostgreSql` is in a name when that dependency is Npgsql or another package made for
   PostgreSQL. That a battery runs on PostgreSQL only is said on its page, not in its name.

6. **No package opens its internals to another package,** in any layer. Tests and benchmarks are excepted. A package that needs
   a member of another one has three ways:
   - The member becomes public API. `[EditorBrowsable(Never)]` and a sentence say when it is for framework packages and
     generated code only.
   - The code is shared source in `src/Shared/`, compiled into both, when it is mechanics without shared state.
   - The two are one package.

   `tools/check_repo.py` refuses an `InternalsVisibleTo` that names anything but `Elarion.Tests` and `Elarion.Benchmarks`. The
   pairs that existed were closed together with the moves, so there is no list of exceptions.

7. **Only assemblies move.** Namespaces, type names, registration methods, migration streams and table names stay as they are,
   so a `using` keeps compiling and no database notices.

### The result

96 packages become **62**. The [plan of spec 0154](../../specs/0154-fewer-packages-with-closed-internals.plan.md) has the row of
every package with its reason. Every row below is built; [the package page](../reference/packages.mdx) says what exists today.

| What moves | Where | Packages |
|---|---|---|
| Idempotency, resource grants, role leases for PostgreSQL | `Elarion.Sql.PostgreSql` | −3 |
| Paging, migrations, tenant stores | `Elarion.Sql` | −3 |
| The stores of agents, app passwords, WebDAV, Web Push, settings, connections, and the key ring | their battery | −7 |
| CalDAV and CardDAV | `Elarion.WebDav` | −2 |
| Settings as configuration | `Elarion.Settings` | −1 |
| TCP connections; tus uploads | `Elarion.Connections`; `Elarion.Blobs.AspNetCore` | −2 |
| Test helpers for SQL and for connections | `Elarion.Testing`, `Elarion.Testing.AspNetCore` | −3 |
| The audit trail; Identity on the SQL session | `Elarion.Auditing`, `Elarion.Identity`: both lose `.PostgreSql` (point 5) | 0 |
| *EF Core:* unit of work, migrations and row rules; the in-memory bus; change capture, Identity and design time | `Elarion.EntityFrameworkCore`; `Elarion`; gone | −8 |
| *The handler cache; its PostgreSQL store, actor snapshots, client events between nodes, settings from notifications* | `Elarion`; gone | −5 |

The rows in italics are part of designs of the same day about which features exist: ADR-0300 and ADR-0301 (hints between nodes,
the handler cache), ADR-0303 (EF Core), ADR-0309 and ADR-0310 (actors). They were built last. `Elarion.ClientCommands` and three
packages for mail and webhooks (ADR-0311 to ADR-0313) are batteries by the same rule and come on top: 66 packages.

Where the rule needs a second look:

- **`Elarion.Sql.Tenancy` moves into `Elarion.Sql`.** It has no dependency of its own, and both database packages need it. It uses
  `JobCatalog` and `JobRun` of `Elarion` today; those two uses become public contracts in `Elarion.Abstractions.Jobs`, so that
  `Elarion.Sql` still does not reference core.
- **`Elarion.Messaging.InMemory` moves into `Elarion`.** Events between modules are core. It learns of a commit through
  `ISqlSessionParticipant` and `ISqlSessionEnlistment` of `Elarion.Sql`, which need nothing but `System.Data.Common`. Both move to
  `Elarion.Abstractions` first, or `Elarion` would reference `Elarion.Sql`. The host still names this bus, because it loses events
  when a node stops.
- **`Elarion.Messaging.Journals` stays.** It implements the same part of core on two batteries, queues and journals.
- **`Elarion.RateLimiting` and `Elarion.Validation` stay,** although ASP.NET Core contains the library each of them needs. A worker,
  a gRPC host and a TCP host limit and validate too, and get neither from ASP.NET Core.
- **`Elarion.Settings.DataProtection` stays,** split from settings by Data Protection. `Elarion.DataProtection` protects columns and
  keeps the key ring, for hosts that may have no settings.
- **The SQL of shares goes to `Elarion.Sql`, not to `Elarion.Sql.PostgreSql`** with the rest of the grants. Generated filters call
  `ResourceGrantSql` in the module's assembly, which needs no Npgsql today and must not start to.

## Consequences

- An application changes package references once, and nothing else. A host of a battery references one package instead of two
  or three.
- Some batteries bring more than before. `Elarion.AppPasswords` and `Elarion.WebDav`, which builds on it, bring Npgsql, because the
  mapper of app passwords binds a `text[]` column with a type of Npgsql; PostgreSQL is the only store either has. Agents,
  connections, settings and Data Protection bring the SQL session, Web Push the session, queues and settings, and
  `Elarion.Testing` the session, connections and client events. No package gains ASP.NET Core, EF Core or a cloud SDK.
- A battery that lists its store in one package must not switch the store on by being referenced. ADR-0306 is therefore built
  before the first merge that adds a store.
- The moves end 35 of the 112 internal uses. The other 77, in 20 pairs, were closed mostly by making a member public, hidden from
  the editor's list. That costs little while nothing is promised. Where a public member would have shown a store's inside, a
  narrow contract took its place, such as `IDeviceNotes` for what device updates keep with a device.
- The six packages an application with modules, a database and HTTP starts with (`Elarion.Abstractions`, `Elarion`, `Elarion.Sql`,
  `Elarion.Sql.PostgreSql`, `Elarion.AspNetCore`, `Elarion.Validation`) depend on no other one after the moves, and `Elarion`
  depends on `Elarion.Abstractions` alone.
- On a host with PostgreSQL, a reference to `Elarion.DataProtection` for protected columns now has the key ring's store within
  reach. It is the master key that moves the key ring into the database, and not the reference (ADR-0306, point 7).
- Names of removed packages stay on nuget.org. The 23 released ones are marked as deprecated there, with the package that
  took them in.

## Rejected alternatives

- **Merge further: one package per area,** such as "durable work" for queues, journals, jobs and workflows. The compiler would
  stop holding the layers of ADR-0275, and an application that wants a queue would get workflows.
- **One package for everything.** It breaks ADR-0017: every application would get Npgsql, EF Core and the Azure SDK.
- **A metapackage over today's packages.** The list in the host gets shorter; every other cost stays, and there is one more
  package.
- **No list of core: "what an application can do without" decides alone.** An application can do without a cache, a rate limit or
  the in-memory bus as well. The rule would have given two answers for each of them.
- **The rate limiter in `Elarion.AspNetCore`.** One package less, and a worker that serves gRPC or TCP would have to write a limiter,
  against ADR-0286, which has every transport ask the same one.
- **Protected settings in `Elarion.DataProtection`.** Either every host with a protected column gets the settings battery, or the
  contract and the re-protection of settings move to other packages for the sake of one package less.
- **The audit trail's store in `Elarion.Sql.PostgreSql`, its module and page in a package of their own.** The battery would be
  two packages again, and its store would change with a reader it does not know.
- **Keep the packages and only close the internals.** 112 members would become public, a third of them only because one battery is
  cut into several packages.
- **A neutral package for the stores of core,** for both databases. PostgreSQL applications would carry it for the sake of
  SQLite (ADR-0226).
- **Internals stay open,** because an application moves all packages together anyway. The gap that an internal use shows would
  stay hidden, and the next battery would copy the grant.
- **A public `Internal` namespace with an analyzer against its use,** as EF Core has. It gives the gap a name and leaves it.
- **The registrations of every ASP.NET Core half in `Elarion.AspNetCore`.** See point 4.
