---
type: Specification
title: "Spec 0043: declared queries on the SQL tier"
description: "What a developer on the SQL tier gets from the first step of declared queries: [SqlQuery] with plain SQL on a static partial method next to the handler that runs it, the method body generated with the statement's text fixed at build time, its parameters bound by type and its rows read into an existing SQL record, the statement described and checked like a fixed-text statement, and build errors for a method or placeholder the generator cannot honor."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-11T16:00:00Z }
status: stable
---
# Spec 0043: declared queries on the SQL tier

This spec adds to the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page.
It builds on the described statements of [spec 0032](0032-sql-described-queries.md) and on the provider forms of
[ADR-0193](../docs/decisions/0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md). The decision and
its rejected alternatives are in
[ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md). How it is built is in
the [plan](0043-sql-declared-queries.plan.md).

## Intent

A developer on the SQL tier writes a hand-written statement as an interpolated string, which the tier turns into SQL
text and parameters each time it runs. With this change a developer can instead declare a query: plain SQL in a
`[SqlQuery]` attribute on a `static partial` method, kept next to the handler that runs it, whose body the generator
writes. The SQL the reviewer reads at the declaration is the SQL the database receives; its text is fixed when the
project builds, each parameter is bound with its own type, and each row is read into an existing SQL record. On
PostgreSQL the statement is described and checked like any fixed-text statement, so a renamed column fails the build
at the declaration. A declared query is a statement next to its handler, not a repository: there is no interface to
implement and no query derived from a method's name. This first step covers queries with one value per parameter
that read rows of an existing SQL record, or that change rows and answer how many; lists of values, optional filters,
sorting and paging stay on interpolated statements for now.

## User scenarios

### Declare a query next to its handler and run it (P1)

A handler `ListOpenOrders` declared `partial`, a SQL record `OrderRow` mapping `orders`, and an `ISqlSession`.

```csharp
public sealed partial class ListOpenOrders(ISqlSession db) : IHandler<ListOpenOrders.Query, Result<List<OrderRow>>> {
    [SqlQuery("""
        SELECT id, customer_id, status, total, created_at
        FROM orders
        WHERE customer_id = @customerId AND status = @status
        ORDER BY created_at DESC
        """)]
    private static partial SqlQuery<List<OrderRow>> OpenOrders(CustomerId customerId, OrderStatus status);

    public async ValueTask<Result<List<OrderRow>>> HandleAsync(Query query, CancellationToken ct) =>
        await db.RunAsync(OpenOrders(query.CustomerId, OrderStatus.Open), ct);
}
```

- Given rows of two customers, when the handler runs the declared query for one customer, then it answers that
  customer's open orders in the order the SQL names, each read into an `OrderRow`.
- Given a declared query whose method answers `SqlQuery<OrderRow?>` and SQL that selects by key, when a row has the key,
  then the row is answered; when none has it, then `null`; when the SQL selects two rows, then
  `InvalidOperationException` is thrown.
- Given a declared query whose method answers `SqlQuery<int>` and SQL that updates rows, when it runs, then it answers
  the number of rows changed.
- Given a declared query, when its method is called and what it answers is not run, then nothing is sent to the
  database; when what it answers is run twice, then the statement runs twice with the same values.
- Given a parameter of a converted type (a strongly typed id), an enum, a nullable value or an instant, when the
  declared query runs, then each value is bound as the same value interpolated into a statement would be.
- Given a declared query run inside a unit of work, when the unit of work rolls back, then what the query changed is
  rolled back with it.
- Given a declared query on SQLite and the same on PostgreSQL, when each runs against the same rows, then both answer
  the same rows.
- Given an `ISqlCommandListener`, when a declared query runs, then the listener observes the SQL as it is written in
  the attribute.

### Be told at build time what a declared query gets wrong (P1)

- Given a placeholder `@customer` and no parameter of that name, when the project builds, then it fails with
  `ELSQL069` at the attribute, naming the placeholder.
- Given a parameter the SQL never names, when the project builds, then it fails with `ELSQL069`, naming the parameter.
- Given a `[SqlQuery]` method that is not `static partial`, or in a type that is not `partial`, or that takes a SQL
  session, a statement batch or a `CancellationToken`, or that answers a type other than the supported ones, or that takes a parameter of
  a type the tier does not bind as one value, when the project builds, then it fails with `ELSQL070`, naming what is
  wrong.
