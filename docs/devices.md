---
type: Concept
title: "Devices: a fleet of an application's own hardware, managed on its database"
description: "Direction, built: a device becomes a thing Elarion knows (a row with a kind, a credential, a state, a configuration, commands and a history), reachable over a link or by polling, with an operator's page and firmware updates; the decisions, the packages, what stays the application's, what was rejected, and the order to build it in."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T12:00:00Z }
status: draft
stale_after: 2027-06-30
sources:
  - https://docs.aws.amazon.com/iot/latest/developerguide/device-shadow-document.html
  - https://docs.aws.amazon.com/iot/latest/developerguide/jobs-configurations-details.html
  - https://learn.microsoft.com/en-us/azure/iot-hub/iot-hub-devguide-c2d-guidance
---

# Devices: a fleet of an application's own hardware, managed on its database

Elarion can pair a device and keep a connection open. Everything between the two is left to the application: which
devices exist, whether one is alive, what it should be configured to, whether it did what it was told, how it gets new
firmware. This page is the plan for closing that gap. Each decision becomes an ADR and each
slice of section 9 a spec before code is written. All seven are built:
[spec 0110](../specs/0110-controlled-connections.md) with
[ADR-0268](decisions/0268-the-server-ends-a-connection-with-a-reason-and-a-deadline.md), and
[spec 0111](../specs/0111-device-identity.md) with
[ADR-0269](decisions/0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md). Where they say more than sections 3 and
4, they win, and [the published page](capabilities/devices.mdx) says how devices are used today. Slice 3 is
[spec 0120](../specs/0120-device-registry.md) with
[ADR-0270](decisions/0270-a-silent-device-is-marked-offline-once.md). Slice 4 is
[spec 0121](../specs/0121-device-protocol.md) with
[ADR-0280](decisions/0280-a-device-is-told-by-rows-over-one-address.md). Slice 5 is
[spec 0130](../specs/0130-devices-page.md). Slice 6 is [spec 0131](../specs/0131-device-updates.md) with
[ADR-0281](decisions/0281-the-build-signs-a-release-and-a-device-is-offered-it-when-it-reports.md), which decides against the blob
store for images, and [its page](capabilities/device-updates.mdx). Slice 7 is
[spec 0132](../specs/0132-device-example.md): the EdgeTelemetry sample and
[its firmware for an ESP32](../samples/EdgeTelemetry/firmware/README.md).

**In one paragraph.** A **device** is a row in the application's PostgreSQL with a kind, a credential and a state. The
application declares the **device kind** in C#: the type of its configuration, of the status it reports, and of its
commands. It changes a configuration or sends a command inside its own unit of work, and Elarion brings it to the
device: at once when the device holds a **device link**, at its next contact when it was off or only polls. The device
reports back over whichever way it has. A module with operations, permissions and a page lets people pair, watch, block
and update devices, as `Elarion.Jobs` does for jobs.

```csharp
[DeviceKind("greenhouse.valve", OfflineAfter = "3m")]
public sealed class Valve : IDeviceKind<ValveStatus>, IConfiguredBy<ValveConfig>;

[ClientCommand("valve.open", Expires = "2m")]
public sealed record OpenValve(int Seconds) : IDeviceCommand<Valve, OpenValveResult>;

// In a handler: the plan, the new configuration version and the command commit together, or not at all.
await db.UpdateAsync(plan, ct);
await configurations.ChangedAsync(plan.DeviceId, ct);
await commands.SendAsync(plan.DeviceId, new OpenValve(Seconds: 30), cancellationToken: ct);
```

This page keeps the names it proposed; the published pages have those that were built.

## 1. Why

A consuming application connected its first ESP32 devices in December 2026. It took neither `Elarion.Connections` nor
`Elarion.Devices`, for reasons that hold for most devices of this class. Beside the code for what the device is for, it
wrote about 2,200 lines of server code in 21 files that would read the same for a valve or a scale:

