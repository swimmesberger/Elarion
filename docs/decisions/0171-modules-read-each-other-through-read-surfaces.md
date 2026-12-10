---
type: Architecture Decision Record
title: "ADR-0171: Modules read each other through read surfaces"
description: "A module publishes the relations of its schema other modules may read and join in the application's one database ([ReadSurface]), the read half of its public API: read-only, without a version suffix, without authorization of its own; the rest of its schema is private. Read dependencies are derived from the schema-qualified names in a module's SQL text, order the modules and their migration streams, never the switches, and are recorded in the manifest for the host to check; [OptionalSource] makes a handler's reads of a module the application may not compose optional, behind a gate that answers not-found; the drift check becomes an error for a read of another module's surface; ELMOD020 to ELMOD027 ([assembly: ExternalSchema] for a schema no module owns), ELSQL043 to ELSQL045."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T22:00:00Z }
status: stable
---
# ADR-0171: Modules read each other through read surfaces

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0140](0140-the-module-model.md) (membership and derived module dependencies),
  [ADR-0143](0143-module-migration-streams.md) (a schema and a migration stream per module),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) and
  [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) (the schema snapshot and the drift
  check), [ADR-0153](0153-required-ports-and-extension-points.md) (required ports and extension points),
  [ADR-0163](0163-module-tooling.md) (the composition document), [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md)
  (the database enforces what this ADR lets the build check), [ADR-0025](0025-distributed-scheduler-coordination.md)
  (the scale tier), [spec 0039](../../specs/0039-module-read-surfaces.md)

## Context

A module that declares its schema owns its tables and migrates them in a stream of its own (ADR-0143), but every
module of an application lives in one database, on one connection. Most modules meet through operations, module
contracts and integration events. One kind of module cannot: a **composing module**, a statistics page or a report
that joins what several modules own, row by row, with grouping and ordering the database does well and C# does badly.
Before this ADR it had three ways, each wrong: read the owner's tables directly, which turned every private column
into a public one nobody knew about; ask each owner's contract for rows and join in memory, which is N+1 calls and no
join; or copy the rows into its own tables through integration events, which is eventual and duplicate storage inside
one database.

Nothing in the build knew that one module read another's tables. The reader's stream was not ordered after its
source's, so a view over another module's table failed on a fresh database whenever the names sorted the wrong way; a
write to another module's table through an updatable view passed silently; and a handler that read a module the host
might not compose could not be off when that module was absent.

The packaged modules concept left the question open (section 14 of [Packaged modules](../packaged-modules.md)).

## Decision

**A module publishes a read surface.** `[ReadSurface("schema.name", …)]` on the `[AppModule]` class, or
`[assembly: ReadSurface(…)]` in the module's contract assembly beside `[assembly: ModuleContracts]`, names the
relations of the module's schema that other modules may read and join: normally views, which the module's own
migrations create over its private tables. Every other relation of the schema is private: the module changes it as it
likes as long as its surface keeps its columns. A reader sees the surface through what it references, the contract
assembly for a packaged module; a reader of a typed row writes `[SqlRecord("billing.invoices")]`, or
`FromSchema = true` to take the row from the schema snapshot.

**The read surface is the read half of the module's public API.** Beside the operations, the module contract, the
integration events, and the required ports and extension points, it is held like one:

1. **Read-only.** A write goes through the owner's operations or contract. `ELMOD021` reports `INSERT INTO`,
   `UPDATE`, `DELETE FROM`, `MERGE INTO` and `TRUNCATE` against a relation of another module, published or not, because
   PostgreSQL's simple views are automatically updatable and the database would allow the write.
2. **No version suffix.** The surface is `billing.invoices`, never `billing.invoices_v1`. The owner changes the view
   in its migration, the readers adapt in the same change, and the application's build checks every reader against the
   new shape. This is the rule that holds for every contract inside one application: structured data flows over
   specified contracts, C# types or views, the build checks them, and no parallel versions exist. Within one
   application build every reader is known, so a version would only defer the check.
3. **No authorization of its own.** The handler that reads the surface is guarded by its own implicit permission; the
   view exposes data to modules, never to callers. A row-level rule stays in the reading handler, as it does for a
   module's own tables.

