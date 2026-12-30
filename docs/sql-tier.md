---
type: Concept
title: "The SQL tier as the main path: what is missing"
description: "Proposed direction: what an application loses today when it leaves EF Core for the generated SQL tier, measured against what Rails, Laravel, Django, EF Core, Ecto and the SQL-first tools chose and against nine applications built on the framework; the nine gaps to close in order, and the one invariant that has to be reworded."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T23:30:00Z }
status: draft
stale_after: 2027-03-31
---

# The SQL tier as the main path: what is missing

> Decided since: the SQL session is the one persistence tier and EF Core an adapter with a closed list of features
> ([ADR-0303](decisions/0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md)). The text below is the state of 2026-12-05.

[Next generation](next-gen.md) treats EF Core as the outlier and the generated SQL tier as where applications should
end up, and leaves open what the tier must offer before the documentation can recommend it. This page answers that
question. Nothing in it is decided or built. Section 5 holds what a survey of nine applications built on the
framework says, what other frameworks chose for the same questions, and the answers that follow. Where the two
disagree, the frameworks weigh more: what applications do measures what a change costs them, not which model is
right.

The tier's foundation is sound and stays: generated mappers with no reflection, SQL that stays SQL, injection made
impossible by the compiler, one session that cannot write outside its transaction, and a migration plan that
orders SQL, code and EF steps. What is missing is nearly all above that foundation: the tier maps rows, and an
application needs more than mapped rows.

## 1. The measure

Rails and Laravel are the measure the author named. Neither is the model to copy: both rest on run-time
reflection over the schema and on change tracking in the record, which is what this tier exists to avoid. They
are the measure for what a developer gets without writing it.

| What the developer gets | Rails (Active Record) | Laravel (Eloquent) | The SQL tier today |
|---|---|---|---|
| Load, change and delete one row by its key | `find`, `update`, `destroy` | `find`, `update`, `delete` | `InsertAsync` only; the rest is hand-written SQL |
| Values the database assigns (key, default, timestamp) | read back into the record | read back into the model | not read back |
| Lost-update protection | `lock_version` | none built in | none |
| The schema as one committed file | `schema.rb` or `structure.sql` | `schema:dump` | `elarion-sql-schema.json`, written by `db snapshot` (step 3, built) |
| The record's fields | read from the schema at run time | read from the schema at run time | written by hand and checked against the snapshot at build time, or written from it (`FromSchema`) |
| A new migration | `rails g migration` | `make:migration` | `migration add` |
| Reset a development database, seed it | `db:reset`, `db:seed` | `migrate:fresh --seed` | `db reset --seed`, `db seed` (step 4, built) |
| A fast, isolated database per test | transactional tests, fixtures | `RefreshDatabase`, factories | `ElarionTestFixture`: a database per worker, a rolled-back scope or a reset per test (step 4, built) |
| Related rows without N+1 queries | `includes` | `with` | hand-written |
| Filter, sort and page from a request | scopes and the relation API | the query builder | `SqlWhere`; sorting and paging by hand |
| Soft delete, timestamps, a tenant column | concerns and default scopes | traits and global scopes | none |

The Rails and Laravel columns are written from knowledge of their guides, not from a reading on this date; the
guides are listed under Sources. The right-hand column was checked in the repository on 2026-12-05.

## 2. Nine gaps

### 2.1 A row has no identity

`[SqlRecord]` has no notion of a key. So the tier cannot load one row, update it or delete it without the
application writing the statement, cannot read back what the database assigned, and cannot refuse a lost update.
This is the largest gap for ordinary application code, and the smallest to close.

- `[SqlKey]` marks the key, one property or several.
- The generator emits the statements whose only predicate is the key: `FindAsync<T>(key)`, `UpdateAsync(row)`,
  `DeleteAsync<T>(key)`, `UpsertAsync(row)`.
- `[SqlGenerated]` marks a column the database assigns; `InsertAsync` and `UpdateAsync` read it back with
  `RETURNING` and return the completed row. A key assigned in code and a key the database assigns are equals, as
  in Dapper.Contrib (`[ExplicitKey]`, `[Key]`). The documentation recommends a UUID version 7 assigned in code.
- `[SqlVersion]` adds the version to the predicate of `UpdateAsync` and `DeleteAsync`. A row that changed in
  between is a `Conflict` error, not an exception. On PostgreSQL the version may be the system column `xmin`, so
  that a table needs no column for it.
- A whole-row update exists for a record with a version only. The tier has no change tracker, so such an update
  writes every column, also those another writer changed since the handler's read. A record without a version
  has the partial update and `OverwriteAsync`, whose name says what is lost. A find may name the version the
  caller expects, so that an edit is compared with the version the person's screen showed
  ([Concurrency control](concurrency.md), sections 4.4 and 4.5).
- A partial update by key is generated too: a set of columns and a key. Hand-written, it would pass by
  what this page hangs on the key statements, namely the version, and
  most updates an application writes are of this kind (section 5). Every framework read ships
  such a form and documents what it bypasses; here it bypasses nothing. Its shape is one typed assignment per
  column (`Order.Set.Status(value)`), which carries a value and never an expression. An update with any other
  predicate stays hand-written SQL.

Two limits come from jOOQ, whose records are the nearest thing to these statements. Its records write only the
columns that were set, and its author shows what an update of all columns does to a counter, to a column a
trigger watches and to the log. A record of the tier is immutable and does not know what was set, so the partial
update names its columns and is the first form; the whole-row form asks for a version. And a key statement is
for one row: a loop of them over a set is the row-by-row style jOOQ's manual tells its users to keep rare. A
change to many rows is one hand-written statement.

This gap is specified: [spec 0010](../specs/0010-sql-key-statements.md) says what a developer gets, and
[ADR-0137](decisions/0137-the-sql-tier-generates-the-statements-by-key.md) (accepted, built) records the decision.

**The invariant to reword.** ADR-0058 says "nothing generated ever contains a predicate". The proposal is: the
only predicate the generator writes is the key, with the version when there is one. That keeps what the rule
protects (no generated query whose meaning depends on a translation the developer cannot see) and gives up
nothing else.

### 2.2 The framework's own features stop at the tier's edge

Outside `Elarion.Sql` and the migration packages, no package uses `ISqlSession`. Twenty-two packages reference EF
Core. An application that leaves EF therefore loses, beyond the stores that decision 14 of
[Next generation](next-gen.md) already moves:

| Feature | On EF Core today | Proposal for the SQL tier |
|---|---|---|
| Pagination (keyset and offset, validated sort) | over `IQueryable` | the session pages the handler's statement, read as a derived table, by a sort map over a generated list of the record's sortable columns (built, [spec 0031](../specs/0031-sql-pagination.md); not as fragments, see below) |
| Resource filters and rules | expressions over `IQueryable` | built ([ADR-0287](decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md)): `[ResourceFilter<T>]` over a `[SqlRecord]` gives `Allows(user, operation)`, a `SqlStatement` predicate for the caller; the list query splices it, the point check runs it for one key; `AllowsPrincipal` asks it for any principal ([ADR-0292](decisions/0292-a-sql-resource-rule-is-also-read-for-a-principal.md)) |
| Tenant scoping | a query filter and a `SaveChanges` interceptor | a store per tenant, which no statement can leave: 2.8 |
| Field-level auditing | a `SaveChanges` interceptor | `IAuditScope.AddChange`, as today for every write that goes past the change tracker. Nothing generated until an application needs it |
| Soft delete | an application interceptor | an archive table per record, not a flag: 2.9 |
| Created and updated timestamps | interceptors or conventions | the time is `TimeProvider`'s, taken once per unit of work; the key statements send it, and on PostgreSQL a trigger applies the same time to every statement that did not |
| Row and advisory locks | `LockRowAsync`, `AdvisoryLockAsync` and their forms for several rows or keys, on the context | a row lock on the find by key, and the advisory locks on the session, with the same modes and the same refusal outside a transaction ([Concurrency control](concurrency.md), section 4.6; built, [spec 0024](../specs/0024-session-locks.md)) |