| It built | Because Elarion |
|---|---|
| A token per device, checked on the link, on uploads and on downloads | authenticates a device only inside a socket, by answering a challenge |
| Pairing in one transaction with its own data, and recognising a chip that comes back | commits the redeemed code and the new key apart from each other and from the application's data |
| One link per device, the newest wins; a close reason; a send queue with a limit; a clean goodbye at shutdown | has none of these on a WebSocket (section 3) |
| Last seen, online or not, firmware, last error | has no record of a device at all |
| A configuration version, compared at each hello | has no notion of a configuration |
| Commands whose result may arrive over a later connection | correlates an answer only within one connection |
| A device's own event history | has none |
| Limits per device rather than per address, since all devices of one site share an address | leaves limits to the application |
| Firmware: releases, a few devices at a time, a stop after failures | names it a non-goal |

[ADR-0054](decisions/0054-device-identity-and-provisioning.md) made inventory, management UI and firmware
deliberate non-goals, as the application's domain. That was right with the evidence of its day, a gateway in front of
industrial devices with an inventory of its own. The table shows the other case: hardware the application's own team
builds and flashes. There the domain is what the device measures or moves, and the rest is the same every time. This
page reverses those two non-goals.

**It stays inside the scale tier** (ADR-0025): up to some thousands of devices, one to ten nodes, the PostgreSQL the
application already runs, no broker. Beyond that, a cloud IoT service or an MQTT broker replaces it.

## 2. The idea that carries it: the row is the truth, the link is the doorbell

Whatever the server wants from a device is a row, written in the caller's unit of work. A link carries nothing the
database does not hold. After the commit, the node that holds the link hears a hint, reads what is open for that device,
and sends it. The same read happens when a device connects or polls.

That one rule answers most of the hard questions:

- **The device is off.** Nothing is lost; the rows wait. A command that waited too long expires instead of opening a
  valve tomorrow.
- **The device is connected to another node.** The hint reaches every node (`INodeHints`, as jobs use it) and only the
  one with the link acts. No home node, no actor, no presence store.
- **The caller rolls back.** The device never hears of it.
- **The device sleeps and only polls.** It asks over HTTP and gets the same answer. The link is an optimisation.
- **A hint is lost.** The node also looks at the devices linked to it at an interval, so it is late and not lost.

**Three things a server wants, kept apart.** Cloud services split them the same way, and mixing them is the common
mistake:

| | Configuration | Command | Live call |
|---|---|---|---|
| Says | "be like this" | "do this once" | "answer me now" |
| Offline | the device gets the newest version when it is back | waits until it expires | fails at once |
| Several in a row | only the newest matters | each one counts | each one counts |
| Example | sampling interval, WLANs, thresholds | open the valve, take a picture, restart | a live preview, a value on screen |
| Azure IoT Hub's word | desired property | cloud-to-device message | direct method |
| In Elarion | new (section 5) | new (section 6) | exists: `ConnectionPendingRequests`, a codec's `InvokeAsync` |

## 3. The ground: links that can be controlled

These belong to `Elarion.Connections` and help every connection, a browser's too. Two rows come from reading the code,
the missing close on the sink and the unlimited sends; the others were observed on `main` with a small test host.

| Today | Decision |
|---|---|
| `CloseAsync` on a WebSocket sends a close frame and waits for the client; messages are still dispatched meanwhile and the connection stays registered if the client never answers | **`CloseAsync(reason)` ends it**: nothing is dispatched afterwards, the socket is gone after a deadline (3 s) |
| Only the adapter's own type can close; the neutral sink cannot | The close is on the sink, with a typed `ConnectionCloseReason` each adapter maps to its wire (a WebSocket status, a TCP reset) |
| Two connections of one principal live side by side | An endpoint may say **one per principal, the newest wins**; the older one ends as `Replaced`. Off by default, since a person has several tabs |
| At shutdown a node waits for its clients until the host's shutdown timeout, then drops them without a close frame | Every adapter closes its connections when the host begins to stop, as `ServerStopping`, so clients know to come back |
| A refused handshake is always `403` | The authenticator answers a refusal with a status and an optional `Retry-After`. A device must tell "wrong token" from "come back later" |
| No subprotocol is chosen | The endpoint names the ones it speaks; a client that offers none of them is refused |
| Sends on a WebSocket wait without a limit; TCP has one (`MaxPendingSends`) | The same limit and a send timeout on both |

This slice is worth building even if the rest of the page is rejected.

