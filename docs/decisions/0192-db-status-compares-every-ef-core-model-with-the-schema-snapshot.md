---
type: Architecture Decision Record
title: "ADR-0192: db status compares every EF Core model with the schema snapshot"
description: "After some tables moved to the SQL tier, the drift check also compares each registered EF Core context's design-time model with the schema snapshot, which is the database's truth: db status fails on a difference, db snapshot reports it against the snapshot it wrote, and EntityFrameworkSchemaDrift.Compare does it in a test. It compares the tables both describe (columns by real spelling, types by the catalog's name without modifiers, nullability, primary key, the unique keys the model declares); a table only one side knows is a note. The EF half is the seam IModelSchemaDescriber, registered by Elarion.Migrations.EntityFrameworkCore."
status: stable
---
# ADR-0192: db status compares every EF Core model with the schema snapshot

- Status: Accepted (implemented 2026-12-10)
- Date: 2026-12-10
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot, the
  drift check, `db status`), [ADR-0188](0188-a-schema-ensurecreated-made-starts-a-stream-from-its-create-script.md) (the
  create script, the seam `IModelScriptGenerator`),
  [ADR-0185](0185-sql-names-are-their-real-spelling-and-quoted-where-needed.md) (names and their spelling),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (EF contexts on the SQL session),
  [spec 0023](../../specs/0023-sql-schema-workflow.md)

## Context

An EF Core application moves to the SQL tier one table at a time: its schema becomes a migration stream (ADR-0188), the
scripts become the truth, and the schema snapshot describes every table. The tables not yet moved are still read and
written through the EF Core context. For them the schema has two descriptions, the scripts (and the snapshot written from
them) and the EF model, and nothing compared the two. A second trial move found the gap the
[SQL tier page](../sql-tier.md) (2.6) had named: a script that renames a column and a model that did not follow, or a
model changed without a script, fail only when a query runs. The drift check of ADR-0150 compares records and a live
database with the snapshot; it did not know an EF model.

Three questions: where the check runs, what it compares, and what it does with a table only one side knows.

## Decision

1. **`db status` runs it, and fails on a difference.** It is part of the drift check: for every EF Core context the
   application registers (`AddElarionDbContext`, `AddDbContext`), the design-time model's tables are compared with the
   snapshot, once the snapshot is current, and each difference is a `model` line and counts like `drift`. No database
   is asked, so the comparison holds whatever is pending. `db status` is what a pipeline runs already (ADR-0150), so CI
   catches the drift without a new step. `db snapshot` runs the same comparison against the snapshot it just wrote and
   reports the lines, with exit code 0: the snapshot is written either way, because it is the database's truth and the
   model is what follows it. A test calls `EntityFrameworkSchemaDrift.Compare(context, snapshot)` of
   `Elarion.Migrations.EntityFrameworkCore`; `SchemaDrift.CompareModel` compares a described model.
2. **The snapshot is the truth, the model is compared with it.** For each table both describe: a column one side lacks
   (both directions, so a renamed column is two lines), a column or table the model spells otherwise, the type, the
   nullability, the primary key, and a unique key the model declares (an alternate key, a unique index without a filter)
   that the database lacks. A unique key the database has beyond the model refuses nothing the model writes and is not
   reported. Views are not compared as EF Core maps them; a model table that is a view in the snapshot is compared for
   columns and types only, as the drift check treats views.

   *Amended 2026-12-28:* of a table the model excludes from its migrations, only the columns the model maps are compared.
   [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) lets an entity that refers to a user map the
   accounts' table itself, and the accounts are the stores' table: a context maps the key and perhaps a name, and `db status`
   failed with a line for each other column. The exclusion is how EF Core says that somebody else keeps the table. A column
   that is mapped and missing, or of another type, is still a difference. Rejected: map every column of such a table, which a
   new column of the framework's own stream would then break.
3. **Names by their real spelling** (ADR-0185): exactly, then the one name that differs only in case. On PostgreSQL such
   a match is itself a difference, because EF Core quotes every name and so reads a table or column that does not exist;
   SQLite compares names without case, quoted or not. A model's table without a schema resolves against the model's
   default schema, then the snapshot's.
