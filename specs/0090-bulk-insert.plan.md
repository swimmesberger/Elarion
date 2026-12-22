---
type: Plan
title: "Plan 0090: bulk insert and upsert with read-back"
description: "How spec 0090 is built: the two bulk packages become one without a seam, the verbs and the one upsert builder, the three ways a call is sent and how one is chosen, the statements of the upsert, the small expression translator, read-back matched by key or by a source ordinal, and the tests and benchmarks of each part, in five steps."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T17:00:00Z }
status: draft
---
# Plan 0090: bulk insert and upsert with read-back

How [spec 0090](0090-bulk-insert.md) is built. The decision is
[ADR-0249](../docs/decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md).
The facts about PostgreSQL this plan relies on are in the
[research note](../docs/research/2026-12-21-bulk-insert-apis-and-postgresql-mechanics.md), with the statements that
were run.

## State

- Step 1, **one package**, is built. `src/Elarion.BulkOperations.PostgreSql` is gone; its code lives on as internal
  code of `src/Elarion.EntityFrameworkCore.BulkOperations`, which references `Npgsql.EntityFrameworkCore.PostgreSQL`
  only. Public: `ExecuteInsertAsync` and `ExecuteUpsertAsync` (both sources, with and without `configure`) and
  `UpsertBuilder<TEntity>` with `Match` and `DoNothing`. Internal: `BulkWriteSpec` (what the builder recorded),
  `BulkWriteValidator` (the one check against the model, producing `BulkWriteShape`), `BulkWriteExecutor` (the provider
  check by `Database.ProviderName`, the choice `Choose`, the direct and the staged mechanism,
  the command timeout), `BulkCopyPlan<TEntity>` (the baseline's compiled writers) and the resolver; the
  `row_security_active` check was remembered per context then, and is asked before every direct copy since step 4.
  The staged mechanism creates its table with `CREATE TEMP TABLE … ON COMMIT DROP AS SELECT … WITH NO DATA`, runs in
  the context's transaction or one of its own (begun through `IRelationalConnection` since step 4), and drops the
  table before the commit. The default update leaves out the discriminator, the match key's and the primary
  key's columns; `DoNothing` names the match key as the conflict target. The validator already refuses a second
  `Match`. Tests: `BulkInsertTests`, `BulkCopyPlanTests`, `BulkStandaloneTests`, `BulkRowSecurityTests`,
  `BulkUpsertTests`, and the read-back verbs in `EntityWriterAnalyzerTests` through a stand-in until step 5.
- Step 2, **the upsert in full**, is built. `UpsertBuilder<TEntity>` gains `SetProperties`, `SetAllExcept` and
  `SetProperty(property, constant)`; a list or a setter may name a member of a complex property, and a complex
  property in a list stands for all of its columns. `BulkWriteSpec` records every call; `BulkWriteValidator` (now
  given the `ISqlGenerationHelper`) refuses what FR-028 lists, plus a match key whose column the database generates
  (no incoming row could match), and produces `BulkWriteShape` with the conflict target, the index filter and the
  update as `BulkUpdateAssignment`s: a column and a `BulkSqlFragment`, text with parameter slots that the statement
  numbers when it is built (`EXCLUDED."c"`, or one `BulkParameter`, a value with the property's type mapping, sent
  through `RelationalTypeMapping.CreateParameter` and so through the value converter). Step 3's translator produces
  such fragments and nothing else. The conflict target prefers a key, then an unfiltered unique index, then a filtered
  one, whose `GetFilter()` it repeats (`ON CONFLICT (cols) WHERE filter`). Both writing statements of an upsert have
  `ORDER BY` the match key; SQLSTATE `21000` from an upsert that updates becomes an `InvalidOperationException` with
  the `PostgresException` inside. `Choose(verb, rowSecurityApplies, count, arraysCarryColumns)` picks the arrays
  mechanism for an upsert, or an insert under row-level security, over a collection of at most `ArrayThreshold`
  (1,000) rows: `INSERT INTO target (cols) SELECT cols FROM unnest($1, …) AS s (cols) [ORDER BY …] [ON CONFLICT …]`,
  constants numbered after the arrays. `BulkCopyPlan` builds one `BulkArrayColumn` per column from the same provider
  value expression as its COPY writer (complex paths, nulls, the converter, the discriminator constant), typed as the
  writer types the column: by `NpgsqlDbType`, else by the facet-stripped store type name with `[]` (EF's own scalar
  mappings are name-addressed). A plan whose columns include an array, a range or multirange, or a mapped PostgreSQL
  enum (`NpgsqlEnumTypeMapping`) has no array columns, so every call of that type is staged: arrays of arrays
  flatten in `unnest`, and the other two are untested as array elements here, so staging (the same COPY writers as
  the direct path) keeps their semantics. `BulkWriteExecutor.ForceMechanism`, internal and per context (ADR-0247),
  forces a mechanism for tests and the benchmark; the value-shape, complex, TPH, upsert, row-level security,
  key-twice and concurrency tests run through the mechanisms that can carry them. FR-029 is checked by counting the
  `Npgsql` activities under a root activity of the test's own and `pg_stat_xact_sys_tables.n_tup_ins` for `pg_class`
  inside the test's transaction, with a forced staged run as the control (four statements, a table). FR-030: after
  a cancelled stream, with a transaction of the call's own no temporary table is left; in the context's
  transaction the caller's rollback takes it. `CREATE TEMP TABLE … AS SELECT … FROM target WITH NO DATA` needs no
  `SELECT` on the target, only the `TEMPORARY` privilege on the database. Tests: `BulkValidationTests`,
  `BulkMechanismTests`, `BulkMechanismIntegrationTests`, `BulkUpsertConcurrencyTests`, and more in `BulkUpsertTests`,
  `BulkInsertTests` and `BulkRowSecurityTests`.
- Step 3, **expressions**, is built. `UpsertBuilder<TEntity>` gains `SetProperty(property, (stored, incoming) => value)`
  and `Where((stored, incoming) => condition)`; the constant overload carries `[OverloadResolutionPriority(1)]`, so a
  `null` or `default` constant (which also converts to an `Expression`) binds to it, while a lambda never converts to
  `TProperty` and binds to the lambda overload. `BulkSetter.Value` and `BulkWriteSpec.Conditions` record them;
  `BulkWriteValidator` (now also given the `IRelationalTypeMappingSource`) refuses a second `Where` and `Where` with
  `DoNothing`, runs a lambda setter through every rule of the constant one, and asks `UpsertExpressionTranslator` for
  the fragments; `BulkWriteShape.Condition` becomes `DO UPDATE SET … WHERE <condition>`. The translator is one visitor
  per lambda. A stored column is qualified by the target table's own delimited name, `schema.table."Column"` (the
  statement keeps no alias, so a filter of the conflict target still names the table it filters), an incoming one is
  `EXCLUDED."Column"`; only these two relations are visible in `DO UPDATE`, in both mechanisms. An incoming column the
  insert does not write (a database default) is refused, since `EXCLUDED` would hold the default, not the instance's
  value; the stored row's may be read. A constant, a closure or static field, `HasValue`/`Value` of a captured nullable
  and the compiler's conversions of these are read once into a `BulkParameter`, typed by the mapping of the other
  operand (or the assigned property), else by the mapping source; a null is `NULL`. An enum compared through the
  compiler's `Convert(e, Int32)` goes back to the enum on both sides, so its constant meets the property's converter.
  Arithmetic `+ - * /` and unary minus on `byte short int long float double decimal`, none of whose operands has a
  converter; implicit numeric widening becomes `CAST(x AS <store type>)` (so `(double)a / b` divides as floating
  point); `T`↔`T?` translates to nothing. `==`/`!=` are `IS [NOT] DISTINCT FROM`, or `IS [NOT] NULL` against a null;
  an ordered comparison is `((a < b) IS TRUE)` where an operand can be null (C#'s lifted comparison is false), and is
  refused on a property with a converter other than `EnumToNumberConverter` (an enum stored as text would order by
  name) and on an operator of a type outside `decimal`, the date and time types and the primitives (no `Guid`
  order); `&&`, `||`, `!` and the test of `?:` read a possibly-null `bool` as `(x IS TRUE)`; `!` of a `bool?` and
  lifted arithmetic keep C#'s null; `??` is `COALESCE`, `?:` is `CASE`. Everything else (a method call, a navigation,
  a property getter of a captured object or a static property, a string concatenation, `%`, a bitwise operator, a
  narrowing conversion, a row or a complex property as a whole) is a `NotSupportedException` that names the node and
  the lambda, before the connection is used. Tests: `UpsertExpressionTests` (C# as the oracle: each value and
  condition is compiled and run on the two instances, through both mechanisms), and more in `BulkUpsertTests` and
  `BulkValidationTests`. The test model gains `BulkScore` in a schema of its own.
