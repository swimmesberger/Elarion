---
type: Specification
title: "Spec 0120: What a device last said, and whether it is still there"
description: "Elarion keeps for each device when it was last heard from, the software it runs, its newest status and a history; a device that stays silent for longer than its kind allows is offline, once, with an event the application can act on; a module brings the operations, permissions and the client event a page for operators needs."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T11:00:00Z }
status: stable
---
# Spec 0120: What a device last said, and whether it is still there

## Intent

The baseline is the published page [Devices](../docs/capabilities/devices.mdx). Elarion knows which devices there are, pairs
them and signs them in. It does not know whether one is alive, which firmware it runs or why it restarted last night, so each
application keeps "last seen", a status and an error log in tables of its own, and writes a timer that looks for silence.
Each also writes the same ten handlers to list, name, pair and block devices. After this change a device **reports**: its
software, its **status** in the application's type, and what happened to it. Elarion notes each **contact**, says **offline**
once when a device was silent for too long, and keeps a **device history**. The module `Devices` has the operations for people.
It is the third slice of [Devices](../docs/devices.md).

```csharp
[DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
public sealed class Valve : IDeviceKind<ValveStatus>;

// The application's operation the device calls, in the application's own protocol.
await devices.ReportAsync(user.GetDeviceId()!, new DeviceReport {
    SoftwareVersion = "2.4.1", Uptime = command.Uptime, RestartReason = "brownout",
    Status = new ValveStatus(Open: true, Battery: 0.81),
    Entries = [new DeviceReportEntry { Kind = "sensor.failed", Message = "no answer on I2C 0x44" }]
}, ct);

// Anywhere in the application: tell somebody.
[ConsumeEvent]
public async ValueTask HandleAsync(DeviceWentOffline e, CancellationToken ct) { … }
```

## User scenarios

### An operator sees which devices are alive (P1)

- Given a device of a kind with `OfflineAfter = "3m"` that calls any operation once a minute, when an operator lists the
  devices, then it is `Online` with a last contact that is at most 30 seconds older than its last call.
- Given its power is cut, then between 3 and 4.5 minutes after its last contact it is `Offline`, `DeviceWentOffline` is
  published once, on any number of nodes, and the history says so.
- Given it returns after an hour, then within five seconds it is `Online`, and `DeviceCameBack` says since when it was offline.
- Given a device with an idle WebSocket on an endpoint with `KeepAliveTimeout`, when it sends no message for an hour, then it
  stays `Online`; given its power is cut, then it becomes `Offline`.

### Nobody is alarmed by the server's own outage (P1)

- Given 200 connected devices, when the application is down for ten minutes and starts again, then no device becomes offline
  that makes contact within its `OfflineAfter` from the start.
- Given one node of two is replaced, then no device becomes offline because of it.
- Given the database is not reachable for ten minutes while the nodes run, then the same holds from its return.

### A device reports (P1)

- Given a report with a status, when the application reads the device's status as `ValveStatus`, then it gets what the device
  sent and when.
- Given a handler that stores data of its own and reports, when it fails, then the earlier status is still there, and the
  contact counts nevertheless.
- Given a report with a software version only, then the status and the hardware model stay as they were.
- Given a device that reports the uptime of a new start, then the history has one entry for the restart, with its reason.
- Given a device that sends the same entry again because the answer was lost, then the history has it once.

### An operator works with the module (P1)

- Given a role with the permission set `devices:read`, then its members list devices, read one with its status and read its
  history, and are refused when they block it.
- Given a role with `devices:operate`, then its members create a device, get a code to type in, rename, block and retire it,
  without a handler of the application.
- Given a host with `GrantAllToAuthenticated()`, when a device calls `devices.block`, then it is refused.
- Given an open page that follows `devices.changed`, when a device goes offline on another node, then the page is told.

### A device in a boot loop (P2)

- Given a device that reports ten entries a second, then its history gains at most 100 entries an hour and one that says
  entries were dropped, each report still succeeds, and the history of other devices is complete.

## Requirements

A device kind:

- FR-001: `[DeviceKind(name)]` on a class that implements `IDeviceKind<TStatus>` MUST declare a kind, the type of its status
  and optionally `OfflineAfter`; a module's kinds MUST be registered at build time without reflection.
