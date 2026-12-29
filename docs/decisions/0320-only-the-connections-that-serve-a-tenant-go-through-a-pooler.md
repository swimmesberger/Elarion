---
type: Architecture Decision Record
title: "ADR-0320: Only the connections that serve a tenant go through a pooler"
description: "Under a store per tenant on PostgreSQL the catalog's connection string names the server, and PostgreSqlTenantStoreOptions.PoolerConnectionString names a pooler in transaction mode for the connections that serve a tenant; the catalog, migrations, the database commands and the lifecycle connect to the server, through ITenantStoreProvider.CreateDirectDataSource; a host that also gives its sessions a role or a tenant setting is refused at start."
status: stable
---
# ADR-0320: Only the connections that serve a tenant go through a pooler

- Status: Accepted
- Date: 2026-12-28
- Amends: [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (a pooler "in front of the server")
- Related: [ADR-0164](0164-the-framework-s-background-work-runs-in-every-store.md) (the workers keep a connection per tenant),
  [ADR-0166](0166-the-gaps-of-a-store-per-tenant-are-closed.md) (the database commands on a tenant's store),
  [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md) (the tenant of a session),
  [ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md) (the role of a connection),
  [spec 0033](../../specs/0033-sql-store-per-tenant.md), FR-017 to FR-019

## Context

Each tenant a node serves has a connection pool of its own, so nodes times tenants connections reach the server.
ADR-0160 answers with a pooler, PgBouncer in transaction mode, in front of the server: a connection to the server still
belongs to one database, and the nodes share a tenant's few instead of holding some each. That mode gives a client a
connection to the server for one transaction at a time, and what belongs to a session does not work through it: `LISTEN`,
session locks, settings of a session ([PgBouncer's table](https://www.pgbouncer.org/features.html)). The framework uses them:

- A node hears the others with `LISTEN` on the catalog. Through the pooler it hears nothing, without an error.
- A migration holds `pg_advisory_lock` for its session. Through the pooler the lock can stay behind on a connection of the
  pooler, and the next migration waits for it without limit.

An application could keep the catalog direct in `ConfigureDataSource`, by the name of the database. It could not do the
same for a migration, because the connections that migrate a tenant's store and those that serve it came from the same
call. So migrating and provisioning needed a process of their own that is configured without the pooler, and a request
could not provision a tenant.

## Decision

1. **The catalog's connection string names the server itself.** `PostgreSqlTenantStoreOptions.PoolerConnectionString`
   names the pooler, for the connections that serve a tenant and no others. It is a partial connection string: what it
   gives replaces the catalog's, what it leaves out stays, and the database is always the tenant's. Unless the string says
   otherwise, the framework sets `No Reset On Close=true` and `Max Auto Prepare=0`.
2. **The provider makes two kinds of data sources.** `ITenantStoreProvider.CreateDataSource` serves a tenant and may lead
   through a pooler. `CreateDirectDataSource` gives sessions on the store itself, as the login; the migration plan and the
   database tools use it. On a host that runs as a module this replaces the case of its own that the migration had.
3. **What a pooler would break silently is refused at start.** A host that names a pooler and runs as a module (`RunAs`) or
   enforces tenant rows (`EnforceTenantRows`) does not start: the role and the tenant are settings of the session.
4. **Nothing is prepared through the pooler unless its string asks for it.** Npgsql names prepared statements `_auto0`,
   `_auto1`, on every connection. A pooler that does not keep them hands a connection the statement another one prepared
   under that name. The framework cannot see whether a pooler keeps them, and the mistake shows no error.
5. **`ConfigureDataSource` runs for every data source**, the pooled ones included, after the pooler is applied.
6. **An instance for one tenant ignores the setting.** It serves, listens and migrates on the catalog's connections, which
   go to the server, and it needs no pooler.

## Consequences

- One process serves through the pooler, migrates at start and provisions tenants from a request.
- The server needs room for the direct connections beside the pooler's: the catalog's pool per node, and those of
  the stores that migrate at the moment (`MigrationConcurrency`, four stores).
- A statement through the pooler is parsed and planned each time, until the operator adds `Max Auto Prepare=64` for a pooler
  that keeps prepared statements (PgBouncer 1.21 or later with `max_prepared_statements` above 0).
- A `Search Path` needs PgBouncer 1.26 or later, which accepts it as a start-up parameter by default.
- Breaking for an implementation of `ITenantStoreProvider` outside the framework: it adds `CreateDirectDataSource`, which
  returns what `CreateDataSource` returns when no pooler is involved.
- The repository's tests put a relay where the pooler would be and record which databases are reached through it. They do
  not run PgBouncer.

## Checked with PgBouncer

By hand on 2026-12-28, PgBouncer 1.26.2 in transaction mode with two connections per database, in front of PostgreSQL 17:

- Two nodes with the workers of a queue served four tenants, 50,400 statements with 32 scopes at a time, without an error
  and with at most two connections per database; with `Max Auto Prepare` at 64 and `max_prepared_statements` at 200, and with a
  `Search Path`. The migrations ran on the server itself, and a store was reset, erased and provisioned beside the pooler's
  open connections.
- With `max_prepared_statements = 0` and automatic preparation on, 148 of 160 scopes failed (`42P05`), and a connection that
  asked for `'A'` was answered `'B'`, the statement of another. With `Max Auto Prepare=0` nothing failed.
- `LISTEN` through the pooler heard nothing and reported nothing. A session lock stayed on the server after both clients
  were gone, and the next client waited for it. The role as a start-up option was refused. A tenant set for the session by
  one client was the next client's tenant.
- After a store is reset, PgBouncer can repeat its last connection error to the tenant's database for up to 15 seconds
  (`server_login_retry`).

## Rejected alternatives

- **The application tells the connections apart in `ConfigureDataSource`.** It sees the database's name and not what the
  connection is for, so a migration cannot be told from a request, and each application repeats a condition whose mistake
  shows no error.
- **A process of its own for migrations**, configured without the pooler. It works, and it forbids provisioning from a
  request and adds a host to run for a reason the framework knows.
- **Prepared statements on by default**, as on the server, with a sentence on the page. PgBouncer keeps them by default since
  1.24, but an older one, one with the setting at 0 or another pooler answers with the wrong rows. A slower default can be
  noticed and changed; wrong rows cannot.
- **`PoolerHost` and `PoolerPort`.** A pooler often has another TLS mode, login or password than the server, and each would
  become one more option. The connection string already has the words, and fits a configuration key.
- **A connection string for the server beside one for the pooler, with the pooler's as the main one.** Whoever forgets the
  second gets a host that starts and misses hints. With the server's as the main one, forgetting costs connections only.
- **Transaction locks in place of session locks for the migration.** A plan runs many transactions and steps that cannot
  run in one, such as `CREATE INDEX CONCURRENTLY`, and `LISTEN` would remain.
- **Running a module's role or the tenant through the pooler with `SET LOCAL`.** Each statement outside a transaction
  would need one. A tenant with a database of its own does not need the tenant setting.