**Read dependencies are derived, never listed.** The build scans a module's SQL text lexically, anchored on keywords:
every C# string literal of its types (regular, verbatim, raw, the text parts of an interpolated string, a `+`
concatenation as one text), every `.sql` file the build hands the generators (the embedded migration scripts), placed by
its resource name as a stream places it, and the table of every `[SqlRecord]`. A schema-qualified name after `FROM`,
`JOIN`, `USING` or `REFERENCES` is a read; after `INSERT INTO`, `UPDATE`, `DELETE FROM`, `MERGE INTO` or `TRUNCATE` a
write. The scanner skips comments and string literals, folds unquoted identifiers to lower case and keeps quoted ones,
and reads `$tag$` bodies. A relation's owner is the module whose schema it is in. A module that reads another module's
relation has a **read dependency** on it:

- it orders the modules and their migration streams (`MigrationStream.DependsOn`), so a view over another module's
  surface is created after that surface; `MigrationStream.ReadSurface` carries the published relations;
- it describes the composition: `ElarionComposedModule.Reads`, `OptionalReads` and `ReadSurface`, and `reads`,
  `optionalReads` and `readSurface` in the composition document;
- it is **never** a switch dependency. The start check that refuses an enabled module whose dependency is switched off
  does not count it, because a switched-off module keeps its tables and the reader keeps reading them;
- a cycle of read dependencies is reported like a cycle of injected ones (`ELMOD009`).

Each assembly records its surface, its reads and its optional sources in its manifest
(`Elarion.Manifest.ReadSurface.v1`, `Elarion.Manifest.Reads.v1`, `Elarion.Manifest.OptionalSource.v1`), so the host's
build checks what a packaged module's own build could not see, the owner's whole surface among it.

**What the scan sees, and what guards the rest.** It reads text, not the statements the snapshot describes, so a
fixed-text statement the snapshot does not describe yet is counted. It does not see a name composed at run time, an
unqualified name that relies on `search_path`, a statement that reaches a relation by a keyword it does not anchor on
(`COPY`, a trigger body), C# outside any type (top-level statements), or a `.sql` resource embedded under a custom
`LogicalName`. On PostgreSQL the role per module of ADR-0172 is the guard for those: the database refuses the read. The
scan has false positives, which an author can rename away: a column written as `alias.column` after `FROM` inside
`EXTRACT(year FROM t.at)` reads as a relation when the alias equals a module's schema, and prose in a string literal
that looks like SQL counts. *Amended 2026-12-08:* a `FROM` in a function call's parentheses is no longer read, and
prose only when it starts like SQL; see the amendment under Diagnostics. *Amended by
[ADR-0182](0182-the-read-scan-resolves-a-name-without-a-schema-as-the-application-would.md):* a name without a schema
is resolved against the schema snapshot as the application's connection would resolve it (`ELMOD030` where several
schemas hold it), `COPY` and a trigger's table are reads and writes, and a name the code completes at run time is never
reported.

**Diagnostics.** All errors, category `Elarion.Modules`:

| Id | Reported |
| --- | --- |
| `ELMOD020` | A read of a relation another module does not publish, in the reader's build when it sees the owner's whole surface |
| `ELMOD021` | A write of a relation of another module, published or not |
| `ELMOD022` | A migration script of a module that names a relation of a module it reads only as an optional source |
| `ELMOD023` | An invalid read surface: not `schema.name`, outside the module's schema, listed twice, on a module without a schema, or on something that is no module or contract assembly |
| `ELMOD024` | In the host's build: a composed module reads a module the application does not compose, outside an `[OptionalSource]` handler naming it |
| `ELMOD025` | In the host's build: a referenced module's read of a private relation its own build could not check |
| `ELMOD026` | An invalid `[OptionalSource]`: not on a handler, a response that cannot carry a failure, its own module, no module |

The composition is fixed when the host builds, so "the host refuses to start without a required source" is realised
as `ELMOD024`, a build error of the host, not a start check.

*Amended 2026-12-08 (unknown schemas):* `ELMOD024` needs an owner, and an owner is known only from a module the build
sees: composed, referenced, or published on a referenced contract assembly. A packaged module that references nothing
of its source, as Statistics references nothing of Payroll, records the read without an owner, and a host that does
not compose the source knew no module of that schema either, so a required read of it built and failed at run time
with a missing relation. The host's build now reports such a read:

