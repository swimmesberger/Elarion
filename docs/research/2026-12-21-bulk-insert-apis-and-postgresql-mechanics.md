---
type: Research note
title: "Bulk insert on PostgreSQL: the APIs of other libraries, the EF Core team's designs, and what the database allows"
description: "What EFCore.BulkExtensions, linq2db, Entity Framework Extensions, PhenX, Npgsql.Bulk, FlexLabs.Upsert, SimpleBulks and Marten offer for bulk insert and upsert, what the EF Core team has designed for ExecuteInsert, ExecuteUpsert and ImportFrom, how Rails, Django, Ecto, SQLAlchemy and jOOQ name the same things, and what PostgreSQL's COPY, ON CONFLICT, MERGE and RETURNING allow, with probes on PostgreSQL 16 and 18; input for ADR-0249."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T10:00:00Z }
status: draft
stale_after: 2027-12-31
sources:
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/EFCore.BulkExtensions.Core/DbContextBulkExtensions.cs
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/EFCore.BulkExtensions.Core/BulkConfig.cs
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/EFCore.BulkExtensions.Core/TableInfo.cs
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/EFCore.BulkExtensions.PostgreSql/SqlAdapters/PostgreSql/PostgreSqlQueryBuilder.cs
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/README.md
  - https://github.com/borisdj/EFCore.BulkExtensions/blob/master/LICENSE.txt
  - https://github.com/borisdj/EFCore.BulkExtensions/issues/1638
  - https://github.com/borisdj/EFCore.BulkExtensions/issues/1701
  - https://github.com/videokojot/EFCore.BulkExtensions.MIT
  - https://github.com/linq2db/linq2db/blob/master/Source/LinqToDB.EntityFrameworkCore/LinqToDBForEFTools.ContextExtensions.cs
  - https://github.com/linq2db/linq2db/blob/master/Source/LinqToDB/Data/BulkCopyOptions.cs
  - https://github.com/linq2db/linq2db/blob/master/Source/LinqToDB/DataProvider/PostgreSQL/PostgreSQLOptions.cs
  - https://github.com/linq2db/linq2db/blob/master/docs/source/documentation/sql/bulk-copy.md
  - https://github.com/linq2db/linq2db/blob/v6.6.0/Source/LinqToDB/LinqExtensions/LinqExtensions.Upsert.cs
  - https://entityframework-extensions.net/bulk-insert
  - https://entityframework-extensions.net/bulk-merge
  - https://entityframework-extensions.net/bulk-insert-optimized
  - https://entityframework-extensions.net/temporary-table
  - https://entityframework-extensions.net/include-graph
  - https://dapper-plus.net/then-bulk-insert
  - https://github.com/PhenX/PhenX.EntityFrameworkCore.BulkInsert/blob/main/src/PhenX.EntityFrameworkCore.BulkInsert/Extensions/PublicExtensions.DbSet.cs
  - https://github.com/PhenX/PhenX.EntityFrameworkCore.BulkInsert/blob/main/src/PhenX.EntityFrameworkCore.BulkInsert/Options/OnConflictOptions.cs
  - https://github.com/PhenX/PhenX.EntityFrameworkCore.BulkInsert/blob/main/src/PhenX.EntityFrameworkCore.BulkInsert/Options/BulkInsertOptions.cs
  - https://github.com/PhenX/PhenX.EntityFrameworkCore.BulkInsert/blob/main/src/PhenX.EntityFrameworkCore.BulkInsert.PostgreSql/PostgreSqlBulkInsertProvider.cs
  - https://github.com/neisbut/Npgsql.Bulk/blob/master/src/Npgsql.Bulk/NpgsqlBulkUploader.cs
  - https://github.com/neisbut/Npgsql.Bulk/blob/master/src/Npgsql.Bulk/InsertConflictAction.cs
  - https://github.com/PostgreSQLCopyHelper/PostgreSQLCopyHelper/blob/master/README.md
  - https://github.com/artiomchi/FlexLabs.Upsert/blob/main/docs/usage.md
  - https://github.com/phongnguyend/EntityFrameworkCore.PostgreSQL.SimpleBulks/blob/main/src/EntityFrameworkCore.PostgreSQL.SimpleBulks/BulkInsert/BulkInsertBuilder.cs
  - https://github.com/JasperFx/marten/blob/master/docs/documents/storing.md
  - https://github.com/dotnet/efcore/issues/27333
  - https://github.com/dotnet/efcore/issues/29897
  - https://github.com/dotnet/efcore/issues/4526
  - https://github.com/dotnet/efcore/issues/27320
  - https://github.com/dotnet/efcore/issues/39919
  - https://github.com/dotnet/efcore/issues/29897#issuecomment-7151680302
  - https://github.com/dotnet/efcore/issues/4526#issuecomment-6902267019
  - https://github.com/dotnet/efcore/issues/4526#issuecomment-7403176139
  - https://github.com/dotnet/efcore/pull/39437
  - https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/what-is-new/ef-core-11.0/whatsnew.md
  - https://github.com/rails/rails/blob/main/activerecord/lib/active_record/relation.rb
  - https://github.com/django/django/blob/main/docs/ref/models/querysets.txt
  - https://github.com/elixir-ecto/ecto/blob/master/lib/ecto/repo.ex
  - https://github.com/sqlalchemy/sqlalchemy/blob/main/doc/build/core/connections.rst
  - https://www.jooq.org/doc/latest/manual/sql-execution/importing/importing-options/import-option-duplicates/
  - https://github.com/jackc/pgx/blob/master/copy_from.go
  - https://github.com/launchbadge/sqlx/blob/main/FAQ.md
  - https://www.postgresql.org/docs/current/sql-copy.html
  - https://www.postgresql.org/docs/current/sql-insert.html
  - https://www.postgresql.org/docs/18/sql-merge.html
  - https://www.postgresql.org/docs/current/populate.html
  - https://www.postgresql.org/docs/current/transaction-iso.html
  - https://www.postgresql.org/docs/release/18.0/
  - https://www.postgresql.org/docs/release/19.0/
  - https://github.com/postgres/postgres/blob/REL_18_STABLE/src/backend/commands/copy.c
  - https://github.com/postgres/postgres/blob/REL_18_STABLE/src/backend/commands/copyfrom.c
  - https://www.postgresql.org/message-id/510048.1681244547@sss.pgh.pa.us
  - https://www.postgresql.org/message-id/2587192.1726865228@sss.pgh.pa.us
  - https://github.com/npgsql/npgsql/blob/main/src/Npgsql/NpgsqlBinaryImporter.cs
  - https://www.npgsql.org/doc/copy.html
  - https://www.npgsql.org/doc/release-notes/10.0.html
  - https://github.com/npgsql/npgsql/issues/2779
  - https://www.tigerdata.com/blog/boosting-postgres-insert-performance
  - https://www.tigerdata.com/blog/benchmarking-postgresql-batch-ingest
  - https://sqg.dev/blog/java-postgres-insert-benchmark/
  - https://github.com/cocoindex-io/cocoindex/issues/2459
  - https://www.pgbouncer.org/features.html
  - https://www.credativ.de/en/blog/bloat-of-system-tables-due-to-big-number-of-created-and-dropped-relations
  - https://www.crunchydata.com/blog/postgres-18-old-and-new-in-the-returning-clause
