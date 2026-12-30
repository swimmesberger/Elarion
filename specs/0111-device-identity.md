---
type: Specification
title: "Spec 0111: A device is known, paired in one step and signed in everywhere"
description: "Elarion keeps a row per device with a kind, a name and a state; pairing commits with the application's own data and can be repeated when its answer was lost; a device token signs a device in on any endpoint and is stored as a hash; blocking a device ends its connections on every node; an application that already has devices imports them."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T15:00:00Z }
status: stable
---
# Spec 0111: A device is known, paired in one step and signed in everywhere

> Changed by [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md): a device is in the store of its tenant, so FR-039 is a transaction of that store, which can be the caller's own unit of work. A device id is unique in the whole application, and signing in finds the store.

## Intent

The baseline is the published page [Device identity](../docs/capabilities/devices.mdx). Elarion can hand a device a key for
a code and check that key inside an open socket. It does not know which devices there are. Redeeming a code commits apart
from the application's data, a lost answer leaves a used code and a device without a key, the key signs in nowhere but
inside a socket, and a revoked device stays connected. After this change a **device** is something Elarion knows: a row
with a kind, a name and a state. The application's handler pairs it in its own unit of work, the device may repeat the
request, a **device token** signs it in on every endpoint, and blocking it takes effect everywhere at once. It is the second
slice of [Devices](../docs/devices.md).

```csharp
// An operator's handler: the device and the application's own row commit together.
var created = await devices.CreateAsync(new DeviceCreateOptions { Kind = "greenhouse.valve", Name = "North 3" }, ct);
if (!created.IsSuccess) return created.Error;
await db.InsertAsync(new ValveRow { DeviceId = created.Value.Id, BedId = command.BedId }, ct);
var code = await devices.IssueCodeAsync(created.Value.Id, cancellationToken: ct);

// The application's anonymous, rate-limited operation the device calls.
var paired = await devices.PairAsync(new DevicePairingRequest { Code = command.Code, Token = command.Token }, ct);
```

## User scenarios

### A device is created and paired (P1)

- Given a handler that creates a device, stores a row of its own and issues a code, when the handler fails afterwards, then
  neither the device nor the code exists.
- Given a `Pending` device and its code, when the device sends the code and a token it made, then the device is `Active`,
  the answer names it, and a request with `Authorization: Bearer {deviceId}.{token}` is signed in as this device.
- Given a pairing handler that writes data of its own and fails, then the code is still valid and the device still
  `Pending`.
- Given a device that sends no token, then the answer holds one that Elarion made.

### The answer got lost (P1)

- Given a device that paired with a token of its own and never received the answer, when it sends the same code and token
  again before the code would have expired, then it gets the same answer and nothing changes.
- Given the same used code with another token, then the answer is the one for an unknown code.

### A device uses one credential for everything (P1)

- Given an active device, when it uploads a photo, downloads a file, calls an operation and opens a WebSocket on an endpoint
  that requires a signed-in caller, then each is made as this device, with the one token.
- Given a host that grants a permission to the role `device:greenhouse.valve`, then a device of that kind holds it and a
  device of another kind does not.
- Given a handler, then `user.GetDeviceId()` and `user.GetDeviceKind()` say which device calls, and both are null for a
  person.

### An operator blocks a device (P1)

- Given a connected device and two nodes, when an operator blocks it on the node that does not hold the connection, then the
  connection ends as `Revoked`, and the device's next request is refused with `403`.
- Given a wrong token for the same device, then the answer is `401`, as for an unknown device.
- Given the operator unblocks it, then the device signs in again with the token it has.
- Given the operator retires it, then its token is refused with `401`, and the device is still listed as `Retired`.

### A known chip appears again (P2)

- Given a device `A` with the hardware id `7C:DF:A1:00:11:22`, when a chip with that id sends a code issued for the new
  device `B`, then pairing is refused, the chip learns nothing about `A`, and reading `B` tells the operator that the chip is
  `A`.
- Given a code for `B` that was issued with `AdoptKnownHardware`, then the chip is paired as `A` again, with `A`'s
  id, `B` is gone, and the pairing handler learns both ids and can move its own rows in the same unit of work.

### A token is replaced without a visit (P2)

