---
type: Architecture Decision Record
title: "ADR-0321: Tenant rows need a session of their own"
description: "EnforceTenantRows() refuses a connection that a pooler or proxy answers in the server's place: the statement that sets elarion.tenant sets it only where pg_backend_pid() is the process that answered the login, else the session, an EF Core context on it and db migrate throw before a tenant is set; Npgsql's multiplexing is refused at start."
status: deprecated
superseded_by: 0327
---
# ADR-0321: Tenant rows need a session of their own

> Superseded: `EnforceTenantRows()` is gone with the tables that tenants shared
> ([ADR-0327](0327-tenancy-is-a-package-over-stores.md)).

- Status: Superseded by [ADR-0327](0327-tenancy-is-a-package-over-stores.md)
- Date: 2026-12-29
- Amends: [ADR-0190](0190-the-sql-tier-scopes-rows-per-tenant.md), point 8 (how the session sets the tenant)
- Related: [ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md) (the role of a connection),
  [ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) (prepared statements),
  [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (a pooler for a store per tenant),
  [spec 0042](../../specs/0042-sql-tenant-rows.md), FR-020

## Context

`EnforceTenantRows()` is the second guard of rows per tenant: a PostgreSQL policy that reads the setting `elarion.tenant`. The
SQL session sets it for the database session, once per connection and value. That holds while every statement of a connection
runs in one session of the server.

A pooler in transaction mode breaks it: it gives a client a session for one transaction at a time. The next statement may
run where another client left its tenant, and the policy lets through that tenant's rows, or every row after the system scope.
Reproduced with two rows of tenant A and one of tenant B, all clients sharing one session: a client in tenant A that had read
its two rows then read B's one after a client in B, and all three after a client in the system scope, outside a transaction and
in one begun later. It was so on the SQL session and on an EF Core context, which leaks each time when its scope used the session
before it, and otherwise when another client comes between its two statements. A connection that sets nothing, which should see
no row, saw the same. Npgsql's own `Multiplexing=true` did the same outside a transaction, without a pooler. The
generated statements were not affected, because they carry the predicate. The guard for all others was open, without a sign.

## Decision

1. **The connection is refused, by the statement that sets the tenant.** It sets the value only where `pg_backend_pid()` is
   the process that answered the login: `SELECT set_config('elarion.tenant', …, false) WHERE pg_backend_pid() = …`. PostgreSQL
   names its own process in the login's `BackendKeyData`; a pooler makes a number up, because a session of the server is not
   its client's. No row means that nothing was set, and the session throws with a message that names `EnforceTenantRows()`. The
   session does this for its own statements, for an EF Core context on it and at the begin of a unit of work.
2. **The migration asks before it locks.** Its session works in the system scope and holds a lock of the session. Both would
   stay behind on a pooler's connection.
3. **The host says so when it starts.** The check of the login logs the error `TenantRowsBehindPooler`. It does not stop the host,
   because it needs the database, which may be away at that moment; every statement is refused anyway.
4. **`Multiplexing` stops the host.** It is visible in the connection string, so nothing has to connect.
5. **Nothing can be configured.** Whatever answers the login in the server's place is refused.

## Consequences

- The guard holds or the statement fails. There is no moment between a check and its use, and a connection string that is
  pointed at a pooler later is refused as well.
- It costs no round trip. Measured on 2026-12-29 (PostgreSQL 18.7 on the same machine, one warm connection, 3,000 rounds with the
  variants taking turns, two runs, on a busy machine): a whole scope, which sends the statement twice, took between 11 µs
  less and 5 µs more than before, at medians between 150 and 640 µs. That is noise. Without `EnforceTenantRows()` nothing runs.
- **It refuses more than it must.** A pooler in session mode keeps a session with its client, and so does a provider's proxy
  that makes up its own number but shares nothing. Neither can be told from a pooler in transaction mode by what the login
  says. Such a host connects to the server itself or goes without the second guard. If an application needs one of them, an option
  that declares it is the place; it would be the operator's word, which nothing checks.
- **It rests on poolers making the number up.** Those whose source was read do (see the references). One that passes on the number of
  a real process while it shares sessions would be refused only when the statement runs in another process, so it could pass
  once and leak later. None is known; Amazon RDS Proxy and Pgpool-II were not examined. A made-up number can also be the right one by
  chance, and then that one connection passes.
- The connection string of a host names the server for other reasons too, as the next section shows.

## What else belongs to a session

Found by searching `src/` for session locks, `LISTEN`, `SET`, `set_config`, temporary tables and cursors. None of it is changed
here. That the lock stays behind, `LISTEN` hears nothing, the start-up role is refused and a prepared statement is mixed up was
seen by hand with PgBouncer 1.26.2 on 2026-12-28, for a store per tenant; the rest of the table is read from the code.

| What | Behind a pooler in transaction mode |
| --- | --- |
| The migration's `pg_advisory_lock`, its `SET ROLE` per module and its `lock_timeout` | The lock can stay behind, and the next migration waits. A role can stay behind for another client, and a step can run without it. Refused now under `EnforceTenantRows()` only. |
| `LISTEN`: the hints between nodes, the settings changes and the client events of other nodes | Hears nothing, without an error. |
| `RunAs`: the module's role as a start-up option | PgBouncer refuses the option. A pooler told to ignore it would drop the role, and the host would run as the login. |
| Prepared statements (`Max Auto Prepare=64`) | A pooler that does not keep them can answer with another statement's rows ([ADR-0193](0193-the-sql-tier-runs-each-statement-in-its-providers-fastest-form.md) names the setting). |

Not affected, because they end with their transaction: every other advisory lock (`pg_advisory_xact_lock`), the staging tables of
`CopyInAsync` and of the bulk verbs (`ON COMMIT DROP`, in a transaction of their own when there is none), the cursor of
`QueryBatchesAsync`, and `lock_timeout` outside the migration (`SET LOCAL`).

## Checked with PgBouncer

By hand on 2026-12-29: PgBouncer 1.26.2 in transaction mode with one connection per database and user, in front of PostgreSQL
17.12, with the tests of this decision pointed at it instead of the relay.

- On the server itself the process id of the login was the one that ran the statement. Through PgBouncer each client had a number
  of its own (1392471596, 1929856021) while the same process, 212, ran the statements of both.
- With this decision all 13 tests passed: the session, an EF Core context, `db migrate` and the check at the start refused the
  connection, and the next client found no tenant set.
- With the two packages as they were before, 12 of the 13 failed, all but the one that shows how a tenant is left behind.
- With the packages as before, a client in tenant A that had read its two rows then read B's one after a client in B, and all three
  after a client in the system scope, in a transaction and outside one: on the SQL session, and on an EF Core context whose scope
  had used the session first. A scope that uses EF Core alone sets the tenant again before each query, so it needs another client in
  between: of 421 such reads beside a client in tenant B, 178 were right, 124 answered B's row and 119 none.
- In session mode the numbers differed as well (1878720717 for process 212), and a setting stayed with its client. The refusal
  there is the price described above.

Not run: any other pooler or proxy.

## Rejected alternatives

- **The tenant for each transaction** (`set_config(…, true)`), with a statement outside a transaction sent in one batch with it.
  It works behind any pooler, and it is faster than today: a scope with one read outside a transaction took about a third of the time,
  because the value needs no reset. It is rejected for its reach. About sixty places in `Elarion.Sql` run a command on the
  session's connection, and each would send a batch and skip its first result; an EF Core command would be rewritten by an
  interceptor; and a command an application creates on `GetConnectionAsync()` would see no row outside a transaction. All that
  would let one feature work behind a pooler while the migration's lock and `LISTEN` on the same connection string do not. It is
  the way to go if the round trips of the setting ever matter.
- **A transaction around each statement outside one.** The same reach, and two round trips more for every statement: four reads
  took more than twice the time.
- **A check at start alone.** The database may be away then, the check would run beside the first requests, and a pooler put in
  front later goes unnoticed. As the only guard it fails open.
- **Recognising a shared session**, by connecting twice and comparing. A busy pooler can answer with two sessions, so a pass
  proves nothing.
- **Asking the pooler for its mode.** The current source of PgBouncer reports `pgbouncer.pool_mode` at the login. Older versions
  and other poolers do not, so it could only allow session mode for some. It can be added when someone needs it.
- **A documented limit.** The guard exists for the statement somebody forgot. One that is silently open is worse than none.

## References

- PgBouncer: [features by pool mode](https://www.pgbouncer.org/features.html), and `welcome_client` in
  [`proto.c`](https://github.com/pgbouncer/pgbouncer/blob/master/src/proto.c), which gives each client a random key in every mode; read
  on 2026-12-29. PgCat, Supavisor and Neon's proxy make up a key too, by their sources read the same day.
- The tests put a relay in the place of the pooler that shares one session and makes up its process id as PgBouncer's source
  does (`TransactionPooler`), so they need no image with a pooler in it.
