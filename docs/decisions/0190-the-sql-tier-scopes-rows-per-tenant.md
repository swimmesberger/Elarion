---
type: Architecture Decision Record
title: "ADR-0190: The SQL tier scopes rows per tenant"
description: "A record marked [SqlTenantScoped] maps a tenant column; every statement the SQL tier writes for it is scoped to the current tenant of ITenantContext: the key, keys and many-rows statements carry the tenant predicate, writes stamp the tenant and refuse another one, an upsert or insert-or-get that meets another tenant's row throws TenantScopeViolationException, and no tenant fails closed. ITenantContext.SystemScope() is the one escape hatch, shared with the EF tier. ELSQL068 warns on a fixed-text statement over a tenant-scoped table that never names the tenant column; PostgreSQL row-level security is an opt-in second line (EnforceTenantRows) whose policies db migrate keeps, and the outbox records the publisher's tenant."
status: deprecated
superseded_by: 0327
---
# ADR-0190: The SQL tier scopes rows per tenant

> Superseded: no table is shared between tenants, so no statement carries a tenant. `[SqlTenantScoped]` and `EnforceTenantRows()` are gone
> ([ADR-0327](0327-tenancy-is-a-package-over-stores.md)).

- Status: Superseded by [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
- Date: 2026-12-09
- Amended by: [ADR-0321](0321-tenant-rows-need-a-session-of-their-own.md) (the setting needs a connection to
  the server itself, and a pooler is refused)
- Related: [ADR-0075](0075-ambient-tenant-scoping.md) (the EF tier's rows per tenant),
  [ADR-0137](0137-the-sql-tier-generates-the-statements-by-key.md) (key statements),
  [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (store per tenant),
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (the bus carries the tenant),
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) (module roles),
  [ADR-0173](0173-unique-constraints-are-declared-errors.md), [ADR-0175](0175-many-rows-by-key-are-one-statement.md),
  [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md),
  [spec 0042](../../specs/0042-sql-tenant-rows.md)

## Context

The SQL tier offered one level of tenancy, a store per tenant (ADR-0160): each tenant's data in a database of its own,
with one schema and no tenant column. Rows per tenant, many tenants in the same tables told apart by a tenant column,
existed on the EF tier only (ADR-0075), as a named query filter and a stamp on save. An application whose tenants are
workspaces a user moves between, with some tables per tenant (projects, documents) and some not (users, push
subscriptions), in one database with one schema per module, had no fit: a store per tenant splits the tables that are
not per tenant and puts a user in many databases, and the SQL tier had no filter. That gap kept such applications on
the EF tier.

The SQL tier writes its statements in two ways. The generator writes every statement of a record's key, keys, many rows,
inserts, upserts, COPY, archive and children by foreign key; the application writes the rest as SQL text. A filter can
be total for the first kind and can only be checked for the second. The research note on tenancy in other frameworks
([2026-12-05](../research/2026-12-05-tenancy-authorization-and-module-hooks-in-other-frameworks.md)) found no data
library that checks hand-written SQL; the libraries that scope rows either own every statement (an ORM filter) or
delegate to PostgreSQL row-level security (RLS).

The facts about RLS that bear on the decision: a superuser and a role with `BYPASSRLS` skip every policy, the table's
owner skips them unless the table has `FORCE ROW LEVEL SECURITY`, views run with their owner's rights, foreign-key
cascades and `TRUNCATE` are outside policies, a policy can read a setting with `current_setting(name, true)`, and
`set_config(name, value, true)` lasts until the transaction ends, so it survives transaction pooling.

## Decision

1. **Declaration.** `[SqlTenantScoped]` on a `[SqlRecord]` marks its table as rows per tenant. The record maps the
   tenant column, `tenant_id` unless `Column` names another, as a property of type `Guid`, `string`, `int` or `long`,
   not nullable, not generated, not the version, not JSON, an array or flattened (`ELSQL066`). The column may be part
   of the key. A record over the same table without the attribute (a projection) is not scoped by the runtime; the
   hand-written-SQL check and RLS still see the table.
2. **The current tenant** is `ITenantContext`, the one the EF tier reads. The scoped `ISqlSession` takes it from the
   container; `AsSqlSession(connection, transaction, tenant)` takes it as an argument; the one-shot sessions of
   `ISqlDatabase` have none. `ISqlStatementSession.TenantContext` exposes it. The system scope wins over a tenant, as on
   the EF tier.
   *Amended 2026-12-28:* it wins over the tenant it was declared in, not over one entered inside it with `Scope(id)`: the
   scope entered last is in force ([ADR-0294](0294-the-innermost-tenant-scope-wins.md)).
3. **Every generated statement of a scoped record is scoped.** A statement that names rows by key (find, exists, delete,
   partial update, rows and children by keys, update and delete of many rows, archive and restore) carries
   `AND tenant_id = @tenant_id` and binds the current tenant. A statement that sends a row (insert, insert many, COPY,
   update, overwrite, upsert, insert-or-get, many rows) binds the row's tenant: an unset value (`Guid.Empty`, `null`
   or empty, `0`) is stamped with the current tenant, another tenant's value throws `TenantScopeViolationException`
   before the statement is sent. The whole-row update never assigns the tenant column, so a row cannot move. An upsert
   updates only a row of the same tenant (`ON CONFLICT … DO UPDATE … WHERE tenant_id = EXCLUDED.tenant_id`) and
   throws when the key belongs to another tenant's row; insert-or-get throws when the conflicting row is not visible in
   the tenant.
4. **No tenant fails closed.** A statement of a scoped record in a session without `ITenantContext`, or with neither a
   tenant nor the system scope, throws `TenantScopeViolationException` before it is sent, the fault the EF tier
   throws.
5. **One escape hatch, `ITenantContext.SystemScope()`**, shared with the EF tier and therefore greppable once. Inside
   it a statement by key drops the tenant predicate and works across tenants; a statement that sends a row keeps the
   predicate with the row's own tenant and refuses a row without one. `ITenantContext.Scope(id)` enters one tenant, which
   is how background work, a scheduled job or a migration's data step works per tenant.
6. **Hand-written SQL is checked at build time, not rewritten.** A fixed-text statement the generator already resolves
   (ADR-0159) that reads or writes the table of a tenant-scoped record of the compilation and never names the tenant
   column is the warning `ELSQL068`. It stays a warning: work in the system scope suppresses it with a justification, `[SuppressMessage("Elarion.Sql", "ELSQL068")]` on the member or its type, which the generator reads itself because a generator's diagnostic does not heed `#pragma`.
   `session.TenantId<T>()` answers the current tenant for such a statement and throws where a generated statement would.
   Text composed at run time and statements of another assembly are not checked; RLS is the guard for those.
7. **A unique constraint of a scoped table should include the tenant column.** `[SqlUnique]` on a scoped record that
   maps a constraint whose columns the snapshot records without the tenant column is the warning `ELSQL067`: such a
   constraint makes a value taken in one tenant taken in all and answers a tenant with another tenant's data.
8. **PostgreSQL row-level security is an opt-in second line, not the enforcement.** `UsePostgreSql(…).EnforceTenantRows()`
   makes `db migrate` give every table of a scoped record `ENABLE` and `FORCE ROW LEVEL SECURITY` and the policy
   `elarion_tenant_rows` over the setting `elarion.tenant`, and makes the session set that setting before its
   statements: the tenant, `*` in the system scope, empty with neither (no row). The setting is set with `set_config`
   once per connection and value, tracked like the module roles, re-set after a rollback, reset before the connection
   goes back to the pool, and applied for an EF Core context on the session too. The policy is dropped from a table that
   is no longer scoped. The migration connection works in `*`. The startup login check warns when the login is a
   superuser or has `BYPASSRLS`. SQLite has no RLS; `EnforceTenantRows` throws there.
   *Amended 2026-12-10 (what the policy guards against):* the policy trusts `elarion.tenant`, a custom setting that any
   login sets in its own session with `SET` or `set_config`: a raw connection of the application's login sees no row,
   and after `SET elarion.tenant = '*'` it sees every tenant's. This is the decision, not a gap in it, in line with
   [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md): the policy catches a statement that forgot the
   tenant filter (hand-written SQL on the session, a connection opened past it, an EF Core context), and does not stop
   SQL that the application's own login runs on purpose, nor injected SQL, which runs as that login and can set the
   setting. No unforgeable variant was built, because anything the login can switch, injected SQL can switch too: a
   role per tenant needs a login that is a member of every tenant role, so `SET ROLE` is the injected statement's as
   well; a value signed by the application needs a secret in the process and a verification per statement, and still
   accepts a replayed value. What stops injected SQL is parameterised SQL, which the tier enforces for the statements it
   describes (every interpolated value is a parameter, there is no constructor from a string, and `ELSQL042` warns on
   text spliced with `Verbatim`); what isolates tenants against the application's own login is a store per tenant
   (ADR-0160) or a login per tenant. The system value stays `*`: a value an injected statement cannot guess would not
   help, since the login reads it in `pg_policy` and in `current_setting` during any system-scope work, and a constant
   keeps the policy the same in every database. [ADR-0191](0191-the-current-tenants-rows-are-generated-statements.md)
   adds generated statements of the current tenant's rows, which refuse the system scope.
9. **Integration events carry the tenant.** The outbox records the publisher's tenant with the message (a nullable
   column added by its migration stream) and delivers inside `ITenantContext.Scope(tenant)`, as the in-memory bus does
   (ADR-0166). Scheduled jobs belong to no tenant; a job that works per tenant enumerates its tenants and enters each
   with `Scope`.
