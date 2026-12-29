---
type: Plan
title: "Plan 0120: device registry"
description: "How spec 0120 is built: two tables beside the device's row, contacts collected per node and written in batches, one statement that marks silent devices, a generator for device kinds, the module in Elarion.Devices, the test for each requirement, and the pages that change with the code."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T11:00:00Z }
status: draft
---
# Plan 0120: device registry

The plan for [spec 0120](0120-device-registry.md). The decisions and the rejected alternatives are in
[ADR-0270](../docs/decisions/0270-a-silent-device-is-marked-offline-once.md).

## Packages

- `Elarion.Devices`: `IDeviceKind<TStatus>`, `[DeviceKind]`, the report and history records, the two events, the in-memory
  store, and the module with its operations. The operations need `IDevices` only, so they run on either store. The package
  gains `Elarion.ClientEvents` and, as a build tool, `Elarion.Generators`, as `Elarion.Jobs` has them.
- `Elarion.Devices` also holds `DevicePresenceService`, the one hosted service that writes contacts, looks for silence and purges
  the history. It knows no database: `IDevicePresenceStore` has one implementation per store, so the rules of FR-008 to FR-014
  are the same on both.
- `Elarion.Devices.PostgreSql`: the tables and its `IDevicePresenceStore`.
- `Elarion.Devices.AspNetCore`: nothing new. A contact by token is noted where the credential is checked, so a credential
  checked without the scheme counts as well.
- `Elarion.Connections` and its adapters: `LastHeardAt`.
- `Elarion.Generators`: device kinds, with the diagnostic `ELDEV001`, whose message names the reason.
- `ClientEventFeed` moves from `Elarion.Jobs` to `src/Shared`, because the module needs the same window and limits.

## Tables

Version 4 of the stream `Elarion.Devices`, in the catalog:

```sql
CREATE TABLE elarion_device_status (
    device_id        varchar(128) PRIMARY KEY REFERENCES elarion_devices ON DELETE CASCADE,
    last_seen_at     timestamptz,
    watched_from     timestamptz,                    -- pairing and unblocking: silence counts from here
    offline_since    timestamptz,                    -- the mark
    software_version varchar(64),
    hardware_model   varchar(64),
    protocol_version varchar(64),
    started_at       timestamptz,
    restart_reason   varchar(200),
    uptime_at        timestamptz,                    -- when the last report with an uptime arrived
    status           json,                           -- not jsonb, which refuses the \u0000 a device may send
    status_at        timestamptz
) WITH (fillfactor = 70);

CREATE TABLE elarion_device_history (
    id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    device_id  varchar(128) NOT NULL REFERENCES elarion_devices ON DELETE CASCADE,
    source     smallint     NOT NULL,                -- Elarion or the device
    kind       varchar(64)  NOT NULL,
    at         timestamptz  NOT NULL,
    device_at  timestamptz,
    message    varchar(500),
    data       jsonb,
    entry_key  varchar(64)
);
CREATE INDEX "IX_elarion_device_history_device_id_id" ON elarion_device_history (device_id, id DESC);
CREATE INDEX "IX_elarion_device_history_at" ON elarion_device_history (at);
CREATE UNIQUE INDEX "UX_elarion_device_history_entry_key"
    ON elarion_device_history (device_id, entry_key) WHERE entry_key IS NOT NULL;
```

- No index on `last_seen_at`: with the free space in each page the frequent update then touches no index. The check reads the
  whole table every 30 seconds, which at a few thousand rows costs less than keeping the index would.
- The migration writes no rows (FR-040). A row appears with the first contact, and a device without one is `Unknown`.

**Rolling deployment.** A node of the earlier version notes no contacts. A device that was heard by a new node and then
moves to an old one can be marked offline until the old node is gone. The changelog says so.

## Contacts

- `DeviceContacts`, a singleton: device id → time heard, and the time written last. `VerifyTokenAsync` and the HMAC verifier
  note a contact after a credential matched an `Active` device; `ReportAsync` and pairing note one as well.
- `DevicePresenceService` looks every two seconds and writes what is due: every 25 seconds everything, and at once a device whose
  last written contact is older than 30 seconds. Before each write it adds `LastHeardAt` of every connection
  whose principal is a device, so no message has to be noted by itself.