4. **Types by the catalog's name, without modifiers.** The snapshot records PostgreSQL's internal type name
   (`int4`, `varchar`, `timestamptz`, `_text`) and no length or precision. The describer turns EF Core's store type into
   that name (`character varying(200)` is `varchar`, `integer[]` is `_int4`, an enum type loses its schema), and the
   comparison drops modifiers on both sides. On SQLite the declared type is compared in upper case. A length or a
   precision is therefore not compared.
5. **A table only one side knows is a note, not a difference.** The SQL tier's own tables are in the snapshot alone,
   and a context of another database knows none of its tables. A model table the snapshot lacks is listed as a `note`
   naming it; a context none of whose tables is in the snapshot gets one `note` and is not compared. A context whose
   provider is not the snapshot's is not compared either, with a note.

   *Amended 2026-12-10:* a trial move found that only the model's side was noted, though the page said a table only
   one side knows is a note. The snapshot's side is now noted too: after the contexts, one `note` names the snapshot's
   tables that no context maps, but only those in a stream and schema that hold a table a context was compared with.
   Every table the snapshot has would name the framework's stores (their own streams) and the schemas of other
   modules, which no context is about; the tables beside a compared one are the SQL tier's own tables of the same part
   of the schema, and a table a context stopped mapping by mistake, which a reader should see. Views are left out, as
   EF Core does not map them for comparison. It stays a note: the SQL tier's tables live only in the snapshot on
   purpose. Rejected: a note per context, which names a table another context maps. A context that matches now says
   so in one line with the number of tables compared, so the output shows that the comparison ran.
6. **The EF half is a seam.** `IModelSchemaDescriber` in `Elarion.Migrations` describes a registered model as a
   `SchemaSnapshot` in the spelling of its provider; `Elarion.Migrations.EntityFrameworkCore` implements it for
   `DbContext` over `IDesignTimeModel` and the relational model, and registers it with the create script generator in
   `AddEntityFrameworkCreateScripts()`, which its package defaults call. The commands find the models as they find the
   context of `--from-dbcontext`: among the service types of the registrations, resolved from a scope, the connection
   never opened. A context that cannot be built is a note.

## Consequences

- An application in the middle of a move gets a failing `db status` the moment the scripts and the EF model disagree,
  in the pipeline it already has, before any query runs.
- A context that maps tables the plan does not create (another database, tables `EnsureCreated` still makes) is noted,
  not failed; a model table missing from a stream that does create the others is a note too, which a reader of the
  output has to take seriously.
- Lengths, precisions, defaults, foreign keys and non-unique indexes are not compared, because the snapshot does not
  record them (ADR-0150).
- The registration method keeps its name, `AddEntityFrameworkCreateScripts()`, though it now registers the describer
  too; a host that composes with `builder.AddElarion(…)` never calls it.

## Rejected alternatives

- **A command of its own (`db check`).** A second command a pipeline must learn to run; the comparison needs nothing
  `db status` does not have, and the drift check is where a reader looks for the schema's disagreements.
- **Only in `db snapshot`.** A developer runs it after writing a script, which is when a model that did not follow is
  noticed; but a model changed without a script is noticed only in a pipeline, which runs `db status`.
- **Fail `db snapshot` on a difference.** The snapshot would not be written until the model follows, but the model
  follows the snapshot: the build's records and the next `db status` need the new snapshot first.
- **A table only one side knows as a difference.** Every table the SQL tier owns would fail the check, and every context
  of a second database; a list of exceptions to configure is the cost this avoids. Reporting nothing at all was rejected
  too: a model table the plan does not create is worth a line.
- **Create the model's tables on a second throwaway database and compare two descriptions.** Exact types for free, but it
  needs a database for a check that otherwise needs none, would run only in `db snapshot`, and fails on a model whose
  tables reference tables outside it.
- **A test helper in `Elarion.Testing.Sql`.** That package does not reference EF Core; the helper lives with the
  describer in `Elarion.Migrations.EntityFrameworkCore`, which an application on EF Core references already.