## 4. Who a device is

**The device exists before it is paired.** `devices.CreateAsync(kind, name)` writes the row as `Pending` in the caller's
unit of work and answers the id. The application stores its own data under that id in the same transaction, so nothing
of the application's has to travel through the pairing code. A pairing code is then issued for the device, as today.

**States.** `Pending`, `Active`, `Blocked` (its credential is known and refused with `403`, reversible) and `Retired`
(the credential is gone, the row and its history stay). Blocking and retiring end the open link after the commit.

**Pairing commits as one.** The application's handler calls `devices.PairAsync`, which uses up the code, stores the
credential and activates the device in the handler's unit of work, together with whatever the handler writes.

**The device may bring its own token.** It makes 32 random bytes and sends them with the code; the server stores only
the hash. If the answer gets lost, the device sends the same code and token again and is told yes again, as long as the
code would have been valid. When the server makes the secret, as it does today, a lost answer leaves a used code and a
device without a key. A device without a good source of randomness lets the server make it and accepts that.

**A chip that comes back.** A device may report a hardware id when it pairs. If it belongs to another device, pairing is
refused and names that device to the operator, never to the caller. A code issued with `AdoptKnownHardware` returns the
chip to its existing device instead, with its history. Refusing is the default because a hardware id is a claim anybody
with a code can make.

**Two credentials, one device.**

| | Device token (new, the default) | Device key (exists) |
|---|---|---|
| Proves itself by | `Authorization: Bearer {deviceId}.{secret}` | answering a challenge with HMAC |
| Works on | the link, uploads, downloads, any operation | inside a link only |
| Server stores | a SHA-256 hash; a dump signs in as nobody | the key, encrypted at rest (ADR-0262) |
| Needs | TLS | nothing; the reason it stays, for links without TLS |

Both end in the same `DevicePrincipal`. A token is replaced without a visit: the device sends a new one while signed in,
and the old one works until the new one has been used once. The token's form lets an application that already issues
`{id}.{secret}` and stores the SHA-256 of the secret import its devices without touching them.

**In ASP.NET Core** a device is an authentication scheme (`AddElarionDevices()`, in `Elarion.Devices.AspNetCore`), so
`[Operation]`, `[HttpEndpoint]`, blob uploads and the link share one sign-in. `401` means the credential is wrong, `403`
means the device is blocked. The principal carries a role per kind (`device:greenhouse.valve`), which the host grants
permissions like any role; `user.GetDeviceId()` and `user.GetDeviceKind()` tell a handler who calls. Limits partition by device id once it is
known, and by address only for strangers.

## 5. What a device is like: status, presence and configuration

**Status** is one JSON document per device, typed by the kind, replaced as a whole by the device. Beside it stand the
facts every device has as columns: software version, hardware model, protocol version, start time and reason of the last
restart. The newest status is kept, not a series: measurements are the application's tables
([time series](capabilities/time-series.mdx)).

**Presence is a mark that is set once.** The last contact is written at most every 30 seconds per device, in batches. A
device is offline when it was not heard from for the kind's `OfflineAfter`; the node that notices marks its row and publishes
`DeviceWentOffline` in the same transaction, and the next contact clears the mark and publishes `DeviceCameBack`. This page
first had presence computed at each read. That would call the whole fleet dead after an outage of the server, so a node
judges only after it could listen that long itself ([ADR-0270](decisions/0270-a-silent-device-is-marked-offline-once.md)). A
closed link alone says nothing, because a WLAN drops for a second all the time. ADR-0053's rule that there is no directory of
connections holds.

**Configuration has a version, and the application keeps the content.** Elarion stores two numbers per device: the
version wanted and the version applied, with the error if applying failed. The application answers the content when it is
asked for:

```csharp
public sealed class ValveConfigSource(ISqlSession db) : IDeviceConfigurationSource<ValveConfig> {
    public ValueTask<Result<ValveConfig>> GetAsync(DeviceIdentity device, CancellationToken ct) { … }
}
```

`IDeviceConfigurations.ChangedAsync` raises the wanted version in the caller's unit of work. Elarion reads the version first and
the content after it, so the content is never older than its version, and sends one configuration at a time per device,
so an old one never arrives last. The device compares the version in its hello, ignores a lower one, and reports what it
applied. Storing the content in Elarion was rejected: it would copy the application's data, and put WLAN passwords into
a second table.