| Id | Reported |
| --- | --- |
| `ELMOD027` | In the host's build: a composed module names a relation, read or written, in code or a migration script, in a schema no module the application composes or references owns, and that is neither `public`, a system schema (`pg_catalog`, `information_schema`, `pg_*`) nor declared with `[assembly: ExternalSchema]` |

- **Only the host reports it.** A module's own build cannot tell the schema of a module it does not reference from one
  no module owns, and the manifest's reads without an owner exist for that reason; the host's build knows the whole
  composition.
- **A read in an `[OptionalSource]` handler's code is that source's read** while one of the handler's sources is not
  composed, or is composed without a schema: it is not reported, and the gate closes the handler. When every source
  the handler names is composed with a schema, the unknown schema cannot be one of them, and the read is reported. A
  migration script is never optional.
- **An error with an explicit escape**, not a warning: a warning lets the host build what fails at run time, and
  suppressing its id would silence every schema at once. `[assembly: ExternalSchema("cron", …)]` declares the schemas
  no module owns that modules may name, an extension's (`cron`, `partman`, `timescaledb_information`) or the
  application's own when it is not `public`; on the host, or on the module that relies on the schema, which carries
  it to every application that composes the module. Rejected: a warning; an MSBuild property listing the schemas,
  which a packaged module could not carry to its hosts; and listing well-known extension schemas in the generator,
  which would always be incomplete and would let a module's typo of one through.
- **The scan reads fewer false positives**, since a false positive is now an error for any word, not only a module's
  schema: a `FROM` inside a function call's parentheses (`EXTRACT(year FROM t.at)`, `TRIM(BOTH FROM t.name)`) names
  no relation, while one inside parentheses that open a query (`(SELECT …`, `(WITH …`) still does; and a C# string is
  SQL text only when it starts like a statement or a fragment of one (`SELECT`, `WITH`, `INSERT`, `UPDATE`, `DELETE`,
  `FROM`, `JOIN`, `CREATE`, …, after whitespace, comments, parentheses and computed values), so prose such as
  `"Loaded from settings.json"` is not read. A fragment that starts otherwise (a column list ending in `FROM x.y`) is
  not read either; on PostgreSQL the role per module of ADR-0172 still guards it.

**Optional sources.** `[OptionalSource("Payroll")]` on a handler makes its reads of that module optional. The
generated pipeline gets `OptionalSourceGateDecorator` at the feature gate's place, just inside visibility and
authorization: while the application does not compose the module the handler answers the generic not-found a closed
feature answers, so the response does not say which module is missing. The decision is made once, when the chain is
built, from the build's composition description; without a description it fails closed. A module that is composed but
switched off counts as composed, and the handler keeps reading its kept data. A composing module builds no database
objects of its own over an optional source (`ELMOD022`): its migration would fail on a database where the source never
existed. Views over required sources are allowed.

**A change of the surface breaks every reader's build.** The SQL generator's drift check covers a reader of another
module's surface like any reader: a view that is gone is `ELSQL021` or `ELSQL037`, a column gone or renamed `ELSQL022`,
`ELSQL037` (SQLSTATE 42703), `ELSQL038` or `CS1061` for a record from the schema, a changed type `ELSQL023`, `ELSQL039`
or `CS0029`. Where the check would switch itself off it becomes an error for such a reader, so a reader can never go
unchecked silently:

- `ELSQL043` (error): a fixed-text statement that reads another module's surface and that a current or unreadable
  PostgreSQL snapshot does not describe;
- `ELSQL044` (error): a record over another module's surface without a readable snapshot, or from the schema without
  any;
- `ELSQL045` (warning, once): a project without a snapshot that reads another module's surface. A packaged module
  points `ElarionSqlSchemaSnapshot` at the snapshot of an application that composes it, which is how its build is
  checked against the shape the application's migrations produce.

A stale snapshot stays the warning `ELSQL027`: the snapshot is written from a migrated database, which needs a build.
For the same reason the build `db snapshot` runs on sets `-p:ElarionSqlSnapshotBuild=true`, which turns `ELSQL043` and
`ELSQL044` back into `ELSQL041` and `ELSQL030`: without it, the build that has to describe a new statement would fail on
that statement.

