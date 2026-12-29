---
type: Specification
title: "Spec 0152: EF Core is an adapter"
description: "What an application on EF Core keeps, what it loses and with what it replaces it, how a context behaves on the SQL session, how an application moves off EF Core, and how the repository keeps the adapter's list closed."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# Spec 0152: EF Core is an adapter

## Intent

The baseline is [Entity Framework Core](../docs/capabilities/entity-framework.mdx) and [Persistence and
transactions](../docs/concepts/persistence-and-transactions.mdx). They describe two ways to data as equals. A reader has to
choose without knowing which one the framework is built on, an application on EF Core cannot tell which features will still be
there next year, and each new feature is asked for twice.

After this change the SQL session is the way to data. An application on EF Core has a list of what the adapter does, a refusal
where it used to lose something silently, and one page that takes it off EF Core, a table at a time. The list and the reasons
are in [ADR-0303](../docs/decisions/0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md).

## User scenarios

### An application moves off EF Core, table by table (P1)

- Given an application with EF Core migrations and a deployed database, when it follows the page about moving, then its schema
  changes are SQL scripts, the deployed database is not touched, and a new database gets the same schema.
- Given one table moved to the session and another still on a context, when a handler writes both and its unit of work commits
  or rolls back, then both writes are there or neither.
- Given an EF model that no longer matches the scripts, when `db status` runs, then it fails and names the difference.
- Given an application whose own migrations created a table that a stream of the framework creates too, when `db dump` writes
  its baseline script without that table, then a new database has the table once, with the application's own columns.
- Given a deployed database with a history, when `db dump` is pointed at it, then it is refused, and no script is written.

### An application moves its accounts (P1)

- Given a database whose Identity tables Elarion's EF Core model created, when the application registers the stores of the
  session and no longer maps the tables, then every account signs in with its password, roles and second factor.
- Given an entity on EF Core that references a user, when the accounts have moved, then the reference still works and no
  migration tries to change the users' table.
- Given the same application after the move, when it creates a new database, then the accounts' tables are there once, with the
  application's own columns, and the reference to a user works.

### A handler begins a transaction on its context (P1)

- Given a context on the session, when code calls `db.Database.BeginTransactionAsync()`, then it throws, and the message says to
  begin on `IUnitOfWork`.
- Given the same context outside a unit of work, when `SaveChangesAsync` or a bulk verb writes several rows and one fails, then
  none is written.
- Given an application's own transaction interceptor on such a context, when the unit of work commits or rolls back, then the
  interceptor is called.

### A job works through a list (P2)

- Given a job that writes through a context, when it calls `RunEachInTransactionAsync` on the unit of work, then each item
  commits or rolls back on its own.
- Given a context with changes the job made before the list, when the job starts the list, then the call is refused before the
  first item, and nothing is saved.
- Given a job that read its list through a context, when another connection changes the first row before the list starts, then
  the first item works on the changed row.

### A host without EF Core (P2)

- Given a host on the session that uses the in-process event bus, when it is published, then its output has no EF Core assembly.
- Given a handler that writes through a context on the session and publishes an event, when its unit of work rolls back, then
  the event is not delivered.

### A contributor adds a feature (P1)

- Given a contributor who adds an EF Core reference to a package, a public member to the adapter, or an example with a
  `DbContext` to a page about something else, when the checks run, then one fails and names the decision record.
- Given a `[ResourceFilter]` over an entity that sets a property the adapter does not support, when the application is built,
  then the build fails and names the property.

## Requirements

A context on the session:

- FR-001: On a context registered on the session, beginning a transaction explicitly MUST throw, synchronously and
  asynchronously, with any isolation level, inside and outside a unit of work. The message MUST name `IUnitOfWork.BeginAsync`
  and, for the schema, the migration plan.
- FR-002: `SaveChanges` with the transaction it opens itself, `ExecuteUpdate`, `ExecuteDelete`, `EnsureCreated` within a unit of
  work, and EF Core migrations as steps of the plan MUST keep working on such a context.
- FR-003: The application's own transaction interceptors on such a context MUST be called for the commit, the rollback and the
  savepoints of the session, as today.
