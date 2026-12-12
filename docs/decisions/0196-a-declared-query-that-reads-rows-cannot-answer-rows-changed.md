---
type: Architecture Decision Record
title: "ADR-0196: A declared query that reads rows cannot answer the rows changed"
description: "A declared query whose method answers int counts the rows its statement changes; when its SQL is a statement that reads rows (SELECT, VALUES, TABLE, or WITH … SELECT), the provider answers -1, so the build fails with ELSQL074, decided from the SQL's main verb by the generator's lexer, and points to a record answer or ExecuteScalarAsync<T>. A scalar answer form, an int that changes meaning with the verb, a check against the schema snapshot's description and a warning are rejected."
status: deprecated
superseded_by: 0197
---
# ADR-0196: A declared query that reads rows cannot answer the rows changed

> Superseded by [ADR-0197](0197-a-declared-query-s-answer-follows-what-its-statement-returns.md): a declared query's
> answer follows what its statement returns, so an `int` over a `SELECT` answers the value selected.

- Status: Superseded by [ADR-0197](0197-a-declared-query-s-answer-follows-what-its-statement-returns.md)
- Date: 2026-12-12
- Related: [ADR-0194](0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md) (declared queries, their
  answers and `ELSQL069`–`ELSQL071`), [ADR-0159](0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)
  (the descriptions), [spec 0043](../../specs/0043-sql-declared-queries.md) (FR-009, FR-021)

## Context

A declared query (ADR-0194) answers a list of a SQL record, one record or `null`, or `int`, the number of rows its
statement changed. The body the generator writes for `int` runs the command with `ExecuteNonQueryAsync`. For a
statement that reads rows and changes none, ADO.NET answers -1: Npgsql and Microsoft.Data.Sqlite both do.

A developer who wants one value reaches for `int`:

```csharp
[SqlQuery("SELECT coalesce(sum(minutes), 0)::integer FROM unbilled_time WHERE client_id = @clientId")]
private static partial Task<int> MinutesOfAsync(ISqlStatementSession db, Guid clientId, CancellationToken ct);
```

It builds, it runs, and it answers -1 on every call. A sample written against the framework hit exactly this. Nothing
said that `int` meant the rows changed: spec 0043 left a scalar answer out of scope, and the method is valid by every
rule the generator checks. ADR-0194's own principle is that a method the generator cannot honor is a build error,
never a run-time surprise; this one it can write, but never as the author meant it.

## Decision

1. **`int` keeps its meaning: the rows changed.** No scalar answer is added to declared queries now.
2. **A declared query that answers `int` and whose SQL reads rows is `ELSQL074`, an error.** The message names the
   method and the verb, and says what to write instead: `List<T>` or `T?` of a `[SqlRecord]`, or one value read with
   `ExecuteScalarAsync<T>` on the session. No body is written, as for `ELSQL069`–`ELSQL071`.
3. **The SQL's main verb decides, read by the generator's lexer.** The pass that already numbers the placeholders,
   skipping strings, quoted names, comments and dollar quotes by the rules it shares with the run-time rewrite
   (ADR-0193), also reads the main statement's verb: its first keyword, parentheses before it being a parenthesised
   query, or after `WITH` the first verb outside the common table expressions' parentheses. `SELECT`, `VALUES` and
   `TABLE` read rows. `INSERT`, `UPDATE`, `DELETE`, `MERGE` and SQLite's `REPLACE` change rows, with or without
   `RETURNING`, and every other statement is left alone.

## Consequences

- The trap is closed at the declaration, in every project, with or without a schema snapshot or a database, on
  PostgreSQL and on SQLite.
- A data-modifying statement with `RETURNING` and an `int` answer is not reported: the provider counts its rows
  correctly, so the answer is the one the type promises.
- A `SELECT` run for its side effect only (`SELECT pg_advisory_xact_lock(@key)`) cannot be declared with `int`. It
  stays an interpolated statement (`db.ExecuteAsync($"SELECT pg_advisory_xact_lock({key})")`). Lowering the rule in
  `.editorconfig` does not help: like `ELSQL069`–`ELSQL071`, the generator writes no body for a method with an error by
  the descriptor's severity, so the build still fails on the unimplemented partial method.
- Reading one value stays the interpolated `ExecuteScalarAsync<T>`, which builds its text per call, or a one-column
  record, which reads at the declared query's cost. A scalar answer on declared queries is still open (below).
- A statement whose verb the lexer does not recognise as reading rows (`SHOW`, `EXPLAIN`, `CALL`) is not reported;
  none of them is a plausible count. `SELECT … INTO new_table` is reported although it creates a table; PostgreSQL
  recommends `CREATE TABLE … AS` for that, which is not.

## Rejected alternatives

- **A scalar answer for declared queries (`Task<long>`, `Task<decimal?>`, `Task<Guid>` of the first column of the
  first row).** It is the more useful feature, and may come, but `int` is already taken by the rows changed, and the
  case that bit is exactly `int`. Every way of telling the two apart adds a public form that needs its own spec: a
  wrapper type, an attribute property, or a meaning that follows the SQL (next). Closing the trap does not wait for
  that design, and the error stays correct after it: whatever form a scalar takes, `int` over a `SELECT` must not
  silently answer -1. Revisable once a scalar form is specified.
- **`int` means one value when the SQL reads rows, and the rows changed otherwise.** It would make the sample's
  method work as written, but the answer's meaning would hang on the SQL, not the signature, and
  `INSERT … RETURNING id` with `Task<int>` would be ambiguous between the id and the count.
- **Deciding from the schema snapshot's description (a statement that has result columns reads rows).** The
  generator has the descriptions, but only on PostgreSQL, only after `db snapshot`, and only while the snapshot is
  current; a statement that changes rows with `RETURNING` has columns too and counts correctly. The verb is known in
  every build and is the property that decides what `ExecuteNonQueryAsync` answers.
- **A warning.** The method answers -1 on every call, which no author means; a warning in a long build log is how the
  sample shipped the bug. The rare `SELECT` run for its effect has the interpolated statement.
- **Running the command with `ExecuteScalarAsync` for `int` over a `SELECT`.** The same change of meaning as the
  verb-dependent `int`, hidden in the body.
