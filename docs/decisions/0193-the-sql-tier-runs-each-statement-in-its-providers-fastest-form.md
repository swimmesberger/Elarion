---
type: Architecture Decision Record
title: "ADR-0193: The SQL tier runs each statement in its provider's fastest form"
description: "The SQL tier sends each statement the way its provider runs it with the least work: on PostgreSQL the statements a connection runs often are prepared on the server (Max Auto Prepare=64 unless the connection string says) and its commands run with positional parameters, which Npgsql sends without parsing (an interpolated statement numbers its own, a composed command is rewritten once per text), bound in the order of their placeholders and with a null typed as its column; on SQLite parameter names carry their @; on both, the rows of the tier's own statements are read by position. The texts stay named where they are written, and a command that cannot be rewritten exactly stays named."
status: draft
---
# ADR-0193: The SQL tier runs each statement in its provider's fastest form

- Status: Proposed
- Date: 2026-12-11
- Related: [ADR-0058](0058-aot-sql-row-mapping.md) (the generated row mapper),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (the key statements),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (the tenant filter the tier adds to a statement),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (one PostgreSQL, ten nodes)

## Context

The SQL tier's statements are a small fixed set per record, plus the interpolated statements an application writes.
Until now they ran the same way on every provider: named parameters (`@customer_name`, bare names on the parameter
objects), rows read through `GetOrdinal` by name, no preparation. Each provider does avoidable work per execution for
that form. Measured on one machine (Apple Silicon, .NET 11, Npgsql 10.0.3, Microsoft.Data.Sqlite 11.0.0, PostgreSQL 18
in a container; a read by key of a seven-column row and a seven-column insert, each on a new command, as the tier
runs them):

| Provider | Work per execution | Avoided by | Measured gain |
| --- | --- | --- | --- |
| PostgreSQL (server) | parse and plan the statement | preparing it (`Max Auto Prepare`) | 30–70 µs per read by key |
| Npgsql | parse the text and rewrite `@name` to `$n` (it skips both when every parameter is unnamed) | positional parameters | 300 B per read, 880 B per insert |
| Microsoft.Data.Sqlite | look a bare parameter name up, then again with each prefix it knows (a string and UTF-8 bytes each) | the name with its `@` | 190 B per read, 1.2 KB per insert |
| Microsoft.Data.Sqlite | a dictionary of the result's column names for `GetOrdinal` | reading by position | part of 0.4–3 KB per request of the end-to-end web benchmark |
| Npgsql | strip a prefix from a parameter name | the bare name | 32 B per parameter |

The rows say the fastest form differs by provider: the `@` SQLite wants costs Npgsql, and the `$n` PostgreSQL wants
SQLite does not support (Microsoft.Data.Sqlite requires a name on every parameter).

## Decision

The tier runs each statement in its provider's fastest form, and keeps the named form everywhere it is written and read.

1. **PostgreSQL prepares the statements a connection runs often.** `AddElarionPostgreSql` sets Npgsql's
   `Max Auto Prepare=64` unless the connection string sets `Max Auto Prepare` itself; Npgsql prepares a statement after
   its fifth execution on a connection (`Auto Prepare Min Usages`) and evicts the least used. A data source the host
   builds itself keeps its own setting.
2. **PostgreSQL commands are positional.** An interpolated statement the tier runs as it is (`QueryAsync`,
   `ExecuteAsync` and the others over a `SqlStatement`) numbers its own values, so it is bound as `$1`, `$2` with
   unnamed parameters directly, without a lookup. Every other command the tier built is rewritten right before it
   executes (`SqlCommandExecution`): `SqlPositionalParameters` turns its `@name` placeholders into `$n`, numbered by
   first appearance, and unnames the parameters. The rewrite of a text is computed once and cached under its named and
   its positional text, so an execution costs one lookup; a full cache (4,096 entries) starts over instead of leaving
   later texts named. It sees the command whole, with what was composed at run time: the tenant filter and stamp, a
   row lock, a partial update. A command that cannot be rewritten exactly stays named and Npgsql binds it as before: a
   parameter already unnamed, two of one name, a placeholder no parameter has while a parameter of that name is bound,
   no placeholder at all, a text that numbers its own placeholders, or more than one statement; only the last two are
   held against the text, the others against that command. A parameter the text never names is dropped, as Npgsql
   ignores it. A name in a string, a quoted identifier, a dollar-quoted body or a comment, or an `@` that is an
   operator, stays as written.