- Given an active device, when it replaces its token, then both tokens sign it in until the new one was used once, and
  after that only the new one does.

### An application brings its devices along (P2)

- Given an application that issued `{id}.{secret}` tokens and stored the SHA-256 of each secret, when it imports its devices
  with these hashes, then every device signs in with the token it has.
- Given a host that upgrades with devices paired for HMAC, then all of them sign in as before and are listed.

## Requirements

A device:

- FR-001: `IDevices` MUST create, find, list, rename, block, unblock and retire devices; a device MUST have an id, a kind, a
  name, a state, an optional hardware id, and the times it was created and paired.
- FR-002: A kind MUST be 1 to 64 lowercase ASCII letters, digits, `-` and `.`, starting with a letter; a name MUST be 1 to
  200 characters.
- FR-003: An id MUST be 1 to 128 ASCII letters, digits, `-`, `_` or `:`, given by the caller or made by Elarion; a second
  device with the same id MUST fail with `device.id_taken`.
- FR-004: The states MUST be `Pending` (never paired), `Active`, `Blocked` and `Retired`, and MUST change only from `Pending`
  to `Active` by pairing or importing, between `Active` and `Blocked`, and from any state to `Retired`, which is final; any
  other change MUST fail with `device.state`. A call that finds the device in the state it asks for MUST succeed and change
  nothing.
- FR-005: Listing MUST return pages in a stable order and narrow by kind and by state.
- FR-006: On a host with one database, everything `IDevices` writes MUST be part of the caller's unit of work, and MUST be
  committed when the call returns if there is none.
- FR-007: A device MUST belong to the tenant it was created in, if any; a caller in a tenant MUST see and change only that
  tenant's devices.

Pairing:

- FR-008: `IssueCodeAsync` MUST issue a code for a `Pending` or `Active` device and invalidate every earlier code of that
  device; length, alphabet and lifetime stay configurable as today.
- FR-009: `PairAsync` MUST use up the code, store the credential, set the hardware id if the device sent one, and make the
  device `Active`, all in one transaction.
- FR-010: An unknown, expired, replaced or used code MUST fail with the one error `device.code_invalid`.
- FR-011: Until the code would have expired, the same code with the same token MUST get the same answer again and change
  nothing, as long as the device is `Active`.
- FR-012: Of two devices that send one code at once, exactly one MUST be paired.
- FR-013: A token the device sends MUST be 43 to 128 characters of base64url, or pairing fails with `device.token_invalid`
  and the code stays valid; without one Elarion MUST make a token of 256 random bits and return it once.
- FR-014: Pairing an `Active` device again MUST end its earlier credential.
- FR-015: Expired codes MUST be removed without the application doing anything.

Known hardware:

- FR-016: A hardware id MUST be 1 to 128 printable ASCII characters and MUST belong to at most one device of a tenant that is
  not `Retired`.
- FR-017: Pairing with the hardware id of another such device MUST fail with `device.hardware_known`, leave the code valid,
  and tell the caller nothing about that device.
- FR-018: The device the code was issued for MUST then show the refusal, its time and the other device's id to whoever reads
  it, also when the pairing handler's unit of work was rolled back; the next successful pairing MUST clear it.
- FR-019: With a code issued with `AdoptKnownHardware`, the chip MUST be paired as its existing device, the device the code
  was issued for MUST be removed if it is `Pending`, and the answer MUST name both; it MUST be refused as in FR-017 when the
  existing device is `Blocked` or of another kind.

Device token:

- FR-020: Elarion MUST store a device token only as the SHA-256 of its text, and MUST NOT write it to a log, a trace or an
  error.
- FR-021: `Elarion.Devices.AspNetCore` MUST offer an authentication scheme, `AddElarionDevices()`, that signs in the device
  of `Authorization: Bearer {deviceId}.{token}`.
- FR-022: The scheme MUST ignore a bearer credential that is not of this form, so that it stands beside other bearer schemes.
- FR-023: An unknown id, a wrong token and a `Pending` or `Retired` device MUST all be answered with the same `401` and
  `WWW-Authenticate: Bearer error="invalid_token"`; the right token of a `Blocked` device MUST be answered with `403` where a
  signed-in caller is required.
