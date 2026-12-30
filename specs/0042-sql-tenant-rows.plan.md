---
type: Plan
title: "Plan 0042: rows per tenant on the SQL tier"
description: "How spec 0042 is built: the attribute and the tenant column on the record's static interface, the tenant predicate in the generated texts, one runtime step that binds, stamps and guards the tenant after the generated binders, the build checks, the row-level security setting on the session and the policies db migrate keeps, and the outbox's tenant column, with the tests of each."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-09T12:00:00Z }
status: deprecated
---
# Plan 0042: rows per tenant on the SQL tier

How [spec 0042](0042-sql-tenant-rows.md) is built. The decision and its rejected alternatives are in
[ADR-0190](../docs/decisions/0190-the-sql-tier-scopes-rows-per-tenant.md).

## State

- Declaration, generated texts and runtime scoping (FR-001 to FR-009, FR-016): built (2026-12-09).
- The tenant property of a record from the schema is not `required` (FR-001): built (2026-12-10), after a trial found
  `new Row { … }` failing with `CS9035`. `TenantColumnName` in `Tenancy.cs` names the column, and `Schema.cs` writes
  its property without `required` (with `= default!` for a `string`).
- A row record from a statement refuses `[SqlTenantScoped]` (FR-001): built (2026-12-10). It maps no table, yet
  registered its type's snake_case name as a tenant table. `CompleteTenant` reports `ELSQL066` before it records a
  tenant, so nothing is registered; `CheckRowStatementTenants` runs ELSQL068 on the row records' statements, which the
  call-site check never saw (FR-010), suppressed by `[SuppressMessage]` on the member that builds the statement. Tests:
  `SqlRowStatementGeneratorTests`.
- Build checks (FR-010, FR-011): built. A generator's diagnostic does not heed `#pragma`, so ELSQL068 is suppressed by
  `[SuppressMessage("Elarion.Sql", "ELSQL068")]` on the member or a type around it, which the generator reads.
- Row-level security (FR-012 to FR-014): built. The upsert's `WHERE` names the target table's tenant column qualified
  (`projects.tenant_id = EXCLUDED.tenant_id`): unqualified, PostgreSQL finds it ambiguous.
- Outbox tenant (FR-015): built.
- The current tenant's rows (FR-018, FR-019): built (2026-12-10, ADR-0191). `EmitTenantMapperMembers` writes
  `SelectTenantRows` and `DeleteTenantRows`, `EmitTenantRows` the record's `TenantRows` (not for a row record from a
  statement); `SqlTenantRows<T>` and `SqlTenantRowsExtensions` in `src/Elarion.Sql` bind the tenant and refuse the
  system scope. Tests: `SqlTenantRowsGeneratorTests` (texts, quoting, compile, `ELSQL011`), `SqlTenantRowsTests` on
  SQLite and PostgreSQL (two tenants, order, `Select`, the replace in a unit of work, system scope and no tenant), and
  `PostgreSqlTenantRowPolicyTests` under row-level security.
- A connection a pooler shares (FR-020): built (2026-12-29, ADR-0321). `SqlTenantRowsSetting` sets the tenant only where
  `pg_backend_pid()` is the process that answered the login, which the PostgreSQL package reads from Npgsql, and throws
  otherwise; `ServerSession` asks the same for the migration's connection, before its lock, and for the check at the start.
  Tests: `PostgreSqlTenantRowPoolerTests` with the relay `TransactionPooler` in place of the pooler, and
  `TenantRowsMultiplexingTests`.
- Not verified by a test: the reset of the setting before a pooled connection returns. The generator's incremental cache with
  a scoped record is held by `SqlTenantRowsGeneratorTests` since 2026-12-10.