- Given a member that calls a declared query's method and does nothing with what it answers, when the project builds,
  then it reports `ELSQL079`: the statement never reaches the database.
- Given SQL with a positional placeholder (`$1`) or with two statements, when the project builds, then it fails with
  `ELSQL071`.
- Given a row type that is neither a SQL record, a single value nor a plain row type, when the project builds, then it
  fails with `ELSQL070` or `ELSQL076` (spec 0047).
- Given a declared query whose method answers `SqlQuery<int>` and whose SQL is a `SELECT` (or `VALUES`, or `WITH …
  SELECT`), when the project builds, then it builds and answers the value selected (spec 0047); an `UPDATE`,
  `DELETE`, `INSERT` or `MERGE` without `RETURNING` answers the rows changed.

### The statement is checked against the schema (P1)

An application on PostgreSQL with a current schema snapshot that describes statements.

- Given a declared query, when the developer runs `db snapshot`, then the snapshot describes its statement as it
  describes a fixed-text statement.
- Given a declared query that names a column a migration renamed, when `db snapshot` ran and the project builds, then
  it fails with `ELSQL037` at the declaration.
- Given a declared query that does not select a column its row record maps, when the project builds, then it fails
  with `ELSQL038`; a result column whose type does not hold the property's type fails with `ELSQL039`, and a non-null
  property over a nullable table column with `ELSQL040`.
- Given a declared query the snapshot does not describe yet, when the project builds, then it reports `ELSQL041` as a
  warning.

### A tenant-scoped table is not read across tenants by accident (P2)

A record `ProjectRow` marked `[SqlTenantScoped]` over the table `projects`.

- Given a declared query over `projects` that never names its tenant column, when the project builds, then it
  reports `ELSQL068`, as for an interpolated statement.
- Given a declared query with `tenant_id = @tenantId` and the handler passing `db.TenantId<Guid>()`, when it runs in
  tenant A, then it reads only A's rows; when it runs without a tenant, then `TenantScopeViolationException` is thrown
  before the statement is sent.

## Requirements

- **FR-001**: `Elarion.Sql` MUST offer `[SqlQuery(string sql)]`, valid on a method only.
- **FR-002**: The generator MUST write the body of a `[SqlQuery]` method that is `static partial`, declared in a type
  that is `partial` with every type around it, with any accessibility.
- **FR-003**: A `[SqlQuery]` method MUST take the query's values and nothing else: no session, no `SqlBatch` and no
  `CancellationToken`. Calling it MUST NOT use a connection. What it answers MUST run with
  `RunAsync(query, cancellationToken)` on any session a statement of the SQL tier runs on, or be added to a statement
  batch (spec 0103), and MUST be runnable more than once.
- **FR-004**: Every parameter MUST be of a type a SQL record column binds as one value: a scalar the tier maps,
  an enum, a type with a SQL converter, or a nullable one of these; or, since spec 0102, a collection of such values.
- **FR-005**: The SQL MUST be the attribute's constant string, sent as written apart from its placeholders, each
  placeholder `@name` naming a parameter of the method by its exact spelling; a name MAY appear more than once.
- **FR-006**: A `[SqlQuery]` method MUST answer `SqlQuery<List<T>>`, `SqlQuery<T?>` or `SqlQuery<int>`, where `T` is a
  SQL record of the compilation or of a referenced assembly. Spec 0047 widens the answers (FR-002 to FR-005 there): `T`,
  a single value, a plain row type, and `SqlQuery` without a type argument for no result.
- **FR-007**: A method answering a list MUST answer every row the statement reads, in its order, each read by `T`'s
  mapping.
- **FR-008**: A method answering `T?` MUST answer the one row the statement reads, `null` when it reads none, and MUST
  throw `InvalidOperationException` when it reads more than one.
- **FR-009**: A method answering `int` MUST execute the statement and answer the number of rows it changed.
- **FR-010**: A declared query MUST bind each parameter, and read each column, as the same value or column of an
  interpolated statement run by the session's query and execute methods is bound and read.
- **FR-011**: A declared query MUST run on the session's connection and in its current transaction, and MUST open and
  close a closed connection as the session's own query methods do.