**The history.** What a device reports (`booted`, `sensor.failed`) and what Elarion did (`paired`, `blocked`,
`went offline`) go into one table with the device's time and the server's, kept 90 days. The kinds are open strings: a
newer firmware may send one the server has never heard of. Writing is limited per device, so a device in a boot loop
does not fill the disk. It is no audit trail; who blocked a device is in the audit trail as for any command.

## 6. What a device does: commands

A command is a row with an id, its arguments, a time it expires, and a state:

`Waiting` → `Sent` → `Running` → `Succeeded` | `Failed` | `Expired` | `Cancelled`

- **At least once.** The link may break after the device acted and before it said so. The device keeps the ids of its
  last commands and answers a repeated one from memory. The documentation and the test vectors make this a duty.
- **It expires, always.** The default is two minutes. A command that may wait a week says so where it is declared.
- **The result may come later, over another connection.** An update that restarts the device is the ordinary case.
- **In order, one at a time** per device. `Replace` on the declaration makes a new one take the place of a waiting one
  of the same name.
- **The end is an event.** `DeviceCommandEnded` is an integration event, so a job, a workflow or a page can go on.
- **Arguments are stored in the clear**, as a job's are, so a secret belongs in the configuration.

A command is no job. A job is run by a worker that claims it and holds a lease; a command waits for one particular
device, which may not exist for hours. While it is open it is a message of the queue below the jobs, beside its row: the
queue keeps the order, gives out one at a time and ends what is over, and the device is a consumer outside the application
([ADR-0291](decisions/0291-a-queue-has-consumers-outside-the-application-and-device-commands-are-one.md)). It had a queue of its
own in that row before.

## 7. What travels: the device protocol

**JSON-RPC 2.0 in both directions**, over a WebSocket with the subprotocol `elarion.device.v1`. It has ids, errors and
one-way messages, small libraries exist for it, and the dispatcher of `Elarion.JsonRpc` serves it; it only had to learn
which transport it serves. [The protocol page](reference/device-protocol.mdx) has every message.

| Direction | Message | Meaning |
|---|---|---|
| device → server | `devices.hello` | protocol, software and hardware version, restart reason, applied configuration version |
| server → device | `device.configure` | version and content |
| server → device | `device.command` | id, name, arguments, seconds left |
| device → server | `devices.report` | status, configuration applied or failed, command states, history entries |
| device → server | any operation of the application | allowed by the kind's role, as over HTTP |

- **Polling is the same call.** A device that sleeps sends `devices.hello` and `devices.report` by `POST` to the same
  address. The answers hold the open configuration and the next command.
- **Bytes do not travel on the link.** Photos and firmware use HTTP with the same token, where uploads, ranges and
  limits already exist.
- **Time and patience are the server's.** The hello answers the server's time, the interval to report at and the largest
  message. The hello also names a spread, so that after a restart a fleet does not return in the same second.
- **Versions.** The number in the subprotocol changes only for a break. Within one version unknown fields are ignored on
  both sides, because firmware in the field is older than the server for years.
- **It is a document, not only code.** The page in `docs/reference/` has every message with an example, and a file of
  test vectors that the C# client, the simulator and a firmware's own tests all run.

An application with a protocol of its own keeps its codec and uses the rest: identity, registry, configuration and
commands are callable from C# without the device protocol.

## 8. Operating it, and new firmware

**The module.** `devices.list`, `.get`, `.create`, `.rename`, `.issueCode`, `.block`, `.unblock`, `.retire`,
`.commands.list`, `.commands.cancel`, `.history`, with a permission per operation and the sets `devices:read` and
`devices:operate`. The client event `devices.changed` keeps a page live. The page is the module's UI package: the list
with state and version, one device with its status, configuration, commands and history, and pairing with a QR code. The
application places its own panel per kind on the device's page through an extension point; it does not build a second
list.

**Firmware updates are a package of their own**, `Elarion.Devices.Updates`, built last.

