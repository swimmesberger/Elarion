---
type: Specification
title: "Spec 0140: upsert many rows on the SQL session"
description: "A SQL record that has UpsertAsync gets UpsertManyAsync(rows): many rows inserted or updated by key in one set-based write, all or none, a key given twice refused; UpsertManyAsync(rows, clause) takes the caller's ON CONFLICT clause for another match, chosen columns, computed values and conditions; both take a list or a stream."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T21:30:00Z }
status: stable
---
# Spec 0140: upsert many rows on the SQL session

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): `EnforceTenantRows()` and tenant-scoped records are gone, and with them every scenario and requirement here that names them.

## Intent

The published pages [Bulk operations](../docs/capabilities/bulk-operations.mdx) and
[SQL mapping](../docs/capabilities/sql-mapping.mdx) are the baseline. An application on the SQL session writes many
new rows as fast as one on EF Core does, but updating many stored rows and inserting the new ones runs one insert per
row. After this change a SQL record is upserted many rows at a time in one set-based write, from a list or a stream,
matched on its key or as the caller's own `ON CONFLICT` clause says. `InsertManyAsync` keeps its behavior, with and
without a suffix.

## Comparison

What the EF Core bulk verbs offer, what the SQL session offered before this change, and what this spec does about it.

| EF Core bulk verb | SQL session before | This spec |
| --- | --- | --- |
| `ExecuteInsertAsync(list)` | `CopyInAsync`, `InsertManyAsync` | nothing missing |
| `ExecuteInsertAsync(stream)` | `CopyInAsync`, by [spec 0091](0091-insert-from-a-query-and-a-streamed-copy-in.md) | nothing missing (FR-001) |
| `ExecuteUpsertAsync(list)`, by primary key | `InsertManyAsync` with a `DO UPDATE` suffix, one insert per row | `UpsertManyAsync(rows)` |
| `ExecuteUpsertAsync(stream)` | missing | `UpsertManyAsync(stream)` |
| `Match` on a unique index | the suffix, one insert per row | `UpsertManyAsync(rows, clause)` |
| `SetProperties`, `SetAllExcept`, `SetProperty`, `Where` | the suffix, one insert per row | `UpsertManyAsync(rows, clause)` |
| `DoNothing()` | the suffix `ON CONFLICT … DO NOTHING`, already one statement per chunk | nothing missing for a list; a stream through the clause |
| `ExecuteInsertReadBackAsync`, `ExecuteUpsertReadBackAsync` | one row at a time (`InsertAsync`, `UpsertAsync`) | left out, see [Out of scope](#out-of-scope) |

## User scenarios

### Many rows are upserted by key in one write (P1)

- Given a table that holds the keys `a` and `b`, when `UpsertManyAsync` writes `b` and `c`, then `b` holds the new
  values, `c` is inserted, `a` is unchanged and the call answers 2.
- Given a list that holds the key `a` twice, when it is upserted, then the call throws an `ArgumentException` that names
  the position of the second row, and nothing is sent.
- Given two keys PostgreSQL takes for equal and .NET does not, when they are upserted, then the call throws an
  `ArgumentException` and no row is stored.
- Given a row that violates another constraint, when it is upserted with others, then the call throws the database's
  error and no row is stored.
- Given a unit of work, when rows are upserted in it and it rolls back, then no row is stored.
- Given a record with an array column, a converter, an enum or a JSON column, when its rows are upserted, then every
  value is stored as `UpsertAsync` stores it.
- Given a record with a version or a key the database generates, when code calls `UpsertManyAsync(rows)`, then it does
  not build, as `UpsertAsync` does not.

### A stream is upserted without being held (P1)

- Given a stream of 20,000 rows, when it is upserted, then every row is stored and the rows are not collected first.
- Given a stream that yields no row, when it is upserted, then nothing is sent and the answer is 0.
- Given a stream that yields a key twice, when it is upserted, then the call throws an `ArgumentException` and no row is
  stored.
- Given a stream that throws after some rows, when it is upserted, then the call throws that exception, no row is stored
  and the session runs the next statement.

### Another match, chosen columns and conditions (P1)

- Given a unique index on `label`, when rows are upserted with
  `$"ON CONFLICT (label) DO UPDATE SET note = EXCLUDED.note"`, then a stored row with the label keeps its key and takes
  the note, and the other rows are inserted.
- Given a clause with a value, `$"… DO UPDATE SET hits = counters.hits + EXCLUDED.hits WHERE counters.hits < {limit}"`,
  when rows are upserted, then the value is a parameter, a stored row the condition turns down is left and not counted.
- Given a clause without `ON CONFLICT`, when rows are upserted, then the call throws before anything is sent.
- Given SQLite, when rows are upserted with a clause, then the call throws `NotSupportedException`, which names SQLite
  and `InsertManyAsync`.

### Rows of a tenant (P1)

- Given a session in tenant `t1`, when it upserts rows without a tenant, then they are stored in `t1`.
- Given a row of tenant `t2` with the key `k`, when `t1` upserts `k` among others, then the call throws
  `TenantScopeViolationException`, the row of `t2` is unchanged and no other row is stored.
- Given a tenant-scoped record, when a clause updates and does not name the tenant column, then the call throws
  `TenantScopeViolationException` before anything is sent.
- Given `EnforceTenantRows()`, when rows and streams are upserted, then the policy checks every row.

## Requirements

- **FR-001**: An upsert of a stream MUST read, cancel and fail as the copy of a stream does by FR-019 to FR-024 of
  [spec 0091](0091-insert-from-a-query-and-a-streamed-copy-in.md): the first row awaited before the connection is asked
  for, the next row read once the one before it is written, and no row stored when the stream throws.
- **FR-002**: Every SQL record that has `UpsertAsync` MUST have `UpsertManyAsync(rows)` for an `IEnumerable<T>` and for
  an `IAsyncEnumerable<T>`; for any other record the call MUST NOT build.
- **FR-003**: `UpsertManyAsync(rows)` MUST insert the rows whose key is new, assign the columns `UpsertAsync` assigns to
  the rows whose key is stored, and answer the number of rows inserted and updated. A record of key columns only has
  nothing to assign: a stored row is left and not counted, and a key a stream yields twice is stored once.
- **FR-004**: Every upsert of many rows MUST be all or none, inside the session's transaction when one is active.
- **FR-005**: `UpsertManyAsync(rows)` of a list that holds a key twice MUST throw `ArgumentException` before anything is
  sent; a key twice that only the write finds, in a stream or because PostgreSQL takes two keys for equal, MUST throw
  `ArgumentException` with no row of the call stored.
- **FR-006**: On PostgreSQL, for a record generated under the Npgsql provider, an upsert of a list MUST write the rows
  with one statement whatever their number, and the upsert of a stream MUST NOT hold the stream.
- **FR-007**: Two upserts by key of the same keys in different orders SHOULD NOT deadlock each other.
- **FR-008**: The SQL session MUST have `UpsertManyAsync<T>(rows, clause)` for every SQL record, a list or a stream,
  where the clause is the caller's SQL from `ON CONFLICT` on, with an optional `ORDER BY` before it, and its values are
  parameters.
- **FR-009**: A clause that names no `ON CONFLICT` MUST be refused with `ArgumentException` before the connection is
  obtained.
- **FR-010**: `UpsertManyAsync(rows, clause)` MUST be refused with `NotSupportedException` where it cannot run as a
  set-based write: on SQLite, and for a record generated without the Npgsql provider. The message MUST name the reason
  and the call that works there.
- **FR-011**: `UpsertManyAsync(rows)` MUST run on SQLite, and for a record generated without the Npgsql provider, with
  the same answer and the same refusals, where two keys are equal when .NET takes them for equal.
- **FR-012**: For a tenant-scoped record, both calls MUST stamp and check each row's tenant as `InsertManyAsync` does,
  and `UpsertManyAsync(rows)` MUST throw `TenantScopeViolationException` with no row stored when another tenant holds one
  of the keys.
- **FR-013**: For a tenant-scoped record, a clause that updates and does not name the tenant column MUST be refused with
  `TenantScopeViolationException` before anything is sent.
- **FR-014**: `InsertManyAsync` with a suffix MUST behave as before: a `DO UPDATE` suffix applies to each row in turn.
- **FR-015**: The module write check MUST report an upsert of many rows as it reports `UpsertAsync`.

## Success criteria

- **SC-001**: Upserting 10,000 rows, half of them stored, is at least twice as fast as the one insert per row it
  replaces.
- **SC-002**: The memory an upsert of a stream allocates per row does not grow with the length of the stream.

## Out of scope

- **Reading back the stored rows of many inserts or upserts.** A row the application gave a key is read with
  `FindManyAsync(keys)` in the same transaction, one more statement. For keys the database generates, matching each
  returned row to its source needs a different statement (`MERGE … RETURNING`, PostgreSQL 17) and an answer of its own,
  because SQL records are immutable and cannot be filled in as EF entities are. An application-assigned version 7 Guid
  needs none of it. Revisit when an application imports parents with database-generated keys.
- **A typed builder for the match, the columns or a condition**, as EF Core's `UpsertBuilder` has. The SQL session keeps
  SQL as SQL.
- **Choosing the write by the number of rows.** A list is one statement, a stream is staged; the caller's type says
  which.
- **Declared errors of a unique constraint** ([ADR-0173](../docs/decisions/0173-unique-constraints-are-declared-errors.md)):
  a violation among many rows throws, as with `InsertManyAsync` and `CopyInAsync`.
- **An upsert of a query's rows**: `UpsertFromAsync` of spec 0091.

## Decisions

- [ADR-0289](../docs/decisions/0289-many-rows-are-upserted-in-one-set-based-write.md): the set-based upsert, the key
  given twice, the caller's clause and what each database runs.
- [ADR-0250](../docs/decisions/0250-a-sql-record-inserts-the-rows-of-a-query-by-column-name.md): the copy of a stream, whose writer and staging
  table an upserted stream uses.
