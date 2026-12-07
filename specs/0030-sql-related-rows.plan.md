---
type: Plan
title: "Plan 0030: rows and children by keys on the SQL tier"
description: "How spec 0030 is built: the keys statement and the foreign key in Elarion.Sql, the texts and binders on each database, what the generator emits per keyed record and per foreign key, the checks of a foreign key in the build and against the schema snapshot, the tests and the benchmark."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T21:00:00Z }
status: stable
---
# Plan 0030: rows and children by keys on the SQL tier

How [spec 0030](0030-sql-related-rows.md) is built. The decision and its rejected alternatives are in
[ADR-0157](../docs/decisions/0157-rows-and-children-are-loaded-by-keys.md).

## State

Built on 2026-12-07. Every FR is built; nothing of the spec is deferred. What the spec leaves out (navigation,
JSON aggregation, several results per round trip, locking children, cross-assembly foreign keys, chunking) is not
started.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlKeysStatement<TKey>` (the texts of one statement by a set of keys and its two binders), `SqlForeignKey<TChild, TParent, TParentKey>` (a keys statement over the child's foreign-key columns, `TryGetParentKey` and `Group`), `SqlChildren<TParent, TParentKey, TChild>` (the grouping), `SqlForeignKeyAttribute`, `SqlChildrenExtensions` (`FindChildrenAsync`). `SqlKeyStatements` gains `FindManyAsync` and `FindManyLockedAsync`, which the generated extension methods call |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Keys.cs` emits the texts, `KeysStatement`, `ByKeys` and the two `FindManyAsync` overloads; `SqlRecordMapperGenerator.ForeignKeys.cs` reads the attribute, resolves each foreign key against the parent's model, reports `ELSQL035`/`ELSQL036` and emits `{hint}.SqlForeignKeys.g.cs`; `ByKeys` and `ForeignKeys` join the reserved names |
| `tests/Elarion.Tests` | `Sql/SqlRelatedRowRows.cs` (the records), `Sql/SqlRelatedRowsTests.cs` (the scenarios, abstract over the database), `Sql/PostgreSqlRelatedRowsTests.cs`, `Sql/SqliteRelatedRowsTests.cs`, `Generators/SqlRelatedRowsGeneratorTests.cs`; `KeyOrderLine.OrderId` in `Sql/SqlKeyRows.cs` gains the attribute and the two key-statement fixtures gain four tables |
| `tests/Elarion.Benchmarks` | `SqlMapping/PostgreSqlSqlRelatedRowsBenchmarks.cs` |

No sample changes: the EdgeTelemetry sample has no parent and child to load as a set (its readings are a time series
read by range, and its provisioning row is one per device, read by key).

## The texts

The generator composes three strings per statement once: the PostgreSQL text and a prefix and suffix around the list
of other databases. For a keyed record the columns are the key's, for a foreign key the child's foreign-key columns:

- one column: `{select} WHERE c = ANY(@c) ORDER BY …`, and `{select} WHERE c IN (` … `) ORDER BY …`;
- several: `{select} WHERE (a, b) IN (SELECT * FROM unnest(@a, @b)) ORDER BY …`, and `{select} WHERE (a, b) IN
  (VALUES ` … `) ORDER BY …`, where each key is a row value `(@k0_0, @k0_1)`.

Rows by keys order by the key; children order by the child's key, or not at all when the child has none.
`SqlKeysStatement.ListCommandText(count)` builds the list between prefix and suffix per call;
`LockedArrayCommandText(mode)` appends the mode's clause and caches one text per mode.

## The binders

`BindArrays` builds one array per key column, of the column's provider type: a converted key is converted per element
with the converter of the column, an enum stored by name becomes its name. The parameter is named like the column and
carries `NpgsqlDbType.Array | …` or the `DataTypeName` with `[]` when the column has one (`citext[]`). `BindList`
binds `@k{key}_{column}` per value with the column's own binder. Both are emitted per statement into a private nested
class, so a call does no lookup and no reflection.

## The calls