- A **release** is a version, the kinds and hardware models it fits, a digest, and an image in the blob store.
- **The server never holds the signing key.** The build signs the image, the device checks the signature. A server that
  is broken into can then offer an old release at worst, and the device refuses to go back unless the release allows it.
- An update is **a wanted version, not a command**: a device that was off for a month gets the newest release and none
  in between. It has succeeded when the device returns with the new version and says it is well, and failed when it
  returns with the old one.
- A **rollout** goes to a few devices first, then to at most *n* at once, inside a time window, and stops by itself
  after *m* failures. AWS IoT Jobs and Eclipse hawkBit offer more (growing rates, percentages, groups); at this size
  these three numbers are enough.

## 9. Order of work

Each slice is a spec and a stack of pull requests, and is useful when the next one never comes. The two EdgeTelemetry
gaps, a key shared by all devices and a hand-made silence alarm, are closed by slices 2 and 3.

| | Slice | Useful alone because | Depends on |
|---|---|---|---|
| 1 | **Controlled links** (section 3) | every connection closes, restarts and refuses properly | none |
| 2 | **Identity**: device row, states, pairing as one transaction, device token, the authentication scheme, limits, import (section 4) | a device signs in on any endpoint; a hand-made token scheme can go | none; blocking ends links with 1 |
| 3 | **Registry**: status, presence, history, the module's operations and permission sets (section 5) | the application's own page has everything to show | 2 |
| 4 | **Configuration, commands and the device protocol**, with a .NET client that is also the simulator (sections 5 to 7) | an application writes no protocol | 1, 3 |
| 5 | **The operator's page** | no page to build | 3; shows more with 4 |
| 6 | **Firmware updates** | no rollout to build | 4 |
| 7 | **The example**: EdgeTelemetry moves over, with an ESP32 firmware example in C (ESP-IDF), built in CI against the test vectors | a firmware author starts from code that works | 4, 6 for updates |

Slices 1 and 2 can be built at the same time. A new ADR with slice 2 amends ADR-0054; one with slice 3 records that
ADR-0053 still holds.

**Packages.**

| Package | Holds | Change |
|---|---|---|
| `Elarion.Devices` | the module, its store on PostgreSQL, its migration stream, its UI package | took in `Elarion.Devices.PostgreSql`, as [consolidation](consolidation.md) did for other stores ([ADR-0280](decisions/0280-a-device-is-told-by-rows-over-one-address.md)) |
| `Elarion.Devices.AspNetCore` | the authentication scheme, the link endpoint, limits | new |
| `Elarion.Devices.Client` | a device written in .NET, and the simulator for tests; no database | new; takes over the reason `Elarion.Devices` was kept free of one |
| `Elarion.Devices.Updates` | releases and rollouts | new, slice 6 |

PostgreSQL only; on SQLite the package refuses to start by name (ADR-0226).

**An application that built this itself** moves in steps, without flashing anything until the last one: after slice 2 it
imports its devices with their token hashes and drops its token check; after slice 3 it drops last seen and history;
after slice 4 it either keeps its own protocol over Elarion's configuration and commands, or moves to the device
protocol with its next firmware.

## 10. What stays the application's

- **What the device measures**, its tables, charts and rules.
- **The content of a configuration**, and what a command means.
- **Getting a device into the WLAN.** Setup WLAN, USB from the browser and Bluetooth differ per product. The ESP32
  example shows one way.
- **A firmware library.** Elarion ships a protocol document, test vectors and an example, not a C component it would
  have to maintain across ESP-IDF versions.

## 11. Rejected

- **Only fixing what the application hit.** Slice 1 is that. It leaves every team to write the 2,200 lines again.
- **MQTT and a broker**: the usual choice for devices, and a second server with its own users and permissions, whose
  messages do not commit with the application's data. A device that speaks only MQTT needs a gateway.
- **One actor or durable object per device.** People list, filter and join devices, and that is a table. The link needs
  no owner once the row is the truth.
- **A merged document of wanted and reported properties**, as AWS's shadow has it: partial updates, deltas and conflict
  rules for a device that receives its whole configuration in a few kilobytes anyway.
- **Commands without expiry**, and a default of "never".
- **Client certificates** (mTLS) now: they need a certificate authority and TLS that is not ended by a proxy before the
  application. A public key per device can become a third credential without changing anything else.