- FR-002: The build MUST refuse a name that is not of the form of spec 0111 FR-002, two declarations of one name in one
  assembly, an `OfflineAfter` that is no duration or is outside one minute to 90 days, and a declaration on a type that does
  not implement the interface once.
- FR-003: The host MUST refuse to start when two assemblies declare one kind.
- FR-004: A host MUST be able to set `OfflineAfter` for any kind, declared or not, in `Elarion:Devices:Kinds:{kind}`, and
  its value MUST win over the declaration.
- FR-005: A device of a kind nobody declared MUST work as before, with a status of any JSON object.

Contact:

- FR-006: Each of these MUST count as contact with a device: pairing, a credential that signed it in, a report, a message on
  its connection, and an open connection on an endpoint that ends a connection whose client is gone (`KeepAliveTimeout`). An
  open connection without that setting MUST NOT count by itself, and a refused credential MUST NOT count.
- FR-007: `IClientConnectionSink` MUST say when the server last heard from the client, on every adapter Elarion ships and in
  the simulation.
- FR-008: The last contact a device is answered with MUST be at most 30 seconds older than its last contact while the database is
  reachable. On a host of one node (`Elarion:SeveralNodes` unset) the **stored** time MAY be up to 5 minutes older, because the node
  answers from what it heard: a node that stops writes it, and a crash may lose the difference ([ADR-0322](../docs/decisions/0322-what-only-several-nodes-need-rests-on-one.md)).
- FR-009: Noting contacts MUST NOT add a statement to a request or a message, and MUST NOT fail or delay one.

Presence:

- FR-010: `Device` MUST carry the last contact and a presence: `Online`, `Offline`, or `Unknown` for a device that is not
  `Active`, was never heard from, or has a kind without `OfflineAfter`.
- FR-011: A device MUST become `Offline` when its last contact is longer ago than its `OfflineAfter`, never before that, and
  at most 90 seconds after. On a host of one node, a device that was not heard since the process started MAY become `Offline` up
  to 7 minutes after, because the process before it may have heard it later than it wrote. So MAY every device while another process is
  connected to the database.
- FR-012: After a time in which the application did not run or did not reach its database, a device MUST NOT become
  `Offline` before its full `OfflineAfter` has passed again.
- FR-013: Unblocking MUST start the time of FR-011 anew.
- FR-014: An `Offline` device MUST be `Online` within five seconds of its next contact.
- FR-015: Each change to and from `Offline` MUST be noted once, whatever the number of nodes.
- FR-016: `DeviceWentOffline` and `DeviceCameBack` MUST be published as integration events in the transaction that notes the
  change, in the tenant of the device, with its id, its kind, its last contact and, on return, since when it was offline. A
  host without delivery for integration events MUST work without them.
- FR-017: Blocking and retiring a device MUST NOT publish either event.

A report:

- FR-018: `IDevices.ReportAsync(deviceId, report)` MUST take any of: software version, hardware model, protocol version,
  uptime, reason of the last restart, status, and history entries. What a report leaves out MUST stay as it was.
- FR-019: The status MUST replace the earlier one as a whole. It MUST be a JSON object of at most 16 KB, or the report fails
  with `device.status_invalid`; a status that is not of the type its kind declares MUST throw.
- FR-020: The versions and the model MUST be at most 64 characters and the reason at most 200, or the report fails with
  `device.report_invalid`.
- FR-021: A report MUST be part of the caller's unit of work as spec 0111 FR-006 says; its contact MUST count also when the
  unit of work is rolled back.
- FR-022: A report for a device that is not `Active` MUST fail with `device.state`.
- FR-023: `IDevices.GetStatusAsync<TStatus>` MUST return the newest status with the time it was reported.

History:

- FR-024: Elarion MUST add an entry when a device was created, paired, refused as known hardware, renamed, blocked, unblocked
  or retired, went offline, came back, or restarted. An entry about a change MUST commit with the change.
- FR-025: A restart MUST be one entry, with the reason if the device gave one, for the first report whose uptime began after
  the report before it, or is shorter than the one it reported last. A report without an uptime says nothing about a restart.
- FR-026: An entry MUST have the server's time, whether Elarion or the device wrote it, and a kind of 1 to 64 characters of
  the form of FR-002; a device's entry MAY have the device's time, a message of at most 500 characters and data, a JSON object
  of at most 4 KB. An entry that breaks these limits MUST fail the report with `device.report_invalid`.