- Step 4, **the command pipeline**, is built. `BulkCommandPipeline` sends every statement but the binary `COPY` as an
  EF Core relational command: `IRelationalCommandBuilderFactory` builds it from a `BulkStatement` (text and the
  provider's own typed `NpgsqlParameter`s, unnamed and positional, `$n` for the n-th one added; a `BulkSqlFragment`'s
  slots become the next parameters), and it runs on the context's `IRelationalConnection` with a
  `RelationalCommandParameterObject` that carries the context, its `IRelationalCommandDiagnosticsLogger`, the detailed
  errors setting and `CommandSource.ExecuteSqlRaw` (`BulkUpdate` is obsolete). So the interceptors' `NonQueryExecuting`
  and `ScalarExecuting` run, `CommandExecuted` is logged, and the pipeline applies the command timeout and the
  context's transaction; the importer still takes the timeout explicitly. The parameters are added by an
  `IRelationalParameter` of the package's own: EF Core's `AddRawParameter` skips a parameter whose name the command
  already holds, which for unnamed positional parameters keeps only the first. `ExecuteReaderAsync` answers a
  `RelationalDataReader` for read-back. The `row_security_active` check goes through the pipeline before every direct
  copy, forced or not, and is not remembered: `RowSecurity` and its per-context cache are gone. `Choose` takes the
  arrays for every verb, `ExecuteInsertAsync` included, when the source is a collection of at most `ArrayThreshold`
  rows whose columns travel as arrays; else an insert is direct unless row-level security applies, then staged; an
  upsert is staged. `AsksRowSecurity` says when the check's answer is needed (an insert that does not take the
  arrays), so a call over arrays is one statement without the check. The staged mechanism's own transaction is begun
  through `IRelationalConnection.BeginTransactionAsync` now: a retrying execution strategy refuses a transaction it
  does not wrap only for the operations it runs, and none of the call's commands runs through it; disposing the
  transaction leaves the context without one and with its connection opened as before. Tests:
  `BulkCommandPipelineTests` (an interceptor that sets `bulk.tenant` and `bulk.actor` before each command, a policy
  and a trigger that read them, on a role without `BYPASSRLS`; command logging; the interceptor's count per
  mechanism; a retrying execution strategy), and more in `BulkMechanismTests`, `BulkRowSecurityTests` and
  `BulkInsertTests`, whose small inserts run through the direct, the arrays and the staged mechanism.