- One statement per write, over `unnest` of ids and times:
  1. lock the rows in the order of their ids with `FOR UPDATE SKIP LOCKED`, insert the missing ones,
  2. set `last_seen_at` to the greater of both times, clear `offline_since`, and return the devices that were marked.

  A row that is skipped because a handler holds it stays due. A failure is logged once until it works again, and what was
  collected stays, so the map holds one entry per device and does not grow.
- **On a host of one node** (ADR-0322) the node judges and answers from `DeviceContacts` itself, so it writes everything every 5 minutes,
  and at once only what others wait for: the first contact after a minute of silence or after the device was paired or unblocked. A
  stopping node writes what it has.
- For the devices that came back: the history entry and `DeviceCameBack` in the same transaction.

## Silence

The same service checks after each full write, over the kinds that have a limit:

```sql
UPDATE elarion_device_status s SET offline_since = $now
FROM elarion_devices d, unnest($kinds, $limits) AS k (kind, silent_after)
WHERE d.device_id = s.device_id AND d.state = 1 AND k.kind = d.kind
  AND s.offline_since IS NULL AND s.last_seen_at IS NOT NULL
  AND GREATEST(s.last_seen_at, s.watched_from) < $now - k.silent_after
RETURNING …
```

- The limit it passes is `OfflineAfter` plus 40 seconds: the 30 of the batch, and ten for a slow write and clocks that differ.
  With the interval of 25 seconds this stays inside the 90 of FR-011.
- On a host of one node it looks once a minute, passes `OfflineAfter` plus ten seconds, and confirms what the statement finds: a device
  the node heard is judged by its memory, and its contact is written before the mark, so the event has the right time. One it never
  heard gets 5 minutes more, because the process before it may have heard it and not written it. So does every device while
  `FindOtherNodesAsync` names another process, which is asked only when a device is about to be marked.
- PostgreSQL evaluates the condition again on a row another transaction changed meanwhile, so a contact that commits first
  wins, and two nodes mark a device once.
- **FR-012**: the node keeps the time since when it could listen: its start, or the first write that worked after one that
  failed. A kind is passed only when that is longer ago than the same limit, the 40 seconds included, so that a first contact
  in the last moment is written before anybody judges. The check itself runs with no kind while none is due, so a lost
  database is noticed when no device is connected.
- **Events**: `IIntegrationEventBus` is resolved as an optional service in the scope of the device's tenant. On one database
  the bus writes in this transaction. Under a store per tenant the check only reads what is due, and then for each active
  tenant publishes in the tenant's store, commits, and marks the devices in the catalog (FR-041). A device without a tenant
  has no store to publish in and is marked without an event.
- Until now no package published an integration event. The generated JSON metadata of a module has the events the module
  declares, so `Elarion.Devices` contributes a JSON context with its two; `Elarion.AotHost` proves the way through the journal of the events (ADR-0275)
  to a consumer.

## Connections

`IClientConnectionSink.LastHeardAt`: the time of the last inbound message or, on a WebSocket with `KeepAliveTimeout`, if that
is later, now less `KeepAliveInterval` and `KeepAliveTimeout`. An open connection proves exactly that much, because .NET
aborts it when a ping stayed unanswered. The adapters write one `long` per message.

## Reports

- The row is locked, the entries are counted and written, and the facts are updated, in the caller's transaction. That is a few
  round trips: what a statement writes depends on what the one before read, so a statement batch (ADR-0263) does not fit.
- The status is serialized with the JSON contracts of the host, by the type the kind declares; the kind's generated
  registration carries it.
- **Restart** (FR-025): `started = now - uptime`. It is one when `started` is later than `uptime_at` and more than ten seconds
  later than the stored start. The first condition is the rule, the second absorbs a slow network. `started_at` is always
  updated, so a clock that drifts does not add up. A device that sleeps and starts anew at each contact leaves the uptime out;
  the page says so.
- The hour of FR-029 counts the device's own entries over the index on `(device_id, id)` and reads at most 100 of them.
- Entries about operator actions are written by `PostgreSqlDeviceStore` with the change. The entry for refused hardware goes
  with the refusal, on its session of its own.

## The module