- FR-024: `IDevices.ReplaceTokenAsync` MUST store a new token beside the current one; both MUST work until the new one signed
  the device in once, and then only the new one.
- FR-025: A state change MUST hold for the first request that begins after its commit, on every node.

The caller:

- FR-026: A device's principal MUST carry its id as the user id, its name, its kind, and the roles `device` and
  `device:{kind}`, whichever credential it used.
- FR-027: `ICurrentUser.GetDeviceId()` and `GetDeviceKind()` MUST return them, and null for any other caller.
- FR-028: On a host with tenancy the principal MUST carry the device's tenant so that the request runs in it, without code of
  the application.
- FR-029: `DeviceRateLimit.PartitionKey(HttpContext)` MUST return one key per signed-in device, and otherwise one per
  address, an IPv6 address counting by its first 64 bits.

Connections:

- FR-030: Blocking, retiring or pairing a device again MUST end its open connections on every node as `Revoked`, within one
  second of the commit, and within 60 seconds when the notice between nodes is lost.
- FR-031: A connection that is being opened while the device is blocked MUST NOT stay open.
- FR-032: Connections of callers that are no devices MUST NOT be touched, whatever their principal id.

Device keys (HMAC):

- FR-033: Pairing with `Credential = DeviceCredentialKind.Key` MUST return a device key made by Elarion, and
  `HmacChallengeVerifier` MUST sign in only an `Active` device with it. A device has one credential, a token or a key.
- FR-034: Device keys MUST be allowed by the host with `AllowDeviceKeys`. Only then MUST it need an `IColumnProtector`; a host
  that does not allow them and finds stored keys MUST refuse to start and name the setting.

Existing devices:

- FR-035: The migration MUST make every stored key an `Active` device of the kind `device`, named by its id, and every
  outstanding code's device a `Pending` one; no device is paired again. `IDevices.AssignKindAsync` MUST set the kind of such a device once.
- FR-036: A device that a node of the earlier version pairs during a rolling deployment MUST sign in on every node.
- FR-037: Such a device whose id is not of the form of FR-003 MUST keep signing in with its key, and pairing it with a token
  MUST fail with `device.id_unsupported`.
- FR-038: `IDevices.ImportAsync` MUST create an `Active` device from an id, a kind, a name, an optional hardware id and the
  SHA-256 of a token as lowercase hexadecimal, and MUST change nothing when the same device is imported again.

A store per tenant:

- FR-039: On a host with a store per tenant, a device and all that belongs to it MUST be in the store of its tenant, and each call of
  `IDevices` MUST take part in the caller's unit of work there.

Testing:

- FR-040: `AddElarionInMemoryDevices()` MUST offer `IDevices` in memory for tests, with the rules of this spec except those on
  units of work and several nodes.

## Success criteria

- SC-001: An application pairs a device, together with its own data, without a table for codes or credentials and without a
  token check of its own.
- SC-002: A copy of the database signs in as no device that uses a token.
- SC-003: An operator who blocks a device sees it gone within a second, on any number of nodes.
- SC-004: A device that loses its connection at any moment of pairing is paired after repeating the request, without a person.
- SC-005: An application with devices of its own moves them over without touching one of them.

## Out of scope

- When a device was last seen, its status and version, its history, and the operations, permission sets and page on devices:
  slice 3 of [Devices](../docs/devices.md). Until then the application writes the handlers that call `IDevices`.
- Configuration, commands and the device protocol: slice 4.
- One connection per device across nodes. [Spec 0110](0110-controlled-connections.md) has it per node.
- Certificates, public keys per device, and tokens that expire.
- The rate limits themselves. The key to partition by is here, the numbers are the application's.
- SQLite, which stays refused by name.

## Decisions

- [ADR-0269](../docs/decisions/0269-a-device-is-a-row-paired-in-the-callers-unit-of-work.md): the device row, one store in
  place of two seams, the token, the repeatable pairing.
- [ADR-0268](../docs/decisions/0268-the-server-ends-a-connection-with-a-reason-and-a-deadline.md): ending a connection as
  `Revoked`.
- [ADR-0262](../docs/decisions/0262-device-keys-are-encrypted-at-rest.md): how device keys rest, unchanged.
