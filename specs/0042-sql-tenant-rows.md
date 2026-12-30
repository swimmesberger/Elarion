---
type: Specification
title: "Spec 0042: rows per tenant on the SQL tier"
description: "What a developer on the SQL tier gets from [SqlTenantScoped]: every generated statement of the record scoped to the current tenant, writes stamped and guarded, no tenant failing closed, the system scope as the one escape hatch, a build warning for hand-written SQL that forgets the tenant, PostgreSQL row-level security as an opt-in second line, and integration events delivered in their publisher's tenant."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-09T12:00:00Z }
status: deprecated
---
# Spec 0042: rows per tenant on the SQL tier

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): the feature is gone. A tenant is a store of its own ([spec 0033](0033-sql-store-per-tenant.md)), and no table is shared between tenants.

This spec changes the SQL tier described on the published [SQL mapping](../docs/capabilities/sql-mapping.mdx) page and
the tenancy described on the [Multi-tenancy](../docs/capabilities/multi-tenancy.mdx) page. It extends the key
statements of [spec 0010](0010-sql-key-statements.md), the related rows of [spec 0030](0030-sql-related-rows.md) and
the writes of [spec 0040](0040-sql-tier-writes-and-rows.md). The decision is
[ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md). How it is built is in the
[plan](0042-sql-tenant-rows.plan.md).

## Intent

Rows per tenant keeps many tenants in the same tables, told apart by a tenant column, and was the EF tier's level only;
the SQL tier offered a store per tenant. An application whose tenants are workspaces a user belongs to several of, in
one database with one schema per module, with some tables per tenant and some not, could not use the SQL tier. With this
change a record marked `[SqlTenantScoped]` is rows per tenant: every statement the SQL tier writes for it reads and
changes only the current tenant's rows and writes rows into the current tenant, a statement without a tenant throws
instead of returning another tenant's data, the system scope the EF tier uses is the one way across tenants, the build
warns on hand-written SQL over such a table that never names the tenant column, and on PostgreSQL the database can
enforce the same rule for every connection that does not set the tenant itself.

## User scenarios

### The generated statements see only the current tenant's rows (P1)

A record `[SqlRecord("projects")] [SqlTenantScoped] record ProjectRow([property: SqlKey] Guid Id, Guid TenantId,
string Name)`, two tenants A and B with rows each, a request in tenant A.

- Given a key of a row of B, when the handler finds, deletes, updates or partially updates it by key, then nothing is
  found, deleted or changed, as for a key no row has.
- Given keys of rows of A and of B, when the handler finds the rows by keys, or the children of parents by keys, then
  only A's rows are returned.
- Given keys of rows of A and of B, when the handler deletes or updates many rows by key, then only A's rows change and
  the count says so.
- Given a row of A read back, when the handler updates or overwrites it, then it is written; given the same row with
  B's tenant, then `TenantScopeViolationException` is thrown and nothing is written.
- Given rows of A and B and an archive table, when the handler archives or restores a row of B by key, then nothing
  moves.

### Writes land in the current tenant (P1)

- Given a new row whose tenant is unset, when the handler inserts it, inserts many, or copies them in, then the rows
  are stored with A's tenant, and the row the insert returns carries it.
- Given `[SqlRecord("projects", FromSchema = true)] [SqlTenantScoped]`, when the handler writes
  `new Project { Id = id, Name = name }` without the tenant and inserts it, then it compiles and the row is stored with
  A's tenant.
- Given a new row with B's tenant, when the handler inserts it in tenant A, then `TenantScopeViolationException` is
  thrown and nothing is written; for insert many and COPY, no row of the batch is written.
- Given the key of a row of B, when the handler upserts a row with that key in tenant A, then B's row is unchanged and
  `TenantScopeViolationException` is thrown; given a key of A's row, then the row is replaced.
- Given the key of a row of B, when the handler calls `InsertOrGetAsync` in tenant A, then
  `TenantScopeViolationException` is thrown and B's row is not returned.

### No tenant fails closed, the system scope is the escape hatch (P1)

- Given a scope without a tenant, when the handler runs any generated statement of a scoped record, then
  `TenantScopeViolationException` is thrown before the statement reaches the database.
- Given a session from `ISqlDatabase.OpenSessionAsync` or `AsSqlSession` without a tenant context, then the same.
- Given `ITenantContext.SystemScope()`, when a job finds or deletes rows by key, then it sees and changes every
  tenant's rows; when it inserts a row, then the row must name its tenant, else `TenantScopeViolationException`.
- Given `ITenantContext.Scope(B)` inside a request of A, then the statements in it work on B's rows.
- Given a record over a table that is not marked, then its statements behave as before, with or without a tenant.

### The current tenant's rows without a hand-written predicate (P1)

Rows of `ProjectRow` in tenants A and B, a request in tenant A.

