---
type: Plan
title: "Plan 0121: device protocol"
description: "How spec 0121 is built: one package for devices, two tables in the application's store, a link object that reads and sends what is open, the endpoint over the JSON-RPC dispatcher, the client on shared wire records, the test for each requirement, and the measurement of links per node."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: draft
---
# Plan 0121: device protocol

The plan for [spec 0121](0121-device-protocol.md). The decisions and the rejected alternatives are in
[ADR-0280](../docs/decisions/0280-a-device-is-told-by-rows-over-one-address.md).

## Pull requests

1. `Elarion.Devices.PostgreSql` moves into `Elarion.Devices`, with this spec, the plan and the ADR (FR-047).
2. Configuration and commands: contracts, generator, store, link, module operations (FR-001 to FR-023, FR-040 to FR-042,
   FR-048 to FR-050).
3. The endpoint, the protocol page and the vectors (FR-024 to FR-039).
4. `Elarion.Devices.Client`, the measurement (FR-043 to FR-046, SC-003).

## Packages

- `Elarion.Devices`: the store with its tables, `IDeviceConfigurations`, `IDeviceCommands`, `IDeviceLinks`, the module with the
  protocol's operations. New references: `Elarion.Sql`, `Elarion.Migrations`, as `Elarion.Jobs` has them.
- `Elarion.Devices.AspNetCore`: `MapElarionDeviceProtocol`. New references: `Elarion.Connections.AspNetCore`, `Elarion.JsonRpc`.
- `Elarion.JsonRpc`: `JsonRpcDispatcher` takes the transport whose routes it serves; it was fixed to `Rpc`.
- `Elarion.Devices.Client`: references `Elarion.Abstractions` only.
- `src/Shared/DeviceProtocol`: the wire records, compiled into the server and the client.
- `Elarion.Generators`: `IConfiguredBy<TSource>` in `DeviceKindGenerator`; `DeviceCommandGenerator` with `ELDEV002`; both add
  their types to the module's JSON roots.

## Tables

A stream of its own, `Elarion.Devices.Work`, in the application's store, so that under a store per tenant it is the tenant's:

```sql
CREATE TABLE elarion_device_configurations (
    device_id varchar(128) PRIMARY KEY,
    wanted bigint NOT NULL,
    applied bigint, applied_at timestamptz,
    failed bigint, failed_at timestamptz, error varchar(500)
);
CREATE TABLE elarion_device_commands (
    id uuid PRIMARY KEY,
    seq bigint GENERATED ALWAYS AS IDENTITY,
    device_id varchar(128) NOT NULL, tenant_id text, kind varchar(64) NOT NULL, name varchar(64) NOT NULL,
    arguments json NOT NULL, state smallint NOT NULL, runs_for interval NOT NULL,
    created_at timestamptz NOT NULL, expires_at timestamptz NOT NULL, sent_at timestamptz, ended_at timestamptz,
    result json, error varchar(500)
);
```

with partial indexes on open commands by device and by expiry, and one by the end for the purge. No foreign key: the device can
be in another database. No configuration row means version 1 is wanted. Version 5 of the catalog's stream adds `link` to
`elarion_device_status`.

## What moves

- **Wake.** A change enlists in the caller's transaction as `DeviceChangeNotice` does and sends the device's id on the channel
  of the devices after the commit. `DeviceLinks` listens on every node and signals the link it has, if any.
- **A link** has one loop. Signalled, it reads in a scope of the device: the version wanted, then, if it is higher than the one
  sent on this link, the content; then the command that is next, which one statement picks and marks as sent. It remembers what
  it sent, so a second signal sends nothing twice. It sleeps until the next signal or the command's expiry.
- **Every 30 seconds** a node reads for all its links the link number (catalog) and the version wanted with the next command
  (one statement per store), and signals those that differ. The only node of a host does it every 5 minutes, because its own commits
  signal its links ([ADR-0322](../docs/decisions/0322-what-only-several-nodes-need-rests-on-one.md)).
- **Next** is the command that was sent or runs, else the oldest that waits. An overdue one is ended first.
- **A report** locks the device in the catalog, checks the link's number, and then writes the configuration and the command in
  the store of the caller. `DeviceReport` gets `Configuration`, `Command` and `Link` for it.
- **Since [spec 0142](0142-queue-consumers-outside-the-application.md)** a command is also a message of the queue: the queue says what is
  next and its worker ends what is overdue, in place of the upkeep below.
- **Upkeep** every 30 seconds in each store: ends overdue commands with `UPDATE … RETURNING` and publishes their events in that
  transaction; `SKIP LOCKED` lets several nodes do it. A command that was sent gets ten seconds on top, for an outcome under way.

## The endpoint

`GET` runs `MapElarionConnectionSocket` with a handler that admits a signed-in device, one connection per principal, pings with
an answer demanded, and 64 KB. Its codec reads one JSON-RPC message, dispatches it in a scope of the connection, and writes the
answer. `POST` does the same for one message in a scope of its own, because the middleware may have given the request's to somebody else. Both use one dispatcher for the protocol's methods and,
for all others, one over the application's operations with the `Connection` transport.

## Tests

- Contract tests that run on both stores: FR-001 to FR-023.
- PostgreSQL: rollback, several nodes as several hosts on one database, a store per tenant, expiry by two sweepers at once.
- Generator snapshots, diagnostics, caching: FR-001, FR-010.
- The endpoint with `WebApplication` on `TestServer`, driven by raw JSON: FR-024 to FR-038. The vectors are the examples of the
  page: each names what the device sends and what the server answers, with placeholders for ids and times.
- The client against the same host, and against the vectors.
- The Native AOT host maps the endpoint; its script pairs, says hello and gets a command.

## Measurement

`tests/Elarion.Benchmarks -- device-links`: one node on Kestrel, 5,000 clients of `Elarion.Devices.Client` from a second process,
memory per link, the statements per second at rest, the time until each got a command, and the time until all are back after a
restart. The result is in the published page with the machine it was taken on.

## Pages

`docs/capabilities/devices.mdx` (configuration, commands, connect a device), `docs/reference/device-protocol.mdx`,
`docs/reference/diagnostics` for `ELDEV002`, `docs/reference/packages.mdx`, `GLOSSARY.md` (device protocol, device link, device
command, device configuration), the skill, `CHANGELOG.md`, and `docs/devices.md`, whose section 7 sketched calls instead of
notifications.
