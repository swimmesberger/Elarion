---
type: Plan
title: "Plan 0144: client commands"
description: "The record of a device command and its rules move into a package on the queue and serve two layers: client commands for any principal, and device commands, which keep their queue, link, event and page."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T15:00:00Z }
status: stable
---
# Plan 0144: client commands

Builds [spec 0144](0144-client-commands.md) on
[ADR-0293](../docs/decisions/0293-client-commands-are-a-block-and-devices-keep-what-speaks-of-a-device.md). The statements, their order and
their locks are those of [plan 0142](0142-queue-consumers-outside-the-application.plan.md), which were measured and tested. A review of the
second pull request should find moved code, new names and one fix (the version that is read again).

## Pull requests

1. **The block**: contracts, generator, `Elarion.ClientCommands`, the stream, the stand-in for tests (FR-001 to FR-023, without the refusals for
   device commands). `Elarion.Devices` is untouched, so for this one step the rules exist twice.
2. **Devices on it** (FR-024 to FR-028), with the sample.

The second targets the branch of the first. Both go into one release.

## Contracts, in `Elarion.Abstractions.Connections`

- `ClientCommandAttribute`, `IClientCommand`, `IClientCommand<TResult>`, `IClientCommands`, `ClientCommandOptions` (`Expires`, `TenantId`),
  `ClientCommandState`, `ClientCommandLimits`, `ClientCommandQuery`, `SentClientCommand` (with `TenantId`), `ClientCommandPage`,
  `ClientCommandErrorCodes`, `ClientCommandEnded`, `ClientCommandDescriptor`.
- `IClientCommandInbox` with `TakeAsync`, `WatchAsync` and `ReportAsync`; `ClientCommandToRun` has the members of `DeviceCommandToRun`, and
  `ClientCommandReport` those of `DeviceCommandReport`.
- `IDeviceCommand` stays in `Elarion.Devices` and implements nothing of these. `DeviceCommandDescriptor` stays too, because it has the kind.

## Generator

`ClientCommandGenerator` takes over from `DeviceCommandGenerator`. A record that implements `IDeviceCommand<TKind>` is registered for its
kind as today, any other as a client command; one that implements both interfaces, neither, or two kinds, is refused by `ELCMD001`. Names of
device commands are unique per kind, as today, and names of client commands in the assembly. `ELDEV002` goes; it was in no release.

Places that know the old attribute: `JsonMetadataPlanner` (roots for arguments and results, with the number of type arguments written in),
`ModuleDefaultsEmitter`, the analyzer release notes, the tables of attributes and diagnostics.

## `Elarion.ClientCommands`

References `Elarion.Queues`, `Elarion.Sql` and `Elarion.Migrations`. Its migration stream `Elarion.ClientCommands` is in the store of the tenant.

- **One table**, `elarion_client_commands`: the columns of `elarion_device_commands` with `principal_id` for `device_id`, `label` for `kind`, and
  `queue`, which says whose command it is.
- **One internal class, `CommandLedger`**, with the rules of `PostgreSqlDeviceOpenWorkStore` without what it says about configurations. It is made
  for a `CommandLayer`: the queue, the key of a principal, the retention, and what to do when a command changed or ended. Every
  statement names the queue of the layer, so neither layer can read or change what is the other's (FR-026).

  | | Client commands | Device commands |
  |---|---|---|
  | Queue | `clients.command` | `devices.command` |
  | Key | tenant and principal | `device:{id}`: the registry has each id once |
  | `label` | none | the kind |
  | Retention | `ClientCommandsOptions.Retention` | `DeviceOptions.HistoryRetention` |
  | Ended | publishes `ClientCommandEnded` | publishes `DeviceCommandEnded`, announces `devices.changed` |

  The class is internal and `Elarion.Devices` gets `InternalsVisibleTo`, as other pairs of packages have it.
- **The key** is `client:{length of the tenant}:{tenant}/{principal}`, or `client:-/{principal}` in no tenant, so that no two pairs share one. It is
  also the key of the advisory lock and of the hint. The limit, `Replace`, the take and the report compare the tenant with
  `IS NOT DISTINCT FROM`; `TenantLabel.Matches` would show a caller without a tenant every row and is right only for `IClientCommands`.
- **The tenant** comes from the scope, or from `ClientCommandOptions.TenantId` by the rule of `StoredMessage.TenantId`. Under a store per tenant the
  ledger refuses to work without one, as `IDeviceOpenWorkStore.Serves` says today.
- **`ReportAsync`** answers the row its `UPDATE` changed, or nothing.
- **`WatchAsync`** holds a waiter that hints wake. Each look is `TakeAsync` in a scope and a unit of work of its own, in the tenant the
  caller had. It looks again after a second when the next command is blocked (`ComesSoon` of today), after a failure with a growing
  pause of up to 30 seconds, and in a round every 30 seconds, which asks for all watched keys in one statement per store and does not
  run while nobody watches. Hints and rounds are read before the first look, so none is lost between the two. The only node of a host
  makes its round every 5 minutes, and what waits behind a paused queue makes its watcher look every 30 seconds by itself
  ([ADR-0322](../docs/decisions/0322-what-only-several-nodes-need-rests-on-one.md)).