- Given `db.FindManyAsync(ProjectRow.TenantRows, ct)`, then A's rows are returned and none of B's; with a `SqlOrderBy`,
  in its order.
- Given `db.QueryOffsetPageAsync(ProjectRow.TenantRows.Select(db), query, Sort, ct)`, then a page of A's rows.
- Given `db.DeleteManyAsync(ProjectRow.TenantRows, ct)`, then every row of A is deleted, B's rows are unchanged, and
  the count is A's.
- Given the delete of A's rows and `InsertManyAsync(rows, ct)` in one unit of work, when the insert fails, then A's old
  rows are still there; when it succeeds and the unit of work commits, then A has exactly the new rows.
- Given the system scope or no tenant, when the handler reads or deletes the tenant rows, then
  `TenantScopeViolationException` is thrown and no row is read or deleted.

### Hand-written SQL is checked (P2)

- Given `QueryAsync<ProjectRow>($"SELECT … FROM projects WHERE name = {name}")` with a fixed text, when the project
  builds, then the build warns with `ELSQL068` naming the table and the tenant column.
- Given the same statement with `AND tenant_id = {session.TenantId<Guid>()}`, then the build does not warn, and the
  value is the current tenant, or the call throws `TenantScopeViolationException` without one.
- Given `[SqlUnique]` on a scoped record mapping a constraint the snapshot records without the tenant column, then the
  build warns with `ELSQL067`.
- Given `[SqlTenantScoped]` naming a column the record does not map, or mapping it as nullable, JSON, an array, a
  flattened value, a generated column or the version, or as a type other than `Guid`, `string`, `int` or `long`, then
  the build fails with `ELSQL066`.

### The database enforces the tenant too (P2)

A host composed with `UsePostgreSql(…).EnforceTenantRows()`.

- Given `db migrate`, then every table of a scoped record has row-level security enabled and forced with the policy
  `elarion_tenant_rows`, and a second run changes nothing; a table no longer scoped loses the policy.
- Given a request in tenant A, when hand-written SQL on the session reads the table without a tenant predicate, then it
  returns only A's rows; when it inserts a row of B, then the database refuses it.
- Given a connection opened past the session with the application's login, when it reads the table without setting
  the tenant, then it returns no row.
- Given the system scope, then hand-written SQL on the session sees every tenant's rows.
- Given an EF Core context on the session in the same unit of work, then its statements run in the same tenant.
- Given a superuser or `BYPASSRLS` login, then the host logs a warning at startup.
- Given a connection string that leads to a pooler in transaction mode, when a statement on the session or on an EF Core
  context runs in a tenant or in the system scope, in a transaction or outside one, then it is refused, and the next client
  of the pooler finds no tenant set.
- Given SQLite, then `EnforceTenantRows` throws at composition.

### Work after the request keeps the tenant (P2)

- Given an integration event published in tenant A through the outbox, when it is delivered, then the consumer runs
  in tenant A, and its statements of scoped records see A's rows.
- Given an event published without a tenant or in the system scope, then the consumer runs without a tenant, as before.

## Requirements

- **FR-001**: `[SqlTenantScoped]` MUST mark a `[SqlRecord]` whose table holds rows per tenant, with the tenant column
  `tenant_id` unless `Column` names another; the record MUST map that column as a non-nullable `Guid`, `string`,
  `int` or `long` that is not generated, the version, JSON, an array or flattened, else the build MUST fail with
  `ELSQL066`. A tenant property the generator writes (a record from the schema) MUST NOT be `required`, so that a new
  row can leave the tenant to the insert's stamp. A row record from a statement maps no table: `[SqlTenantScoped]` on
  it MUST fail the build with `ELSQL066` and MUST NOT register a tenant table.
- **FR-002**: Every generated statement of a scoped record that names rows by key (find, find locked, exists, delete,
  partial update, rows by keys, children by keys, delete and update of many rows, archive, restore and archived reads
  by key) MUST match only rows of the current tenant.
- **FR-003**: Every generated statement of a scoped record that sends a row (insert, insert many, COPY, update,
  overwrite, upsert, insert-or-get, update and overwrite of many rows) MUST store the current tenant in a row whose
  tenant is unset (`Guid.Empty`, `null` or empty, `0`), and MUST throw `TenantScopeViolationException` without sending
  a statement for a row of another tenant.
- **FR-004**: A whole-row update or overwrite of a scoped record MUST NOT change a row's tenant column.
- **FR-005**: An upsert of a scoped record whose key belongs to another tenant's row MUST leave that row unchanged and
  throw `TenantScopeViolationException`; an insert-or-get MUST throw it instead of returning that row.
- **FR-006**: A generated statement of a scoped record MUST throw `TenantScopeViolationException` before it is sent
  when the session has no `ITenantContext` or the context has neither a tenant nor the system scope.
