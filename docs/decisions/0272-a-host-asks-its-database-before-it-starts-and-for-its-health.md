---
type: Architecture Decision Record
title: "ADR-0272: A host asks its database before it starts and for its health"
description: "One question to the host's database, answered or not and passing or not, decides both the health and the wait at the start; the health is a check of ASP.NET Core's health checks, and a host on PostgreSQL waits a minute by default."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:30:00Z }
status: stable
---
# ADR-0272: A host asks its database before it starts and for its health

- Status: Accepted
- Date: 2026-12-26
- Related: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (commands live in
  the application), [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition entry), [ADR-0017](0017-dependency-light-core.md)
- Implemented by: [spec 0116](../../specs/0116-health-and-a-late-database.md)

## Context

A server without its database can do nothing, and Elarion knows that database. Still each host writes its own health
endpoint, its own command for images without a shell, and its own loop for a database that starts later. Measured with
Npgsql: a refused connection, an unknown host name and a dropped connection are reported as passing
(`DbException.IsTransient`), a wrong password is not. A database that accepts and does not answer holds the caller for 15
seconds, and a cancelled token does not shorten that.

## Decision

1. **One question.** `IDatabaseProbe` (`Elarion.Abstractions`) asks the host's database for an answer within a time and
   says whether it answered, and if not, whether the failure may pass and why. `Elarion.Sql` implements it over the
   catalog database with `SELECT 1` and `DbException.IsTransient`, so it holds nothing specific to a provider. The time is
   a hard one: the caller stops waiting even when the driver does not.
2. **The health is ASP.NET Core's.** `Elarion.AspNetCore` adds the database as a check to the platform's health checks,
   and `MapElarionHealth()` maps them at `/healthz`, open to everyone, with the status as the whole answer. The checks of
   the application and of other libraries count without another mechanism.
3. **The path is fixed**, because the command `health` runs before the host is built and could not know another one.
   Whoever serves it elsewhere passes `--address`.
4. **A host waits by default**: right after the start check and before every other hosted service, one minute at most.
   When the time is up, the start fails, and the supervisor's restart policy takes over. A host that names SQLite has
   nothing to wait for.
5. **The endpoint is a line of the host**, not part of `MapElarion()`: it is open to everyone and causes a query.
6. **The wait asks before the migrations ran** (`ProbeBeforeMigrationsAsync`), so a database that lacks only what they
   create has answered. The health asks through the application's own pool, and an exhausted pool is no answer. For the
   wait that is the same question, except on a host that runs as one module
   ([ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md)): every connection of its pool
   starts with the module's role, which the migrations create. There the wait connects as the login, with the
   application's own configuration of the data source and on a connection it closes again.

## Consequences

- One line replaces the endpoint, the command and the wait.
- A host on PostgreSQL that started without its database, because it neither migrates nor reads anything at the start,
  now waits and then refuses to start. `elarion.WaitForDatabase(TimeSpan.Zero)` brings the old behavior back.
- On a host that runs as one module and does not migrate at its start, a role that is missing or that the login may not
  take on passes the wait. The first statement and the health say it.
- A wrong host name looks like a database that is not there yet, so it is reported in the log at once and ends the start
  only after the limit.
- Stopping a host that waits ends `app.RunAsync()` with an `OperationCanceledException`, as in any .NET host whose start
  is interrupted.

## Alternatives considered

- **Waiting in the migrations only.** Other start-up work asks the database too, and hosts that migrate in a separate
  step would get nothing.
- **Off by default.** The host that needs it finds out after the first reboot.
- **No limit.** A wrong host name would look like a server that is starting, forever.
- **Starting anyway after the limit.** The migrations would then fail with a worse message, or requests would.
- **Taking a missing role for an answer in the one question.** The health would call a host healthy that cannot run a
  statement.
- **Running the wait after the migrations on such a host.** The migrations are what fails first without the database.
- **A health endpoint of our own.** Smaller, but a second mechanism beside the platform's, which every other library's
  check would miss.
- **The path as an option in the configuration.** One more setting for something `--address` covers.