- FR-027: An entry's kind MUST NOT need a declaration, so that newer firmware can send one the server does not know.
- FR-028: An entry with a `Key` the device chose, at most 64 characters, MUST be stored once per device and key.
- FR-029: A device's reports MUST add at most 100 entries an hour, those of FR-025 included. Beyond that the report MUST
  succeed and say how many of the device's entries were dropped, and the history MUST have one entry per hour that says so.
- FR-030: Entries MUST be deleted after 90 days, or the time the host sets, without the application doing anything.
- FR-031: `IDevices.ListHistoryAsync` MUST return a device's entries, newest first, in pages.

Finding devices:

- FR-032: `DeviceQuery` MUST also narrow by presence, by software version, and by a text that occurs in the name, the id or the
  hardware id, whatever its case.

The module:

- FR-033: The module `Devices` MUST have the operations `devices.list`, `.get`, `.history`, `.create`, `.rename`,
  `.assignKind`, `.issueCode`, `.revokeCodes`, `.block`, `.unblock` and `.retire`, each with the rules of `IDevices` and the
  permission of its name.
- FR-034: The permission set `devices:read` MUST hold `list`, `get` and `history`; `devices:operate` MUST hold all of them.
- FR-035: Every operation of the module, and its client event, MUST be refused to a caller that is a device, whatever it is
  granted.
- FR-036: `devices.issueCode` MUST NOT be offered over MCP, because its answer lets somebody in. The other operations MUST be
  available over HTTP, connections and MCP.
- FR-037: Each operation that changes something MUST be in the audit trail of a host that has one, without the pairing code.
- FR-038: The module MUST be opt-in ([spec 0165](0165-operating-workflows.md), FR-007), and a host MUST be able to switch it off as
  well; without it `IDevices` MUST work as before. A host that has the module and no
  device store MUST refuse to start and name both ways out.
- FR-039: The client event `devices.changed` MUST tell subscribers of the device's tenant who hold `devices.get` that a device
  was created, refused a chip, or changed its name, kind, state, presence, versions or status, with its id, state and presence
  and nothing it reported. A new contact alone MUST NOT send one. When more than 50 devices change within a quarter of a second, one event
  MUST tell to read again.

Existing hosts:

- FR-040: Devices that exist before the upgrade MUST be `Unknown` until their first contact, and none MUST become `Offline`
  before it.
- FR-041: Under a store per tenant, what this spec stores MUST be in the catalog with the device. The events of FR-016 MUST
  then reach the tenant's consumers at least once, and a tenant that is not active MUST get none.
- FR-042: `AddElarionInMemoryDevices()` MUST follow this spec except where it speaks of several nodes, units of work, the
  database or integration events.

## Success criteria

- SC-001: An application with devices has no table and no timer for last seen, versions, status or errors of its devices.
- SC-002: An operator learns of a dead device within its `OfflineAfter` and 90 seconds, and of an outage of the server not at
  all from its devices.
- SC-003: 1,000 devices that make contact every ten seconds on ten nodes cost the database at most two statements per node
  and second for presence.
- SC-004: A device page of an application is written against the module's operations alone.

## Out of scope

- The operator's page: slice 5 of [Devices](../docs/devices.md). This spec has what it reads.
- An operation a device calls to report or to pair. Its form is a wire protocol that firmware keeps for years, which slice 4
  decides as a whole. Until then the application's own operation calls `ReportAsync` and `PairAsync`.
- Configuration and commands: slice 4. A late report over an old connection can overwrite a newer one until then.
- A series of measurements or of earlier status documents. That is the application's
  [time series](../docs/capabilities/time-series.mdx).
- Which node holds a device's connection.
- Rules on status values ("battery below 20 %"), and sending mails or push messages. The events are what they start from.
- SQLite, which stays refused by name.

## Decisions

- [ADR-0270](../docs/decisions/0270-a-silent-device-is-marked-offline-once.md): the mark, what counts as contact, the outage
  rule, and why the module refuses devices.
- [ADR-0269](../docs/decisions/0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md): the device row and the unit of
  work.
- [ADR-0053](../docs/decisions/0053-bidirectional-client-connections.md): connections stay local to their node.
