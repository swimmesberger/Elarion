---
type: Specification
title: "Spec 0047: what a declared query answers"
description: "A declared query's answer follows what its statement returns: from a statement that returns rows it reads every row, exactly one, or one or none, into a SQL record, a single value or a plain row type of any assembly; from a statement that changes rows, an int answers the rows changed; any statement can run without an answer. A mismatch, a wrong column count and a type the generator cannot read are build errors, checked against the statement's description where the snapshot has one."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T22:00:00Z }
status: stable
---
# Spec 0047: what a declared query answers

This spec changes the answers of declared queries, specified in [spec 0043](0043-sql-declared-queries.md) and
described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx#declared-queries) page. The decision and
its rejected alternatives are in
[ADR-0197](../docs/decisions/0197-a-declared-query-s-answer-follows-what-its-statement-returns.md); the survey of other
frameworks in [What a query method answers](../docs/research/2026-12-12-what-a-query-method-answers.md). How it is
built is in the [plan](0047-sql-declared-query-answers.plan.md).

## Intent

Today a declared query answers a list of a SQL record, one SQL record or `null`, or `int`, the rows its statement
changed. A developer who wants one value (a sum, a count, an id from `RETURNING`) or rows shaped like the handler's
response has no declared form: they fall back to the interpolated `QueryValueAsync<T>` (spec 0048), whose text is
composed on every call and whose types are checked only when it runs, or write a SQL record only to copy it into the
response. A developer who declared
`Task<int>` over a `SELECT` got -1 (fixed as the build error `ELSQL074` by ADR-0196). With this change the answer
follows what the statement returns, as in Micronaut Data and Room: a statement that returns rows is read into the
answer the method declares, whether a SQL record, a single value or a plain row type; a statement that changes rows
answers the rows changed as `int`; and any statement can run without an answer. Where the schema snapshot describes
the statement, the build checks the answer against its result columns, so a `sum()` read into `int`, a misspelled
alias or a column nobody reads fails at the declaration.

## User scenarios

### Read one value (P1)

A handler `GetUnbilledTime` declared `partial`, on PostgreSQL with a current schema snapshot.

```csharp
[SqlQuery("SELECT coalesce(sum(minutes), 0)::integer FROM unbilled_time WHERE client_id = @clientId")]
private static partial Task<int> MinutesOfAsync(ISqlStatementSession db, ClientId clientId, CancellationToken ct);
```

- Given rows of the client, when the query runs, then it answers the sum.
- Given a declared query answering `Task<long?>` over `SELECT max(seq) FROM t`, when the table is empty, then it
  answers `null`; when the method answers `Task<long>` instead, then `InvalidOperationException` is thrown.
- Given a declared query answering `Task<bool>` over `SELECT EXISTS (SELECT 1 FROM t WHERE …)`, when it runs, then it
  answers whether a row exists.
- Given a declared query answering `Task<OrderId?>`, an enum or a `DateTimeOffset`, when it runs, then the value is
  read as a SQL record's property of that type is read, and as `QueryValueAsync<T>` reads it: through its converter, by
  the enum's storage, a `DateTimeOffset` as stored.
- Given a declared query answering `Task<List<Guid>>` over `SELECT id FROM t WHERE …`, when it runs, then it answers
  every row's value in order.
- Given a single-value answer over a statement that returns two rows, when it runs, then
  `InvalidOperationException` is thrown.
- Given a statement described with `sum(minutes)` (`bigint`) and a method answering `Task<int>`, when the project
  builds, then it fails with `ELSQL039`; given a statement described with two result columns, then with `ELSQL075`.

### Read rows into the handler's response type (P1)

A response record `InvoiceSummary(Guid Id, string Customer, decimal Total)` in the module's contracts assembly, with
no Elarion attribute and not `partial`.

```csharp
[SqlQuery("""
    SELECT i.id, c.name AS customer, i.total FROM invoices i JOIN customers c ON c.id = i.customer_id
    WHERE i.customer_id = @customerId ORDER BY i.issued_on DESC
    """)]
private static partial Task<List<InvoiceSummary>> SummariesAsync(ISqlStatementSession db, CustomerId customerId, CancellationToken ct);
```

- Given invoices of the customer, when the query runs, then each row is read into an `InvoiceSummary`, the column
  `customer` into `Customer`.
- Given a nominal class with `required`/`init` properties, when the query runs, then each row is read through its
  initializer; given a positional record, through its constructor.
