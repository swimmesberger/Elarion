---
type: Specification
title: "Spec 0018: stores on the SQL session"
description: "Every framework store works in a host with EF Core and in a host without it, from one implementation on the SQL session, and brings its tables as a migration stream of its own; the EF Core store packages go. Built: part 1 (the outbox, idempotency with the event inbox, the scheduling claims) and part 2 (the audit trail, settings, blobs, actor snapshots, role leases and the other batteries' stores)."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: stable
---
# Spec 0018: stores on the SQL session

This spec is slice G of [Next generation](../docs/next-gen.md) (decision 14). It changes what the published pages of
the batteries describe, which is the baseline: a framework store is an entity the application maps into its own
`DbContext` and a store generic over that context, so a host without EF Core has none of them. It builds on the SQL
session as the unit of work ([spec 0015](0015-sql-session-unit-of-work.md)) and on migration streams
([spec 0016](0016-module-migrations.md)). Why it is shaped this way, and what was rejected, is in
[ADR-0145](../docs/decisions/0145-framework-stores-are-written-once-against-the-sql-session.md).

**State.** Built. Part 1: the transactional outbox, idempotency with the event inbox, and the scheduling claims
(FR-001 to FR-012). Part 2 (FR-013): the audit trail, settings, the PostgreSQL blob and staged-upload stores, actor
snapshots, role leases, app passwords, device identity, resource grants, Web Push and the WebDAV collection store, one
change each. What stays in EF Core packages is EF Core's own: the `DbContext` generator, change capture for
`[Audited]` entities, query filters and paging over `IQueryable`, EF migrations as steps of the plan, Identity's model,
and the read mapping of the grants table for the `[ResourceFilter] Shared` rule.

## Intent

A developer adds a battery to a host and gets the same store whether the host uses EF Core or not: one registration
call, the store's tables created by the host's migration plan, and the store's writes committing with the handler's
own writes. The application's `DbContext` holds the application's model and nothing of the framework's. An
application that already has the store's tables keeps them and their rows.

## User scenarios

### An EF-free host publishes integration events durably (P1)

A host registers its PostgreSQL database for the SQL session, the migration plan, and the outbox; it has no EF Core.

- Given a handler that inserts a row through the session and publishes an integration event, when the handler's
  transaction commits, then the event is delivered to its consumers after commit.
- Given the same handler, when its transaction rolls back, then neither the row nor the event exists.
- Given the host starts on an empty database, when the migration plan runs, then the outbox's table exists and the
  outbox's stream records its version.

### An EF host uses the same stores (P1)

A host registers its database for the SQL session with an EF Core context enlisted in it, the migration plan, the
outbox, idempotency and the scheduling claims.

- Given a handler that saves an entity through the context and publishes an integration event, when the transaction
  commits, then both are stored; when it rolls back, then neither is.
- Given an idempotent command that saves through the context, when it is sent twice with the same key, then the
  handler runs once and the second call replays the first result.
- Given the context, then its model has no table of the outbox, the idempotency keys or the scheduling claims.

### Idempotency and the inbox without EF Core (P1)

- Given an idempotent command on a host without EF Core, when it is sent twice with the same key, then the handler
  runs once and the second call replays the first result.
- Given concurrent requests with one key, then the handler runs once and every other request is a conflict or a
  replay.
- Given a handler-form integration consumer, when its message is delivered twice, then the consumer runs once.

### Recurring jobs run once across nodes, with or without EF Core (P1)

- Given two nodes of one host on one database, when a recurring job's occurrence is due on both, then it runs on
  exactly one.

### An existing database keeps its store tables (P1)

- Given a database whose context created a store's table with the removed mapping's defaults, and rows in it, when
  the host starts with the new registration, then the table and its rows remain, the store's stream records its
  first version, and the store works on the rows that were there.
- Given the host starts a second time, then the migration plan applies nothing.

### A store refuses a database it does not support (P2)

- Given a host on SQLite that registers a store that keeps its table on PostgreSQL, when the migration plan runs,
  then the start fails with a message that names the store and PostgreSQL.

### The NativeAOT host publishes with the outbox (P2)

- Given the EF-free sample with the outbox and the inbox, when it is published with NativeAOT, then the publish
  reports no trimming or AOT warning.

## Requirements

- **FR-001**: Each framework store MUST work from one implementation in a host with EF Core contexts on the SQL
  session and in a host without EF Core.
- **FR-002**: A store's writes in a request MUST commit and roll back with the unit of work of the request, whether
  the handler wrote through the session or through an EF Core context enlisted in it.
- **FR-003**: Each store MUST ship its tables as a migration stream of its own, with its own history, registered by
  the store's registration call and applied by the host's migration plan.
- **FR-004**: A store's first migration step MUST take over a table the removed EF Core mapping created with its
  default names, keeping its rows.
- **FR-005**: A store's migration step MUST refuse a database the store does not support, with a message that names
  the store and the database it needs.
- **FR-006**: The EF Core store packages, their `[GenerateElarion…]` attributes and their `modelBuilder.UseElarion…()`
  calls MUST be removed with the store that replaces them, without an obsolete alias.
- **FR-007**: The outbox MUST be registered by `AddElarionOutbox()` without naming a context, idempotency by
  `AddElarionPostgreSqlIdempotency()` and the scheduling claims by `AddElarionPostgreSqlSchedulerClaims()`.
- **FR-008**: The outbox MUST let concurrent workers claim disjoint batches, and a worker's finalize MUST NOT change
  a delivery another worker claimed since.
- **FR-009**: The idempotency store MUST run a command once per key under concurrent duplicates, and its claim MUST
  NOT shorten the lock timeout of the handler's own statements.
- **FR-010**: A recurring occurrence MUST be claimed by exactly one node, a window claim included, and a window claim
  MUST wait for a node of 0.2.21 or earlier holding the job's lock.
- **FR-011**: A store package MUST NOT add a public mapper registration that makes the host's own
  `AddElarionSqlMappers` call ambiguous.
- **FR-012**: The outbox MUST NOT use reflection, so a NativeAOT host publishes it without warnings.
- **FR-013**: The audit trail, settings, blobs, actor snapshots, role leases and the other batteries' stores MUST
  follow FR-001 to FR-006 when they move. [Built in part 2.]

## Success criteria

- **SC-001**: Each moved store's test suite passes against a host with EF Core and a host without it.
- **SC-002**: The EF-free sample publishes an event in a handler and its consumer runs after commit.
- **SC-003**: A database created by the removed EF Core mappings starts with the new packages without losing a row.
- **SC-004**: The NativeAOT publish of the EF-free sample reports zero trimming and AOT warnings.

## Out of scope

- Stores on SQLite, SQL Server or another database: the moved stores keep their tables on PostgreSQL, except
  settings and Web Push, which ran on SQLite before they moved and keep running there.
- A schema of its own for a store, or a configurable table name.
- Moving a store's table out of the application's schema.
- Leased work as a primitive for applications' own queue tables; it stays as it is.

## Decisions

- [ADR-0145](../docs/decisions/0145-framework-stores-are-written-once-against-the-sql-session.md): stores written
  once against the SQL session.
- [ADR-0142](../docs/decisions/0142-the-sql-session-is-the-unit-of-work.md): the SQL session is the unit of work.
- [ADR-0143](../docs/decisions/0143-module-migration-streams.md): migration streams.