Tenant scoping and soft delete are not carried over in the shape they have on EF Core. Both exist there as a
predicate that every query must carry, and on a tier where every statement is hand-written a predicate protects
only the statements that remember it. Both get a shape in which a forgotten predicate cannot happen (2.8, 2.9).
Audit triggers were considered and are not proposed.

Timestamps hold two questions that an earlier state of this page took for one: whose clock it is, and who
applies it.

- **The clock is the application's.** Every other time in the framework comes from `TimeProvider`. A rule such as
  "not changed for thirty days" compares the handler's clock with the column; with the database's clock in the
  column that is two clocks in production and a rule no test can place in time. The unit of work takes the time
  once, so rows written together carry the same time.
- **The database applies it, where it can.** Every `UPDATE` with another predicate is hand-written and would
  leave the updated time stale if only the key statements stamped it; jOOQ's page for the same feature
  recommends a trigger for this reason. On PostgreSQL the unit of work publishes its time as a setting of the
  transaction, with the lock timeout it already sends, and a trigger writes that value into the updated time of
  every row an `UPDATE` touches. A session that published none, such as a person at `psql` or a migration, gets
  the database's own time. The created time has the same expression as its column default.
- **The key statements send the time on both databases**, so their text is the same on both.
- **SQLite has no setting a trigger can read.** There the key statements are all there is, and a hand-written
  `UPDATE` has to set the column itself. This is a documented difference and accepted by the author.

`migration add` writes the trigger with a table that has the two columns, and the drift check reports a table
that has the columns and no trigger.

Pagination is built (2026-12-07, [spec 0031](../specs/0031-sql-pagination.md),
[ADR-0158](decisions/0158-a-page-of-a-hand-written-statement.md)), with one change to the proposal above: the
handler does not compose the page from fragments. `QueryOffsetPageAsync` and `QueryKeysetPageAsync` take the
statement the handler writes without paging and order, seek, limit and count it as a derived table, so no list can
forget the seek or the extra row, and step 9's `SqlOrderBy` is not needed for it. The sort keys map to the generated
sortable columns (`Order.SortBy`), the envelopes, request contracts, sort grammar and cursor codec are the EF tier's,
and `Elarion.Paging` no longer depends on EF Core. The statement a paging call takes is described in the schema
snapshot as the derived-table read the call runs, and a page is checked against its record
([ADR-0168](decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md)); a nullable column stays no sort key.
Step 8 built pagination only: the unit of work's time and the
updated-time trigger, resource filters as predicates (built since,
[ADR-0287](decisions/0287-a-resource-filter-of-the-sql-tier-is-a-predicate.md)) and tenant scoping (2.8, step 7) are other
rows of this table.

Locks are the one row of this table that is about more than the tier. How a write behaves when another runs at
the same time, and who answers a conflict, a deadlock or a serialization failure, is a concern of the pipeline
and of both tiers, and has its own page: [Concurrency control](concurrency.md).

### 2.3 The schema is described twice and checked nowhere

A table is described in a migration script and again in a record. Nothing compares the two until a query fails at
run time. The frameworks read fall into two camps, and each has one source of truth: the migration is written and
the model follows (Rails, Laravel, Ecto, sqlx, sqlc), or the model is written and the migration is generated
(Django, EF Core, Prisma, Drizzle). Where a tool offers both directions, its documentation says to choose one.
The tier's migrations are SQL scripts, so the script is the truth and everything else follows from it.

ADR-0058 already commits to the first step, a schema snapshot (`elarion-sql-schema.json`) written from a migrated
database and read by the generator. It is built, with items 1, 2, 4 and 5 below
([spec 0023](../specs/0023-sql-schema-workflow.md),
[ADR-0150](decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md)), and item 3
as step 9 of section 4 ([spec 0032](../specs/0032-sql-described-queries.md),
[ADR-0159](decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)). Four things follow from it:

1. **Drift check** (ADR-0058): a missing column, a wrong type or a nullability mismatch is a build error.
2. **Records from the schema.** `[SqlRecord("orders")] public sealed partial record Order;` with no properties:
   the generator writes them from the snapshot. This is what Rails and Laravel do at run time, done at build
   time, and what jOOQ and sqlc do with files nobody edits. A property the record declares itself is not
   generated and gets the drift check instead: that is where a different name, a converted type, a comment or
   logic goes. This is the recommended way. Updating a hand-edited source file in place, which an earlier state
   of this page proposed, has no precedent in any tool read.