- **Deleting ended commands** once an hour and per layer, in each store.
- **Registration.** The package default registers client commands when the host names PostgreSQL and has no other implementation. A host with
  devices references the package through them, and gets the consumer of a queue that stays empty: no statement more, because the worker
  asks for all names at once. The check at the start looks for client commands only (FR-021).
- **JSON.** `ClientCommandEnded` gets a context in the package, as `DeviceCommandEnded` has one in `DevicesJsonContext`.
- **The stand-in** is the ledger's second implementation, on a dictionary.

## Devices

- `DeviceCommandService` keeps its checks and maps rows to `SentDeviceCommand`. It and `IDeviceOpenWorkStore` call the ledger of the device layer,
  which `AddElarionPostgreSqlDevices` and `AddElarionInMemoryDevices` register themselves, each with its own implementation, whatever
  the host has for client commands (FR-028).
- `DeviceLinks`, `DeviceProtocolLink`, their round, the channel of their hints and the operations stay.
- **The look** (`TakeOpenAsync`, for the link, for `TakeOpenWorkAsync` and for the hello over HTTP) is one `SqlBatch`: the turn of the device and its
  open command, written by the ledger, then the versions, written by devices. In this order whoever sees a command also sees the version
  that was committed before it.
- **The version is read again** when the command that was taken is not the one the look saw (FR-027). The look can see a command that has
  expired; the take ends it and answers the next one, which may have been committed with a newer version. The one statement of today has
  the same gap. It costs a round trip in this case only.
- **Migration.** Version 1 of `Elarion.Devices.Work` creates `elarion_device_configurations` only, and version 2, which ended the commands that
  were open before the queue, is deleted. Both are in no release. No stream depends on another. A database created from `main` has the old
  versions in its history and is created again. Version 1 to 5 of `Elarion.Devices` stay: they adopt devices of released versions.

## Risks

- **Locks.** A report of a device takes the device's row, then the message, then the record. The move must not change the order;
  `DeviceCommandQueueTests` has the cases that deadlocked.
- **The stream has no real user yet.** A codec on TCP and one on a WebSocket stand in for it in tests, and the WebSocket one goes into the
  documentation as it is: it needs a task beside the reading loop, the token of the connection and an end for both.

## Tests

| Seam | What it shows |
| --- | --- |
| A contract suite of the ledger, from `DeviceOpenWorkContractTests` and `DeviceCommandQueueTests`, on PostgreSQL and the stand-in, for both layers | FR-003 to FR-010, FR-015, FR-019, FR-023 |
| One principal id in two tenants and in none: order, limit, replace, take, report, read; a sender in the system scope; a caller that names another tenant; a store per tenant | FR-012 to FR-014 |
| Two hosts on one database with codecs that watch; a lost hint; a killed node; a database that fails and returns; two watchers of one principal; no statement without a watcher; no connection held | FR-016 to FR-018 |
| Reports twice, late, for another principal, too large | FR-019 |
| Generator snapshots, `ELCMD001` for each reason, two kinds with one name, a device command passed to `IClientCommands` | FR-001, FR-002, FR-026 |
| Log, trace and metric capture with a marker in arguments and result | FR-011 |
| Hosts with `AddElarion` on PostgreSQL, on SQLite, without a database, with devices in memory beside client commands on PostgreSQL | FR-020, FR-021, FR-028 |
| One queue paused while the other goes on | FR-022, FR-025 |
| `devices.commands.cancel` and `IClientCommands.CancelAsync` with an id of the other layer | FR-026 |
| The existing suites of devices, protocol, client, vectors, operations and page, with names changed only | FR-024, FR-025, FR-027, SC-003 |
| A configuration and a command that commit between the statements of the look, and while the command it saw expires | FR-027 |
| `Elarion.AotHost` sends, takes and reports | FR-020 |
| `DeviceLinkLoadRunner` before and after, with the counts of round trips and statements | SC-004, SC-005 |

**SC-004, measured on 2026-12-29** as SC-003 of [plan 0142](0142-queue-consumers-outside-the-application.plan.md) was: 5,000 commands are
sent in 2.6 to 2.8 s, as before this spec; half arrive within 0.19 s and the last within 0.4 s, in six runs. The criterion asked for 1.3 s
of sending, the time from before spec 0142, whose plan says why it is longer now.

Tests of internals change with them: the list of migrations (the stream `Elarion.Devices.Work` has one version), the columns of the
table, the names of internal types.

## Documentation

Connections (a page of its own on client commands, with the table of the spec and the codec), devices (the new names; the paragraph on commands
that were open before the queue goes), `docs/devices.md`, queues (which
to take for a program outside), migrations, actors where they name device commands, attributes, diagnostics, packages, telemetry,
`CHANGELOG.md` (the unreleased entry on device commands is rewritten, without an upgrade note), the `elarion` skill, the sample.