10. **Index guidance, not generated indexes.** The key stays the row's identity; a find by key uses the key's index and
    checks the tenant on one row. A list or page over a scoped table needs an index that leads with the tenant column,
    and a unique constraint includes it. The migrations are the application's; the framework writes none.

## Rejected alternatives

- **Reusing `ITenantScoped<TKey>`.** The EF interface has a settable `TenantId`; SQL records are immutable and the
  generator needs the column at build time. An attribute names it once.
- **A hidden tenant column the record does not map.** Reads could never show it, writes could not compare it, and the
  snapshot check could not see it. The record maps it.
- **RLS as the enforcement.** It needs a non-owner, non-`BYPASSRLS` login or `FORCE`, a setting on every connection
  that a pooler must not leak, and it is PostgreSQL only; failing silently to empty results is worse to debug than an
  exception. It is defense in depth for what the generator cannot see.
- **Rewriting hand-written SQL to add the predicate.** Parsing and editing SQL text at run time is fragile and costs on
  every statement; the libraries that scope rows do not attempt it.
- **A second escape hatch on the session (`session.AcrossTenants()`).** Two ways to leave the tenant would differ
  between the tiers in one unit of work. The system scope already exists and is audited by searching for one name.
- **Generated tenant-leading indexes or constraints.** Migrations are hand-written SQL (ADR-0143); writing them for the
  application would be a second schema source.