3. **The parameters are bound in the order of their placeholders.** A generated binder adds its parameters in the
   order its statement names them, and the tenant predicate ends every `WHERE` clause by key, after the version, since
   the stamp binds the tenant last; a row's tenant column, which the stamp only checks, comes after the others and is
   dropped. The rewrite then only unnames the parameters; it reorders them (one pooled array, the collection cleared
   and refilled) only for a command composed in another order, such as hand-written SQL.
4. **A null is typed as its column.** Npgsql matches a prepared statement by the types of its parameters and sends an
   untyped null as of no type, so a statement prepared for a value ran unprepared for every null, and the other way
   round. A generated binder declares the `DbType` of a null column whose `DbType` Npgsql maps to the type it infers
   for the column's values (`Guid`, `string`, the integers, `bool`, `decimal`, `double`, `float`, `DateTimeOffset`,
   `DateOnly`, `TimeOnly`, `byte[]`, and enums and converted values stored as one of them); a `DateTime`, whose type
   depends on its kind, stays untyped.
5. **SQLite parameter names carry their `@`.** The generated binders and `SqlStatement` name a parameter `@name` on a
   Microsoft.Data.Sqlite command (`SqlParameterPrefix`, decided per command); a mapper generated for PostgreSQL
   (`[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]`) emits bare names without asking.
6. **The tier reads its own statements by position.** Every `SELECT` list and `RETURNING` clause the generator writes
   lists the record's columns in declaration order, so the key statements and the insert read their rows through
   `ISqlRowMapper<T>.ReadInColumnOrder`; hand-written SQL keeps reading by name.

The texts stay named: the generated constants, `SqlStatement.Text` and `ApplyTo`, what `ISqlCommandListener`s observe
(a statement run positionally is shown to them named first), and every
binder an application calls for its own SQL (`BindParameters`, `Columns.AllParameters`). New tier code executes
through `SqlCommandExecution`; a new provider brings the same table: what its driver does per execution, and the form
that avoids it.

## Consequences

- On PostgreSQL the server stops parsing and planning the hot statements, and Npgsql stops parsing their text. Npgsql's
  own command log shows the statement as sent, with `$n`.
- A pooler in transaction mode between the nodes and the server must keep prepared statements (PgBouncer 1.21 or later
  with `max_prepared_statements` above 0); behind one that cannot, the connection string says `Max Auto Prepare=0`.
- A prepared statement belongs to a connection; a schema change that alters a column a prepared statement returns
  fails that statement once on each connection that holds it. Migrations run before the application serves.
- Commands an application builds and executes itself are untouched: the rewrite runs only where the tier executes.
- The rewrite is a small lexer over PostgreSQL's lexical rules for strings (`'…'`, `E'…'`), quoted identifiers,
  dollar quotes and nested comments. A rule it gets wrong leaves a placeholder named, and Npgsql then fails the
  command with a mixed-parameters error instead of binding a wrong value; the tests pin each rule.

## Rejected alternatives

- **Generating `$n` texts and positional binders per statement, now.** The tier composes texts at run time (the tenant
  filter, row locks, partial updates), and Npgsql rejects a command that mixes named and positional parameters, so
  every composing site must append at the position the generated text expects. That is solvable: the binder can take
  the tenant stamp and the variants can be enumerated per record (tenant or system scope, lock mode), which makes the
  run-time lookup unnecessary. It changes the generated surface of every record and is a design of its own: statement
  shapes with both forms, a provider driver, interceptors for interpolated statements. Until then the rewrite at
  execution covers every composed command in one place for the cost of a lookup, and the binders' order and typed
  nulls already give it what a generated positional statement would send.
- **Turning Npgsql's SQL rewriting off (`Npgsql.EnableSqlRewriting = false`).** It is process-wide: every named
  parameter in the application, EF Core's included, would stop working.
- **`NpgsqlBatch` with one command.** It skips the parse of a parameterless text, but measured no gain over a
  positional command.
- **Positional `?` on SQLite.** Microsoft.Data.Sqlite requires a name on every parameter.
- **A larger `Max Auto Prepare`, or `Prepare()` on every command.** A prepared statement holds a plan in each server
  backend; with the minimum of five executions only the hot statements are prepared, and 64 holds them without a plan
  for every statement a connection ever ran.

Not decided here: reusing a prepared Microsoft.Data.Sqlite command across requests (4.9 → 1.8 µs and 540 B less per read
in the same measurement). A connection's prepared statements end when it closes at the end of each request, so it
needs the tier to keep open connections and a command cache per connection; that is a change of its own.