- **A tree of gateways with devices behind them**, groups with rules, and per-device maps: on demand.

## 12. Open

- **Store per tenant.** The device's row and its credential live in the tenant catalog, because a device signs in before
  its tenant is known; spec 0111 lets the device repeat a pairing whose second commit failed. Configuration and commands
  have to commit with the tenant's data, so they are in the tenant's store, and a device whose tenant's store is not
  available is answered `503`.
- **One link per device across nodes.** A device that changes nodes leaves an old link behind. A link number
  on the device's row, raised at connect, ends it: the older node hears of it, and late reports are refused. Tested with
  several nodes on one database, not in a deployment.
- **How many links one node holds** was measured with slice 4 (`device-links` of `tests/Elarion.Benchmarks`): 5,000 devices of
  the .NET client on one node, everything on one machine. [Devices](capabilities/devices.mdx) has the figures. Not measured:
  the same over a real network, behind a proxy, or on a database with other traffic.
- **The ESP32 side.** Espressif's WebSocket client (ESP-IDF 6.1) sends the subprotocol and does not look at the one the server
  chose, so a firmware cannot tell a server that speaks another version from the upgrade; the first answer has to show it. Its
  update functions ask for no secure boot: an image that Elarion's way of signing vouches for is one they accept. The example
  runs in Espressif's emulator in CI. Nobody has run it on a chip, so WLAN, TLS and the real flash are untested.
- **The evidence** for most of the table in section 1 is one application. The gateway behind ADR-0054 is the second case, and
  needs sections 3 and 4 but not the rest. The requirements of a third one, whose gateways stand at
  its customers, were read when all slices were built. It would have found these missing:
  - *A question that is answered now.* Somebody stands in front of a page and wants the device to do or show something, and wants
    to know soon when it is not connected. A command is the wrong shape: it is stored, waits and expires.
    The client call of [spec 0133](../specs/0133-client-calls.md) answers it now, on any connection; `IDeviceCalls` puts the
    checks of a device in front of it.
  - *Rollouts to some devices.* A release goes to every device of its kind. Missing are a rollout to devices the application names,
    one of them included, and a failed offer that is tried again without resuming the whole rollout. Which devices belong to a customer
    is the application's to know, so Elarion needs no groups.
  - *What firmware does around an update.* Keep the new image only after the link held for a while and not after the first
    answer; refuse to pair or to update while an image is on trial, which means "later" and not "failed"; say whether the
    download, the check or the start failed.
  - *Smaller things.* A device that announces what it can do; health in a form Elarion knows (memory, signal, why it
    restarted); a setup over USB or an access point of the device's own.

  Two more of its needs are no gap. Its gateway passes on the raw frames of a machine: an application with such a protocol keeps a
  connection of its own and uses the rest of Elarion's devices from C#. And its customers are rows of its own, not tenants, so a device
  goes from the stock to a customer and back without Elarion. What stays is that the tenant of a device is set when it is created,
  for an application whose customers are tenants.

## Sources

- [AWS IoT, device shadow documents](https://docs.aws.amazon.com/iot/latest/developerguide/device-shadow-document.html):
  a version that grows with each change, and a client that may ignore a lower one.
- [AWS IoT Jobs configurations](https://docs.aws.amazon.com/iot/latest/developerguide/jobs-configurations-details.html):
  rollout rate, stopping at a share of failures, timeouts.
- [Azure IoT Hub, cloud-to-device guidance](https://learn.microsoft.com/en-us/azure/iot-hub/iot-hub-devguide-c2d-guidance):
  when to use a method, a desired property or a message, and which survive an offline device.
- [Eclipse hawkBit, rollout management](https://eclipse.dev/hawkbit/concepts/rollout-management): groups with a success
  and an error threshold; known from a search summary only, the page itself was not read.
- [Device pairing and identity](capabilities/devices.mdx), [connections](capabilities/connections/index.mdx),
  [ADR-0053](decisions/0053-bidirectional-client-connections.md),
  [ADR-0054](decisions/0054-device-identity-and-provisioning.md),
  [ADR-0262](decisions/0262-device-keys-are-encrypted-at-rest.md): what exists today.