- FR-004: A context registered with `AddDbContext` MUST behave as EF Core defines it.
- FR-005: `IUnitOfWork.RunEachInTransactionAsync` MUST refuse to start while a context on the session has unsaved changes, and
  MUST name the context. Before the first item it MUST reset what the contexts track, so that no item works on a row read
  before the list.
- FR-006: The bulk verbs MUST write all rows or none on a context on the session, inside and outside a unit of work.
- FR-007: An event that a handler publishes while it writes through a context MUST be delivered after the unit of work commits
  and dropped when it rolls back, without a registration that names the context.

What the adapter is:

- FR-008: Every feature ADR-0303 lists as kept MUST behave as before.
- FR-009: Every feature ADR-0303 lists as removed MUST be gone with its types, attributes, options, build properties and
  diagnostics. The changelog MUST name each with what to write instead.
- FR-010: When an attribute that the session and the adapter both read has a setting the adapter does not support, the build
  MUST fail for an entity that uses it and name the setting.
- FR-011: A package outside the adapter MUST NOT bring EF Core into an application.

Identity:

- FR-012: The stores of the session MUST take over the tables that Elarion's EF Core model created in any released version,
  although that model is no longer part of the framework.
- FR-013: An application MUST be able to keep its accounts on EF Core with `AddElarionIdentity<TUser, TRole>()` and Microsoft's
  EF Core stores, and a user it creates in a handler MUST commit and roll back with the handler's other writes.

The repository:

- FR-014: The repository check MUST fail when a project that is not on its list references EF Core or a package of the adapter,
  and when an entry of the list no longer applies.
- FR-015: The repository check MUST fail when a package outside the adapter uses `IQueryable` or an expression tree, except in
  the files it lists with a reason.
- FR-016: The repository check MUST fail when a published page outside its list shows a `DbContext` in C# code.
- FR-017: A test MUST fail when the public surface of the adapter differs from the committed one.
- FR-018: The messages of FR-014 to FR-017 MUST name ADR-0303 and say that an extension needs a decision record.

What is taught:

- FR-019: The published pages MUST show the session only, except the adapter's page, the page about moving, and the pages of
  features only the adapter has. None MUST show one example for both.
- FR-020: The adapter's page MUST open with the list of what the adapter does and what it does not do, each with the counterpart
  on the session.
- FR-021: One published page MUST describe the move: the context on the session, the end of EF Core's migrations, the accounts,
  one table at a time, and the removal of the last context. It MUST name what a mixed state does not do, first of all that a
  statement of the session does not see a context's unsaved changes.
- FR-022: `README.md`, `AGENTS.md`, the pattern rules, the glossary, the architecture page, the contribution guide, the samples
  and the `elarion` skill MUST name the session as the way to data and EF Core as an adapter, and MUST NOT speak of two tiers to
  choose between.

The baseline script:

- FR-023: `db dump` MUST be able to write a baseline script without the tables a stream of the framework creates, with the
  application's own columns on them, and MUST refuse a database that has a history.

## Success criteria

- SC-001: The published output of a host with the in-process bus and without EF Core contains no file named
  `Microsoft.EntityFrameworkCore*`.
- SC-002: A test carries out the steps of the moving page on a database that EF Core migrations created. The schema before and
  after is the same, a new database built from the scripts has it as well, and a table written through a context and one written
  on the session commit in one unit of work.
- SC-003: An application with Elarion's EF Core Identity tables moves with changes to its registration, its two account types
  and its model only. No row is copied.
- SC-004: Adding one public method to the adapter makes the test suite fail with a message that names ADR-0303.
- SC-005: `make check` finds no C# example with a `DbContext` outside the listed pages, and no page has a tab per persistence
  tier.

## Out of scope

- Which packages the adapter and the core consist of, and their names.
- A counterpart on the session for a feature the adapter keeps, such as rules as expressions.
- The move to EF Core 11.
- A date for the end of the adapter.
- A tool that rewrites an application's code.

## Decisions

- **`EnsureCreated` and `MigrateAsync` are refused on the session, not excepted.** EF Core gives an interceptor no way to tell
  them from a begin in a handler, and the migration plan owns the schema.
- **Unsaved changes stop a list, and are not saved first.** Saving them would commit work the caller did not ask to commit;
  discarding them would lose it.
- **SQLite gets no Identity stores for this change.** An application on SQLite uses FR-013 (ADR-0226).