- **FR-012**: An `ISqlCommandListener` MUST observe a declared query's command with the SQL as written in the attribute.
- **FR-013**: A declared query MUST run on PostgreSQL and on SQLite, decided by the session's connection when it runs,
  with no declaration of the provider.
- **FR-014**: The build MUST report `ELSQL069` as an error for a placeholder that names no parameter and for a
  parameter that no placeholder names.
- **FR-015**: The build MUST report `ELSQL070` as an error for a `[SqlQuery]` method that breaks FR-002, FR-003,
  FR-004 or FR-006, naming the rule it breaks.
- **FR-016**: The build MUST report `ELSQL071` as an error for SQL that holds a positional placeholder (`$n`)
  outside a string, a quoted name or a comment, or more than one statement. A `?` is not reported: PostgreSQL's
  `jsonb` operators `?`, `?|` and `?&` are written with it.
- **FR-017**: A declared query MUST be a fixed-text statement for `db snapshot`, `db status` and the build checks
  `ELSQL037` to `ELSQL041`, with the row record its method answers as the record it reads.
- **FR-018**: A declared query over the table of a `[SqlTenantScoped]` record that never names its tenant column MUST
  be reported with `ELSQL068`, and `[SuppressMessage("Elarion.Sql", "ELSQL068")]` on the method MUST suppress it.
- **FR-019**: A declared query MUST work in an application published with NativeAOT, without trim or AOT warnings.
- **FR-020**: Declared queries SHOULD be documented as kept in the handler that runs them, or in its module when
  several handlers run them, and not behind an interface.
- **FR-021**: The build MUST report `ELSQL074` as an error for a method whose answer does not fit what its main
  statement returns, as spec 0047 specifies (FR-001 to FR-006 there); an `int` over a statement that reads rows answers
  the value it reads. (It read: `ELSQL074` for any `int` over a statement whose main verb is `SELECT`, `VALUES` or
  `TABLE`.)
- **FR-022**: The values, and with them the query variant (spec 0044), MUST be taken when the method is called: changing
  a collection other than an array afterwards MUST NOT change what is bound.
- **FR-023**: The build MUST report `ELSQL079` as a warning where a member calls a `[SqlQuery]` method and does nothing
  with what it answers, or only initializes a local with it that is never used. Discarding it with `_ =` says that this is
  meant and is not reported.

## Success criteria

- **SC-001**: A declared query that reads one row by key allocates no more than the same query written by hand
  against the provider's own command API with parameters bound by position, on PostgreSQL and on SQLite.
- **SC-002**: A declared query and the same query as an interpolated statement answer the same rows in every
  acceptance scenario above.
- **SC-003**: After a migration renames a column a declared query names, the next build after `db snapshot` fails at
  that declaration, without the application being run.
- **SC-004**: The text the database receives for a declared query, apart from its placeholders, is the text of its
  attribute, character for character.
- **SC-005**: Running a declared query on the session or in a batch differs in the call alone; the query is declared once.

## Out of scope

- A list of values for `IN` and a flattened value object as a parameter. An array parameter came with
  [spec 0102](0102-sql-declared-query-arrays.md).
- Optional filters, sorting, paging, row locks and any other part chosen when the query runs.
- Row types written from the statement's description, and streaming rows (`IAsyncEnumerable<T>`). Single values and plain
  row types as answers came with [spec 0047](0047-sql-declared-query-answers.md).
- Generated fragments inside the SQL (`Order.Select`, `Order.Table`, column tokens) and interpolation holes.
- A code fix that turns an interpolated statement into a declared query.
- Call-site interception of the tier's query methods.
- Reusing a prepared command across requests on SQLite.
- Declared queries on a `DbConnection` without a session.

## Decisions

- [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md): a query is
  declared on a static partial method in plain SQL; interception, interpolation holes, repository interfaces and
  `.sql` files are rejected.
- [ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md): fixed-text
  statements are described in the schema snapshot.
- [ADR-0193](../docs/decisions/0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md): each statement
  runs in its provider's fastest form.
- [ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md): rows per tenant and `ELSQL068`.
- [ADR-0196](../docs/decisions/0196-a-declared-query-that-reads-rows-cannot-answer-rows-changed.md): an `int` answer
  from SQL that reads rows is `ELSQL074`; a scalar answer form is rejected for now. Superseded by
  [ADR-0197](../docs/decisions/0197-a-declared-query-s-answer-follows-what-its-statement-returns.md) (spec 0047).
