---
type: Specification
title: "Spec 0116: a health answer that asks the database, and a start that waits for it"
description: "A host maps one health endpoint that also asks its database, asks itself with the command health in an image without a shell, and waits a limited time at the start for a database that comes up later."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:30:00Z }
status: stable
---
# Spec 0116: a health answer that asks the database, and a start that waits for it

## Intent

Whoever runs an application needs two things that every host writes by hand today: an answer to "can this server do its
work?", which depends on its database, and a start that survives a database that comes up a few seconds later, as after
the reboot of a machine that runs both. A small image has neither a shell nor `curl`, so the executable has to ask for
the health itself. Elarion knows the host's database, so it provides all three
([hosting](../docs/capabilities/hosting.mdx), [commands](../docs/reference/commands.mdx)).

## User scenarios

### An operator asks whether the server can do its work (P1)

1. **Given** a host that names a PostgreSQL database and calls `app.MapElarionHealth()`, **When** `GET /healthz` is
   called without credentials, **Then** the answer is `200` with the text `Healthy`.
2. **Given** that host, **When** its database goes away, **Then** the answer is `503` with the text `Unhealthy` and
   nothing else, and the log says why; **When** the database is back, **Then** it is `200` again without a restart.
3. **Given** a database that accepts connections and never answers, **When** the health is asked for, **Then** the
   answer is `503` within three seconds.
4. **Given** an application that registered health checks of its own with ASP.NET Core, **When** one of them fails,
   **Then** the answer is `503`.

### A container asks through the executable (P1)

1. **Given** a running server, **When** the same executable runs with `health` in the same environment, **Then** it
   ends with 0 while the server is healthy and with 1 while it is not, also when no server answers.
2. **Given** a server that listens on another address than the command finds in its configuration, **When** `health
   --address http://127.0.0.1:9000/app/healthz` runs, **Then** that address is asked.
3. **Given** a host with `AllowedHosts`, **When** `health` runs, **Then** the server does not refuse it because of the
   host name.

### The database comes up after the server (P1)

1. **Given** a database that cannot be reached, **When** the server starts, **Then** the log says that it waits and why,
   nothing else has started, and it becomes healthy once the database is there, its migrations applied.
2. **Given** a database that answers and refuses, for example a wrong password or an unknown database, **When** the
   server starts, **Then** it ends at once with the reason.
3. **Given** a database that never comes, **When** the limit has passed, **Then** the server ends with the reason, so
   that whatever supervises it sees the failure.
4. **Given** a host that runs as one module and an empty database, **When** the server starts, **Then** it does not take
   the module's role, which its migrations create, for a refusal, and it starts.
5. **Given** a server that waits, **When** it is told to stop, **Then** it stops without waiting any longer.

## Requirements

- **FR-001** `endpoints.MapElarionHealth()` MUST answer `GET /healthz` with `200` when every registered health check
  passes and with `503` when one fails.
- **FR-002** On a host that names a PostgreSQL or SQLite database, the health MUST include whether that database
  answers; on a host with a store per tenant, the catalog.
- **FR-003** The database's part of the health MUST be decided within two seconds, also when the database hangs.
- **FR-004** The answer MUST need no credentials and MUST NOT say more than the status; the reason goes to the log.
- **FR-005** Health checks registered with ASP.NET Core's `AddHealthChecks()` MUST be part of the same answer.
- **FR-006** `MapElarionHealth` MUST return a convention builder and MUST be mapped only by a host that calls it.
- **FR-007** Every host with `Elarion.AspNetCore` that calls `RunElarionCommandAsync` MUST have the command `health`,
  which exits with 0 for a healthy server and with 1 for every other answer or none within five seconds.
- **FR-008** The command MUST find the address in the settings the server reads itself (`Kestrel:Endpoints`, `urls`,
  `http_ports`, `https_ports`, else ASP.NET Core's default), and use the loopback for an address that means every
  interface.
- **FR-009** `--address` MUST replace the whole address, its path included.
- **FR-010** The command MUST send a host name that `AllowedHosts` accepts.
- **FR-011** A host that names a PostgreSQL database MUST wait for it before any other hosted service starts, while the
  failure is a passing one.
- **FR-012** A failure that is not a passing one MUST end the start at once.
  What only the host's migrations create, such as the role of a host that runs as one module, is no failure of the
  database.
- **FR-013** The wait MUST end the start with the last reason after one minute, unless the host sets another limit with
  `elarion.WaitForDatabase(limit)`; a limit of zero turns the wait off.
- **FR-014** The log MUST name the reason when the wait begins and when the reason changes, not on every attempt, and
  MUST NOT contain the connection string's secrets.
- **FR-015** A build-time export of the application MUST NOT wait for a database.
- **FR-016** Everything here MUST work under Native AOT and raise no trimming or AOT warning.

## Success criteria

- **SC-001** An application needs one line for the health, none for the command and none for the wait.
- **SC-002** On a machine that restarts, the application becomes healthy without anybody acting, in whatever order it and
  its database come up.
- **SC-003** A start with a database that is already there takes less than 50 ms longer than without the wait.

## Out of scope

- A liveness answer that does not ask the database: `app.MapHealthChecks("/livez", …)` of ASP.NET Core does it.
- Waiting in the database commands: `db migrate` is run by a person or a deployment, which should hear at once.
- Waiting for other services than the database.
- Reconnecting while the application runs; every request already opens a connection anew.

## Decisions

- [ADR-0272](../docs/decisions/0272-a-host-asks-its-database-before-it-starts-and-for-its-health.md)