- **FR-007**: Inside `ITenantContext.SystemScope()` the statements by key MUST work across tenants, and the statements
  that send a row MUST use the row's own tenant and throw `TenantScopeViolationException` for a row whose tenant is
  unset.
- **FR-008**: The scoped `ISqlSession` MUST read the container's `ITenantContext`, and `AsSqlSession` MUST accept one;
  `ISqlStatementSession.TenantContext` MUST expose it.
- **FR-009**: `session.TenantId<T>()` MUST answer the current tenant converted to `T` (`Guid`, `string`, `int`,
  `long`) and MUST throw `TenantScopeViolationException` without a tenant or in the system scope.
- **FR-010**: The build MUST warn with `ELSQL068` for a fixed-text statement, a call's or a row record's, that reads or
  writes the table of a tenant-scoped record of the compilation and does not name its tenant column; the warning MUST
  stay a warning under `TreatWarningsAsErrors`, and MUST NOT be reported for a statement in a member or type that
  carries `[SuppressMessage("Elarion.Sql", "ELSQL068")]`.
- **FR-011**: The build MUST warn with `ELSQL067` for a `[SqlUnique]` of a scoped record whose constraint the current
  snapshot records with columns that do not include the tenant column.
- **FR-012**: `EnforceTenantRows()` on a PostgreSQL host MUST make `db migrate` enable and force row-level security with
  the policy `elarion_tenant_rows` on every table of a scoped record of the loaded assemblies, idempotently, and drop the
  policy from a table no longer scoped; on another database it MUST throw at composition.
- **FR-013**: Under `EnforceTenantRows()` the policy MUST let a statement read and write only rows of the tenant the
  session set, every row in the system scope, and no row when nothing was set; the scoped session and an EF Core context
  enlisted on it MUST set it before their statements, and MUST NOT leave it on a connection returned to the pool.
- **FR-014**: Under `EnforceTenantRows()` the host MUST log a warning at startup when its login is a superuser or has
  `BYPASSRLS`.
- **FR-015**: The outbox MUST record the publisher's tenant with each message and MUST deliver the message inside that
  tenant; a message without one MUST be delivered without a tenant.
- **FR-016**: Records that are not scoped MUST behave as before, with or without a tenant context.
- **FR-017**: Every addition MUST work in an application published with NativeAOT and trimming.
- **FR-018**: A scoped record over a table MUST get `TenantRows`, whose `FindManyAsync` (with an optional `SqlOrderBy`)
  and `DeleteManyAsync` read and delete every row of the current tenant with one statement ending with the tenant
  predicate, and whose `Select(session)` MUST be that read as a `SqlStatement` with the session's tenant bound.
- **FR-019**: The statements of FR-018 MUST throw `TenantScopeViolationException` before a statement is sent in the
  system scope and without a tenant; they MUST NOT read or delete another tenant's rows.
- **FR-020**: Under `EnforceTenantRows()` the session, an EF Core context on it and the migration MUST refuse a connection
  whose statements the server does not run in the process that answered its login, before they set a tenant and with a
  message that names `EnforceTenantRows()`; the host MUST log an error at startup for such a connection, and MUST NOT start
  with `Multiplexing` on. Without `EnforceTenantRows()` nothing MUST be checked.

## Success criteria

- **SC-001**: For every generated statement kind, a test with two tenants shows that a request in one tenant neither
  sees nor changes the other's rows.
- **SC-002**: A find by key and a page of rows of a scoped record cost no more round trips than those of an unscoped
  record, and their time differs by less than a tenth in the benchmark.
- **SC-003**: A raw connection of the application's login reads no row of a scoped table under row-level security.
- **SC-004**: A developer can move a record from the EF tier's rows per tenant to the SQL tier without changing how the
  request's tenant is resolved or how the system scope is entered.

## Out of scope

- Rewriting or checking SQL composed at run time, and statements of assemblies that do not hold the scoped record.
- Generating indexes or constraints that lead with the tenant column.
- Tenant fan-out of scheduled jobs by the framework.
- Row-level security on SQLite, and policies for tables of records that are not scoped.
- Changing how `TenantContext` resolves the tenant.
- Isolation from SQL that the application's own login runs on purpose, or from injected SQL: both can set
  `elarion.tenant` (ADR-0190, amended 2026-12-10). Parameterised SQL prevents injection; a store per tenant or a login
  per tenant isolates tenants from the application's login.

## Decisions

- [ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md): the SQL tier scopes rows per tenant.
- [ADR-0191](../docs/decisions/0191-the-current-tenants-rows-are-generated-statements.md): the current tenant's rows
  are generated statements.
- [ADR-0321](../docs/decisions/0321-tenant-rows-need-a-session-of-their-own.md): a connection that a pooler shares is refused.
- [ADR-0075](../docs/decisions/0075-ambient-tenant-scoping.md): the EF tier's rows per tenant, whose context and system
  scope this reuses.