## Declaration and runtime scoping (FR-001 to FR-009, FR-016)

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlTenantScopedAttribute`; `SqlTenantColumn` (column name, value kind, the predicate fragment, parse, unset and compare) and `ISqlRecord<TSelf>.Tenant` (`static virtual`, `null` by default); `ISqlStatementSession.TenantContext` (default `null`); `SqlSession` and `ConnectionSqlSession` take an optional `ITenantContext`; `SqlTenantRows.Apply<T>(session, command)` and `session.TenantId<T>()` |
| `src/Elarion.Sql.Generators` | `SqlRecordMapperGenerator.Tenancy.cs`: reads the attribute (`ELSQL066`), the predicate appended to the key predicate and to the keys texts, the tenant column left out of the assignable columns, the upsert's `WHERE`, the `Tenant` member of the record; one-line hooks in `Keys.cs`, `Many.cs`, `ForeignKeys.cs`, `Archive.cs` |

`SqlTenantRows.Apply<T>` runs after the generated binder of every statement of `SqlKeyStatements`, `SqlManyStatements`,
`SqlUniqueStatements`, `SqlArchiveStatements`, the children by keys and the inserts; for a record whose `Tenant` is
`null` it returns at once. It reads the command's tenant parameter, named like the column:

- in a tenant: absent (a statement by key) is added with the tenant; present (a statement by row, or a key that holds
  the tenant) is checked, element by element for an array, unset values stamped, another value refused;
- in the system scope: absent drops the predicate fragment from the text; present must not be unset;
- with neither: `TenantScopeViolationException`.

The upsert and insert-or-get read the answer: no row back (or no row affected) from the upsert, no row found after
the conflict of the insert-or-get, is the violation. COPY checks and stamps each row while it writes it, through the
same `SqlTenantColumn`, so a refused row aborts the copy before it completes.

## Build checks (FR-010, FR-011)

`SqlRecordMapperGenerator.Tenancy.cs` collects the tables of the scoped records of the compilation with their tenant
column. `Resolve` of a fixed-text statement already scans its relations (`SqlRelationScanner`); a relation that is one
of these tables and a text that does not contain the column as a word is `ELSQL068`. `CheckUnique` gets one call that
compares a mapped constraint's snapshot columns with the tenant column (`ELSQL067`).

## Row-level security (FR-012 to FR-014, FR-020)

| Project | Change |
|---|---|
| `src/Elarion.Sql` | `SqlTenantTables` (registry the generated module initializer fills: table, column, value kind); `SqlTenantRowsSetting` (the setting's name and values); `SqlSession` sets `elarion.tenant` with `set_config` when it differs from the value it last set on the connection, forgets it after a rollback, a rollback to a savepoint and a closed connection, resets it before release, and applies it in `PrepareStatement(Async)` for EF Core |
| `src/Elarion.Sql.PostgreSql` | `EnforceTenantRows()` (throws off PostgreSQL), `TenantRowPolicyProvisioner` run by the migration session at the end of the plan (per table, as its owner when the login is not), the migration session's setting `*`, the login check |

## Outbox (FR-015)

`Elarion.Messaging.Outbox`: version 2 of the stream adds `tenant_id text NULL`; `OutboxMessage.TenantId`; the bus
records `ITenantContext.TenantId` outside the system scope; the delivery enters `Scope(tenant)` in the consumer scope.

## Tests

- `tests/Elarion.Tests/Generators/SqlTenantRowsGeneratorTests.cs`: the texts of each statement kind, a quoted tenant
  column, `ELSQL066` to `ELSQL068`.
- `tests/Elarion.Tests/Sql/SqlTenantRowsTests.cs`: one scenario per statement kind on SQLite and PostgreSQL
  (`PostgreSqlTenantRowsTests`), no tenant, system scope, `Scope`, unscoped records.
- `tests/Elarion.Tests/Sql/PostgreSqlTenantRowPolicyTests.cs`: migrate, a policy taken off a table no record scopes,
  idempotence, raw connection, hand-written SQL, a row for another tenant refused, the setting across a rollback, the
  login check.
- `tests/Elarion.Tests/Messaging/OutboxTenantTests.cs`: the recorded tenant and the delivery's tenant.
- `tests/Elarion.Benchmarks/SqlMapping/PostgreSqlSqlTenantRowsBenchmarks.cs`: find by key and a page, scoped and not.