`FindManyAsync` materialises the keys once, returns `[]` for none, then asks `SqlProviderDetection.IsNpgsql` on the
session's connection and runs the array text or the list text, reading with the record's mapper.
`FindManyLockedAsync` validates the mode and calls `SqlSessionLocking.EnsureLockable` before looking at the keys, so
an empty set outside a transaction is refused like a full one; on SQLite it runs the unlocked list text, because the
transaction's write lock holds every row. `FindChildrenAsync` takes the parents' keys with `TParent.KeyOf`, runs the
foreign key's statement through `FindManyAsync`, and groups with `Group`, which asks the generated `TryGetParentKey`
of each child (false for a null part).

## What the generator emits

For a keyed record with a self-mapping:

- on the mapper: `FindByKeys`, `FindByKeysListPrefix`, `FindByKeysListSuffix` and `KeysStatement`;
- on the record: `ByKeys(values)` when the key is one column;
- in `{Type}SqlKeyStatements`: `FindManyAsync(keys, ct)` and `FindManyAsync(keys, mode, ct)`.

For a record with `[SqlForeignKey]`, after every record of the compilation is complete (so a parent from the schema
has its key): `{hint}.SqlForeignKeys.g.cs` with a nested static class `ForeignKeys` (public when the record is) and
one property per resolved foreign key.

## The checks

`ResolveForeignKeys` groups the declarations by name and checks, in order: the name, one parent per name, each
property is a column of its own and not JSON, an array or `byte[]`, the parent is a record of the compilation with a
key, the count of properties matches the key, and each property's storage matches the key property's (value type,
column kind, read type, converter, type name, Npgsql type). Every failure of one foreign key is one `ELSQL035` at the
first property. A parent with an error of its own (no self-mapping, `ELSQL013`) emits nothing and reports nothing
more. With a current snapshot, each foreign-key column whose table and the parent's key table are in it is compared
by type (PostgreSQL: the type name; SQLite: the affinity), one `ELSQL036` per column. A missing column is left to
`ELSQL022`.

## Tests

- `SqlRelatedRowsTests` holds the scenarios once; the PostgreSQL class runs them on the Testcontainers database of the
  key statements, the SQLite class on a database file. Each test uses fresh keys and no time, so no two clocks are
  compared. The concurrency scenario runs eight sessions at once, each locking ten orders in a shuffled order and
  incrementing their version.
- The 55P03 and the one-text scenarios are only in the PostgreSQL class, the busy writer only in the SQLite class.
- `SqlRelatedRowsGeneratorTests` covers the emitted texts and members, the array type name, a parent from the
  schema, `ELSQL035` (one theory row per reason), `ELSQL036` with and without a mismatch and with a stale snapshot,
  `ELSQL011`, and the calls that do and do not compile.

## Benchmark

`--filter "*RelatedRows*"`, twenty parents with five children each, against the interpolated statement with
`SqlArray.Of(ids)` that a handler writes, and for the children `ToLookup` over its result. The gate is FR-020. The
numbers are on the published page, under Performance. Rows by keys, locked or not, allocate as the hand-written
statement does (0.97× to 0.99×). Children by keys allocate 1.12× of the hand-written statement and `ToLookup`, the
lists the grouping keeps per parent and for the whole set; FR-020 is a SHOULD, and the 2.4 KB for a hundred
children are accepted. On the machine of the run the times were dominated by the shared container runtime (0.7 to
3 ms per call on either side), so no time ratio is claimed. A container runtime that fails while removing the
container no longer discards the measurements: the benchmark's cleanup tries twice and then reports it.

## Decisions taken while building

- `FindManyAsync` returns `List<T>`, like `QueryAsync`; the order is the key's, never the order of the keys given.
- `ByKeys` exists for a key of one column only: a composite key's values are tuples the caller already holds as
  `ByKey` calls.
- The foreign key's parent key type is the parent's `{Type}SqlKey`, so `Of(parent)` and the parents' keys need no
  conversion.
- The grouping keeps the children in the order loaded, a `List<TChild>` per parent, and answers an empty array for
  a parent without children rather than throwing or returning null.

## Relies on

[ADR-0137](../docs/decisions/0137-the-sql-tier-generates-the-statements-by-key.md),
[ADR-0150](../docs/decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md),
[ADR-0151](../docs/decisions/0151-locks-on-the-sql-session-and-on-sqlite.md),
[ADR-0157](../docs/decisions/0157-rows-and-children-are-loaded-by-keys.md).