- `DevicesModule` on the model of `JobsModule`: constants for the names, the permission sets, the transports.
- **FR-035**: an authorization policy, `devices.people`, on every operation beside its permission, because a policy alone would
  take the place of the operation's own; a test walks all operations of the module, so that a new one cannot forget it. The
  client event has the same policy. A topic knew only permissions and roles, so `[RequirePolicy]` now works on it too.
- **FR-038**: a check when the host starts (`DevicesPackageDefaults`), with a stand-in for `IDevices` until then, so that the
  container does not complain first. Not a capability of `ElarionCapability`: those are for what an application's handlers use.
  A host that is only built, as for the schema export, needs no store.
- `devices.get` answers the status as a `JsonElement`: the module does not know the application's type.
- Texts to search for go into `ILIKE` escaped, over the devices of the caller's tenant, without an index of its own.
- `DeviceChangeNotice` already hears of each changed device at the commit; it also feeds `devices.changed`, and drops what a
  rollback to a savepoint undid. The window and the limit of FR-039 are the feed of `jobs.changed`, moved to `src/Shared`. The
  presence store announces after its own commit. The publisher crosses nodes, so nothing of this does.

## Tests

In `tests/Elarion.Tests/Devices`, on the PostgreSQL container, with the contract suite of plan 0111 extended to both stores.
Times are driven by the test clock, which never shows whole microseconds.

| Requirement | Test |
| --- | --- |
| FR-001 to FR-003 | generator tests with each diagnostic, the incremental cache test; two fixture assemblies with one kind |
| FR-004, FR-005 | a configured limit over a declared one and for an undeclared kind |
| FR-006, FR-007 | one test per source; a refused token; an idle WebSocket with and without `KeepAliveTimeout`; the TCP adapter; the simulation |
| FR-008, FR-009, SC-003 | statements counted over a minute for 1,000 devices; the database gone while requests go on; a row locked by a handler, for a contact, a mark and a return |
| FR-008, FR-011 on one node | the contract of the registry on a host of one node; the writes of ten minutes counted; a device marked by what was heard; a process beside the first, and a device that goes back to it |
| FR-010 to FR-014 | one device through every state and presence; the limit less a second, and plus 90 seconds |
| FR-012 | a restart; a node that starts next to another; a database that is away for longer than the limit |
| FR-015, FR-016 | ten checks at once: one mark, one event, one entry; the transaction rolled back: none; no bus |
| FR-018 to FR-023 | each field alone; 16 KB and one byte more; another type; the rollback of a handler; each state |
| FR-024 | each change with its entry, and both gone after a rollback |
| FR-025 | uptimes over a restart, a slow network, a week with a clock that drifts, a boot loop, no uptime |
| FR-026 to FR-031 | each limit; a repeated key; 1,000 entries; entries of 91 days; pages while entries are added |
| FR-032 | `%`, `_` and upper case in the text; another tenant's devices |
| FR-033 to FR-038 | every operation over HTTP and a connection; the lists of the two sets; a device with every permission; MCP's list of tools; the audit entries, searched for the code; the module off; no store |
| FR-039 | who receives it; 51 devices at once; a contact alone (that an event reaches the other nodes is tested with the client events) |
| FR-040 | a database of version 3 with devices |
| FR-041 | a store per tenant, one of them not active; a crash between event and mark |
| FR-042 | the contract suite |

`Elarion.AotHost` gets a kind, a report, a device that comes back and a consumer of its event. There is no
benchmark: a contact adds one write to a dictionary to a request, and the tests count the statements.

## Order

1. `LastHeardAt`, device kinds, the tables, contacts, presence with its events, reports and history (FR-001 to FR-032, FR-040 to
   FR-042). They share the two tables and one migration, so they are one pull request.
2. The module and its client event (FR-033 to FR-039).

Each is a pull request that can ship alone. The in-memory store follows in each (FR-042).

## Pages that change with the code

- `capabilities/devices.mdx`: kinds, reports, presence, history, the module; what to do about sleeping devices.
- `reference/configuration.mdx`, `reference/packages.mdx`, the page of the diagnostics, `connections/websocket.mdx`
  (`KeepAliveTimeout` is what keeps a silent device online), the `elarion` skill's section on devices.
- `CHANGELOG.md`: the new member of `IClientConnectionSink`, as breaking; the module that a host with the package now has; the
  note on rolling deployments.

## Validation

`make check`, the baseline of `CONTRIBUTING.md`, the AOT smoke test, the website's build and link check.