**Composition changes between deployments.** An application's composition changes between deployments, never while it
runs. A module absent at t0, composed at t1, switched off or removed at t2 and composed again at t3 keeps its history
through all of it: switched off, its stream still runs and its tables stay (a customer moving between subscription
plans keeps its data); removed, its history is an orphaned stream that `db status` and `db migrate` report without
failing and `db drop-stream <schema> [--force]` drops deliberately (refused while a stream of the plan keeps its history
there, and outside Development without `--force`); composed again, it resumes from its recorded history. A database
whose history is ahead of the plan, a downgrade, is refused (`MigrationOptions.AheadOfPlan`, `AheadOfPlanPolicy.Deny` by
default, `Ignore` for the one deployment that moves a module out of the application's stream). Under a store per tenant
the commands take `--tenant`, `--all-tenants` and `--catalog`, as the other database commands do.

**The data engineering picture.** Module tables are owned, validated domain data; a read surface is a conformed layer
over them; a composing module is what a data platform calls the gold layer. The closer analogy is a data mesh's output
port rather than a medallion architecture: views are virtual, always current and read in the same transaction as the
reader's own rows, with no copy, and the module tables are validated domain data, not raw input. A composing module may
define views of its own over required sources; a materialized view refreshed by a scheduled job is a documented recipe
for a slow report, not framework machinery. Everything stays on the scale tier of ADR-0025: one database, one
connection pool.

## Consequences

- A composing module reads and joins other modules' data in one statement, in the reader's transaction, without a
  contract call per row and without a copy.
- What a module publishes for reading is declared in one place, and every other relation of its schema is private by
  default. A module that read another module's table before this ADR now fails to build (`ELMOD020`) until the owner
  publishes a relation: a breaking change for such applications, and the point of it.
- A migration stream that reads another module's surface runs after it on a fresh database, so a view over another
  module's view works without hand-ordering.
- The owner of a surface changes it in one change with its readers. A packaged module checks its reads against an
  application's snapshot; the application's build is the one that sees every reader.
- A handler that reads a module the application may not compose is off, not broken, in an application without it.
- The scan is lexical and has the gaps listed above. ADR-0172 closes them at run time on PostgreSQL; on SQLite the
  build-time checks are the only guard.
- PostgreSQL keeps no `NOT NULL` for a view's columns, so every view column is nullable to the snapshot: a record from
  the schema over a view gets nullable properties, and `ELSQL024` and `ELSQL040` never fire for a view. Describing a
  view's definition (`pg_get_viewdef`) through the statement description that `db snapshot` already runs, to carry the
  nullability of its source columns, is the proposed next step; it is not built.
  *Amended by [ADR-0178](0178-a-view-columns-nullability-is-derived-from-its-plan.md):* `db snapshot` derives each view
  column's nullability from the view's plan instead, and records a column the plan proves nothing about as not known;
  `ELSQL024` and `ELSQL040` fire for a column of a read surface that can be NULL, and a record from the schema over a
  view gets non-null properties where the view guarantees a value.

## Rejected alternatives

- **Versioned surfaces** (`billing.invoices_v1` beside `_v2`). Parallel views to maintain, readers never forced to
  move, drift hidden behind the old version. Inside one application build every reader is known and the build checks
  it, so the owner and its readers move together. Across separately deployed services a version is right; this is one
  database.
- **Records in the contract assembly as the surface.** A C# type describes a row, not a join, a filter or a grouping,
  and a reader would join in memory. A view is checked by the database itself, and the snapshot describes it.
- **Hand-listed read dependencies** (`[ReadsFrom("Billing")]`). A list goes stale the day a statement changes; the SQL
  text is the declaration, as the constructor is for injected dependencies (ADR-0140).
- **An EF Core `DbContext` per module with queries across contexts.** EF Core cannot join across contexts in one
  statement, and the SQL tier is the main path.
- **Copying data into the reader through integration events.** Eventual, duplicate storage, and a projection to keep
  correct, for data that is in the same database and the same transaction. It stays the right answer across services.
- **`security_invoker` views.** The view would run with the reader's rights, so every reader would need rights on the
  owner's private tables, which is what the surface exists to avoid (ADR-0172 grants the surface, not the tables).
- **Reading through module contracts only.** N+1 calls and no join for exactly the modules that need joins.
