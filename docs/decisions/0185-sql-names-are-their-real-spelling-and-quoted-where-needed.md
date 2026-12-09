---
type: Architecture Decision Record
title: "ADR-0185: SQL names are their real spelling and quoted where needed"
description: "A table, schema or column name in [SqlRecord] and [SqlColumn] is the identifier's real spelling; the generator quotes it in every statement unless it is a lower-case regular identifier and no keyword, matches it against the snapshot exactly and then by the one name that differs only in case (adopting the snapshot's spelling), maps an unnamed property of a record shaped by the snapshot by exact, case-insensitive and snake_case name, and derives a parameter name from it by replacing what a parameter cannot hold."
status: stable
---
# ADR-0185: SQL names are their real spelling and quoted where needed

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the snapshot),
  [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) (described statements, column tokens),
  [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md) (the read scan),
  [ADR-0176](0176-a-row-record-is-written-from-its-statement-s-description.md) (records from the snapshot)

## Context

The generated SQL tier wrote every table, schema and column name into its statements as written. PostgreSQL folds an
unquoted name to lower case, so a schema whose names are not lower case is reachable only through quoted names. That
is every schema EF Core creates on Npgsql with its default naming (`"WorkspaceMembers"`, `"UserId"`), and any schema
that uses a reserved word (`"order"`, `"user"`) or a character outside `[a-z0-9_$]` as a name. For such a schema every
generated statement failed: `SELECT UserId FROM WorkspaceMembers` reads `userid` from `workspacemembers`. An
application that shares a database with an EF Core model could not use the SQL tier on those tables at all.

Two things had to be decided: what a name in an attribute means, and how the generator compares it with the names the
schema snapshot records.

## Decision

1. **A name in an attribute is the identifier's real spelling.** `[SqlRecord("WorkspaceMembers")]` and
   `[SqlColumn("UserId")]` name the table and column whose catalog name is `WorkspaceMembers` and `UserId`. A name
   given already quoted (`"\"WorkspaceMembers\""`) is the same name: the generator unquotes it and undoubles `""`. A
   schema-qualified name is split at the dots outside quotes, and each part is a name of its own
   (`Billing.Invoices` is the table `Invoices` in the schema `Billing`).
2. **The generator quotes a name where it must.** A name that matches `[a-z_][a-z0-9_$]*` and is not a reserved word
   of PostgreSQL (its reserved keywords and those that cannot be a type or function name) is written bare; any other
   name is written in double quotes with an embedded `"` doubled. Each part of a qualified name is quoted on its own
   (`billing."Invoices"`). Every generated text uses the written form: the key statements, the writes of many rows,
   the copy, `Select`, `Table`, the mapper's column constants and the column tokens (`T.SqlColumns.X`), so a hand-written
   statement built from tokens quotes the same way. The same rule holds on SQLite, which accepts the same quoting. A
   lower-case schema of regular names therefore produces byte-identical SQL to what it did before.
3. **The reader reads a column by its real spelling.** `GetOrdinal` gets the unquoted name, which is what a data reader
   reports.
4. **The snapshot is matched by real spelling, with one case-only fallback.** A table, schema or column name is first
   looked up exactly. When no name matches exactly and exactly one name differs only in case, that is the name, and
   the generator adopts the snapshot's spelling for the SQL it writes (the table's, each column's, the archive
   table's). Two names that differ only in case, with neither exact, match nothing. Without a snapshot the written
   spelling is used as it is.
5. **A record shaped by the snapshot maps an unnamed property by its name.** In a `FromSchema` or `FromStatement`
   record, a declared property without `[SqlColumn]` maps to the column of the same name, else the one column whose
   name differs only in case, else the column named by the property's snake_case, exactly and then without case. A
   property that matches several columns alike at the first level that matches at all is the error `ELSQL065`; it
   names the columns, and `[SqlColumn]` settles it. Two properties that end on one column are `ELSQL002`, as before.
6. **A parameter name is derived from the real spelling.** The parameter of a column is its real name with every
   character that is not a letter, a digit or `_` replaced by `_` (`"Unit Price"` binds `@Unit_Price`); a plain name
   is its own parameter name, as before. The runtime partial update and the archive insert apply the same rule to the
   column text they get.
7. **The read scan and the statement description keep quoted names.** The scanner already keeps a quoted name's case
   and folds an unquoted one; a quoted relation in a statement or read surface is compared with the snapshot as in 4.

## Consequences

- A table EF Core created on Npgsql is usable with the SQL tier: key statements, writes of many rows, the copy, pages,
  tokens, and records from the snapshot all reach it.
- A mixed-case name in an attribute that relied on folding (`[SqlRecord("Orders")]` over the table `orders`) now
  names the table `Orders`. With a snapshot, the case-only fallback still finds `orders` and adopts that spelling, so
  the generated SQL does not change. Without one, the statement quotes `"Orders"` and fails where it used to work; the
  fix is to write the real spelling. This is the one behavior change for existing code.
- Plain records (not shaped by the snapshot) keep their convention: a property without `[SqlColumn]` maps to its
  snake_case name, whether a snapshot is present or not. The mapping of a record therefore never depends on whether
  the snapshot is there.
- The mapper's column constants (`TSqlMapper.Columns.X`) are now the SQL text of a column, quoted where needed, as the tokens are. Code that
  passed them to `GetOrdinal` for a quoted column must use the real name.

## Rejected alternatives

- **Fold an unquoted name in an attribute as PostgreSQL would.** It would keep `[SqlRecord("Orders")]` meaning
  `orders`, but leave no way to name `Orders` other than quoting inside a C# string, and every EF Core model would have
  to be written that way. The attribute is not SQL text; its name is a name.
- **Always quote.** Simpler, but every generated statement of every existing record would change, statements in logs
  and snapshots would stop reading like hand-written SQL, and a lower-case schema would gain nothing.
- **Map unnamed properties by name for every record when a snapshot is present.** A record's mapping would then
  change when a snapshot appears or disappears; plain records keep their snake_case convention, and records shaped by
  the snapshot, whose columns come from it anyway, match by name.
- **Match the snapshot without case always.** Two columns that differ only in case (`CODE` and `code`) are legal in
  PostgreSQL; an exact match must win, and an ambiguous one must not be guessed.