- Given a plain row type answered as `T?` and a statement that returns no row, when it runs, then it answers `null`;
  answered as `T`, then `InvalidOperationException` is thrown.
- Given a column aliased `customer_nme`, when the project builds with a description, then it fails with `ELSQL038`
  for `Customer`; without a description, when the query runs, then it throws naming the missing column.
- Given a statement that selects a column the plain row type has no member for, when the project builds with a
  description, then it fails with `ELSQL077`; without one, when the query runs, then it throws naming the column.
- Given a plain row type with two public constructors and no parameterless one, or a member of a type that is not a
  single value, when the project builds, then it fails with `ELSQL076`, naming what is wrong.

### Change rows, read what they return (P1)

- Given a declared query answering `Task<int>` over `UPDATE … WHERE …`, when it runs, then it answers the rows changed.
- Given `INSERT … RETURNING id` answered as `Task<OrderId>`, when it runs, then it answers the new row's id; answered
  as `Task<int>` over `RETURNING seq`, then it answers `seq`, not the rows changed.
- Given `UPDATE … RETURNING *` answered as `Task<List<Order>>`, when it runs, then it answers the changed rows.
- Given a declared query answering `Task<long>`, `Task<bool>`, a list or a record over an `UPDATE` without
  `RETURNING`, when the project builds, then it fails with `ELSQL074`.
- Given a declared query answering `Task<int>` over a `SELECT`, when the project builds, then it builds and answers
  the value selected.

### Run a statement for its effect (P2)

- Given `SELECT pg_advisory_xact_lock(@key)` declared on a method answering `Task` or `ValueTask`, when it runs, then
  the statement runs and the method completes.
- Given `CALL archive_orders(@before)` declared on a method answering `Task`, when it runs, then the procedure runs;
  answering anything else, when the project builds, then it fails with `ELSQL074`.

### Variants and providers (P2)

- Given a declared query with optional filters answering a single value or a plain row type, when each query variant
  runs, then each answers as the declared SQL does.
- Given the same declared query on SQLite and on PostgreSQL, when each runs over the same rows, then both answer the
  same single values and the same plain rows, an integer column read into `int` and a date into `DateOnly` on both.

## Requirements

- **FR-001**: A declared query's statement MUST be classified at build time as returning rows (its main statement is
  `SELECT`, `VALUES`, `TABLE` or `WITH … SELECT`, or `INSERT`, `UPDATE`, `DELETE` or `MERGE` with a top-level
  `RETURNING`), as changing rows (`INSERT`, `UPDATE`, `DELETE`, `MERGE` or `REPLACE` without one), or as neither.
- **FR-002**: A method MAY answer `Task` or `ValueTask` without a result over any statement; it MUST run the statement
  and complete.
- **FR-003**: A method over a statement that changes rows MUST answer `int`, the rows changed, or no result.
- **FR-004**: A method over a statement that returns rows MUST answer `List<T>` (every row, in order), `T` (exactly
  one row) or `T?` (one row or `null`), where `T` is a SQL record, a single value or a plain row type.
- **FR-005**: A method over a statement that is neither MUST answer no result.
- **FR-006**: A method whose answer breaks FR-003, FR-004 or FR-005 MUST be reported with `ELSQL074` as an error.
- **FR-007**: When the snapshot describes the statement, the build MUST report `ELSQL074` as an error for a statement
  classified as returning rows that the description gives no result column, and for one classified as changing rows
  or as neither that the description gives result columns, with an answer other than no result.
- **FR-008**: A single value MUST be a type a method parameter of a declared query may have (a scalar the tier maps, an
  enum, a type with a SQL converter, or a nullable one of these), read as a SQL record's property of that type is read.
  A `T`, `T?` and `List<T>` answer of a single value MUST answer as `QueryValueAsync<T>`, `QueryValueOrDefaultAsync<T>`
  and `QueryValuesAsync<T>` do for the same statement (spec 0048), except that a reference type's nullability follows
  its annotation (FR-018).
- **FR-009**: A plain row type MUST be an accessible class, record or struct, of the compilation or a referenced
  assembly, that is neither a SQL record nor a single value; it needs no attribute and no `partial`.
- **FR-010**: A plain row type MUST be constructed through its one public constructor, or its public parameterless
  constructor when it has several, and every remaining public property with a `set` or `init` accessor MUST be
  assigned.
- **FR-011**: A result column MUST match the constructor parameter or property whose name, or whose name in
  snake_case, equals the column's name ignoring case.