- Step 5, **read-back**, is built. `ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` (with and without
  `configure`) over an `IReadOnlyCollection<TEntity>`; `BulkWriteSpec.ReadBack` marks them. The resolver lists what
  the insert leaves to the database (`BulkInsertTarget.GeneratedColumns`, a shadow property left out), and
  `BulkReadBackPlan<TEntity>`, compiled on the first read-back of a type and kept with its copy plan, returns the
  primary key and those columns: one compiled reader per column (`GetFieldValue<provider type>`, the converter's
  `ConvertFromProviderExpression`, `NULL` for a type that can hold it, else an error) and one compiled setter,
  through the member EF Core's access mode names, through complex properties (a null one on the way leaves nothing
  to assign, a struct is copied and written back). A returned property without a setter or writable field (an init
  accessor will do) is refused before the connection is used, and so is an instance whose match key holds null.
  Every source row carries its 1-based position, `elarion_ordinal` (`WITH ORDINALITY` over the arrays, one more
  column of the staging table); a returned row carries it back, and is assigned to the instance it names. Matched on
  a key (an upsert's match key, an insert's assigned primary key), the statement joins the written rows back to the
  source in the database: `WITH [s AS (…unnest… WITH ORDINALITY …),] w AS (INSERT … RETURNING t.k AS elarion_k0, …,
  t.c AS elarion_r0, …) SELECT s.elarion_ordinal, w.elarion_r0, … FROM w LEFT JOIN s ON s.k = w.elarion_k0`, the
  arrays' key cast to the column's type (`CAST(s.k AS numeric(9,2))`), so the database compares a key as its unique
  index did (a collation, a time's precision, a numeric scale), where a dictionary of the provider's values would
  miss. With `DoNothing` the rows go `ORDER BY` the key and then the ordinal, `RETURNING ctid`, and the answer is
  `DISTINCT ON (ctid)` the lowest ordinal: of two source rows with one key the first is inserted and read back, the
  second is left as it was. Where the database generates the key: `MERGE INTO t USING (…) AS s ON false WHEN NOT
  MATCHED THEN INSERT (cols) VALUES (s.cols) RETURNING s.elarion_ordinal, t.c, …`; on a server older than 17
  (`NpgsqlConnection.PostgreSqlVersion`, `BulkReadBack.EnsureMergeReturning`) it fails before a statement is sent.
  `Choose` takes `readBack`: the arrays where they can carry the call, else staged, never the direct copy; a
  read-back never asks the row-level security check. A read-back always runs in a transaction, the context's or one
  of its own (for the arrays too: Npgsql sends the `BEGIN` with the statement, so it costs the `COMMIT`'s round trip),
  reads every row into a buffer before the drop and the commit, and assigns only after the call succeeded; a
  returned row that names no instance, or one already assigned (two written rows of one key, as a filtered index
  allows), fails the call. The SQLSTATE 21000 translation wraps the reader. Tests: `BulkReadBackTests` (real
  PostgreSQL 17, both mechanisms), `BulkReadBackUnitTests` (the version check, the buffer, the refusals),
  `BulkReadBackPostgres16Tests` (a fixture of its own on `postgres:16-alpine`), and more in `BulkMechanismTests`,
  `BulkRowSecurityTests`, `BulkCommandPipelineTests` and `EntityWriterAnalyzerTests`, whose stand-in is gone. The
  published pages, the changelog and the agent skill still describe the baseline.
- The **benchmarks** are built and ran; the numbers, the baseline beside them, are in
  [ADR-0249](../docs/decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md#benchmarks).
  `tests/Elarion.Benchmarks/BulkInsert` holds `BulkBenchmarkDatabase` (the container, the context with a row whose key
  the application assigns and one with an identity key, the rows, the resets and the two hand-written floors on the
  context's connection), `PostgreSqlBulkInsertBenchmarks`, `PostgreSqlBulkUpsertBenchmarks`,
  `PostgreSqlBulkReadBackBenchmarks` and `PostgreSqlBulkThresholdBenchmarks`; each iteration is one awaited call on a
  table an iteration setup resets (`TRUNCATE … RESTART IDENTITY`, and for an upsert the stored half copied back).
  The package gives `Elarion.Benchmarks` its internals for `ForceMechanism`. The baseline was measured with the same
  data and job in a throwaway worktree of commit 48157c87. The one `ArrayThreshold` became two constants:
  `InsertArrayThreshold = 2_000` for a plain insert, whose arrays meet the direct copy at about 2,000 to 2,500 rows,
  and `ArrayThreshold = 4_000` for an upsert and a read-back, whose arrays meet staging at about 4,000 to 7,000;
  `ArraysUpTo(verb, readBack)` picks one, and `Choose` and `AsksRowSecurity` stay pure. SC-003 and SC-004 are met.
  A written column named `elarion_ordinal` (the read-back's position column) is refused by the read-back plan before
  the database is touched.

## The public surface

All in `Elarion.EntityFrameworkCore.BulkOperations`, namespace unchanged. Nothing else of the package is public.

```csharp
public static class ElarionBulkOperationsDbSetExtensions {
    Task<long> ExecuteInsertAsync<TEntity>(this DbSet<TEntity> set,
        IEnumerable<TEntity> entities, CancellationToken cancellationToken = default);

    Task<long> ExecuteUpsertAsync<TEntity>(this DbSet<TEntity> set,
        IEnumerable<TEntity> entities, CancellationToken cancellationToken = default);
    Task<long> ExecuteUpsertAsync<TEntity>(this DbSet<TEntity> set,
        IEnumerable<TEntity> entities, Action<UpsertBuilder<TEntity>> configure,
        CancellationToken cancellationToken = default);

    // each of the three also over IAsyncEnumerable<TEntity>

    Task<long> ExecuteInsertReadBackAsync<TEntity>(this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities, CancellationToken cancellationToken = default);
    Task<long> ExecuteUpsertReadBackAsync<TEntity>(this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities, CancellationToken cancellationToken = default);
    Task<long> ExecuteUpsertReadBackAsync<TEntity>(this DbSet<TEntity> set,
        IReadOnlyCollection<TEntity> entities, Action<UpsertBuilder<TEntity>> configure,
        CancellationToken cancellationToken = default);
}

public sealed class UpsertBuilder<TEntity> where TEntity : class {
    UpsertBuilder<TEntity> Match<TKey>(Expression<Func<TEntity, TKey>> key);
    UpsertBuilder<TEntity> SetProperty<TProperty>(
        Expression<Func<TEntity, TProperty>> property,
        Expression<Func<TEntity, TEntity, TProperty>> value);          // (stored, incoming) => …
    UpsertBuilder<TEntity> SetProperty<TProperty>(
        Expression<Func<TEntity, TProperty>> property, TProperty value);
    UpsertBuilder<TEntity> SetProperties<TProperties>(Expression<Func<TEntity, TProperties>> properties);
    UpsertBuilder<TEntity> SetAllExcept<TProperties>(Expression<Func<TEntity, TProperties>> properties);
    UpsertBuilder<TEntity> Where(Expression<Func<TEntity, TEntity, bool>> condition);
    UpsertBuilder<TEntity> DoNothing();
}
```

- `key` and `properties` are `e => e.A` or `e => new { e.A, e.B }`, parsed as EF Core parses `HasKey`.
- The builder only records. `BulkWriteSpec`, internal and immutable, is what it produces; it is validated against the
  model in one place before the connection is opened (FR-028).
- The delegates' parameters are named `stored` and `incoming`, and the documentation writes them so.

### Beside EF Core's planned verbs

The published page carries the table of ADR-0249 that maps each call to the EF Core team's design (FR-034). Compiled
against stand-ins with the designs' signatures on `IQueryable<T>` in a second namespace, both imported, every call
above binds to this package, and a call in the design's nested shape binds to the stand-in; nothing is ambiguous.
When EF Core ships a verb, that check is repeated against the real methods and the benchmark gains EF Core's verb.

## Projects

| Project | Change |
|---|---|
| `src/Elarion.EntityFrameworkCore.BulkOperations` | References `Npgsql.EntityFrameworkCore.PostgreSQL`. Gets the verbs, the builder and, as internal code, everything of the provider package. `BulkInsertTarget`, `BulkInsertColumn` and `BulkInsertTargetResolver` become internal; `IBulkInsertProvider`, `BulkInsertOptions` and `BulkInsertConflictBehavior` go |
| `src/Elarion.BulkOperations.PostgreSql` | Removed, with its entries in `Elarion.slnx` and in the test and benchmark projects |
| `src/Elarion.Generators` | `EntityWriterAnalyzer.SetMethods` gains `ExecuteUpsertAsync`, `ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` (FR-032) |
| `tests/Elarion.Tests/BulkOperations` | The existing tests keep their calls for the plain insert and move to the upsert verb for conflicts; new classes per part, below |
| `tests/Elarion.Benchmarks/BulkInsert` | The existing benchmark, and `PostgreSqlBulkUpsertBenchmarks`, below |

## How a call is sent

One internal entry, `BulkWriteExecutor`, after the provider check (`context.Database.ProviderName`, FR-008) and the
validation:

| Mechanism | When | Statements |
|---|---|---|
| Arrays | The source is a collection of at most `InsertArrayThreshold` (plain insert) or `ArrayThreshold` (upsert, read-back) rows and no written column is an array | One statement over one array parameter per column |
| Direct | Otherwise, `ExecuteInsertAsync` and row-level security does not apply | `COPY target (cols) FROM STDIN (FORMAT BINARY)`, as today |
| Staged | Otherwise | In a transaction: create the staging table, `COPY` into it, one statement from it, drop it |

- **The choice is a pure function** of the spec, the column plan, the source (its count when it has one) and whether
  row-level security applies. It is unit-tested on its own.
- **Row-level security.** `SELECT row_security_active($1::regclass)` before every direct copy, asked each time and
  not remembered: it is the command that lets the application's interceptors run before the copy (FR-035), and its
  answer depends on the role in force. When it answers true, the insert takes the staged mechanism, whose insert the
  policy checks (FR-011). A call that takes the arrays does not ask.
- **The command pipeline (FR-035).** Every statement but the binary copy is an EF Core relational command, built
  with the context's `IRelationalCommandBuilderFactory` and run on its `IRelationalConnection` with its diagnostics
  logger, so command interceptors and command logging see it. The parameters stay the provider's own typed
  parameters.
- **The thresholds** were set from the benchmark, for the insert and for the upsert apart because they differ:
  `InsertArrayThreshold` (2,000) for a plain insert, `ArrayThreshold` (4,000) for an upsert and a read-back. FR-029
  guarantees no less than 1,000 for either. They are constants, not options (FR-033).
- **A stream never takes the arrays mechanism**: its count is unknown, and it must not be held (FR-010).
- **Transactions.** Direct and arrays are one statement. Staged runs in `Database.CurrentTransaction` when there is
  one, else in a transaction it begins and commits (FR-009). The staging table is created `ON COMMIT DROP` and also
  dropped explicitly after the statement, so a caller's long transaction does not collect tables (FR-030).
- **Timeout.** The pipeline applies the context's command timeout to its commands; the importer gets
  `Database.GetCommandTimeout()`.

### The statements

The target has no alias: a stored column is named by the table's own delimited name, so that the filter of a
filtered index, which names the table, keeps working. The parameters are positional and typed.

Arrays, for an upsert:

```sql
INSERT INTO target (a, b, c)
SELECT a, b, c FROM unnest($1, $2, $3) AS s (a, b, c)
ORDER BY a                                       -- the match key, FR-023
ON CONFLICT (a) WHERE <index filter>             -- FR-014
DO UPDATE SET b = EXCLUDED.b, c = target.c + EXCLUDED.c
WHERE EXCLUDED.b IS DISTINCT FROM target.b       -- the condition, FR-018
```

Staged: `CREATE TEMP TABLE elarion_bulk_<random> ON COMMIT DROP AS SELECT a, b, c FROM target WITH NO DATA`, which
gives the columns their exact types without the store-type strings the baseline composes; then the same statement
with `FROM elarion_bulk_<random>`.

With read-back by key (an upsert, or an insert that writes the primary key), the write becomes a CTE and its answer
is joined back to the source, which carries the ordinal (FR-024, FR-025):

```sql
WITH s AS (SELECT * FROM unnest($1, $2, $3) WITH ORDINALITY AS s (a, b, c, elarion_ordinal)),
w AS (INSERT INTO target (a, b, c) SELECT a, b, c FROM s ORDER BY a
      ON CONFLICT (a) DO UPDATE SET b = EXCLUDED.b
      RETURNING target.a AS elarion_k0, target.id AS elarion_r0, target.xmin AS elarion_r1)
SELECT s.elarion_ordinal, w.elarion_r0, w.elarion_r1
FROM w LEFT JOIN s ON CAST(s.a AS <column type>) = w.elarion_k0
```

The arrays form casts the source's key to the column's type, so both sides compare as the index does; the staged
form needs no cast, because the staging table (which gets an `elarion_ordinal` column) has the column's type. With
`DoNothing` the answer is `DISTINCT ON` the written row's `ctid`, ordered by the ordinal.

`ExecuteInsertReadBackAsync` where the database generates the key (PostgreSQL 17 or later, FR-027; the version is
`NpgsqlConnection.PostgreSqlVersion`):

```sql
MERGE INTO target
USING (SELECT * FROM unnest($1, $2) WITH ORDINALITY AS s (b, c, elarion_ordinal)) AS s ON false
WHEN NOT MATCHED THEN INSERT (b, c) VALUES (s.b, s.c)
RETURNING s.elarion_ordinal, target.id, target.created_at, target.xmin
```

An insert has no conflict to arbitrate, so `MERGE` is safe here; it is never used for an upsert, where only `ON
CONFLICT` promises insert or update under concurrency. The staged form merges from the staging table.

### The upsert

- **Match key.** The selector resolves to properties that must equal the properties of a key or of a unique index
  (`IEntityType.GetKeys()`, `GetIndexes()` with `IsUnique`), as the baseline checks its conflict properties. A
  matched index with `GetFilter()` contributes its filter as the conflict target's predicate.
- **Update set** (FR-015, FR-017). `All` is the written columns minus the discriminator, the match key's columns and
  the primary key's. Nothing named: `All`. `SetProperties(list)`: the list. `SetAllExcept(list)`: `All` minus the
  list. Each `SetProperty` then adds its column or replaces its assignment. Only `SetProperty` calls: exactly those.
- **A key twice.** SQLSTATE `21000` from the statement becomes an `InvalidOperationException` that says the source
  holds a match key twice (FR-022).

### Expressions (FR-019 to FR-021)

`UpsertExpressionTranslator`, one visitor over the `(stored, incoming)` lambdas, producing text and parameters:

| Node | Becomes |
|---|---|
| A mapped scalar property of the first parameter, through complex properties | The column qualified by the target table's delimited name (`schema.table."column"`; the target has no alias) |
| The same of the second parameter | `EXCLUDED."column"` |
| A constant or a closure member | A parameter, typed by the mapping of the property it is compared with or assigned to, else by `IRelationalTypeMappingSource`; a value with a converter goes through it |
| `+ - * /` on numeric operands without a converter | The operator |
| `== !=` | `IS NOT DISTINCT FROM`, `IS DISTINCT FROM`, which gives C#'s nulls |
| `< <= > >=`, `&& \|\| !`, `??`, `?:` | The operator (as `(a < b) IS TRUE` where an operand can be null), `AND OR NOT`, `COALESCE`, `CASE` |
| The compiler's implicit conversions | Nothing for `T` to `T?`; `CAST` for a numeric widening; an enum compared as its number goes back to the enum |
| Anything else | `NotSupportedException` that prints the node |

It is deliberately not EF Core's query translator: binding these lambdas to it needs provider-facing internals for a
grammar of a dozen nodes.

### Read-back (FR-024 to FR-027)

- **What is returned**: the primary key, and every property whose column the insert leaves to the database (the
  resolver already knows them: identity and serial, a default with `ValueGenerated.OnAdd`, computed, on-add-or-update
  such as `xmin`).
- **Matching** is done by the database, never by the client and never by the position of the answer. Every source
  row carries its ordinal (`elarion_ordinal`, 1-based). For an upsert and for an insert that writes the primary key,
  the writing statement is a CTE whose `RETURNING` is joined back to the source on the match key (or the primary
  key), so the answer names each instance by its ordinal; the database compares the key as its unique index did (a
  collation, a time's precision, a numeric scale), where a dictionary of the provider's values on the client would
  miss rows. Where the database generates the key, the ordinal travels through `MERGE … RETURNING`.
- **A key twice with `DoNothing`**: the first instance in source order is read back, the second is left
  (`DISTINCT ON` the written row's `ctid`, ordered by the ordinal).
- **When instances change**: the answer is buffered in one typed array per returned column and assigned only after
  the statement and the call's own commit succeeded, so a failing call leaves every instance as it was. For that, a
  read-back over the arrays also runs in a transaction of its own when the context has none.
- **Assigning**: one compiled setter per returned column, the mirror of the compiled writers: read the provider
  value, run `ConvertFromProviderExpression`, assign through the property's member. A property without a setter or
  a field is refused at validation.

## Tests

In `tests/Elarion.Tests/BulkOperations`, against real PostgreSQL through the existing fixture (`postgres:17-alpine`),
one test per acceptance scenario, named after it.

| Class | Covers |
|---|---|
| `BulkInsertTests` (the existing integration tests) | FR-004, FR-007, FR-009, FR-010, FR-012, FR-031 |
| `BulkStandaloneTests` | FR-001 (a context built with `UseNpgsql` alone), FR-008 (a SQLite context), and a check that the package's project references no Elarion project |
| `BulkRowSecurityTests` | FR-011: a role without `BYPASSRLS` under a forced policy, an allowed set and a set with one refused row, for insert and upsert |
| `BulkUpsertTests` | FR-005, FR-006, FR-012 to FR-018, FR-022, FR-030; the test by a unique index asserts that the stored primary key is unchanged |
| `BulkUpsertConcurrencyTests` | FR-023: two connections upsert the same hundred keys in opposite orders, fifty rounds, no deadlock |
| `UpsertExpressionTests` | FR-019 to FR-021, with a parameter check for a captured string that holds a quote |
| `BulkReadBackTests` | FR-024 to FR-026, with a table whose default is random so that a positional match would fail; FR-027 through the version check as a unit, since the fixture runs 17 |
| `BulkMechanismTests` | The choice as a unit; FR-029 by reading `pg_stat_xact_sys_tables` for `pg_class` inside the call's transaction |
| `BulkValidationTests` | FR-028, each case without a database |
| `Analyzers/EntityWriterAnalyzerTests` | FR-032 |

FR-002, FR-003 and FR-033 are checked by the public API of the package in review.

## Benchmarks

`tests/Elarion.Benchmarks/BulkInsert`, real PostgreSQL, as the existing class does it.

- `PostgreSqlBulkInsertBenchmarks`: unchanged in what it compares; the plain insert has to stay at the hand-written
  importer (SC-003), including with the row-level security check in front of it.
- `PostgreSqlBulkUpsertBenchmarks`, new: 100, 1,000, 10,000 and 100,000 rows, half of them stored; the arrays and
  the staged mechanism forced through an internal switch, PhenX, EFCore.BulkExtensions.MIT and a hand-written
  `unnest` statement. It sets `ArrayThreshold` and answers SC-004 against the baseline's numbers, taken before the
  baseline's code goes. A second pair measures read-back by key and by ordinal.

The numbers go into ADR-0249, as ADR-0051 carries its table.

## Documentation and other files

- `docs/capabilities/bulk-operations.mdx`: rewritten from the spec's scenarios: setup is a package reference; insert;
  upsert; computed values; read-back with the parents-and-children example; transactions and the command timeout;
  row-level security; what is refused; the table beside EF Core's planned verbs.
- `docs/capabilities/data-rate-shaping.mdx`, `time-series.mdx`, `sql-mapping.mdx`, `index.mdx`,
  `docs/reference/packages.mdx`, `docs/reference/diagnostics.mdx`, `website/app/(home)/page.tsx`,
  `.agents/skills/elarion/SKILL.md` and the comment of `WriteBehindBuffer`: the upsert verb, the one package, no
  registration.
- `CHANGELOG.md`: the breaking change, what replaces what, and the two changed behaviors (the primary key is kept;
  `DoNothing` applies to the matched key only).
- Done with the decision: ADR-0051 marked superseded, `docs/consolidation.md`, the persistence rule in
  `.github/instructions/framework.instructions.md` and the glossary.

## Order of work

Five steps, each green on its own:

1. **One package.** The merge of the two projects, the provider check, no registration, the context's command
   timeout, row-level security through the staged mechanism. `ExecuteUpsertAsync` with `Match` and `DoNothing` and
   the default update over the baseline's staged path, with the primary-key rule, so the options bag can go in the
   same step. FR-001 to FR-005, FR-007 to FR-013, FR-015, FR-016, FR-031 to FR-033.
2. **The upsert in full.** `SetProperties`, `SetAllExcept` and `SetProperty` with a constant, the validation, the
   filtered index, key order, the key-twice error, the arrays mechanism, the transaction of the call's own. FR-006,
   FR-014, FR-017, FR-022, FR-023, FR-028 to FR-030.
3. **Expressions.** Value lambdas and `Where`. FR-018 to FR-021.
4. **The command pipeline.** Every statement but the copy as a command of the context, the check asked on every
   direct copy, small inserts through the arrays. FR-035, FR-029.
5. **Read-back.** FR-024 to FR-027.

Then the benchmarks, the published pages (FR-034) and the changelog.

## Open points the work has to settle

- Settled: `ArrayThreshold`, from the benchmark. The arrays beat the direct copy with its check by about 15 to 25 % for
  a plain insert of 100 to 1,000 rows (0.35 to 0.6 ms) and meet it at about 2,000, so a plain insert takes them up to
  `InsertArrayThreshold` (2,000); an upsert and a read-back take them up to `ArrayThreshold` (4,000).
  [ADR-0249](../docs/decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md#benchmarks)
  has the numbers.
- Settled: the cost of the `row_security_active` round trip before a direct copy. It is one round trip, 0.1 to
  0.5 ms on a local server, lost in the noise at 100,000 rows; a list up to `InsertArrayThreshold` does not send it.
  The check stays on every copy (FR-035).
- Array parameters for properties with value converters, nullable value types and mapped enums: the element type
  comes from the same `NpgsqlTypeMapping` the writers use; the tests of every value shape run through both
  mechanisms.
- Whether a `MERGE` insert fires the same triggers and defaults as the `INSERT` form in every case the tests cover
  (it is documented to); a trigger test settles it.