3. **Queries described ahead of time.** A statement that is one fixed text is prepared against the migrated
   database and its parameter and column types are recorded, as sqlx does with `cargo sqlx prepare` and checks in
   CI. A query whose table or column does not exist then fails the build, not production. sqlx, sqlc and Prisma
   all stop at fixed text and say so; a statement composed from fragments at run time is not described here
   either. Built on PostgreSQL (step 9): `db snapshot` describes the statements on its throwaway database and
   writes the descriptions into the snapshot, and the build checks each statement and the record it reads
   (`ELSQL037`–`ELSQL041`), the statements of the paging calls of 2.2 included (ADR-0168).
   Further work, parked: checking names earlier (PostgreSQL's raw parser in the generator against the snapshot) or
   describing without a container (an embedded server) is weighed in
   [PostgreSQL's parser and analyzer in process](research/2026-12-08-postgresql-parser-and-analyzer-in-process.md).
   Three things the snapshot knows are not declared again on a generated record: the key (the primary key), the
   columns the database assigns (identity and generated columns, never a mere default) and the version (a
   column named `version`). `[SqlKey]`, `[SqlGenerated]` and `[SqlVersion]` are for the properties a record
   declares itself, and the drift check compares them; a declared key is accepted when it matches any unique
   constraint. This is how jOOQ's generator learns all three. A column can be left out of a generated record,
   for the phase of a rolling deployment in which it is still in the table and no longer used. A column's
   comment becomes the property's documentation. A view gets a generated record like a table, which gives a
   joined query a typed row before the described queries exist.
4. **A database without replaying every migration.** A development or test database is created from a dump, and
   after years a baseline replaces the old steps. The dump is SQL written by the database's own tool, beside the
   JSON snapshot and not from it: Rails states that its own schema format cannot express everything a database
   holds and sends such applications to `structure.sql`, and a tier of hand-written scripts is that case.
5. **A snapshot that knows its age.** The snapshot records the newest migration it was written from, and the
   generator reports a diagnostic when the project holds a newer script. jOOQ's manual names going out of sync
   as the cost of a committed schema description; neither ADR-0058 nor an earlier state of this page had a
   check for it. The check needs no database.

The snapshot is written from the scripts and a throwaway database, as ADR-0058 describes and as jOOQ's author
recommends, and never from the developer's database. An earlier state of this page had the application's own
`db migrate` rewrite it, which is what made the build wait for a command that needs the build (section 6). As
built, `db snapshot` runs inside the application, because the plan's code steps, EF Core steps and module streams
change the schema too; the deadlock is avoided the other way: a snapshot older than the scripts is a warning that
switches the drift check off, and `db status` fails on it in the pipeline (ADR-0150).

As built, the three things the snapshot knows are taken as item 2 says: the primary key, identity and computed
columns, and a non-null integer `version` column. A view gets a generated record and is checked for columns and
types, and for the nullability `db snapshot` derives from its plan
([ADR-0178](decisions/0178-a-view-columns-nullability-is-derived-from-its-plan.md)), not for keys. The drift check compares an enum stored by name with the column's
`CHECK … IN (…)` or its PostgreSQL enum type, which closes the remainder of 2.4.

A module that reads another module's read surface
([ADR-0171](decisions/0171-modules-read-each-other-through-read-surfaces.md)) depends on this check more than any
other reader: the surface has no version, so the drift check is how the owner of a view finds every reader its change
breaks. For such a read the check never switches off quietly. A fixed-text statement the snapshot does not describe is
the error `ELSQL043`, a record without a readable snapshot (or from the schema without any) `ELSQL044`, and a project
without a snapshot gets the warning `ELSQL045`; a packaged module points `ElarionSqlSchemaSnapshot` at an application's
snapshot. A stale snapshot stays a warning, for the reason above, and the build `db snapshot` runs on passes
`-p:ElarionSqlSnapshotBuild=true` to turn the two errors back into warnings.

### 2.4 The mapped types are too few

A column maps to a primitive, an enum by its number, or JSON. Missing, in the order applications meet them:

- an enum stored as text (the EF tier has this as a convention, and every surveyed EF application configures it);
- an array column (`string[]` as `text[]`);
- a converter for a type the application owns, such as a strongly typed id (`OrderId` over a `Guid`);
- a value object flattened into several columns (`Money` as `amount` and `currency`);
- provider types an application meets early on PostgreSQL: ranges, `citext`, `inet`.

All are generator work with no reflection. A converter is a static method pair the generator calls, never a
registered service.

A converter is declared once for a database type or a domain, at assembly level, and a property may still
declare its own. jOOQ's author gives the reason: a rule in the generator cannot be forgotten on the next record,
a converter on a property can. With an enum stored as text, the drift check compares the enum's names with the
column's `CHECK (… IN (…))` or its enum type.

This gap is specified and built: [spec 0017](../specs/0017-sql-mapped-types.md) says what a developer gets, and
[ADR-0144](decisions/0144-mapped-types-are-generated-conversions.md) (accepted, built) records the decision. An enum is
stored by its name unless declared otherwise; a converter is a pair of static methods, found on the property, the
assembly or the type; a hand-written statement binds the same conversions through a registry the generated code
fills. The drift check against the enum's names stays with 2.3.

### 2.5 Related rows have no supported way

Relationship mapping stays a non-goal: it is where an ORM starts to hide queries. An application still has to
load an order with its lines. Three ways exist:

- **Children by keys**: load the parents, then `WHERE order_id = ANY(…)`, then attach. This is the default of
  Rails `includes`, Laravel `with`, Django `prefetch_related` and Ecto `preload`. A generated helper per pair of
  records removes the grouping code.
- **JSON aggregation**, which works today: a subquery with `json_agg` into a `[SqlJson] List<OrderLine>`
  property is one statement. It is the default of jOOQ, Prisma and Drizzle.
- **Several results in one round trip**: `QueryMultipleAsync` over one batch, as in Dapper.

The proposal is to build the first, document the second as the one-statement form, and leave the third until an
application asks.

Which of the two fits is a matter of size. The measurements of jOOQ's author put aggregation in the statement
ahead for one parent, and one query per level ahead for a whole set. A handler that loads one order with its
lines is the first case, a list is the second. The documentation says so, with a measurement of the tier's own
for a page of parents, which his does not have.

Built as proposed (2026-12-07,
[ADR-0157](decisions/0157-rows-and-children-are-loaded-by-keys.md), [spec 0030](../specs/0030-sql-related-rows.md)):
a child declares its parent's key column with `[SqlForeignKey(typeof(Order))]`, and
`db.FindChildrenAsync(OrderLine.ForeignKeys.Order, orders)` loads the children of a set of parents in one statement
and groups them by parent. The same statement gives every keyed record rows by keys (`FindManyAsync`) and the
locking of several rows in key order. The measurement for a page of parents against JSON aggregation is not
written yet; the benchmark compares the calls with the statements a handler writes by hand.

The third way was asked for on 2026-12-23, first by the framework's own job claim.
[ADR-0263](decisions/0263-statements-share-a-round-trip-through-a-batch-with-typed-results.md) and
[spec 0103](../specs/0103-several-statements-in-one-round-trip.md) offer it as a batch with a typed result per
statement, not as `QueryMultipleAsync`.

### 2.6 There is no workflow

The [migration plan](capabilities/migrations.mdx) itself holds up against the
[tools read](research/2026-12-06-schema-migration-workflows.md). It shares Flyway's model: versioned and
repeatable scripts, a history table with checksums, one lock that a second instance waits for, validation before
anything runs, a baseline for a database that exists. It does what Flyway's free edition does at run time, and
three things Flyway does not: code steps in the application's language, EF Core's migrations as steps of the same
plan, and one version space across all three. A failed step leaves no history row, because the row commits with
the step; only a script marked `no-transaction` can leave a failed row, and `ResolveFailedAsync` is the plan's
answer to Flyway's `repair` and Prisma's `migrate resolve`. Running it at start under the lock is what EF Core calls acceptable for simple deployments, and what a new
Rails application's container does. What the plan lacks is the half of Rails, Laravel and Prisma that a developer
meets every day, a way to start a database from something shorter than the whole history, and a way out of EF
Core's migrations.

The tier is a library. Rails and Laravel are a library and a command line, and the command line is most of what
"batteries included" feels like. Missing:

- **Commands**: `migration add <name>` writes the timestamped file, `db migrate` applies the plan, `db status`
  lists what is applied and what is pending, `db snapshot` writes the snapshot from the scripts and a throwaway
  database, `db dump` writes a baseline script (below), `db reset` rebuilds the development database, `db seed`
  loads development data. Every tool read has the first; five of six have a status and a rebuild. `db status`
  ends with a non-zero exit code when a step is pending or the plan is invalid, as Prisma's does, so a pipeline
  can stop on it. `db migrate` is also the step an application runs in its pipeline instead of at start, which is
  what Flyway, Prisma and EF Core advise once review and separate credentials matter.
  Where they live is decided (section 6): in the application, as in Rails, Laravel and Django, so it never has to
  be found; `dotnet ef` is a tool outside it and documents what that costs. All are built
  ([spec 0023](../specs/0023-sql-schema-workflow.md); `db seed` with step 4,
  [spec 0027](../specs/0027-sql-test-support.md)).
- **A migration drafted from the command line.** `migration add AddStatusToOrders status:text` writes the
  `ALTER TABLE`, as the Rails generator does: from the name and the arguments, never from a model. A draft
  computed by comparing records with the snapshot is not proposed. It would make the record a second source of
  truth, no tool read drafts from a model that lacks lengths, defaults and indexes, and a renamed property would
  be drafted as drop and add.
- **A new database from one script** ([ADR-0139](decisions/0139-a-new-database-starts-from-a-baseline-script.md),
  [spec 0012](../specs/0012-baseline-scripts.md), built). Today a new database replays every step since the first. Rails loads its
  schema file, Laravel runs its schema dump first when no migration has run, and Flyway runs its newest baseline
  migration on an empty history and skips the steps below it. The proposal takes Flyway's form, because it is a
  file of the plan and not a second mechanism: a script `B{version}__name.sql` runs only when the history is
  empty, is recorded as the baseline, and the steps at or below its version are skipped, as after
  `BaselineAsync` today. A database with history never runs it. Flyway has this in every edition; Prisma and EF
  Core document the same split as a procedure by hand. `db dump` writes it from a migrated database with
  the database's own tool (`pg_dump --schema-only`, SQLite's `.schema`), which is the dump of 2.3 item 4 with a
  place in the plan. The old steps may then be deleted: the plan already ignores a recorded step that is no longer
  planned, so a deployed database does not notice.
- **A way off EF Core's migrations.** An application on EF Core keeps its schema in migrations generated from the
  model; the eight surveyed ones hold about 180 (5.1). It leaves in three moves, none of which touches a deployed
  database: `db dump` writes a baseline script at a version above its last EF migration, the EF migrations leave
  the plan, and every later change is a SQL script. A deployed database keeps its `ef` rows and skips the
  baseline; a new one runs the baseline and never meets EF. `__EFMigrationsHistory` stays until a script drops
  it. Converting the EF migrations one by one into scripts of the same versions is not the way: the plan refuses a
  version whose recorded kind changes, and that rule stays, because a version names one step forever. An
  application that still reads through EF Core after the move has two descriptions of its schema, EF's model and
  the scripts. That was the cost of moving the migrations before the reads; a second trial move found it, and it is
  closed ([ADR-0192](decisions/0192-db-status-compares-every-ef-core-model-with-the-schema-snapshot.md)): the drift
  check of 2.3 also compares every registered EF Core context with the snapshot, for each table both describe
  (columns, types, nullability, keys, by real spelling). `dotnet run -- db status` fails on a difference,
  `db snapshot` reports it against the snapshot it wrote, and `EntityFrameworkSchemaDrift.Compare(context, snapshot)`
  runs it in a test. A table only one side knows is a note, not a failure.
- **A way off `EnsureCreated`** ([ADR-0188](decisions/0188-a-schema-ensurecreated-made-starts-a-stream-from-its-create-script.md),
  built). An EF Core application that never had migrations has no steps for `db dump` to replay. `migration add
  create_schema --from-dbcontext <context>` writes the context's create script (what `EnsureCreated` runs) as the
  stream's first versioned script, and `db baseline <version>` records it as run on each database `EnsureCreated` made;
  every later change is a script.
- **Required data as a step of the plan.** A first administrator, roles and reference data are a repeatable step:
  it runs under the plan's lock and again when it changes. Not a hook at every start, which EF Core warns
  against once several instances start together. Development and test data are separate and loaded by `db seed`.
  Built ([ADR-0154](decisions/0154-test-support-and-required-data.md),
  [spec 0027](../specs/0027-sql-test-support.md)): an `R__` script or an `IRequiredData` class with a revision, and
  `ISeedData` for the rest.
- **Test support**, shipped as one fixture: a migrated database per parallel worker and a rolled-back transaction
  per test, which is the default of Rails, Laravel, Django and Ecto, and a second mode that empties the tables
  for code that commits. Every application writes this today. The fixture also switches on counters in the
  session: the same statement text run many times in one session is reported as a query per row, and so is a
  result column no mapper read. The tier's statements are parameterised, so equal text means equal statement
  and no parser is needed. jOOQ ships the same diagnostics. Built
  ([ADR-0154](decisions/0154-test-support-and-required-data.md),
  [spec 0027](../specs/0027-sql-test-support.md)) as `Elarion.Testing.Sql` and `Elarion.Testing.PostgreSql`, with
  the repeated-statement counter. The unread-column counter is not built; the described queries of step 9, which know a
  fixed-text statement's columns, are what it can now read.
- **Migrations of a module**: a module's assembly contributes its steps without the host naming it. This is what
  [Packaged modules](packaged-modules.md) needs, and how Django keeps each application's migrations. Rails
  engines and Laravel packages do it the other way: they copy their migrations into the application, with new
  timestamps, so that they take a place in its one order. The plan has one version space, so a module's steps
  need a rule for their versions; which of the two is open (section 6).
- **A lock timeout for each step.** The plan's `LockTimeout` bounds the wait for the plan's lock, not for the
  locks a step takes. An `ALTER TABLE` that waits behind a long query makes every later query on that table wait
  behind it, and on a running application during a rolling deployment that is an outage. No runner read sets a
  lock timeout of its own; `strong_migrations` recommends ten seconds and squawk requires one in every file. The
  proposal: every step runs with a lock timeout by default, a directive in the script changes it, and a step that
  runs out fails and is run again by the next start; a transactional step left no row, and a step marked
  `no-transaction` has to be written so that it can run again, as today. It is the default lock timeout of
  [Concurrency control](concurrency.md) (section 4.3) applied to the plan.
  [ADR-0264](decisions/0264-a-migration-step-waits-a-short-time-for-a-lock-and-runs-again.md) and
  [spec 0106](../specs/0106-step-lock-timeout.md) settle it, built: two seconds, runs again within the same start, and
  PostgreSQL's own `SET LOCAL lock_timeout` in place of a directive.
- **A lint for unsafe steps**: an index created without `CONCURRENTLY`, a column added `NOT NULL` without a
  default, a constraint added without `NOT VALID`. Migrations run at start on one to ten nodes during a rolling
  deployment, so these are the steps that hurt. squawk checks exactly these in SQL files without a database, and
  Flyway's free edition has a lint step; `strong_migrations` does it for Rails. The lint reads the scripts at
  build time, so a finding is a diagnostic beside the drift check.

Not on the list: `down` migrations. The precedents are split. Rails, Laravel, Django and EF Core reverse a
migration; Flyway does so only in its paid editions, Prisma documents a hand-written script for a failed
migration only and undoes a successful one with a new migration, and Drizzle has no reverse path. Section 6 keeps
it open.

Not on the list either: a draft from a diff, which Prisma, Drizzle, EF Core and Flyway's top edition write
(the record is not the truth, see above); pushing a schema without a migration, as Prisma and Drizzle do for
prototypes (`db reset` covers the case); and a second repair command (see above).

### 2.7 Composition is safe, and nothing checks the columns

`SqlWhere` and interpolation make a dynamic query safe. A column name inside the text is still a string: rename
the column and the query breaks at run time. The generated `Columns.*` constants exist for this and do not solve
it. They are `const string`s on the mapper, so inside an interpolated statement they need the `:raw` marker, and
the text reads worse than the column name. The surveyed application on the SQL tier uses none of them in about
six hundred statements. Two additions, and no query language:

- the described queries of 2.3, which check the column names a statement actually contains, written as text;
- `SqlOrderBy`, which accepts only the generated column constants, so that a sort column from a request can never
  be spliced as text.

Both are built (step 9, [spec 0032](../specs/0032-sql-described-queries.md)). The constants `SqlOrderBy` takes are
column tokens, `Order.SqlColumns.CreatedAt`, typed so that an interpolation splices them as the column's name where a
`const string` would bind as a parameter. An order states where a nullable column's NULLs go (`SqlNullOrder`, `NULLS
FIRST`/`LAST`, alike on PostgreSQL and SQLite) and has an exact reverse (`Reversed()`)
([ADR-0168](decisions/0168-described-pages-and-null-orders-on-the-sql-tier.md)).

This is the answer to "why no query builder": the text stays SQL, and the build knows its columns.

It is an incomplete answer, and jOOQ's manual says where: a statement composed from fragments at run time is
checked by neither addition, and a renamed column in it is found when it runs. A view with a generated record
(2.3) and a test against a real database are what the tier has for that case.

One more check costs little. `SqlStatement.Verbatim` is the one place where text that is not a compile-time
literal can enter a statement. An analyzer reports a call with such text outside a scope that allows it, in the
role of jOOQ's `@PlainSQL` checker. Built as `ELSQL042`; the scope that allows it is a suppression with a
justification, not an attribute of its own
([ADR-0159](decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md)).

### 2.8 A tenant has no store of its own

The author's answer (2026-12-05): tenants are separated at the data layer, a database or a file each, which can
also be separated physically without many changes. A filter on shared tables is disliked on any tier. This is
often not the easy way, and that is where the framework should do the work. Not every application can take the
strongest form, so the framework offers levels, and names one as its own.

| Level | What is separate | Who does it | What the application writes |
|---|---|---|---|
| An instance per tenant | process, configuration and database | the deployment, one instance for each tenant | a single-tenant application; the framework adds nothing and must not stand in the way |
| A store per tenant | a database on PostgreSQL, a file on SQLite | the framework, inside one instance | the same single-tenant schema and the same handlers; no tenant column anywhere |
| Rows per tenant | rows in shared tables, by a tenant column | the EF tier's scoping as it exists; on the SQL tier the generated statements, with PostgreSQL row-level security as an opt-in second guard (ADR-0190) | a tenant column in every scoped table |

The second level is the one the framework makes easy and the documentation recommends. It is offered on the SQL
tier only (the author's answer, 2026-12-05): the EF tier keeps its scoping by filter as it is, as the third
level, and gets no store per tenant of its own. The first needs a
platform that deploys per tenant, which an application cannot assume. The third stays for an application whose
tenants are many and small or whose rows cross tenants, and it is the weakest: on SQLite nothing enforces it.

The first two levels share the schema and the code, and that is the property worth protecting: an application
written for a store per tenant runs as an instance per tenant with one tenant configured, and the reverse.
Moving between them is configuration. Moving to or from shared tables is a migration of every table.

`AddElarionSqlDatabase<T>()` already routes a session to a tenant's data source. Everything around it is missing:

- **A tenant catalog.** One store that is not a tenant's: which tenants exist, their state (provisioning, active,
  suspended, erased), where each store is, and what cannot belong to one tenant, above all a login that may
  enter several. "Which tenants exist" is a query on the catalog. An erased tenant keeps its row there, without
  personal data, so the question stays answerable afterwards.
- **Provisioning as one operation.** Create the database or the file, apply the migration plan, write required
  data, mark the tenant active. Resumable, because it can fail between any two of these.
- **The plan per store.** The migration plan runs on the catalog first, then on every tenant store, a few at a
  time, and records per tenant where it stands. A tenant whose store is behind is refused, not served on an old
  schema. Two sets of steps exist: the catalog's and the tenant's.
- **No tenant, no session.** A statement outside a tenant has nowhere to run. That is the fail-closed default
  which the libraries with a filter mostly lack.
- **Two sessions that cannot be confused.** The catalog and a tenant store are different types to the compiler,
  so that a statement for one cannot be sent to the other.
- **Work across tenants.** There is no SQL across stores. A job enters each tenant in turn, as the multi-tenancy
  page already shows, and the framework ships that loop with bounded concurrency and one result per tenant. What
  an administrative view shows often (a count, a last activity, a usage figure) the application writes into the
  catalog as it happens; a view that asks every store on every request does not scale past a handful.
- **The lifecycle.** Suspend, export and erase are operations on one store: a dump is the export, dropping the
  database or deleting the file is the erasure. This is the level's strongest argument for data protection.
- **Each framework store says where it lives.** The jobs, the queues and the journals with the integration events belong to the tenant store, since they commit with
  the data; schedules belong to the catalog. Decision 14 of [Next generation](next-gen.md) writes the stores
  once on the session, which is where this is decided for each.

Precedents: `activerecord-tenanted` isolates by a database per tenant and fully supports SQLite only;
`django-tenants` uses a PostgreSQL schema per tenant; EF Core documents a database per tenant beside the filter
([research note](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md)). A schema per tenant is not
proposed: it shares one connection pool, which is cheaper, and it cannot be moved to another server, which is
what the author asks of the level.

The cost on PostgreSQL is connections. A pool belongs to one database, so tenants times nodes pools exist. Within
the scale tier that means small pools, opened on first use and closed when idle, and a connection pooler in
front once tenants reach the hundreds. Past that, the seam is replaced, not tuned.

Built (2026-12-07, [spec 0033](../specs/0033-sql-store-per-tenant.md),
[ADR-0160](decisions/0160-a-store-per-tenant-on-the-sql-tier.md)), as the new package `Elarion.Sql.Tenancy`, now
`Elarion.Tenancy` ([ADR-0327](decisions/0327-tenancy-is-a-package-over-stores.md)): the catalog with the logins of each tenant,
provisioning that resumes, the plan per store (a stream says which set it belongs to, `MigrationStream.Store`; the
position recorded per tenant is the highest version per stream, and a node refuses a store behind its plan), the
session that refuses a scope without an active and current tenant, `ISqlOwnStoreSession` beside `ISqlSession`, the loop
across tenants, suspend, export and erase, small pools that close when idle, and the placement of every framework
store (role leases, app passwords, device identity and the jobs across tenants in the catalog; the rest in the tenant's
store). An instance per tenant is `TenantStoreOptions.Tenant`. Not built, each named in the ADR: settings change
notification from a tenant's store; a test fixture for a store per tenant; database commands per tenant; stores on more
than one server.

The framework's background work followed the same day ([ADR-0164](decisions/0164-the-framework-s-background-work-runs-in-every-store.md)):
the workers whose store is in the tenant's store (the queues with the jobs, the journals with the events, the idempotency keys' purge, the
audit retention, the blob and staged-upload sweeps, the settings' re-protection) run each unit of their work through
the loop across stores, `IStoreLoop`. A host with one database registers none, and a worker runs once as before; under
a store per tenant the work runs in every tenant store the node serves, four at a time, with scopes inside the tenant.
Actor snapshots stay refused, because an actor has no tenant.

Rows per tenant on the SQL tier followed (2026-12-09, [spec 0042](../specs/0042-sql-tenant-rows.md),
[ADR-0190](decisions/0190-the-sql-tier-scopes-rows-per-tenant.md)), for an application that keeps one database and
whose users belong to several tenants: `[SqlTenantScoped]` on a record ends every generated statement by key with the
tenant predicate, stamps an insert and refuses a row of another tenant, refuses a statement without a tenant, and
warns about a fixed-text statement over a scoped table that never names the tenant column (`ELSQL068`).
`EnforceTenantRows()` adds forced PostgreSQL row-level security, kept by `db migrate`, for every statement the
generator did not write. An integration event carries the tenant to its consumers. Not built: a scheduled job fanned out per
tenant; on SQLite nothing guards a hand-written statement but the build's warning.

### 2.9 A deleted row has nowhere to go

The author's answer (2026-12-05): a row that is deleted softly moves to an archive table with the same columns,
it does not stay behind a flag. The live table then holds live rows only. No query needs a predicate, a unique
constraint and a foreign key mean what they say, and the indexes stay small. The archive is also where data
protection work happens: a retention period and the erasure of personal data are statements on one table that
nothing else reads.

- `[SqlArchive]` on a record names its archive table (`orders_archive`): the live table's columns, the time and
  the caller of the archiving, and no unique constraint and no foreign key, so that archiving can never fail on
  one.
- `ArchiveAsync(key)` moves the row in one transaction, and `RestoreAsync(key)` moves it back. Both are key
  statements (2.1). `DeleteAsync` stays a real delete.
- The archive is read through a generated record of its own. A list that shows deleted rows queries it
  explicitly; nothing mixes the two by default.
- **The drift check covers the pair.** A column added to the live table and not to the archive is a build error,
  and `migration add` drafts both statements. This is the part that makes archive tables cheap to keep, and the
  reason they come after the snapshot in section 4.
- **Retention.** A period on the attribute, and a scheduled purge the framework runs. Erasing one person's data
  ahead of the period is a hand-written `DELETE` or `UPDATE` on the archive.

Not checked against other frameworks: the two research notes did not ask about archive tables, and the libraries
they read for soft delete all use a flag.

Built (2026-12-07, [spec 0028](../specs/0028-sql-archive-tables.md),
[ADR-0155](decisions/0155-a-deleted-row-moves-to-an-archive-table.md)), with two changes to the list above. The
purge is generated (`OrderArchived.PurgeExpiredAsync`) and an application's scheduled job runs it; the framework runs
no purge of its own, because the store per tenant (2.8) would have to visit every store. `migration add` does not
draft the archive statement, because drafting from arguments is not built; the documentation gives the DDL, and the
drift check fails the build when the two tables differ. The time and the caller come with the call as a stamp,
until the unit of work has a time of its own (2.2).

## 3. What stays a non-goal

- **Change tracking.** A handler says what it writes; nothing is flushed at commit.
- **LINQ and query translation**, and a query-builder language of any shape.
- **Lazy loading and relationship graphs.**
- **Repair and placeholders in scripts.** `down` migrations are an open question (section 6).
- **A third provider** before an application needs one.
- **A reflection fallback** for any of the above.

## 4. Order

| | Step | Why here |
|---|---|---|
| 1 | Keys and the key statements (2.1) | Small; ordinary handlers stop writing boilerplate SQL; the stores of decision 14 need it |
| 2 | The mapped types (2.4); built ([spec 0017](../specs/0017-sql-mapped-types.md)) | Without them the first real model does not fit; an enum as text is in every surveyed model |
| 3 | The snapshot, the drift check, records from the schema, the commands and the baseline script (2.3, 2.6); built ([spec 0023](../specs/0023-sql-schema-workflow.md), [spec 0012](../specs/0012-baseline-scripts.md)) | The hub the later steps read, the workflow a new developer meets first (write the script, migrate, use the property), and the way an EF application leaves its migrations |
| 4 | Test support and required data as a plan step (2.6); built ([spec 0027](../specs/0027-sql-test-support.md)) | Four frameworks ship the fixture; six of the nine surveyed applications wrote their own |
| 5 | Archive tables (2.9); built ([spec 0028](../specs/0028-sql-archive-tables.md)) | Small once keys and the drift check exist; it removes a predicate from every query of an application that deletes softly |
| 6 | Related rows, children by keys first (2.5); built ([spec 0030](../specs/0030-sql-related-rows.md)) | The default of Rails and Laravel; five of the eight EF applications load related rows |
| 7 | A store per tenant (2.8); built ([spec 0033](../specs/0033-sql-store-per-tenant.md)) | The catalog, provisioning and the plan per store; what the author wants the framework to be good at |
| 8 | Pagination on the session (2.2); built ([spec 0031](../specs/0031-sql-pagination.md)) | What an application with lists needs to leave EF |
| 9 | Described queries and `SqlOrderBy` (2.3, 2.7); built ([spec 0032](../specs/0032-sql-described-queries.md)) | PostgreSQL first; fixed-text statements only |

Steps 1 and 2 can start before slice E of [Next generation](next-gen.md); steps 7 and 8 need it. The steps of
[Concurrency control](concurrency.md) run beside these: its versions are part of step 1 here, and its locks on
the session follow step 1.

## 5. What the applications say

Nine applications built on the framework were read on 2026-12-05, in their main branches, by counting patterns
in their source and reading the code behind the counts that mattered. They have between 20 and 392 handlers.
Eight keep their data through EF Core. One runs on the SQL tier, with 108 records and about six hundred
statements, beside one small EF context. Six use PostgreSQL and three SQLite. The counts are text matches, so
they are sizes, not exact numbers. The applications are not named here, and nothing below is shaped for one of
them: a finding counts when it says something about the tier.

### 5.1 What they do

- **Keys.** All nine assign their keys in code, as UUID version 7. None lets the database generate a domain key;
  one application's notes state this as its rule, after EF Core's generated-key convention had turned an insert
  into an update. Three EF applications have composite keys, and the application on the SQL tier has natural
  composite keys throughout. One application uses optimistic concurrency, through `xmin`.
- **Writes.** The common shape is load, change, save: between 11 and about 700 `SaveChanges` calls per
  application. Set-based updates and deletes are frequent in the largest application (about 370) and rare
  elsewhere. The application on the SQL tier writes about a hundred `UPDATE` and a hundred `DELETE` statements
  by hand; the ones read were updates of one or two columns by key.
- **Reads.** Projections outnumber everything else. Five of the eight EF applications also load related rows
  through `Include`, the two largest in about 65 and 250 places.
- **Types.** An enum stored as text is configured in all eight EF applications. JSON columns appear in three
  applications, arrays in four, a flattened value object in one, a strongly typed id in none of the eight.
- **Migrations.** The eight EF applications hold about 180 migrations generated from the model. Hand-written
  DDL is the exception: three scripts, in one application. Three already use the migration plan for their EF
  migrations, beside code steps; one of these has the rule that a code step reads through SQL frozen at its version and never through the
  entities, after entities that moved on broke an older step.
- **The schema.** The application on the SQL tier writes its scripts first, because its schema follows an
  outside reference. It wrote the drift check of 2.3 itself: a test that migrates a database and compares every
  record with its table by reflection over the generated mappers. Of its 58 record files, 45 document their
  properties and 3 carry logic of their own; it has 464 column names set by attribute.
- **Statements.** In that application 359 lines splice the table as a token and 64 name a table as text. No
  statement uses a column constant. `SqlWhere` occurs twice. 192 statements span several lines. It keeps
  migration scripts and data scripts as files and no query in a file. The largest EF application writes its raw
  SQL (a time series, conversions, a few services, in about thirty files) inline as well.
- **Framework features.** Pagination: two applications widely, three more in a few places. Tenant scoping: one, and it runs on
  SQLite. Resource filters: none. Field-level change capture: none. The audit trail: one, on 51 of its 84
  handlers. An archived flag behind a query filter: one, on 19 entities.
- **Tests.** Six applications wrote a database fixture of their own: a real PostgreSQL in a container in four, a
  database created and dropped per test in one, SQLite in memory in one. One used EF Core's in-memory provider in
  69 places, and its notes record a bug that provider hid until a test ran against PostgreSQL.
- **Seeds.** Four applications seed at every start: a first administrator, roles, reference data, a first
  workspace. None of it is development data.

### 5.2 The answers

**Records from the schema: generated is the rule, declared is the exception.** The survey argued the other way:
most records of the application on the tier document their properties, some carry logic, and a part are
projections that no table describes. From that this page first concluded that the tool should write properties
into the source file. The [precedents](research/2026-12-05-data-layer-choices-in-other-frameworks.md) do not know that form.
Every tool has one source of truth and either regenerates what nobody edits (jOOQ, sqlc, EF Core's repeated
scaffolding with partial classes) or scaffolds once and maintains by hand. So: the script is the truth, the
generator writes the properties, and a declared property is the place for what differs (2.3). A projection of a
joined query is the same rule applied to a statement: a row record names its statement with `FromStatement`, and the
generator writes its properties from the statement's description, the outer side of an outer join nullable
([ADR-0176](decisions/0176-a-row-record-is-written-from-its-statement-s-description.md),
[spec 0040](../specs/0040-sql-tier-writes-and-rows.md)).

**The migration: written by hand, drafted from the command line.** Eight of nine applications hardly ever write
DDL, and this page first answered that with a draft computed from the records. That kept a habit and made a
second source of truth. Rails and Laravel, the measure of this page, have generators that read the migration's
name and arguments and nothing else (2.6). An application that comes from EF Core learns to write an
`ALTER TABLE`. That is the cost, and it is the point of a tier where SQL stays SQL.

**Tenant scoping: a store per tenant, by the author's decision.** This answer moved three times. The first
draft put it on row-level security. The survey moved it to a predicate with a build diagnostic, because the one
application that uses the feature runs on SQLite; that let one application's provider choose the model. The
[precedents](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md) moved it to "the store enforces":
every library with a filter scopes only what its query builder writes, none checks a hand-written statement, and
the one precedent on SQLite isolates by file. The author then settled it one step further (2.8): a database per
tenant on PostgreSQL too, not a policy on shared tables, with an instance per tenant above it and shared rows
below it as the options an application may have reasons for. Among the surveyed applications one does tenancy
above the framework altogether, by deploying a container per tenant; the one with shared rows on SQLite is
small, and for it that would be too much. Row-level security remains what the note describes it as, a recipe for
shared tables on PostgreSQL.

**Soft delete: archive tables, by the author's decision** (2.9). One surveyed application keeps an archived flag
behind a query filter on 19 entities. That is the shape this replaces, and the move is that application's cost.

**Auditing: no trigger.** No application uses field-level change capture. The one that audits uses the audit
trail, which records an operation and its caller per handler and does not depend on how a row is written; it
needs its store on the SQL session (decision 14 of [Next generation](next-gen.md)) and nothing in the database.
A trigger would move a feature into the database for a use nobody has.

**Named queries in `.sql` files: not now, and not excluded.** The application with six hundred statements keeps
every one next to the code that runs it. The tools are split: sqlc and Prisma require files, Dapper is inline,
and sqlx, the closest relative of the tier, ships both under the same check. Inline is the one way for now. A
file form is a small addition once the described queries exist, since a file is the simplest fixed text.

**The commands: one set, and where they live is open.** One command line for migrations, data, reset and tests
is what Rails, Laravel, Django and Mix have. All four put its entry point into the application. A tool outside
the application is the `dotnet ef` design, with the costs its documentation shows: two projects to name,
application code run at design time, a configuration file searched from the working directory. One surveyed
application's notes record that kind of mistake for the schema export. Section 6 holds the question.

**Auditing, again.** No trigger now stands. If field-level capture is ever needed, the precedents point to the
database: every application-level audit hangs on a per-object hook of an ORM and misses set-based statements,
and this tier has no such hook.

### 5.3 What changed, and from which source

From the survey: the order of the mapped types (2.4), an enum as text and arrays before a strongly typed id;
typed column tokens left the list of gaps, since they exist and are not used (2.7); test support, required data
and related rows moved ahead of the framework's features on the session (section 4); resource filters wait for
an application that uses them on any tier.

From the precedents, against the survey: records generated from the schema, the migration drafted from the
command line and not from the records, tenant scoping moved off the predicate, a database-assigned key as an equal
of a key assigned in code, a generated partial update by key.

From the precedents, against the first draft: children by keys before JSON aggregation, a database per parallel
worker instead of a clone per test class, required data as a plan step instead of a start hook, a SQL dump
beside the JSON snapshot.

From jOOQ and its author's writing ([research note](research/2026-12-05-what-jooq-does-around-its-dsl.md)): the partial update as the first form and the limit
of a key statement to one row (2.1); a trigger that applies the updated time, so that no statement can skip
it (2.2); key, assigned columns and version
taken from the schema for generated records, views as records, a snapshot that knows its age and is written
without the application (2.3); a converter declared once per database type (2.4); the size rule for related
rows (2.5); the session's counters in tests (2.6); the analyzer for verbatim text (2.7). Kept against jOOQ,
knowingly: a version that is always compared, a missing row told from a changed one, and no upsert of a
versioned record. jOOQ supports the store per tenant: each of its own rewriting features is documented as not
reaching plain SQL.

From the author, after the jOOQ note: the time in a timestamp stays `TimeProvider`'s. The trigger applies the
time the unit of work published and does not read the database's clock, and SQLite going without the trigger
is accepted (2.2).

From the [migration note](research/2026-12-06-schema-migration-workflows.md), after the author asked whether the
migration plan is good enough: `db status` with an exit code, a baseline script in Flyway's form, the way off EF
Core's migrations that it allows, a lock timeout for each step, the precedents for a lint, and the correction on
`down` migrations (2.6, section 6).

From the author, after both: a store per tenant as the level the framework makes easy, on the SQL tier only,
with an instance per tenant and shared rows as the other two (2.8), and archive tables in place of a deleted
flag (2.9).

From the first application that moved a module from EF Core onto the tier, on 2026-12-09: its tables have the names
EF Core gives them on Npgsql (`"WorkspaceMembers"`, `"UserId"`), which PostgreSQL reaches only quoted, and every
generated statement failed on them. Eight of the nine applications keep their data through EF Core, so this is the
shape a move to the tier starts from. A name in an attribute is now the identifier's real spelling, quoted wherever
SQL needs it, matched against the snapshot exactly and then without case, and a declared property of a record shaped
by the snapshot maps by its own name
([ADR-0185](decisions/0185-sql-names-are-their-real-spelling-and-quoted-where-needed.md)). Nothing in the survey
showed it, because the one application on the tier uses lower-case names.

## 6. Open questions

- **`down` migrations.** The plan rolls forward, and this page keeps that. Rails, Laravel, Django and EF Core
  have a reverse path, and EF Core names the missing rollback as a cost of migrating at start. Flyway's free
  edition, Prisma and Drizzle have none, and Prisma undoes a successful migration with a new one. Against a
  reverse path: a `down` script that never ran is untested code, Rails itself calls data migrations hard to roll
  back, and `db reset` covers the development case. An earlier state of this page said that every tool has one;
  the [migration note](research/2026-12-06-schema-migration-workflows.md) corrected that. The author's call.
- **The version of a module's step.** Decided in [ADR-0143](decisions/0143-module-migration-streams.md): neither
  copied into the application with versions of its own, as Rails engines and Laravel packages do, nor interleaved
  with the application's versions. A module that declares its schema has a migration stream of its own, with its
  own versions and its history in its schema; the streams run in module dependency order, the application's last.
- **Where the commands live.** Decided in
  [ADR-0150](decisions/0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md): in the
  application, as in Rails, Laravel and Django. The host calls `builder.RunElarionCommandAsync(args)` before it
  builds (an entry of Elarion core since [ADR-0163](decisions/0163-module-tooling.md), which other packages add
  commands to), and `dotnet run -- db snapshot` runs the whole plan, its code steps, EF Core steps and module streams
  included, on a throwaway database. A tool outside the application was rejected because it cannot run those
  steps: a plan whose code or EF steps change the schema is the common case, not the exception. The deadlock
  between the build and the command that needs it is broken by making a stale snapshot a warning in the build and
  a failure of `db status`. The build does not run `db snapshot` itself, as jOOQ's Gradle plugin can; that stays
  revisable as an opt-in target, at the cost of a database at build time.
- **A login in several tenants.** Partly decided in
  [ADR-0160](decisions/0160-a-store-per-tenant-on-the-sql-tier.md): the catalog records which tenants a login may
  enter, and app passwords and device identity live in the catalog. Where the login itself lives (the Identity
  tables) stays the application's choice, a stream of either set. Since
  [ADR-0288](decisions/0288-identity-has-stores-on-the-sql-session.md) the tables have stores on the SQL session, whose option
  `Store` is that choice: the tenant's set by default, the catalog for one login that enters several tenants. The people
  directory and the principal directory over the tables refuse the catalog, which knows the people of every tenant.
- **The delivery of events in many stores.** Decided for the outbox, and kept by the job store that replaced it, in
  [ADR-0164](decisions/0164-the-framework-s-background-work-runs-in-every-store.md): one polling loop per node, whose
  cycle visits every tenant store the node serves, a few at a time, and drains each. A wake-up by notification, per
  tenant database or through the catalog, stays revisable once the probes or the connections cost too much.
- **Archiving a row with children.** Decided in
  [ADR-0155](decisions/0155-a-deleted-row-moves-to-an-archive-table.md): the handler archives them explicitly, in
  its unit of work, with `ArchiveWhereAsync<OrderLine>($"order_id = {id}", stamp)`, a set-based move whose predicate
  the handler writes. The generator moves no row the call does not name; a parent named on the attribute stays
  revisable when an application shows it is needed.
- **Personal data.** Decided in the same ADR, for now: no mark. Erasure in the archive stays a hand-written `UPDATE`
  or `DELETE`, because what erasure means (null, a placeholder, a hash) is the application's. A mark that also
  keeps values out of logged parameters, as jOOQ 3.21 does for redacted columns, concerns every statement and
  comes with its own decision when an application needs it.
- **A key type that foreign keys share.** jOOQ can type `order_id` on a child record by the key of `Order`, so
  that one record's key cannot be passed for another's. Decided in
  [ADR-0157](decisions/0157-rows-and-children-are-loaded-by-keys.md): a `[SqlForeignKey]` property must have the
  type and storage of the parent's key, so the application's strongly typed id of 2.4 (`OrderId`, a converted type)
  is the shared type, and the compiler keeps the keys apart. The generator generates no key types, and the check
  needs no foreign keys in the snapshot: the attribute declares the reference, and the snapshot compares the two
  columns' types.
- **The nullability of a view's columns.** PostgreSQL keeps no `NOT NULL` for a view's columns. Answered by
  [ADR-0178](decisions/0178-a-view-columns-nullability-is-derived-from-its-plan.md): `db snapshot` plans each view and
  calls a column non-null only where the plan proves it (a `NOT NULL` column read off the nullable side of every outer
  join, a literal, a count, a `COALESCE` with such an argument), nullable where it proves that, and not known
  otherwise. A record from the schema over a view gets non-null properties where the view guarantees a value, and
  `ELSQL024` and `ELSQL040` fire for a read of a column that can be NULL, read surfaces included. The describe of the
  view's definition that ADR-0171 proposed was rejected: it names the column read through a subquery, but not an
  outer join inside it.
  [ADR-0183](decisions/0183-a-view-columns-nullability-follows-subqueries-and-unions.md) follows the plan below its
  root: a kept subquery by the column names of the view's rewrite rule, and a union's column through every branch.
- **How far SQLite goes.** No tool read holds a parity rule: each documents at the feature what one database
  lacks. The proposal follows that. Key statements, the drift check, generated records and the test fixture work
  on both. On SQLite `[SqlVersion]` needs a column, no trigger applies the updated time (2.2), a schema change
  is often a table rebuild, which bears on
  hand-written scripts and on the lint, and described queries start on PostgreSQL only. Answered since by
  [ADR-0226](decisions/0226-postgresql-first-sqlite-second.md): PostgreSQL first, and SQLite never shapes a feature.

## Sources

- [SQL mapping](capabilities/sql-mapping.mdx), [Migrations](capabilities/migrations.mdx),
  [Pagination](capabilities/pagination.mdx), [Multi-tenancy](capabilities/multi-tenancy.mdx) ("What this does not
  cover") and [Entity Framework Core](capabilities/entity-framework.mdx) ("Interceptors and their order"), for the
  tiers as they are
- [ADR-0058](decisions/0058-aot-sql-row-mapping.md) (the non-goals, the planned snapshot and the rejected query
  builder), [ADR-0057](decisions/0057-postgresql-sql-migration-runner.md),
  [ADR-0081](decisions/0081-one-migration-plan.md), [ADR-0068](decisions/0068-aot-sql-binary-copy.md)
- `src/Elarion.Sql/` and `src/Elarion.Sql.Generators/`, searched on 2026-12-05 for a key, an update, a delete and
  `RETURNING` (none), and `src/` for users of `ISqlSession` outside the tier (none)
- [Next generation](next-gen.md), decisions 12 and 14 and its open question on the SQL tier
- [Tenant scoping, authorization defaults, module hooks and declared errors in other frameworks](research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md),
  for where other frameworks enforce the tenant scope, the precedents for a store per tenant, and what the
  row-level security recipe must cover
- [Multi-tenancy](capabilities/multi-tenancy.mdx), "Work that spans every tenant", for the loop over tenants
  that exists today
- [Data-layer choices in other frameworks](research/2026-12-05-data-layer-choices-in-other-frameworks.md), for what Rails,
  Laravel, Django, EF Core, Ecto, sqlc, sqlx, Dapper, jOOQ, Prisma and Drizzle chose and the reasons they give
- [What jOOQ does around its DSL](research/2026-12-05-what-jooq-does-around-its-dsl.md), for its records, its optimistic locking, its generator's configuration
  and workflow, its diagnostics and its author's arguments, and where they contradict or support this page
- [Concurrency control](concurrency.md), for versions, locks and the answers to concurrent writes
- [Schema migration workflows](research/2026-12-06-schema-migration-workflows.md), for what Flyway, Rails, Laravel,
  Prisma, Drizzle Kit and EF Core ship from the first migration to production, and how a database adopts or
  leaves a tool's migrations (2.6 and section 6)
- `src/Elarion.Migrations/MigrationPlan.cs`, read on 2026-12-06: a recorded step that is no longer planned is
  ignored, and a version whose recorded kind changes is refused
- Nine applications built on the framework, read on 2026-12-05 in their main branches: their source, their
  migrations and, where they keep them, their notes about the framework. They are private and are not named
- The Rails, Laravel, sqlc and sqlx documentation was not read for the first draft of this page; the research
  note above read it on 2026-12-05 and lists the pages