- **FR-012**: Every constructor parameter and assigned property of a plain row type MUST be of a single-value type and
  MUST match exactly one result column, and every result column MUST match a member.
- **FR-013**: The build MUST report `ELSQL076` as an error for a plain row type that FR-010 or FR-012 cannot construct
  or read, naming the member or constructor, and for a member that two columns' names would match.
- **FR-014**: When the snapshot describes the statement, the build MUST report `ELSQL038` for a member without its
  column, `ELSQL077` for a column without its member, and `ELSQL039` and `ELSQL040` for a column whose type or
  nullability does not hold the member's, as for a SQL record.
- **FR-015**: When the snapshot describes the statement, the build MUST report `ELSQL075` as an error for a single-value
  answer whose statement has other than one result column, and `ELSQL039` and `ELSQL040` for that column.
- **FR-016**: Without a description, a single-value answer over a result of other than one column, and a plain row
  type over a result missing a member's column or holding a column without a member, MUST throw
  `InvalidOperationException` naming the column count or the column, before any row is answered.
- **FR-017**: A `T` answer MUST throw `InvalidOperationException` when the statement returns no row, and a `T` or `T?`
  answer when it returns more than one. A reference type in code without nullable annotations, which cannot be told
  from its nullable form, MUST answer as `T?`.
- **FR-018**: A single value MUST be read as `null` from a NULL column when the answer is nullable (a nullable value
  type, or a reference type annotated nullable or not annotated), and MUST throw `InvalidOperationException` when it
  is not.
- **FR-019**: Every query variant of a declared query MUST answer as the declared query does.
- **FR-020**: Answers MUST work on PostgreSQL and on SQLite and in an application published with NativeAOT, without
  trim or AOT warnings.
- **FR-021**: A method answering `int` over a statement with `RETURNING` MUST answer the returned value, not the rows
  changed; the change MUST be listed in `CHANGELOG.md` as breaking.

## Success criteria

- **SC-001**: The method of the originating sample (`Task<int>` over `SELECT coalesce(sum(minutes), 0)::integer`)
  builds and answers the sum, with no change to its text.
- **SC-002**: Reading one value through a declared query allocates no more than reading it with `QueryValueAsync<T>`,
  on PostgreSQL and on SQLite.
- **SC-003**: A handler that answered a SQL record only to copy it into its response type answers the response type
  directly, with one type fewer.
- **SC-004**: With a current snapshot, a misspelled alias, an unread column and a `bigint` read into `int` each fail
  the build at the declaration, without the application being run.

## Out of scope

- Plain row types in the interpolated API (`QueryAsync<T>`, `QuerySingleOrDefaultAsync<T>`): it finds a mapper
  through the record, and a type from another assembly has none without reflection. Single values there are read by
  `QueryValueAsync<T>` and its siblings (spec 0048).
- Nested value objects, arrays, JSON and flattened members in plain row types and single values.
- Streaming rows (`IAsyncEnumerable<T>`), a result of several result sets, and tuples as answers.
- A row id from an `INSERT` without `RETURNING` (SQLite's `last_insert_rowid`), and `bool` as rows changed.
- A rows-changed type, and an execution result carrying more than the rows changed.
- Attributes on a plain row type to rename a member's column: the SQL names it with `AS`.

## Decisions

- [ADR-0197](../docs/decisions/0197-a-declared-query-s-answer-follows-what-its-statement-returns.md): the answer
  follows what the statement returns; supersedes ADR-0196's `int`-is-always-rows-changed and its rejection of single
  values; a rows-changed type, a marker attribute on plain row types, row records only and a generated row type are
  rejected.
- [ADR-0196](../docs/decisions/0196-a-declared-query-that-reads-rows-cannot-answer-rows-changed.md): `ELSQL074` and the
  verb read by the lexer.
- [ADR-0198](../docs/decisions/0198-an-interpolated-statement-reads-one-value-as-a-record-reads-a-column.md) and
  [spec 0048](0048-sql-query-values.md): the rules a single value of an interpolated statement is read by, which a
  declared query's single value follows.
- [ADR-0194](../docs/decisions/0194-a-query-is-declared-on-a-static-partial-method-in-plain-sql.md): declared queries.
- [ADR-0159](../docs/decisions/0159-fixed-text-statements-are-described-in-the-schema-snapshot.md) and
  [ADR-0176](../docs/decisions/0176-a-row-record-is-written-from-its-statement-s-description.md): descriptions, and row
  records from a statement.
