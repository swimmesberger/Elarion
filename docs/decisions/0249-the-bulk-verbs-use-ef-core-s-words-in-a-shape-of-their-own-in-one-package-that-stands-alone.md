---
type: Architecture Decision Record
title: "ADR-0249: The bulk verbs use EF Core's words in a shape of their own, in one package that stands alone"
description: "The EF Core bulk package offers ExecuteInsertAsync and ExecuteUpsertAsync on DbSet. The verbs, the words (Match, SetProperty, Where, DoNothing) and the meaning are the EF Core team's design; the shape is the best one found, not a compatible one: one flat builder, a match key named once, SetProperties and SetAllExcept for lists of columns, stream sources, and read-back of the stored key and generated values into the given instances, matched by key or by a source ordinal. Every call is atomic, keeps the stored primary key, applies rows in key order and works under row-level security; the call picks binary COPY, one statement over arrays or a staging table by itself; one package that references only the Npgsql EF Core provider, without registration and without a database's name in its API. Supersedes ADR-0051."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-21T16:00:00Z }
status: stable
---
# ADR-0249: The bulk verbs use EF Core's words in a shape of their own, in one package that stands alone

- Status: Accepted
- Date: 2026-12-21
- Amended by: [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (the bulk verbs are no longer extended, and begin their own transaction on the connection)
- Supersedes: [ADR-0051](0051-postgresql-bulk-insert.md)
- Related: [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0038](0038-client-assigned-entity-identity.md) (client-assigned keys),
  [ADR-0174](0174-binary-copy-on-the-sql-session.md) (copy-in on the SQL tier),
  [ADR-0107](0107-a-shared-entity-names-the-module-that-writes-it.md) (the analyzer that knows the write verbs),
  [ADR-0177](0177-postgresql-16-is-the-minimum.md) (PostgreSQL 16 is the minimum),
  [spec 0090](../../specs/0090-bulk-insert.md), the
  [research note](../research/2026-12-21-bulk-insert-apis-and-postgresql-mechanics.md) this decision rests on

## Context

Elarion is built on the SQL session first and on EF Core second, and [the consolidation page](../consolidation.md)
keeps the EF Core adapter as a closed list. Bulk insert is the one item on that list that is useful without the
framework: every application on EF Core and PostgreSQL meets the import, the backfill or the periodic flush that
`SaveChanges` is too slow for, and the libraries that answer it are revenue-gated, commercial, or carry a second
query engine. A package that needs nothing of Elarion serves those applications and Elarion's own.

[ADR-0051](0051-postgresql-bulk-insert.md) built the fast path well: binary `COPY` on the context's connection, at
the speed of a hand-written importer. A survey of eight libraries, six other ecosystems and PostgreSQL's rules
([research note](../research/2026-12-21-bulk-insert-apis-and-postgresql-mechanics.md)) found what is wrong around it:

1. The conflict target is a list of property names; the updated columns cannot be chosen; there is no condition and
   no computed value.
2. `Update` assigns every written column outside the target, the primary key included, so an upsert by a natural
   key replaces the stored row's id.
3. Nothing comes back, so an application with identity keys cannot insert parents and then their children.
4. Every upsert creates and drops a temporary table, four statements for a flush of a hundred rows, and each
   table of eight columns leaves about 36 dead rows in the system catalogs (measured). A write-behind buffer that
   flushes every few seconds does that all day.
5. A direct `COPY` is refused on a table whose row-level security applies to the role (verified on PostgreSQL 16
   and 18).
6. Two packages, a public provider seam and a registration call stand between an application and its first bulk
   insert. They exist for a second database that is not planned (ADR-0226).

In November and December 2026 the EF Core team wrote down its own designs
([research note](../research/2026-12-21-bulk-insert-apis-and-postgresql-mechanics.md#what-the-ef-core-team-has-designed)):
`ExecuteInsertAsync(entities)`, where a unique violation is an error, and `ExecuteUpsertAsync` with builders
(`Match`, `WhenMatched`, `SetProperty`, `Where`, `DoNothing`), the latter scheduled for EF Core 12. Both allow a
provider to send the rows by another transport that keeps the contract. They are the best-argued vocabulary in the
survey, and they will be what .NET developers know. Their shape, though, is built for a source of another type
than the entity and for `MERGE`'s clauses: a key named twice, a builder inside a builder, two builder arguments.
And they leave out what a bulk path needs: stream sources, lists of columns, and a way to tell which generated key
belongs to which object.

The package is before 1.0, and compatibility with ADR-0051's surface is not a goal.

## Decision

### 1. One package that stands alone

`Elarion.EntityFrameworkCore.BulkOperations` references `Npgsql.EntityFrameworkCore.PostgreSQL` and nothing else. It
references no Elarion package, so any EF Core application can use it. `Elarion.BulkOperations.PostgreSql`,
`UseElarionPostgreSqlBulkOperations()`, `BulkInsertOptions`, `BulkInsertConflictBehavior` and the public seam
(`IBulkInsertProvider`, `BulkInsertTarget`, `BulkInsertColumn`, `BulkInsertTargetResolver`) go; the column rules stay
as internal code.

There is no registration. A call reads the provider from the context and refuses any other than Npgsql by name,
before it touches the database. No type, method or option carries a database's name: the implementation is
PostgreSQL's, the API says what happens, not how.

The package stays out of the merge into `Elarion.EntityFrameworkCore` that the consolidation page proposed, because
that package needs the framework.

### 2. EF Core's verbs, words and meaning; the best shape, not a compatible one

```csharp
// Insert; a unique violation fails the call
await db.Orders.ExecuteInsertAsync(orders, ct);

// Upsert by primary key, every column
await db.Counters.ExecuteUpsertAsync(counters, ct);

// Insert what is new, leave what exists, by a unique key
await db.Tags.ExecuteUpsertAsync(tags, u => u.Match(t => t.Name).DoNothing(), ct);

// Only these columns take the incoming values
await db.Prices.ExecuteUpsertAsync(prices, u => u
    .Match(p => new { p.Sku, p.Currency })
    .SetProperties(p => new { p.Amount, p.UpdatedAt }), ct);

// Every column but one
await db.Customers.ExecuteUpsertAsync(customers, u => u.SetAllExcept(c => c.CreatedAt), ct);

// A computed value, only when newer
await db.Counters.ExecuteUpsertAsync(counters, u => u
    .Match(c => c.Key)
    .SetProperty(c => c.LastSeen, (stored, incoming) => incoming.LastSeen)
    .SetProperty(c => c.Hits, (stored, incoming) => stored.Hits + incoming.Hits)
    .Where((stored, incoming) => incoming.LastSeen > stored.LastSeen), ct);
```

**Taken from the EF Core team's design:**

- The two verbs, and the split between them: an insert never handles a conflict, an upsert always names what
  happens to a stored row.
- The words `Match`, `SetProperty`, `Where` and `DoNothing`, with `SetProperty` as `ExecuteUpdate` has it and the
  stored row before the incoming one in every lambda.
- The meaning. Without `Match` the primary key decides. Without an action every column is updated. A conflict on
  another unique key than the matched one stays an error. `Where` gates the update only, so a stored row that fails
  it is neither updated nor inserted. A key twice in the source is an error and is not removed for the caller. An
  empty source answers 0 and sends nothing. Nothing is tracked. The answer counts the rows inserted and updated.
- No option that chooses the transport.

**Shaped differently, because it reads and writes better:**

| EF Core's design | Here | Why |
|---|---|---|
| `match => match.Match(t => t.Sku, s => s.Sku)` | `u.Match(t => t.Sku)` | The source is the entity, so the key has one name |
| `upsert => upsert.WhenMatched(u => u.DoNothing())` | `u.DoNothing()` | With one source type there is no insert clause to tell the update clause from |
| Two builder arguments and three builder types with two type parameters | One `UpsertBuilder<TEntity>` | One lambda says the whole upsert |
| `ExecuteUpsertAsync(source, cancellationToken: ct)` | `ExecuteUpsertAsync(source, ct)` | The shortest call should not need a named argument |
| Columns one `SetProperty` at a time | `SetProperties(list)` and `SetAllExcept(list)` as well | "These columns" and "all but these" are the two most common upserts after "all" and "none", and a hand-kept list of all columns goes stale without a word |
| `Task<int>` | `Task<long>` | A copy counts in 64 bits |

`SetProperties` and `SetAllExcept` say which columns take the incoming value; `SetProperty` sets one column to a
value or an expression and wins over them. The lists take one property or an anonymous type of several, as `Match`
does and as `HasKey` and `HasIndex` do.

**Guarantees the design does not give:**

- A call is all or nothing, with or without a transaction of the context's.
- An update never assigns the match key or the primary key, so the stored row keeps its identity.
- A match key that is a filtered unique index matches the rows the index covers.
- Rows are applied in the order of the match key, so two upserts of the same keys do not deadlock each other.
- A table under row-level security can be written, and the policy checks every row.
- A key twice in the source fails with a message that says so.
- Every verb also takes an `IAsyncEnumerable<TEntity>` and writes it as it is produced.

The value and condition lambdas are translated by a small, stated grammar, not by EF Core's query pipeline: the
mapped scalar properties of both rows, constants and captured values (sent as parameters), arithmetic on numbers,
comparisons, `&&`, `||`, `!`, a comparison with `null`, `??` and `?:`. Anything else is refused before the database
is touched.

**When EF Core ships its verbs.** The plain insert is the same call. An upsert is rewritten by hand, mechanically:
wrap the action in `WhenMatched`, name the key twice. With both namespaces imported nothing is ambiguous: a call in
this package's shape binds to this package, one in EF Core's shape to EF Core (compiled against stand-ins, see the
research note). The package is then measured against EF Core's verbs, and stays for as long as it is faster or
offers what they lack.

### 3. Read-back writes what the database stored into the given instances

```csharp
await db.Orders.ExecuteInsertReadBackAsync(orders, ct);
foreach (var order in orders)
foreach (var line in order.Lines) line.OrderId = order.Id;          // the caller carries the keys
await db.OrderLines.ExecuteInsertAsync(orders.SelectMany(o => o.Lines), ct);
```

`ExecuteInsertReadBackAsync` and `ExecuteUpsertReadBackAsync` take the same arguments as their plain verbs, over a
collection instead of a sequence. After the call, every instance whose row was inserted or updated holds the primary
key of its stored row and the values the database generated for it: identity and sequence keys, column defaults the
insert left to the database, computed columns and the row version. The instances stay untracked; with their keys
and versions they can be attached.

EF Core's design returns a projection instead and assigns nothing, and says itself that a result cannot be traced
to its source row by a generated identity. A projection is therefore no way to give children their parents' keys.
Read-back is: the caller holds the instances, and the package can match.

- **Matching is exact.** Returned rows are matched to instances by the match key, or by the primary key the caller
  assigned, and where the database generates the key and there is no other, by an ordinal the statement carries
  through `MERGE … RETURNING`. Never by position: PostgreSQL promises no order for `RETURNING`.
- **That last case needs PostgreSQL 17.** On 16 it is refused by name, with the two ways out: assign the key, or
  upgrade.
- **A row that was not written is not read back**: one that `DoNothing` left or the condition turned down keeps its
  values.
- They are verbs of their own because read-back changes the statement, costs a result set and holds every instance
  until the end.

### 4. The call chooses the mechanism

| What was asked | What runs |
|---|---|
| Any verb, for rows held in memory up to a measured threshold, when no written column is an array | One `INSERT … SELECT … FROM unnest(…)` over one array per column, with the conflict clause and `RETURNING` in the same statement |
| `ExecuteInsertAsync` otherwise, on a table whose row-level security does not apply to the role | Binary `COPY` into the table, as before |
| Anything else | Binary `COPY` into a temporary table that is dropped at commit, then one `INSERT … SELECT` (or `MERGE`) from it |

All three run on the context's connection and in its transaction, with the context's command timeout. When the
context has no transaction and the call needs more than one statement, it runs in a transaction of its own. The
mechanism is not part of the contract: the benchmark sets the threshold, and what the caller can observe is the
same on all three.

**Every statement but the copy goes through the context's command pipeline.** The check for row-level security, the
statement that creates the temporary table and every `INSERT` and `MERGE` are EF Core relational commands, so the
application's command interceptors run before them and its command logging shows them. Only the binary `COPY`
is sent on the connection itself, because EF Core has no command for it. A call sends at least one command through
the pipeline before a `COPY` into the target table: the check for row-level security, which is asked on every such
call and not remembered. The reason is session state. An application that sets a role or a setting in a command
interceptor (a tenant for a row policy, a user for an audit trigger) expects it to hold for every statement on the
context's connection, and the framework's own unit of work sets the tenant of a row policy this way
([ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md)). A list up to the threshold takes the arrays for every
verb, a plain insert included, so the small call stays one round trip and needs no check.

## Consequences

- An application adds one package and writes one call. An Elarion application removes a package reference and a
  line of its context options.
- The old surface goes without a shim: the options bag, the conflict enum, the timeout option, the registration,
  the provider package and the public seam. The plain insert keeps its call.
- Two behaviors change. An upsert by a unique key no longer changes the stored row's primary key. And
  `DoNothing` applies to the matched key, by default the primary key; the old mode skipped a row on any unique
  constraint, and such a row is an error now.
- A developer who knows EF Core's design recognizes every word and has to learn the flatter shape; one who learns
  this package first has to learn the nesting later. Moving an upsert to EF Core's verb is an edit of each call,
  not the removal of a `using`.
- The builder is for a source of the entity's type. A source of another type, when an application needs one, is a
  second builder and new overloads, not a change to this one.
- A flush of up to the threshold is one round trip and creates no database object.
- The expression grammar is a small translator that Elarion owns and tests. It refuses what it does not know, so it
  grows only on request.
- A long load is bounded by the context's command timeout, as `ExecuteUpdate` is; the page says to raise it with
  `Database.SetCommandTimeout`.
- The write-verb list of the entity writer analyzer (ADR-0107) gains `ExecuteUpsertAsync` and the two read-back
  verbs.
- ADR-0051 is superseded. The consolidation page's closed list names the bulk verbs as the one item that stands
  alone and is extended, and the persistence rule in `.github/instructions/framework.instructions.md` no longer
  speaks of a provider seam for bulk inserts.
- The benchmark of ADR-0051 stays the gate for the plain insert, and gains the upsert and the read-back against the
  same libraries. Its numbers are in [Benchmarks](#benchmarks) below.
- The research found one thing outside this decision: the SQL tier's `CopyInAsync` is a direct `COPY` too, so it
  meets the same refusal on a tenant-scoped table under its row policy. That needs a fix of its own.

## Benchmarks

Measured 2026-12-21 on an Apple M4 Pro (14 cores, macOS 26.5), .NET 11.0.0 (SDK 11.0.100, Arm64 RyuJIT, server
GC), BenchmarkDotNet 0.16.0-preview.2, EF Core 10.0.16 and Npgsql 10.0.3, against PostgreSQL 17.12
(`postgres:17-alpine` with Testcontainers' defaults) in a local podman machine (7 vCPUs, 8 GB): a round trip costs
a few tenths of a millisecond, less than on a network. The classes are in `tests/Elarion.Benchmarks/BulkInsert`.
The row has eight columns: a `uuid` key the application assigns, two `text` (one nullable), `integer`, `bigint`,
`numeric(18,2)`, `timestamptz` and `boolean`; the generated-key row is the same with a `bigint` identity key. An
upsert writes as many rows again as are stored, every stored one with every value changed. Each iteration is one
awaited call on a table that an iteration setup resets outside the measurement (`TRUNCATE … RESTART IDENTITY`, and
for an upsert the stored half copied back), so every iteration does the same work; ten warm-up and thirty measured
iterations (forty for the thresholds), the memory diagnoser on. The cells are mean (median) in milliseconds and
the bytes allocated per call.

The baseline is commit 48157c87: its `ExecuteInsertAsync`, and its upsert `BulkInsertOptions { OnConflict =
Update }` on the primary key, run in a throwaway worktree with the same rows, image, job and hand-written floors.
Both hand-written floors run on the context's connection; the hand-written importer ran in both processes, as a
control that the two runs compare. The machine was shared with other work for part of the session: runs during
which other processes took the CPU were discarded and repeated (one insert and upsert run, two read-back runs), and
the tables below are from runs whose controls agree with each other. The insert and upsert pair was repeated; the
repeat is quoted with the success criteria (its 100-row inserts were disturbed, its 100,000-row calls were not).

**Plain insert.** The hand-written importer is the floor; the direct copy is forced with its row-level security
check in front, as every call that copies sends it.

| Method | 100 rows | 1,000 rows | 10,000 rows | 100,000 rows |
|---|---|---|---|---|
| Baseline `ExecuteInsertAsync` (48157c87) | 1.16 (1.18) / 9.2 KB | 3.42 (3.38) / 52.0 KB | 19.9 (13.0) / 478.7 KB | 120 (120) / 4.63 MB |
| Hand-written importer (baseline run) | 0.99 (0.96) / 8.9 KB | 3.29 (3.26) / 51.2 KB | 12.8 (12.7) / 478.6 KB | 119 (120) / 4.64 MB |
| **`ExecuteInsertAsync`, as it chooses** | 1.06 (1.02) / 26.2 KB | 3.13 (2.91) / 136.5 KB | 13.4 (13.2) / 483.0 KB | 125 (118) / 4.65 MB |
| Direct (forced, with the check) | 1.34 (1.29) / 13.6 KB | 3.53 (3.51) / 56.4 KB | 13.4 (13.4) / 484.3 KB | 119 (118) / 4.64 MB |
| Arrays (forced) | 0.93 (0.91) / 26.4 KB | 3.15 (2.97) / 136.7 KB | 23.1 (23.0) / 1.21 MB | 253 (245) / 12.01 MB |
| Staged (forced) | 2.72 (2.67) / 24.1 KB | 5.22 (5.23) / 66.8 KB | 19.2 (19.1) / 494.6 KB | 175 (175) / 4.67 MB |
| Hand-written importer | 1.14 (1.16) / 8.5 KB | 3.23 (3.22) / 51.2 KB | 12.9 (12.9) / 479.0 KB | 125 (119) / 4.64 MB |
| `AddRange` + `SaveChanges` | 5.02 (4.73) / 1.14 MB | 18.5 (16.8) / 10.78 MB | 152 (151) / 101.51 MB | 2,186 (1,812) / 1,003.04 MB |
| EFCore.BulkExtensions.MIT | 1.41 (1.53) / 111.9 KB | 3.80 (3.61) / 569.5 KB | 14.0 (13.8) / 5.03 MB | 154 (151) / 49.70 MB |
| linq2db `BulkCopy` | 1.41 (1.36) / 50.2 KB | 4.76 (3.68) / 240.6 KB | 13.6 (13.6) / 2.09 MB | 165 (153) / 20.71 MB |
| PhenX | 1.16 (1.15) / 27.9 KB | 3.56 (3.46) / 218.6 KB | 20.3 (13.3) / 2.07 MB | 120 (120) / 20.66 MB |

**Upsert**, half of the rows stored. The hand-written statement has no `ORDER BY`, which the verb adds so that two
upserts lock in the same order; at 100,000 rows it varied between runs (717 to 912 ms).

| Method | 100 rows | 1,000 rows | 10,000 rows | 100,000 rows |
|---|---|---|---|---|
| Baseline upsert (48157c87, staged) | 2.92 (2.92) / 19.3 KB | 9.86 (9.86) / 61.9 KB | 68.1 (68.1) / 489.3 KB | 685 (685) / 4.65 MB |
| Hand-written `unnest` (baseline run) | 1.28 (1.28) / 17.3 KB | 8.10 (8.10) / 127.7 KB | 77.3 (77.3) / 1.20 MB | 912 (912) / 11.98 MB |
| **`ExecuteUpsertAsync`, as it chooses** | 1.55 (1.40) / 33.5 KB | 8.67 (7.87) / 143.9 KB | 68.8 (68.4) / 500.9 KB | 643 (644) / 4.67 MB |
| Arrays (forced) | 1.46 (1.41) / 33.6 KB | 8.13 (7.88) / 143.6 KB | 75.7 (75.5) / 1.21 MB | 748 (747) / 12.00 MB |
| Staged (forced) | 3.14 (3.13) / 31.0 KB | 9.97 (10.0) / 73.7 KB | 69.2 (68.5) / 501.0 KB | 670 (661) / 4.67 MB |
| Hand-written `unnest` | 1.24 (1.22) / 17.3 KB | 8.30 (8.12) / 127.7 KB | 69.1 (68.8) / 1.20 MB | 733 (733) / 11.99 MB |
| EFCore.BulkExtensions.MIT | 5.49 (5.42) / 141.2 KB | 12.5 (12.2) / 598.6 KB | 85.2 (71.2) / 5.05 MB | 684 (680) / 49.74 MB |
| PhenX | 4.24 (4.11) / 41.2 KB | 11.6 (11.5) / 231.5 KB | 72.8 (71.6) / 2.09 MB | 684 (679) / 20.68 MB |

**Read-back**, each against the same call without read-back (without → with), median and allocated:

| Call | Mechanism | 100 rows | 1,000 rows | 10,000 rows |
|---|---|---|---|---|
| Insert, generated key (`MERGE`) | Arrays | 1.01 → 1.36 ms, 24.0 KB → 29.9 KB | 2.83 → 3.36 ms, 120.3 KB → 141.1 KB | 21.3 → 24.9 ms, 1.05 MB → 1.22 MB |
| Insert, generated key (`MERGE`) | Staged | 2.84 → 3.25 ms, 23.8 KB → 28.2 KB | 5.55 → 6.16 ms, 66.6 KB → 85.8 KB | 19.1 → 21.9 ms, 489.1 KB → 663.8 KB |
| Insert, assigned key | Arrays | 0.95 → 1.42 ms, 26.7 KB → 34.0 KB | 3.26 → 4.11 ms, 136.7 KB → 166.2 KB | 26.0 → 33.9 ms, 1.21 MB → 1.45 MB |
| Insert, assigned key | Staged | 2.91 → 2.97 ms, 24.1 KB → 29.9 KB | 5.18 → 6.16 ms, 66.8 KB → 94.5 KB | 21.6 → 29.3 ms, 493.5 KB → 740.3 KB |
| Upsert, half stored | Arrays | 1.38 → 1.90 ms, 33.6 KB → 41.7 KB | 7.60 → 8.73 ms, 143.6 KB → 173.9 KB | 74.1 → 81.9 ms, 1.21 MB → 1.46 MB |
| Upsert, half stored | Staged | 3.13 → 3.43 ms, 31.0 KB → 37.1 KB | 9.84 → 10.9 ms, 73.7 KB → 101.8 KB | 71.1 → 77.0 ms, 501.0 KB → 749.3 KB |

The 10,000-row column is from an earlier run, whose values there agree with the upsert class's; the later run's
10,000-row part was disturbed, and the earlier run's smaller sizes were.
Read-back adds up to 0.5 ms at 100 rows, about a millisecond at 1,000, and 10 to 35 % at 10,000, mostly the join
back to the source and the returned rows; the `MERGE` form costs no more than the join on a key. The arrays carry a
read-back faster than staging up to the threshold, as the table below shows.

**Where the arrays stop paying.** The arrays' median divided by the other mechanism's, in two runs (a dash: the
size was not in the first run; *disturbed*: another process took the CPU while it ran):

| Rows | Insert: arrays ÷ direct | Upsert: arrays ÷ staged | Insert read-back, assigned key | Insert read-back, generated key | Upsert read-back |
|---|---|---|---|---|---|
| 100 | 0.75 / 0.72 | 0.43 / 0.43 | 0.49 / 0.57 | 0.48 / 0.50 | 0.66 / 0.59 |
| 250 | 1.10 / 0.77 | 0.58 / 0.65 | 0.56 / 0.65 | 0.52 / 0.63 | 0.68 / 0.68 |
| 500 | 0.86 / 0.90 | 0.72 / 0.69 | 0.61 / 0.57 | 0.57 / 0.59 | 0.83 / 0.74 |
| 1,000 | 0.83 / 0.85 | 0.71 / 0.79 | 0.65 / 0.65 | 0.68 / 0.64 | 0.77 / 0.83 |
| 2,000 | 0.90 / 1.01 | 0.83 / 0.90 | 0.83 / 0.80 | 0.75 / 0.72 | 0.94 / 0.90 |
| 3,000 | – / 1.23 | – / 0.87 | – / 0.92 | – / 0.88 | – / 0.95 |
| 4,000 | – / disturbed | – / disturbed | – / disturbed | – / disturbed | – / 1.01 |
| 5,000 | 1.49 / 1.49 | 0.97 / 0.89 | 1.04 / 1.04 | 1.10 / 1.02 | 0.99 / 1.06 |
| 10,000 | 1.71 | 1.10 | 1.16 | 1.14 | 1.06 |

**The thresholds.** The crossovers differ by a factor of two, so there are two constants, as the plan allowed. A
plain insert takes the arrays up to `InsertArrayThreshold` = **2,000** rows: up to 1,000 they beat the direct copy
by 15 to 25 % (0.35 to 0.6 ms, the check's round trip and the copy's own), at 2,000 the two are even, and from 3,000
the copy wins by a fifth and more; the arrays also allocate about two and a half times as much, which the copy does
not. An upsert and a read-back take them up to `ArrayThreshold` = **4,000**: their alternative is staging, which
the arrays beat up to 3,000 rows in every form, and at 4,000 to 5,000 the two are even (within 10 %) for the
read-backs while the upsert's arrays are still ahead; at an even time the arrays win, because they create no table
and leave no dead catalog rows (Context, item 4). FR-029's floor of 1,000 holds for both. The check before a direct
copy costs 0.1 to 0.5 ms (forced direct against the hand-written importer: +0.13 ms at 100 rows, +0.3 ms at 1,000,
+0.5 ms at 10,000, noise at 100,000); it stays on every copy (FR-035), and a list up to the threshold does not send
it.

**Success criteria.**

- **SC-003, met.** A plain insert of 100,000 rows: 125.3 ms (median 118.0) and 4,757.7 KB, against the hand-written
  importer's 125.4 ms (118.9) and 4,751.2 KB: no slower, 0.1 % more allocated. Repeated: 129.2 ms (121.7) against
  119.6 ms (120.0), 8.0 % by the mean and 1.4 % by the median, 0.0 % more allocated; the forced direct copy, the
  same statements, took 122 ms in that run. Against the baseline's `ExecuteInsertAsync`, 119.7 ms (119.5) and
  4,745.5 KB: 4.7 % slower by the mean, 1.2 % faster by the median, 0.3 % more allocated. What separates the two
  besides noise is the check's one round trip.
- **SC-004, met.** An upsert of 100 rows: 1.55 ms against the baseline's 2.92 ms, 47 % less (repeated: 1.69 against
  3.02 ms); it is one statement over arrays instead of four with a temporary table. An upsert of 100,000 rows:
  643 ms against 685 ms, 6 % faster (repeated: 658 against 677 ms). Both are staged; the new one creates its
  table with `CREATE TABLE AS` and writes the rows in the order of the key. The difference was not profiled.

**Not measured.** A table under row-level security, where an insert past the threshold is staged (the forced
staged insert sends the same statements without a policy); a stream source (`IAsyncEnumerable`), which copies as
the list does; `DoNothing`, a `Where` condition, computed setters and a match key on a unique index; array, range
and enum columns, which are always staged; PostgreSQL 16 and 18; a server across a network, where every round trip
saved by the arrays is worth more and the crossovers move up; concurrent callers; the runtime-async comparison
(`ELARION_BENCH_RUNTIME_ASYNC=compare`); and the dead catalog rows a staged call leaves, which item 4 of the Context
measured.

## Rejected alternatives

- **EF Core's shape call for call**, so that an application migrates by removing a `using`. The second draft of
  this record. It buys a migration that may come in a year or later, for a design that has API review ahead of it,
  and pays in every upsert written until then: the key twice, two lambdas deep. The words carry over anyway, and the
  rewrite is mechanical.
- **A vocabulary of Elarion's own**: one verb `BulkInsertAsync` with
  `OnConflict(c => c.Key).Update(c => c.LastSeen).Where((existing, incoming) => …)`. The first draft. One more
  private dialect, like every surveyed library has, with a conflict option on an insert and SQL's words where EF
  Core's are as short.
- **Other names for the verbs**, to keep clear of EF Core's. A call on a `DbSet` will bind to this package's method
  while its namespace is imported. With the same meaning behind both that is no trap, and the names are the ones a
  developer looks for next to `ExecuteUpdateAsync`.
- **`ImportFromAsync`**, EF Core's name for the native loader. That issue still needs design and excludes conflict
  handling.
- **Waiting for EF Core.** The upsert is on the milestone of EF Core 12, by the yearly cadence November 2027, and
  the insert is not scheduled; neither will be a bulk path unless the Npgsql provider makes it one. The defects in
  the context are present now.
- **The whole of EF Core's design now**: a source of another type with property mappings, the `Returning` verbs,
  the synchronous twins. More than any application has asked for.
- **`SetProperty(property)` with one argument** for "takes the incoming value". Several of them say what one
  `SetProperties` says, and a forgotten second argument would compile.
- **Keeping the options bag.** It cannot say that a condition needs an update and names properties by strings.
- **Bare commands on the connection, with a contract of the package's own for preparing it.** The first build sent
  every statement as a provider command past EF Core, so no interceptor ran: on a host that sets a tenant or a role
  before each command, a bulk verb ran with the state the connection last had. A contract that the unit of work
  implements would make one package reference the other, or both a third, for something EF Core's
  `IDbCommandInterceptor` already is.
- **Remembering the answer of the row-level security check.** It saves a round trip on a large insert, where it is
  noise, and it takes away the one command that lets an interceptor run before a `COPY`; the answer also depends on
  the role in force, which a host may change between two calls.
- **A timeout per call.** `ExecuteUpdate` and `ExecuteDelete` have none either; one place sets it.
- **A projection instead of read-back**, as EF Core's design has it. It cannot tell which result belongs to which
  source row, which is the one thing the caller needs.
- **Read-back as an option of the plain verbs.** It needs a collection where they take a stream, and it changes the
  statement and the cost; a verb says that, a flag hides it.
- **Raw SQL for the condition or a value** (EFCore.BulkExtensions, Entity Framework Extensions, PhenX). It names the
  database's aliases in application code and escapes the type mapping.
- **Removing duplicate keys for the caller**, last one wins. Wrong for the computed update, where two rows should add
  up, and cheap for the caller to do when it is right.
- **Skipping a row on any unique constraint** (the old `DoNothing`, Rails, Django). It hides the violation of a
  constraint nobody named.
- **Always a staging table** (ADR-0051, and every surveyed library). Simple, and it costs a fixed few milliseconds
  and catalog bloat per call for the small sets that are most upserts.
- **Always arrays.** Slower than `COPY` from a few thousand rows, and no answer for array columns or a stream.
- **An option that picks the mechanism** (linq2db's `BulkCopyType`). It makes the mechanism a contract, and linq2db
  shows the cost: its default is the slow one.
- **Write-back by position** (EFCore.BulkExtensions, Npgsql.Bulk), **by sorting the generated keys** (SQLAlchemy), or
  **from values taken from the sequence beforehand.** PostgreSQL's maintainers call the order unspecified, and an
  application role may not call `nextval` on an identity column's sequence (verified).
- **Reading back the stored row for a row `DoNothing` left.** PostgreSQL 19 has `ON CONFLICT DO SELECT` for it; below
  19 it is a second statement. Left out until asked for.
- **Counts of inserted and of updated rows.** PostgreSQL 18 can tell them apart soundly; below it the known trick
  relies on an implementation detail. Left out.
- **Inserting an object graph** (EFCore.BulkExtensions, Entity Framework Extensions). Their own documentation limits
  it, and the two calls with read-back above say what happens.
- **Delete what the source lacks** ("synchronize"). A different operation with a different risk; EF Core plans it
  as `ExecuteMerge`.
- **Batch size and progress callbacks.** `COPY` streams; a batch size has nothing to set here.
- **Keeping the two packages and the public seam** for a second database. PostgreSQL applications would keep paying a
  package, a seam and a registration for it (ADR-0226). A second database, if it comes, splits the package then.
- **Merging into `Elarion.EntityFrameworkCore`**, as the consolidation page proposed. The package would need the
  framework, which is the opposite of the reason to extend it.
- **A fallback for SQLite.** It has `ON CONFLICT` and `RETURNING`, so a parameterized form would be cheap. Not built
  until an application needs it; until then SQLite is refused by name.
- **Depending on a library.** ADR-0051's reasons stand: licences that gate revenue, a second query engine, or a
  small library whose temporary tables and parameter names are among the mistakes the survey lists.
