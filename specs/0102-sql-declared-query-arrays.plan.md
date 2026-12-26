---
type: Plan
title: "Plan 0102: array parameters in declared queries"
description: "How spec 0102 is built: the declared-query generator maps a collection's element as a column of its type and emits one bind of an array through two helpers of SqlDeclaredQueries, a check of the provider before the connection is opened, the type of a null array where the assembly declares Npgsql, and ELSQL078 from the SQL's tokens; which test covers each requirement, and the allocations measured against the interpolated statement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T20:00:00Z }
status: stable
---
# Plan 0102: array parameters in declared queries

This plan describes the first form, whose generated method ran the query. Since 2026-12-25 the method answers a
`SqlQuery<T>`, and choosing the variant, binding, refusing and running are in `SqlQueryDefinition`
([plan 0043](0043-sql-declared-queries.plan.md#state)).

How [spec 0102](0102-sql-declared-query-arrays.md) is built, on top of [plan 0043](0043-sql-declared-queries.plan.md)
and [plan 0044](0044-sql-query-variants.plan.md). The decision and its rejected alternatives are in
[ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md), point 7.

## State

Implemented on a branch (2026-12-23); the spec is approved. Decisions taken in the implementation, revisable:

- **The parameter types.** The four are the array itself and the three types handler requests and rows use; a `HashSet<T>`,
  an `ImmutableArray<T>` or a collection expression converts to one of them at the call. `IEnumerable<T>` is refused: it
  has no count, and nothing says that it may be read once per call.
- **`byte[]` first.** A type that is one value is tried before a collection, so `byte[]` stays `bytea`, as ADR-0077 has it.
  A list of `byte` is refused rather than bound as binary, and so is an enum stored in a `byte`.
- **The refusal of a provider stands before the opening of the connection** and does not look at the values, so a SQLite
  application finds the query the first time it runs, not the first time a filter is set.
- **A null array is typed only where the assembly declares Npgsql.** `DbType` has no arrays. The NativeAOT check found
  what that means in an assembly that does not: `(@ids IS NULL OR id = ANY(@ids))` run as one text fails with `42P08`,
  because PostgreSQL reads the untyped parameter before anything gives it a type. A folded filter never sends the null.
  The page and FR-013 name the cast that settles the remaining case. A null `DateTime[]` stays untyped everywhere, as its
  PostgreSQL type depends on the values' kind.

## Modules that change

- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.Queries.cs`: `QueryParameterModel` gains `Array` (the element as a
  `ColumnModel`, its type with nullability, whether the collection may be null); `ReadQueryArray` maps the element through
  the same `MapValue` as a single value; the value and the null's type are written by one method each for the one-text
  body and the variant binder; `FindArraysInLists` reads the tokens of the SQL for `ELSQL078`. The model stays equatable,
  so an unrelated edit regenerates nothing (ADR-0006).
- `src/Elarion.Sql.Generators/SqlRecordMapperGenerator.QueryVariants.cs`: an optional filter asks the parameter whether
  it may be null, a single value and a collection alike.
- `src/Elarion.Sql/SqlDeclaredQueries.cs`, called by generated code: `ArrayValue<T>` and `ArrayValue<T, TProvider>`, which
  answer the array to bind, and `RequireArrayParameters`, which refuses a provider that is not Npgsql by the detection
  `SqlArray` uses. No reflection and no package reference.
- Unchanged: the catalog text, the described statements and their checks. A placeholder is a placeholder.
- The EdgeTelemetry sample gains `GET /readings/latest`, the newest reading of each device named, so the binary CI
  publishes with NativeAOT holds an array parameter.

## Tests

| Requirement | Test |
| --- | --- |
| FR-001, FR-002, FR-003, FR-010 | `SqlDeclaredQueryGeneratorTests` (`ACollection_BindsAsOneArray…`, `EachElement_BindsAsAColumn…`, `AByteArray_…`); on PostgreSQL `EveryCollection_…`, `TypedIds_Enums_AndInstants_…`, `EveryElementType_…`, `TheArrayOperators_…`, `Unnest_InsertsARowPerElement_…` |
| FR-004, FR-005 | `AnEmptyArray_MatchesNothing_AndNotAll_MatchesEverything`, `ANullForAnArrayThatIsNotNullable_IsRefused_…` |
| FR-006 | `ANullableArray_IsAnOptionalFilter_FoldedLikeAnyOther`, `ANullableArray_LeavesItsFilterOut_…`, folded and as one text |
| FR-007 | `ArraysOfAnyLength_AndANullOne_RunAsOnePreparedStatement` (`pg_prepared_statements`), `AListener_SeesTheQueryAsWritten_…` |
| FR-008, FR-009 | `AnArrayInAnInList_IsELSQL078_…`, `AnArrayElsewhere_IsNoELSQL078`, `ACollectionNoArrayParameterHolds_IsELSQL070` |
| FR-011 | `SqliteDeclaredQueryTests.AnArrayParameter_IsRefusedByName_WhateverItsValue_BeforeAnythingRuns` |
| FR-012 | `AQueryOfAnArray_IsRegistered_AndCheckedAgainstItsDescription`, `DbSnapshot_DescribesAQueryOfAnArray_…`; the snapshot of the EdgeTelemetry sample |
| FR-013 | the generator tests compile without Npgsql (`ANullArray_IsTypedUnderNpgsql_AndUntyped…`); CI publishes EdgeTelemetry with NativeAOT |
| ADR-0006 | `TheArrayPipeline_IsReusedAfterAnIrrelevantEdit` |

NativeAOT was also checked by hand on macOS arm64 (2026-12-23): EdgeTelemetry published without a trim or AOT warning and
answered `/readings/latest` from PostgreSQL, and a throwaway program without a reference to `[UseElarionSql]` ran typed
ids, enums, instants, null elements, a null, an empty and a set filter seven times each on a connection that prepares.

## Benchmarks

`PostgreSqlSqlRelatedRowsBenchmarks` gains the declared query next to the interpolated statement with `SqlArray.Of` and
the generated `FindManyAsync`: twenty rows by their ids, PostgreSQL 17, .NET 11, Apple silicon
(`--filter "*RelatedRows*.FindMany*"`, 2026-12-23).

| Ids | Interpolated, `SqlArray.Of` | Declared | `FindManyAsync(ByKeys)` |
| --- | --- | --- | --- |
| `Guid[]` | 4.70 KB | 3.43 KB (−27 %) | 3.45 KB |
| `BenchParentId[]`, converted | 5.04 KB | 3.77 KB (−25 %) | |

The time is the same: 181 µs declared, 184 µs interpolated, within noise, for the `Guid[]` pair run on its own. The
round trip dominates, so SC-002 is about garbage. In the first run of all five, on a machine other work was loading,
the declared `Guid[]` query had a mean of 909 µs with a deviation of 475 µs; the pair was run again for that reason,
with the same allocations.

## Follow-ups

- The framework's own fixed statements that bind an array (the outbox claim among them) can move to a declared query, in
  a change of their own.
