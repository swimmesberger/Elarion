---
type: Plan
title: "Plan 0010: key statements on the SQL tier"
description: "How spec 0010 is built: the three attributes, what the generator emits per keyed record, how the session's key statements find their statement text without reflection or boxing, how a conflict is told from a missing row, and the test seams."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:55:00Z }
status: draft
---
# Plan 0010: key statements on the SQL tier

How [spec 0010](0010-sql-key-statements.md) is built. The decision and its rejected alternatives are in
[ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md). Nothing here is built; the
plan is revised when the spike in step 1 has run.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlKeyAttribute`, `SqlGeneratedAttribute`, `SqlVersionAttribute`; the key statements in `SqlSessionExtensions` and `SqlWriteExtensions`; `SqlAssignment<T>`; the error for a conflict; `InsertAsync` returns the row |
| `src/Elarion.Sql.Generators` | the record model gains key, generated and version columns; the emitter gains the key type, `ByKey`, `Set`, the statement texts and their parameter binding; diagnostics `ELSQL013` to `ELSQL015`, and `ELSQL011` for two more names |
| `src/Elarion.Sql.PostgreSql`, `src/Elarion.Sql.Sqlite` | nothing expected: `RETURNING` and `ON CONFLICT (…) DO UPDATE` read the same on both. If the spike finds a difference, it becomes a provider seam and this plan says so |
| `tests/Elarion.Tests` | generator tests, and the acceptance scenarios against PostgreSQL and SQLite |
| `tests/Elarion.Benchmarks` | find, update and delete by key against the hand-written statement |

`Elarion.Abstractions` is not touched: `Result<T>`, `Result` and `AppError` exist, and `Elarion.Sql` references
them already.

## What the generator emits for a keyed record

For `[SqlRecord("orders")] partial record Order` with `[SqlKey] Guid Id` and `[SqlVersion] int Version`:

- **A key type**, `OrderSqlKey`, generated beside `OrderSqlMapper` and holding one field per key property, and
  `Order.ByKey(Guid id)` returning it. It is a struct, so a key costs no allocation, and it is not nested in the
  record, so that it reserves no further name there (a record may well have a property called `Key`).
- **Statement texts** as constants on the mapper, one per statement and shape:
  - find: `SELECT <all> FROM orders WHERE id = @id`
  - update: `UPDATE orders SET <non-key, non-generated>, version = version + 1 WHERE id = @id AND version = @version`
  - overwrite, for a record without a version: `UPDATE countries SET <non-key, non-generated> WHERE id = @id`
  - delete by key: `DELETE FROM orders WHERE id = @id`; delete by row adds `AND version = @version`
  - upsert: the insert followed by `ON CONFLICT (id) DO UPDATE SET <non-key> = EXCLUDED.<non-key>`
  - exists: `SELECT 1 FROM orders WHERE id = @id`, used on the failure path only
- **`RETURNING <all>`** is appended to insert and update when the record has a `[SqlGenerated]` column or a
  version, and the returned row is read with the mapper that exists. A record with neither gets its own row back
  and the statement returns only the affected count. This avoids generated copy code for records with
  constructors, `required` and `init`.
- **Binding of the key**, a generated method on the key type that adds its parameters to a command, typed and
  without boxing, in the way `BindParameters` binds a row.
- **`Order.Set`**, a nested static class with one method per assignable column returning `SqlAssignment<Order>`.
- **The session methods for this record.** See the open point below.

A partial update has no constant text, since its columns vary. Its text is composed at the call from the
assignments' column constants, the version increment and the key predicate. The column names come from generated
constants only, never from a caller's string.

## How a call finds the record's statement: the open point

`sql.FindAsync(Order.ByKey(id))` has to resolve, at compile time, the record, its mapper and its statement text
from the key alone. Two ways, and the spike decides:

1. **Generated extension methods per record.** The generator emits `FindAsync(this ISqlSession, OrderSqlKey, …)`,
   `UpdateAsync(this ISqlSession, Order, …)` and the others into a static class beside the record. Overload
   resolution picks them by the key or row type. No generic method, no interface call, no boxing; the cost is a
   handful of small methods per record and that the record's namespace has to be imported at the call.
2. **Generic methods over a static abstract interface.** `ISqlKeyedRecord<TSelf, TKey>` carries the texts and
   the binder as static members, and one `FindAsync<T, TKey>` serves all records. C# does not infer `T` from
   `TKey`'s constraint, so the key would have to be passed as an interface (`ISqlKey<T>`), which boxes the struct.

The first is the working assumption. FR-024 and FR-025 (a call that does not build) follow from it without an
analyzer: the method does not exist for a record that may not have it.

## Telling a conflict from a missing row

Update and delete of a row check the affected count, or whether `RETURNING` produced a row. On zero, for a
versioned record, the exists statement runs on the same connection and transaction: a row means
`AppError.Conflict(code: "concurrency.conflict")`, none means `AppError.NotFound`. A record without a version
returns not found directly. The second round trip is on the failure path only (FR-035).

A find with an expected version needs no statement of its own: it is the find by key, and the version of the row
it returns is compared in code. One round trip tells a missing row from a changed one (FR-039).

Which methods exist for a record follows from what the generator emits for it (see the open point above): a
record without a version gets no `UpdateAsync(row)`, a record with one gets no `OverwriteAsync`. FR-036 and
FR-038 need no analyzer.

The code `concurrency.conflict` is the constant `ErrorCodes.ConcurrencyConflict` of
[spec 0011](0011-concurrency-failure-answers.md), which the EF tier's stale row answers with too. If this spec
is built first, it adds the constant.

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

Each step is a pull request of its own, stacked on the one before.

## Tests

- **Generator tests** (`.github/instructions/generators.instructions.md`): the emitted source for a record with a
  single key, a composite key, a generated key, a numeric version and an `xmin` version; one test per
  diagnostic; incrementality of the new model fields.
- **Acceptance tests**: one test per scenario of the spec, named after it, run against PostgreSQL in a container
  and against SQLite, through the fixtures the SQL tier's tests use today. The lost-update scenario of SC-002 runs
  many concurrent updates and counts one success. It uses the concurrent test call of
  [Concurrency control](../docs/concurrency.md), section 4.9, when that exists, and a local helper until then.
- **A build that must fail** (FR-024, FR-025, the last scenario of the spec): compiled in the generator tests and
  asserted on the compiler's error at the call.
- **AOT**: the key statements are added to the NativeAOT sample or test host that covers the tier today, and its
  publish stays free of warnings.
- **Benchmark**: find, update and delete by key, generated against hand-written, with allocations. The gate is
  that the generated call allocates no more than the hand-written one and is within noise in time.

## Documentation with the code

- `docs/capabilities/sql-mapping.mdx`: a section on rows by key, the three attributes, the two forms of update
  and delete, the conflict result; the table of generated members; `InsertAsync`'s return value.
- `docs/reference/`: the three diagnostics and the wider `ELSQL011`.
- `.github/instructions/framework.instructions.md`: the sentence of ADR-0137 beside "not an ORM".
- `.agents/skills/elarion/SKILL.md`: key statements as the way to load and save a row on the SQL tier.
- `CHANGELOG.md`: the additions, and `InsertAsync`'s return type as a breaking change.

## Relies on

- [ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md), which must be accepted
  before step 2.
- [ADR-0058](../docs/decisions/0058-aot-sql-row-mapping.md) for the generator's conventions and the benchmark
  gate, and [ADR-0006](../docs/decisions/0006-incremental-source-generator-conventions.md) for incrementality.
