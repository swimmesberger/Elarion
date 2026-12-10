---
type: Plan
title: "Plan 0010: key statements on the SQL tier"
description: "How spec 0010 is built: the three attributes, what the generator emits per keyed record, how the session's key statements find their statement text without reflection or boxing, how a conflict is told from a missing row, the test seams, and what was decided and changed while building it."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:55:00Z }
status: stable
---
# Plan 0010: key statements on the SQL tier

How [spec 0010](0010-sql-key-statements.md) is built. The decision and its rejected alternatives are in
[ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md). Built on 2026-12-06 as one
change; [What was built](#what-was-built) records the result and where it differs from the plan below.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlKeyAttribute`, `SqlGeneratedAttribute`, `SqlVersionAttribute`; `ISqlKeyedRecord<TSelf, TKey>` and `ISqlVersionedRecord<TSelf, TKey, TVersion>`; the shared generic `SqlKeyStatements` the generated methods call; `SqlAssignment<T>`; `InsertAsync` returns the row |
| `src/Elarion.Abstractions` | `ErrorCodes.ConcurrencyConflict` (`concurrency.conflict`), shared with spec 0011 |
| `src/Elarion.Sql.Generators` | the record model gains key, generated and version columns; the emitter gains the key type, `ByKey`, `Set`, the statement texts, their parameter binding and the per-record extension methods; diagnostics `ELSQL013` to `ELSQL015`, and `ELSQL011` for two more names |
| `src/Elarion.Sql.PostgreSql`, `src/Elarion.Sql.Sqlite` | nothing: `RETURNING` and `ON CONFLICT (…) DO UPDATE` read the same on both |
| `tests/Elarion.Tests` | generator tests, and the acceptance scenarios against PostgreSQL and SQLite |
| `tests/Elarion.Benchmarks` | find, update, partial update and delete by key against the hand-written statement |
| `samples/EdgeTelemetry` | a device registry on the key statements, the NativeAOT proof |

## What the generator emits for a keyed record

For `[SqlRecord("orders")] partial record Order` with `[SqlKey] Guid Id` and `[SqlVersion] int Version`:

- **A key type**, `OrderSqlKey`, a `readonly record struct` generated beside `OrderSqlMapper` with one field per
  key property, and `Order.ByKey(Guid id)` returning it. It is a struct, so a key costs no allocation, and it is
  not nested in the record, so that it reserves no further name there (a record may well have a property called
  `Key`).
- **Statement texts** as constants on the mapper, one per statement and shape:
  - `FindByKey`: `SELECT <all> FROM orders WHERE id = @id`
  - `UpdateByKeyAndVersion`: `UPDATE orders SET <assignable>, version = version + 1 WHERE id = @id AND version = @version RETURNING <all>`
  - `OverwriteByKey`, for a record without a version: `UPDATE countries SET <assignable> WHERE id = @id`, with
    `RETURNING <all>` when the record has a generated column
  - `DeleteByKey`: `DELETE FROM orders WHERE id = @id`; `DeleteByKeyAndVersion` adds `AND version = @version`
  - `Upsert`: the insert followed by `ON CONFLICT (id) DO UPDATE SET <assignable> = EXCLUDED.<assignable>
    RETURNING <all>`
  - `ExistsByKey`: `SELECT 1 FROM orders WHERE id = @id`, used on the failure path only
  - `PartialUpdatePrefix`, `PartialUpdateByKeySuffix`, `PartialUpdateByKeyAndVersionSuffix`: the parts around the
    assignments of a partial update
  - `InsertReturning` on `ISqlRecord<T>` when the record has a generated column; the `Insert` constant leaves
    generated columns out (`DEFAULT VALUES` when every column is generated)
- **Binding**: `BindInsertParameters`, `BindUpdateParameters`, `BindKey(cmd, in OrderSqlKey)` and
  `BindKeyAndVersion` on the mapper, typed and without boxing, in the way `BindParameters` binds a row.
- **`Order.Set`**, a nested static class with one method per assignable column (neither key, generated nor
  version) returning `SqlAssignment<Order>`.
- **`OrderSqlKeyStatements`**, a static class of extension methods on `ISqlSession` beside the record. Which
  methods it has depends on the record: see the table in the spec, and [Decisions](#decisions-taken-while-building).

A partial update has no constant text, since its columns vary. Its text is composed at the call from the prefix,
the assignments' column names, and the suffix (version increment and key predicate). The column names come from
the generated mapper only, selected by the assignment's column index, never from a caller's string.

## How a call finds the record's statement

Settled by building the first way, with the second's shared code behind it:

1. **Generated extension methods per record**, `FindAsync(this ISqlSession, OrderSqlKey, …)` and the others in
   `OrderSqlKeyStatements`. Overload resolution picks them by the key or row type, and FR-024, FR-025, FR-036 and
   FR-038 follow without an analyzer: the method does not exist for a record that may not have it.
2. **Each generated method is one line** that calls a generic helper of `SqlKeyStatements` with every type
   argument spelled out (`SqlKeyStatements.FindAsync<Order, OrderSqlKey>(session, key, OrderSqlMapper.FindByKey,
   ct)`). The helper reaches the mapper, the binders and the key of a row through the static abstract members of
   `ISqlKeyedRecord<TSelf, TKey>`, which the record implements explicitly, so nothing is added to its public
   surface. The key is passed as `TKey`, never as an interface, so it is not boxed, and the connection handling
   exists once instead of once per record.

## Telling a conflict from a missing row

Update and delete of a row check the affected count, or whether `RETURNING` produced a row. On zero, for a
versioned record, `ExistsByKey` runs on the same connection and transaction: a row means
`AppError.Conflict(code: ErrorCodes.ConcurrencyConflict)`, none means `AppError.NotFound`. A record without a
version (the overwrite) returns not found directly. The second round trip is on the failure path only (FR-035).

A find with an expected version needs no statement of its own: it is the find by key, and the version of the row
it returns is compared in code (`HasVersion`). One round trip tells a missing row from a changed one (FR-039).

## Decisions taken while building

- **Return types are `ValueTask`** with the pooling builder, like the rest of the session surface's hot paths.
  `InsertAsync` stays `Task<T>`, as it was `Task<int>`.
- **Results.** Find by key returns `T?` (`Nullable<T>` for a struct record); delete by key returns whether a row
  was deleted; the partial update by key returns whether the row existed. These forms check nothing, so a missing
  row is an answer, not an error. The forms that compare a version, and the overwrite, return `Result<T>` or
  `Result`.
- **Two overloads per partial update**: `params SqlAssignment<T>[]` for the call that reads well, and
  `IReadOnlyList<SqlAssignment<T>>` with a `CancellationToken`, since a `params` array cannot be followed by one.
- **An assignment names its column by index**, which the generated `Set` method fixes, and the generated
  `AssignableColumn(index)` turns into the column name. No string from the caller reaches the statement. An empty
  partial update, a default `SqlAssignment<T>` and a column assigned twice throw `ArgumentException` before any
  connection is opened: they are programming errors, not outcomes.
- **`ByKey` and `Set` are reserved on every record** (`ELSQL011`), keyed or not, so adding `[SqlKey]` to a record
  later never turns into a name clash.
- **A key or version error keeps the mapper.** `ELSQL013` to `ELSQL015` drop the key statements and nothing else,
  so the rest of the record's code still builds and the one error is what the developer sees.
- **A version is `int`, `long`, or any type with `[SqlGenerated]`.** `uint` became a supported column type; under
  `[UseElarionSql(Provider = SqlProvider.Npgsql)]` it binds as `xid`, which `xmin` needs (Npgsql cannot write a
  `uint` without a type). An `xmin` version therefore requires the Npgsql provider attribute.
- **No assignable column** (every column is key, generated or version): no `Set`, no partial update, no overwrite,
  and the upsert is `ON CONFLICT (key) DO NOTHING`, which returns the given row when it already existed.
- **Upsert returns the row as stored**, read back with `RETURNING`, so a generated column comes back from it too.
  It is not generated for a versioned record (FR-024) or a record whose key is generated, where there is no key to
  conflict on before the insert.
- **The conflict message** is "The record was changed by someone else. Reload it and try again.", the wording of
  spec 0011, so both tiers answer a stale row alike.
- **A record with `[SqlGenerated]` reads every insert back.** `InsertAsync` uses `InsertReturning` then, and the
  plain insert otherwise; `InsertManyAsync` keeps the plain insert and the affected count.

## What was built

All of the spec's functional requirements, with the deviations below.

- **Deviation: one change, not a stack.** The order of work below was built in one branch and one commit, with
  the spike folded in: the generated extension methods worked on the first attempt, and the benchmark settled the
  allocation question in their favour.
- **Deviation: the plan said `RETURNING` for an insert or update with a version.** Only the update by row of a
  versioned record reads back (the version changed); an insert with a numeric version and no generated column
  stores the row as given, so it returns it without a read.
- **Deviation: `ErrorCodes.ConcurrencyConflict` lives in `Elarion.Abstractions`**, which the plan expected not to
  touch. The constant was added here, as foreseen for the case that this spec is built before spec 0011.
- **Addition: the EdgeTelemetry sample** gained a device registry (`GetDevice`, `RegisterDevice`, `RenameDevice`)
  on the key statements, because the sample held no by-key SQL to rewrite. Its NativeAOT publish has no IL2xxx or
  IL3xxx warning, and its test checks the rename, the `409` with `concurrency.conflict` for a stale version and the
  `404` for a missing device.

The benchmark (Apple M4 Pro, .NET 11, PostgreSQL 17 in a container, 10 iterations) meets the gate: every key
statement is within noise of the hand-written interpolated statement and allocates less (find 0.70×, update by
row 0.73×, partial update 0.90×, delete 0.71×), because the statement text is a constant and the key is bound by
the generated binder.

## Order of work

1. **Spike**: emit the key type, `ByKey` and find by key for one record by hand-edited generator output; settle
   the open point above with the benchmark; check `xmin` reads as `uint` through the generated mapper. Revise this
   plan.
2. **Attributes, model and diagnostics** (FR-001, FR-008, FR-014, FR-026 to FR-029), generator tests first.
3. **Find, delete by key, and the overwrite of a record without a version** (FR-002, FR-003, FR-006, FR-007,
   FR-025, FR-030, FR-037). The update and delete by row come with the versions in step 5 (FR-004, FR-005,
   FR-036, FR-038).
4. **Generated columns and the insert's return type** (FR-015 to FR-017, FR-032).
5. **Versions**: numeric, then database-maintained with `xmin`, and the find with an expected version (FR-009
   to FR-013, FR-039).
6. **Upsert** (FR-023, FR-024).
7. **Partial update** (FR-018 to FR-022).
8. **Both providers, AOT and the benchmark gate** (FR-031, FR-033, FR-035), then the documentation.

## Tests

- **Generator tests** (`tests/Elarion.Tests/Generators/SqlKeyStatementsGeneratorTests.cs`): the emitted source for
  a record with a single key, a composite key, a generated key, a numeric version and an `xmin` version; one test
  per diagnostic; incrementality of the new model fields.
- **Acceptance tests** (`tests/Elarion.Tests/Sql/SqlKeyStatementsTests.cs`, run by `PostgreSqlKeyStatementsTests`
  in a container and `SqliteKeyStatementsTests` on a file database): one test per scenario of the spec. The
  lost-update scenario of SC-002 runs eight concurrent updates from one read and counts one success and seven
  conflicts, with a local helper until the concurrent test call of [Concurrency control](../docs/concurrency.md),
  section 4.9, exists. The `xmin` scenarios run on PostgreSQL only.
- **A build that must fail** (FR-024, FR-025, FR-036, FR-038, the assignment of a key, generated or version
  column): compiled in the generator tests and asserted on the compiler's error at the call.
- **AOT**: the EdgeTelemetry device registry; its publish stays free of warnings.
- **Benchmark** (`tests/Elarion.Benchmarks/SqlMapping/PostgreSqlSqlKeyStatementBenchmarks.cs`): find, update,
  partial update and delete by key, generated against hand-written, with allocations. The gate is that the
  generated call allocates no more than the hand-written one and is within noise in time.

## Documentation with the code

- `docs/capabilities/sql-mapping.mdx`: the section "Rows by key", the table of generated members,
  `InsertAsync`'s return value, the benchmark, and the non-goals sentence.
- `docs/reference/`: the three attributes, the three diagnostics and the wider `ELSQL011`.
- `.github/instructions/framework.instructions.md`: the sentence of ADR-0137 beside "not an ORM".
- `.agents/skills/elarion/SKILL.md`: key statements as the way to load and save a row on the SQL tier.
- `CHANGELOG.md`: the additions, and `InsertAsync`'s return type as a breaking change.
- `GLOSSARY.md`: key statement, row version, overwrite, assignment.

## Relies on

- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md), accepted with this change.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md) for the generator's conventions and the benchmark
  gate, and [ADR-0006](../docs/decisions/0006-incremental-source-generator-conventions.md) for incrementality.