---

# Bulk insert on PostgreSQL: other libraries' APIs, the EF Core team's designs, and what the database allows

This note is input for [ADR-0249](../decisions/0249-the-bulk-verbs-use-ef-core-s-words-in-a-shape-of-their-own-in-one-package-that-stands-alone.md) and
[spec 0090](../../specs/0090-bulk-insert.md). The question: Elarion ships a bulk insert for EF Core
([ADR-0051](../decisions/0051-postgresql-bulk-insert.md), `ExecuteInsertAsync`); is there a better API, and a faster or
safer way to run it on PostgreSQL?

## How it was researched

Three research agents read primary sources on 2026-12-21: the libraries' source files and READMEs, the EF Core
issues, the other frameworks' documentation, the PostgreSQL manual, release notes and source, the Npgsql source, and
published benchmarks. Every claim below goes back to a URL in `sources`. The products of ZZZ Projects (Entity
Framework Extensions, Dapper Plus) are closed source, so only their documentation was read, and it says little about
PostgreSQL. Claims an agent could not verify are marked *unverified*. Eleven claims about the database were then run
as statements against PostgreSQL 16.16 and 18.7 in local containers; [What was run here](#what-was-run-here) lists
them. No library was run. The two EF Core design comments were read in full a second time, through the GitHub API.

## What Elarion has today

`ExecuteInsertAsync` on `DbSet<TEntity>`, for `IEnumerable<T>` and `IAsyncEnumerable<T>`, returning the row count.
A plain insert is one binary `COPY` into the table, on the context's connection, inside its transaction, with one
compiled typed write per column and the value converters inlined. `BulkInsertOptions` holds a timeout,
`OnConflict` (`Throw`, `DoNothing`, `Update`) and `ConflictProperties`, a list of property names. A conflict mode
copies into a temporary table created and dropped per call and merges with `INSERT … SELECT … ON CONFLICT`. Two
packages, a public provider seam, and `UseElarionPostgreSqlBulkOperations()` on the context options. Generated
values are not read back.

Reading the code against the findings below shows these gaps:

- The conflict target is a list of strings, and the updated columns cannot be chosen: `Update` assigns every
  written column that is not in the target. With a unique index as the target that includes the primary key, so an
  upsert by a natural key overwrites the stored row's id with the incoming one.
- There is no condition on the update ("only when newer") and no value computed from the stored row (a counter).
- Without a transaction of the caller's, the staged path runs its four statements each on its own.
- A plain insert is always a direct `COPY`, which PostgreSQL refuses on a table whose row-level security applies to
  the role.
- ADR-0051 says an identity column declared `GENERATED ALWAYS` rejects explicit values. That holds for `INSERT`, not
  for `COPY`.
- The simplest call has to name its argument: `ExecuteInsertAsync(orders, cancellationToken: ct)`.

## .NET libraries

| Library | Entry point | On PostgreSQL | Conflict handling | Generated values | Input | Licence |
|---|---|---|---|---|---|---|
| EFCore.BulkExtensions 11.0 | `context.BulkInsertAsync(list, BulkConfig)` and seven sibling verbs on `DbContext` | Binary `COPY` into the table; any other mode copies into a staging table, then `INSERT … SELECT … ON CONFLICT`, then drops it | `BulkInsertOrUpdate`; `UpdateByProperties`, `PropertiesToIncludeOnUpdate`, all lists of strings; a raw SQL hook for the condition | `SetOutputIdentity` writes into the given objects, matched by key and otherwise by position | Materialized (`ToList`) | Free under USD 1M revenue, else from USD 1,000 a year |
| EFCore.BulkExtensions.MIT 10.22 | The same, over `IList<T>` | The same | The same | The same, with fixes | Materialized | MIT; no EF Core 11 package |
| linq2db.EntityFrameworkCore 11.0 | `context.BulkCopyAsync(options, source)` | Multi-row `INSERT … VALUES` by default; `COPY` only with `BulkCopyType.ProviderSpecific` | `ConflictAction.Ignore`, only in the multi-row mode; upsert is a separate `Upsert`/`Merge` API on `ITable<T>` | None from `BulkCopy` | `IEnumerable` and `IAsyncEnumerable` | MIT |
| Entity Framework Extensions 11.106 | `context.BulkInsertAsync(list, options => …)`, `BulkMerge`, `BulkSynchronize` | *Unverified*: the documentation describes SQL Server | Over a hundred options named per operation, some with a database's name in them | Written into the given objects by default | List; streaming is an option that turns output off | Commercial |
| PhenX 0.6 | `set.ExecuteBulkInsertAsync(entities, configure, onConflict)` on `DbSet` and `DbContext` | Binary `COPY` into the table; a conflict clause or a returning verb copies into a temporary table first | `OnConflictOptions<T>` with `Match`, `Update`, `Where` as lambdas, `RawWhere` as SQL | `ExecuteBulkInsertReturnEntitiesAsync` answers new entities through `FromSqlRaw`, in no stated order | `IEnumerable`, streamed | MIT |
| Npgsql.Bulk | `new NpgsqlBulkUploader(context).Insert(entities)` | Temporary table with `ON COMMIT DROP`, then `INSERT … SELECT … ORDER BY __index … RETURNING` | `InsertConflictAction.DoNothing…`/`Update…`, targets partly as SQL text | Written into the given objects by position; skipped when a conflict action is set | Materialized | MIT; last push 2025 |
| FlexLabs.Upsert | `set.UpsertRange(rows).On(…).WhenMatched((existing, incoming) => …).RunAsync()` | Parameterized `INSERT … ON CONFLICT`; its README says it is no bulk loader | `On`, `WhenMatched`, `Exclude`, `NoUpdate`, `UpdateIf`, all lambdas | `RunAndReturnAsync` | List | MIT |
| SimpleBulks for PostgreSQL | `BulkInsertAsync(rows, columns, options)`, `BulkMergeAsync(rows, id, update, insert, options)` | `COPY`; for generated ids a temporary table with an index column and `MERGE … ON 1 = 0 … RETURNING a.id, b.idx` | Positional column lambdas | Ids, exactly correlated, on PostgreSQL 17 or later | *Unverified* | MIT |
| Marten | `store.BulkInsertAsync(docs, BulkInsertMode.X)` | Binary `COPY`; a mode other than the default copies into a temporary table | An enum: `InsertsOnly`, `IgnoreDuplicates`, `OverwriteExisting`, `OverwriteIfVersionMatches` | Not needed: ids are assigned before the copy | Collection with a batch size | MIT |

What the sources say beyond the table:

- **EFCore.BulkExtensions.** One mutable `BulkConfig` serves every verb and every database, so it carries options
  that do nothing on PostgreSQL (`ConflictOption`, the SQL Server hints) and one verb that throws there
  (`BulkInsertOrUpdateOrDelete`). The staging table is an ordinary table unless `UseTempDB` is set. When
  `UpdateByProperties` names columns without a unique index, the library creates one with
  `CREATE UNIQUE INDEX CONCURRENTLY` and drops it afterwards, which cannot run inside a transaction. The positional
  write-back sits behind a comment in the source that asks whether `COPY` keeps the order. `IncludeGraph` sorts the
  object graph and copies keys into foreign keys; its README limits it to SQL Server.
- **linq2db.** `LinqToDBForEFTools.Initialize()` is a static call an application makes once. Binary `COPY` needs type
  hints for `jsonb`, `interval`, `date` and others, because the bulk path does not go through EF Core's type mapping.
  Version 6.6 added a typed `Upsert` with `Match((t, s) => …)`, `Insert`, `Update` and `When`; a set of rows or a
  match that is not the primary key is lowered to `MERGE`.
- **Entity Framework Extensions.** `BulkInsertOptimized` answers an analysis that says why the fast path was not
  taken. `TemporaryTableMinRecord` (20) switches to inline SQL below a row count. Graph insert takes its per-type
  options through type checks in one callback.
- **PhenX.** The lambda parameters are named `(inserted, excluded)`, where `inserted` is the stored row, and the
  README's comments disagree with each other about that. A collection known to be empty throws. `BatchSize` is
  documented as not applying to PostgreSQL. The temporary table has neither `ON COMMIT DROP` nor an explicit drop in
  the PostgreSQL provider, as far as the source was read.
- **Dapper Plus.** `BulkInsert(orders).ThenForEach(o => o.Items.ForEach(i => i.OrderId = o.Id)).ThenBulkInsert(o => o.Items)`:
  the parent's keys reach the children through code the caller writes and can read.

## What the EF Core team has designed

EF Core 10 and 11 shipped nothing here. The team's plan is four operations, each its own issue. Two of them have a
written design by a team member (Andriy Svyryd), posted in November 2026 and edited on 4 December 2026; they were
read in full for this note, through the GitHub API, on 2026-12-21.

| Issue | Title | State on 2026-12-21 | What it is |
|---|---|---|---|
| [#29897](https://github.com/dotnet/efcore/issues/29897) | Non-tracking ExecuteInsert | Open, backlog, labelled `consider-for-next-release` | Insert rows the client holds, as an `INSERT` |
| [#4526](https://github.com/dotnet/efcore/issues/4526) | Single-table ExecuteUpsert | Open, milestone 12.0.0, 134 comments | Insert rows, updating or leaving the ones that match a unique key |
| [#39919](https://github.com/dotnet/efcore/issues/39919) | Single-table ExecuteMerge | Open, backlog, no comments | The general `MERGE`, split off on 4 December when #4526 was cut down to upsert |
| [#27333](https://github.com/dotnet/efcore/issues/27333) | Bulk import | Open, backlog, labelled `needs-design` | The database's native loader behind `ImportFrom` |
| [#27320](https://github.com/dotnet/efcore/issues/27320) | Merge/upsert data across tables in bulk | Open, backlog | `INSERT … SELECT` between tables, not client rows |

Nothing is merged. Both designs end in a work list that still contains the entry points themselves, API review and
the question of an experimental status. The upsert design was renamed and narrowed two weeks before this note.

### `ExecuteInsert` ([design](https://github.com/dotnet/efcore/issues/29897#issuecomment-7151680302))

```csharp
Task<int> ExecuteInsertAsync<TEntity>(this IQueryable<TEntity> target,
    IEnumerable<TEntity> entities, CancellationToken cancellationToken = default);

Task<int> ExecuteInsertAsync<TTarget, TSource>(this IQueryable<TTarget> target,
    IEnumerable<TSource> source, Action<InsertSettersBuilder<TTarget, TSource>> propertyMappings,
    CancellationToken cancellationToken = default);

IAsyncEnumerable<TResult> ExecuteInsertReturningAsync<TEntity, TResult>(this IQueryable<TEntity> target,
    IEnumerable<TEntity> entities, Expression<Func<TEntity, TResult>> returning,
    CancellationToken cancellationToken = default);
// plus the two-type returning overload, and a synchronous twin of each

public sealed class InsertSettersBuilder<TTarget, TSource> {
    SetProperty<TProperty>(Expression<Func<TTarget, TProperty>> propertyExpression,
                           Expression<Func<TSource, TProperty>> valueExpression);
    SetProperty<TProperty>(Expression<Func<TTarget, TProperty>> propertyExpression, TProperty value);
}
```

- **Contract.** Always an `INSERT`, never a `MERGE`. A unique violation is an error; there is no conflict option,
  and the design points to `ExecuteUpsert` for that. No concurrency-token checks. The answer is the number of rows
  inserted. An empty source answers 0 and sends no command; a null source is an argument error.
- **Transport.** Parameterized `VALUES` in batches by default, and the design says it is not a specialized bulk
  loader. It also says a provider can choose another transport that keeps the insert-only contract, and that no API
  to choose the transport is exposed.
- **Atomicity.** Not promised across batches; the shared transaction and retry infrastructure governs.
- **What is written.** The mapped, writable properties of the entities, with value generation, save behavior and
  converters respected. Keyless entity types can be inserted.
- **Property mappings** are for a source type other than the entity and for shadow properties:
  `SetProperty(b => EF.Property<int>(b, "TenantId"), tenantId)`. They add to the default bindings from members of
  the same name. The value lambda sees the source row only.
- **Returning.** A projection of the inserted row, as a deferred sequence that runs the insert again when
  enumerated again. Generated values are results and are never assigned to the source objects. The results follow no
  source order, and the design states that generated identities alone do not tell which source row a result belongs
  to.
- **PostgreSQL.** Parameterized `INSERT … VALUES`, `RETURNING` for the projection.

### `ExecuteUpsert` ([design](https://github.com/dotnet/efcore/issues/4526#issuecomment-6902267019), [re-scoped](https://github.com/dotnet/efcore/issues/4526#issuecomment-7403176139))

```csharp
Task<int> ExecuteUpsertAsync<TEntity>(this IQueryable<TEntity> target,
    IEnumerable<TEntity> source, Action<UpsertBuilder<TEntity, TEntity>>? buildUpsert = null,
    CancellationToken cancellationToken = default);                      // matches on the primary key

Task<int> ExecuteUpsertAsync<TTarget, TSource>(this IQueryable<TTarget> target,
    IEnumerable<TSource> source, Action<UpsertMatchBuilder<TTarget, TSource>> buildMatch,
    Action<UpsertBuilder<TTarget, TSource>> buildUpsert, CancellationToken cancellationToken = default);
// plus ExecuteUpsertReturning[Async] with a projection, and synchronous twins

public sealed class UpsertMatchBuilder<TTarget, TSource> {
    Match<TKey>(Expression<Func<TTarget, TKey>> targetKey, Expression<Func<TSource, TKey>> sourceKey);
}
public sealed class UpsertBuilder<TTarget, TSource> {
    WhenNotMatched(Action<UpsertInsertBuilder<TTarget, TSource>> setPropertyCalls);
    WhenMatched(Action<UpsertUpdateBuilder<TTarget, TSource>> buildAction);
}
public sealed class UpsertUpdateBuilder<TTarget, TSource> {
    SetProperty<TProperty>(Expression<Func<TTarget, TProperty>> propertyExpression,
                           Expression<Func<TTarget, TSource, TProperty>> valueExpression);
    SetProperty<TProperty>(Expression<Func<TTarget, TProperty>> propertyExpression, TProperty value);
    Where(Expression<Func<TTarget, TSource, bool>> condition);
    void DoNothing();
}
```

```csharp
await context.Products.ExecuteUpsertAsync(productRows,
    match => match.Match(t => t.Sku, s => s.Sku),
    upsert => upsert.WhenMatched(u => u
        .SetProperty(t => t.Price, (t, s) => s.Price)
        .Where((t, s) => s.Price > t.Price)),
    cancellationToken);
```

- **Match.** The one-type overload always matches on the primary key. Another unique key needs the two-type overload,
  also when source and target are the same type; several `Match` calls or an anonymous type make a composite key. The
  key must be a usable unique arbiter. A conflict on a different unique key stays an error.
- **`WhenMatched`.** Left out, every property is updated. `DoNothing()` leaves a matching row unchanged. Setters name
  the updated columns one by one; there is no "all but these". The value lambda sees the stored row and the incoming
  one, in that order.
- **`Where`** conditions the update only. A stored row that fails it stays matched: it is not updated and not
  inserted. At most one condition.
- **`WhenNotMatched`** sets the insert's columns explicitly. Inserting cannot be switched off.
- **Not in it**: deletes, insert conditions, automatic concurrency checks, removing duplicate source keys (the
  design names the outcome provider-specific: PostgreSQL rejects a key twice), a graph, a bulk loader.
- **Count.** Insert and update actions, without skipped rows.
- **Returning.** The new image of inserted and updated rows; skipped and unchanged rows produce nothing. Generated
  values are returned, not assigned to source objects. On order the two designs disagree: the insert design says
  results follow no source order, the upsert design says to keep a source-order contract.
- **PostgreSQL.** `INSERT … ON CONFLICT (key) DO UPDATE SET … WHERE …` or `DO NOTHING`. PostgreSQL's own extras
  (`DO SELECT`, lock modes, old and new images) are left out of the portable API. The PostgreSQL translation is
  assigned to a community contributor.
- **Transport.** As for insert: parameterized `VALUES` by default, a provider may choose another, no option for it.

### Bulk import ([#27333](https://github.com/dotnet/efcore/issues/27333))

`ctx.Blogs.ImportFrom(blogs)`, with `ImportFromAsync` over `IEnumerable` and `IAsyncEnumerable`: the native loader
(binary `COPY` on PostgreSQL), non-tracking, no generated values read back, a fallback through plain inserts, and a
hook for provider-specific options. A team member stated in 2022 that upsert and delete-if-missing are outside it.
The issue still needs design. A community draft pull request ([#39437](https://github.com/dotnet/efcore/pull/39437),
updated on the day of this note) prototypes `DbSet.ImportFromAsync`; the team asked for a measurement of the API's
overhead against the native loader on every database before it decides whether this belongs in core or in each
provider.

### What this means for a package that wants to be migrated from

- **The calls can be the same.** `db.Orders.ExecuteInsertAsync(orders, ct)` and the two `ExecuteUpsertAsync` shapes
  are plain calls with lambdas. A package that offers them with the same names, parameter order and lambda shapes
  is replaced by removing its `using`.
- **The contract allows a faster transport.** Both designs let a provider send the rows another way as long as the
  semantics hold. Binary `COPY` and one statement over arrays keep them: an insert, a unique violation as an error,
  the count of rows written.
- **Which one runs, once both exist.** An extension on `DbSet<TEntity>` is a better match than one on
  `IQueryable<TEntity>` for a call on a set, so the package's method is chosen while its namespace is imported, and
  EF Core's when it is not. No call becomes ambiguous, by C#'s rule that the better conversion of the receiver wins.
  EF Core's methods do not exist yet, so this was compiled against stand-ins with the designs' signatures in a
  second namespace (see the last rows of the table below). A type named explicitly (`UpsertBuilder<,>`) would be
  ambiguous in a file that imports both namespaces. A call that uses a member the package lacks binds to EF Core's
  method, and so to its transport.
- **The same holds for a package that keeps the verbs and changes the builder.** With one flat builder
  (`u => u.Match(t => t.Key).DoNothing()`) in place of the designs' nested ones, a lambda binds only to the builder
  that has its members, so a call in the package's shape binds to the package and one in the designs' shape to EF
  Core. Such a package is not replaced by removing a `using`; each upsert is rewritten by hand.
- **A wider answer converts.** `long written = await …` compiles against `Task<long>` and against `Task<int>`.
- **Where the designs are thinner than what a bulk path needs**: no `IAsyncEnumerable` source for insert and upsert;
  no assignment of generated values to the source objects, and no way to tell which result belongs to which source
  row; no "every column but these"; no atomicity across batches; nothing about row order and deadlocks, filtered
  unique indexes or row-level security; the token after an optional builder, so the shortest upsert call has to
  name it.
- **The risk.** The design is two weeks old in its current form, has API review ahead and may ship as experimental.
  Whoever copies it now follows at least one more round of changes.

## Other ecosystems

| | Call | On conflict, by default | Conflict target | Updated columns | Generated values |
|---|---|---|---|---|---|
| Rails | `insert_all`, `insert_all!`, `upsert_all` | `insert_all` skips, `insert_all!` raises, `upsert_all` updates | `unique_by:`; otherwise every unique index | Every column but the primary key and the target; or `update_only:`; or SQL | `returning:` answers rows, no models |
| Django | `bulk_create(objs, ignore_conflicts, update_conflicts, update_fields, unique_fields)` | Error | `unique_fields` | `update_fields`, required | The given objects get their primary keys; not with `ignore_conflicts` |
| Ecto | `insert_all(schema, entries, on_conflict:, conflict_target:, returning:)` | `:raise` | `conflict_target:` | `:replace_all`, `{:replace, fields}`, `{:replace_all_except, fields}`, or a query | `returning:` answers rows |
| SQLAlchemy 2 | `insert(t).on_conflict_do_update(index_elements, index_where, set_, where)` | Error | `index_elements`, with `index_where` for a partial index | Explicit, over `excluded` | `RETURNING`; the order is not promised unless asked for |
| jOOQ loader | `loadInto(T).onDuplicateKeyUpdate()/Ignore()/Error()` | Error | The table's keys | All | None |

Shared by all but Rails: a conflict is an error unless the caller says otherwise. Shared by Rails, Ecto and FlexLabs:
"every column except" and "only these columns" as the two shortcuts for the update. SQLAlchemy is the only one that
carries a partial index's predicate. pgx (Go) has `CopyFrom` over a pull source and nothing else; sqlx (Rust) has no
`COPY` and documents `INSERT … SELECT * FROM unnest($1::text[], $2::bool[])`, one array per column, which composes
with `ON CONFLICT` and `RETURNING` because it is an ordinary statement.

## What PostgreSQL allows

### COPY

- `COPY … FROM STDIN` has no `RETURNING` and no `ON CONFLICT`. It is one statement: an error leaves no row visible.
- It fires triggers and checks constraints, and skips rules. A `BEFORE` row trigger or a volatile default makes it
  insert row by row.
- **Row-level security.** The manual says `COPY FROM` is not supported for a table with row-level security; the source
  raises the error only when the policy applies to the role. Run here: a role under a forced policy gets
  `COPY FROM not supported with row-level security`, on 16 and on 18. The same rows copied into a temporary table and
  inserted from there are accepted, and the policy's check then refuses a row of another tenant.
  `row_security_active('table')` answers whether the policy applies to the current role.
- **Identity columns.** `COPY` writes the value it is given, also into a `GENERATED ALWAYS` column (run here). A
  generated column (`GENERATED ALWAYS AS (…) STORED`) cannot be in the column list. A column left out gets its default.
- **Binary format is strict.** The bytes must be the column type's own: an `int` sent to a `bigint` column breaks the
  stream. `ON_ERROR ignore` (17), `REJECT_LIMIT` (18) and `ON_ERROR set_null` (19) are for text and CSV only.

### The Npgsql importer

`BeginBinaryImportAsync`, `StartRowAsync`, `WriteAsync<T>(value, NpgsqlDbType)` or `(value, dataTypeName)`,
`WriteNullAsync`, `CompleteAsync` answering the server's row count. Disposing without completing cancels the copy and
reverts it. Npgsql checks nothing against the target column; its documentation asks for the overload that names the
type. A server error surfaces at `CompleteAsync` and, inside a transaction, leaves the transaction aborted. An
exception while a value is written breaks the connection. No other command can run on the connection while an import
is open. Since Npgsql 10 the infinite timeout is `Timeout.InfiniteTimeSpan`.

### Other ways to send many rows, and what was measured

- Multi-row `INSERT … VALUES` is capped at 65,535 parameters and is planned anew for each row count.
- `INSERT … SELECT * FROM unnest(…)` takes one array per column: one statement text for any number of rows, so it can
  be prepared. `unnest` flattens an array of arrays (run here), so a column that is itself an array cannot travel
  this way.
- Published numbers, none of them Elarion's:

| Source | Finding |
|---|---|
| [npgsql#2779](https://github.com/npgsql/npgsql/issues/2779), 2023 run, PostgreSQL 14 to 16 | Arrays against `COPY`: 0.53 ms against 0.75 ms at 100 rows, 2.8 against 3.9 at 1,000, 19 against 17 at 10,000, 200 against 100 at 100,000 |
| [sqg.dev](https://sqg.dev/blog/java-postgres-insert-benchmark/), Java, PostgreSQL 18 | Arrays lead at 100 rows; `COPY` leads from 1,000 rows and is 2.5 to 3 times as fast from 10,000 |
| [Tiger Data](https://www.tigerdata.com/blog/boosting-postgres-insert-performance) | Arrays against multi-row `VALUES` at 1,000 rows: 2.1 times as fast with three columns, 5 times with ten, saved in planning |
| [cocoindex#2459](https://github.com/cocoindex-io/cocoindex/issues/2459), PostgreSQL 17, 15 columns | A staging table costs a fixed 6 to 8 ms per call: at 100 rows 4.5 ms through arrays against 9.5 ms through `COPY` and a temporary table; at 631,000 rows the staging table wins, 6.0 s against 7.9 s |

So `COPY` wins on volume, arrays win on small sets, and the crossing lies between 1,000 and 10,000 rows. No source
measured where an upsert through a staging table overtakes one through arrays.

### Conflicts

- `ON CONFLICT (columns) DO UPDATE` needs a unique index or constraint on exactly those columns. For a partial unique
  index the target must repeat the index's predicate: `ON CONFLICT (name) WHERE deleted_at IS NULL` (run here: without
  the predicate the statement is refused). `DO NOTHING` may leave the target out.
- **A key twice in one statement** fails with SQLSTATE 21000, "cannot affect row a second time" (run here). `DO
  NOTHING` accepts it and keeps the first.
- In Read Committed, `ON CONFLICT DO UPDATE` promises that each row is inserted or updated. `MERGE` does not: two
  sessions inserting the same key at once end in a unique violation.
- **Deadlocks.** Row locks are taken in the order the rows are processed, so two upserts of the same keys in different
  orders can deadlock. Tom Lane's answer on the mailing list, and incident.io's fix in production, is to sort the
  rows by key in every writer.
- **Was the row inserted or updated?** `RETURNING (xmax = 0)` works (run here) and relies on an artifact of the
  locking implementation. PostgreSQL 18 has `RETURNING old.*, new.*`, where `old` is null for an inserted row (run
  here). A row the update's `WHERE` turned down is not returned.
- **PostgreSQL 19** (released 2026-11-19) adds `ON CONFLICT DO SELECT … RETURNING`, which answers the stored row for a
  conflicting one without writing it.

### Matching returned rows to the rows that were sent

`RETURNING` of an `INSERT` sees only the target table, and its order is unspecified: Tom Lane has said more than once
that an `ORDER BY` in the `SELECT` promises nothing about the order in which the insert acts or answers, and that
parallel insert would break the habit. What is sound:

1. Return a key the client already knows, and match on it: a client-assigned key, or the conflict target.
2. On PostgreSQL 17 or later, `MERGE … USING (source with an ordinal) ON false WHEN NOT MATCHED THEN INSERT …
   RETURNING source.ordinal, target.id`: `MERGE` may return source columns (run here on 18; a syntax error on 16).
   SimpleBulks does this.
3. SQLAlchemy sorts the returned serial or identity values and pairs them with the input order, on the claim that an
   `INSERT … SELECT … ORDER BY` creates them in order. It is the weakest of the three, given the paragraph above.

Taking the values from the sequence beforehand is a fourth way and needs a privilege an application role often lacks:
a role that may insert into a table with an identity column may not call `nextval` on its sequence (run here).

### Temporary staging tables

- `CREATE TEMP TABLE … ON COMMIT DROP` lives for one transaction, which is also the only form PgBouncer's
  transaction pooling supports.
- `CREATE TEMP TABLE s ON COMMIT DROP AS SELECT a, b FROM target WITH NO DATA` gives the columns their exact types and
  no constraints (run here).
- Every created and dropped table leaves dead rows in the catalogs. Measured here on 18.7: 730 staging tables of eight
  columns left 18,250 dead rows in `pg_attribute`, 4,380 in `pg_depend`, about 2,200 in `pg_class` and 1,460 in
  `pg_type`, that is about 25, 6, 3 and 2 per table. credativ and Percona describe production systems where this
  bloat made catalog access slow and autovacuum take exclusive locks.
- Autovacuum does not analyze a temporary table. An insert that only reads it front to back needs no statistics.

## What was run here

PostgreSQL 16.16 and 18.7 (`postgres:16-alpine`, `postgres:18-alpine`), `psql`, 2026-12-21. Same result on both unless
said.

| Statement | Result |
|---|---|
| `COPY t FROM STDIN` as a role under a forced row-level security policy | `ERROR: COPY FROM not supported with row-level security` |
| The same rows copied into a temporary table, then `INSERT … SELECT` | Accepted; a row the policy's check refuses fails the insert |
| `row_security_active('t')` as the owner and as that role | `f`, `t` |
| `COPY` of an explicit value into a `GENERATED ALWAYS AS IDENTITY` column | Accepted |
| `nextval` of an identity column's sequence by a role with `INSERT` on the table | `permission denied for sequence` |
| `INSERT … SELECT FROM unnest(array[1,1], …) ON CONFLICT (k) DO UPDATE` | `ERROR: ON CONFLICT DO UPDATE command cannot affect row a second time`; with `DO NOTHING`, one row |
| `… ON CONFLICT (k) DO UPDATE … RETURNING k, (xmax = 0)` | `f` for the updated row, `t` for the inserted one |
| `MERGE … ON false WHEN NOT MATCHED THEN INSERT … RETURNING s.ord, t.id` | 18: each ordinal with its id. 16: syntax error |
| `… ON CONFLICT … RETURNING old.n, new.n, (old.k IS NULL)` | 18: as documented. 16: error |
| `ON CONFLICT (name) DO NOTHING` against a partial unique index, without and with its predicate | Refused without, accepted with |
| `unnest(array[array[1,2], array[3,4]])` | Four rows |
| A C# program with the designs' signatures on `IQueryable<T>` in one namespace and the same signatures on a `DbSet<T>` stand-in in another, both imported, .NET 10 SDK | Every call on the set compiles and binds to the second namespace's method; a lambda that uses `WhenNotMatched`, which only the first namespace has, binds to that namespace's method; a call through `IQueryable<T>` binds there too; `long n = await …` compiles |
| The same program with one flat `UpsertBuilder<T>` (`Match`, `SetProperty`, `SetProperties`, `SetAllExcept`, `Where`, `DoNothing`) in the second namespace | Calls in the flat shape bind to the second namespace; calls in the designs' nested shape, and with their two builder arguments, bind to the first; nothing is ambiguous, and the two `UpsertBuilder` types differ in arity |

One timing was taken and is rough: inside one server-side loop, an upsert of 100 rows through a created and dropped
temporary table took about 1 ms longer per call than the same upsert through arrays (7.0 ms against 5.9 ms), and was
about 8 % faster at 1,000 and 10,000 rows. Round trips are not in these numbers, and the loop ran in one transaction,
which inflates both sides. The benchmark the plan asks for has to settle the threshold.

## What this suggests

Adopt:

- An error as the default for a conflict (EF Core, Ecto, Django, jOOQ, Marten), and conflict handling the caller asks
  for in typed lambdas: the target, the updated columns as "all", "only these" or "all but these", a value computed
  from the stored and the incoming row, and a condition (FlexLabs, linq2db's `Upsert`, EF Core #4526, Ecto).
- EF Core's planned verbs, `ExecuteInsertAsync` and `ExecuteUpsertAsync`, its split between them, its words
  (`Match`, `SetProperty`, `Where`, `DoNothing`) and its meaning. Whether also its shape, call for call, is a choice
  between a migration by removing a `using` and shorter calls until then: its nesting and its key named twice serve
  a source of another type, which a package for entities does not have.
- Lists of columns for the two commonest partial updates, "only these" and "all but these" (Rails' `update_only`,
  Django's `update_fields`, EFCore.BulkExtensions' include and exclude lists), as typed selectors.
- The primary key and the conflict target kept out of the default update (Rails, FlexLabs).
- A partial index's predicate carried with the target (SQLAlchemy).
- One entry point that chooses the mechanism from what was asked (PhenX), and never a slower one in silence
  (linq2db's default is the counter-example).
- Generated values written into the given objects only on request, because it changes the statement
  (EFCore.BulkExtensions, Entity Framework Extensions), and matched by key or by `MERGE`'s source ordinal, never by
  position (SimpleBulks, Tom Lane).
- The caller's transaction, a transaction of the call's own when there is none, and `ON COMMIT DROP` (Npgsql.Bulk,
  PhenX, PgBouncer's table).
- Rows applied in key order (Tom Lane, incident.io).
- `IEnumerable` and `IAsyncEnumerable`, no count required, and 0 for an empty source (EF Core #27333 and #29897).
- The parent's keys carried to the children by code the caller writes (Dapper Plus), instead of a graph walk.

Avoid:

- One options bag for every verb and database, with names as strings and options that do nothing
  (EFCore.BulkExtensions).
- A database's name in an option (`UsePostgreSql…` in Entity Framework Extensions).
- Raw SQL hooks for the condition (EFCore.BulkExtensions, Entity Framework Extensions, PhenX's `RawWhere`).
- Hidden DDL beyond a temporary table: a permanent staging table, a unique index created on the fly
  (EFCore.BulkExtensions).
- A skip of conflicting rows as the default (Rails' `insert_all`).
- Positional write-back (EFCore.BulkExtensions, Npgsql.Bulk), and write-back that silently stops in one mode
  (Npgsql.Bulk, Django).
- Hidden materialization of a stream (EFCore.BulkExtensions, Npgsql.Bulk, Django).
- Options that do not apply to the database in use (PhenX's `BatchSize`), a throw on an empty collection (PhenX),
  misleading parameter names (PhenX).
- A static initialization call (linq2db), and a registration step where the provider can be read from the context.
- Words of one's own for what EF Core is about to name: every surveyed library has them, and none of them will
  read like EF Core's when it ships.