- **One policy per tenant, or a role per tenant.** Unbounded catalog growth, and a role switch per request; one policy
  over a setting serves every tenant.
- **A policy without the system arm, with a `BYPASSRLS` role for system work.** Only a superuser creates such a role,
  and the login would need to switch to it; the `*` value keeps system work inside the same policy.
- **Fanning scheduled jobs out per tenant in the framework.** The framework does not know the application's tenants;
  `Scope` makes the loop the application's.

## Consequences

- An application of rows per tenant runs on the SQL tier: the generated statements cannot read or change another
  tenant's rows, writes cannot create them, and a missing tenant is an exception, not an empty list.
- Hand-written SQL stays the application's responsibility, with a build warning for the common miss and RLS as the
  safety net for the rest. A `SELECT` composed at run time is not checked at build time.
- The cost of scoping is one more predicate on a statement that already uses the key's index and one more parameter:
  no extra round trip. With RLS, a session sets the setting once per connection and value, one statement more per
  request in the common case; the policy's system arm keeps a statement without its own tenant predicate from using a
  tenant-leading index, so hand-written lists should carry the predicate. Both fit ten nodes on one PostgreSQL.
- `TenantContext` semantics are unchanged: the SQL tier reads `TenantId` and `IsSystemScope` as the EF tier does.
- The three levels of tenancy are now: rows per tenant on either tier, a store per tenant on the SQL tier, an instance
  per tenant by configuration.
