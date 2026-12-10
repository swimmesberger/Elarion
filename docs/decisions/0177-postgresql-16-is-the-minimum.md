---
type: Architecture Decision Record
title: "ADR-0177: PostgreSQL 16 is the minimum"
description: "Elarion supports PostgreSQL 16 or later: the schema snapshot describes statements with EXPLAIN (GENERIC_PLAN), which 16 introduced, and the test server already runs 17; the migration database and the describe refuse an older server (server_version_num below 160000) with the version found, before anything is locked or changed."
status: stable
---
# ADR-0177: PostgreSQL 16 is the minimum

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot
  and the database commands), [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md) (the described statements that
  need `GENERIC_PLAN`), [spec 0040](../../specs/0040-sql-tier-writes-and-rows.md)

## Context

The schema snapshot describes the application's statements at `db snapshot`. The protocol-level describe gives each
result column's type but not whether it can be NULL when it comes from the outer side of an outer join.
`EXPLAIN (VERBOSE, GENERIC_PLAN, FORMAT JSON)` plans a statement with its `$n` parameters unbound and names each join's
type and output columns, which is enough to tell. `GENERIC_PLAN` exists from PostgreSQL 16 on (released 2023-09). No
minimum version was stated so far; the test server, the documentation's container recipes and the benchmarks run 17.

## Decision

1. **Elarion supports PostgreSQL 16 or later.** The installation page, the migrations page and the package reference
   say so.
2. **The database commands refuse an older server.** The PostgreSQL migration database (every migrate, at start and
   from `db migrate`, and the throwaway database of `db snapshot`) and the describe check the server's version right
   after they connect, before a lock or a change, and throw `NotSupportedException` naming the version the server
   reported and its `server_version_num`. The version comes from the connection's startup parameters; no query is
   sent.
3. **No fallback for older servers.** The described statements use `GENERIC_PLAN` unconditionally.

## Rejected alternatives

- **A fallback without `GENERIC_PLAN`** (`PREPARE` and `EXPLAIN EXECUTE` with NULL arguments, or the documented
  limitation on 15 and older): a second code path for servers whose community support ends in 2027 at the latest, and
  NULL arguments change plans; the cost of the minimum is nil for a framework whose own servers run 17.
- **Refusing at host start** in `UsePostgreSql`: the host opens no connection at registration, and an application that
  never migrates still works on 15 except for the snapshot; refusing where the snapshot and the migrations run is
  enough and costs no round trip at start.
- **A warning instead of an error**: a snapshot written against an older server would lack the nullability it claims;
  a clear failure is better than a quietly weaker check.

## Consequences

- An application on PostgreSQL 15 or older cannot migrate or snapshot until the server is upgraded; the message says
  which version it found.
- The described statements can rely on `GENERIC_PLAN` (ADR-0176).
