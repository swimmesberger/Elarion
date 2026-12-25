---
type: Architecture Decision Record
title: "ADR-0269: A device is a row, paired in the caller's unit of work"
description: "Elarion keeps a row per device with a kind, a name and a state, behind one contract that writes in the caller's unit of work; the device brings its own token and may repeat the pairing; the server stores a hash, so the token signs in on every endpoint; HMAC keys stay for connections without TLS; a known chip is refused unless the operator said to adopt it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T15:00:00Z }
status: stable
---
# ADR-0269: A device is a row, paired in the caller's unit of work

- Status: Accepted
- Date: 2026-12-25
- Related: [spec 0111](../../specs/0111-device-identity.md), [Devices](../devices.md),
  [ADR-0262](0262-device-keys-are-encrypted-at-rest.md)
- Amends: [ADR-0054](0054-device-identity-and-provisioning.md): its non-goal of a device inventory, its two store seams and
  its rule that every call commits on its own

## Context

ADR-0054 owns the chain from a pairing code to a principal and leaves the device itself to the application. A consuming
application with ESP32 devices built its own instead, for four reasons that are not its own: the credential works only
inside a socket, while its devices also upload and download; the code, the key and the application's data commit in three
steps; a lost answer costs a person with a new code; and nothing knows whether a device is blocked.

The split into `IDeviceKeyStore` and `IPairingCodeStore` is what makes pairing two commits: no transaction spans two
seams that each open a session of their own.

## Decision

1. **A device is a row** of `Elarion.Devices.PostgreSql`, with a kind, a name and a state, and it exists before it is
   paired. The application keys its own tables by the device's id from the first moment.
2. **One contract, `IDevices`, in the caller's unit of work.** It writes on the catalog session, which on one database is the
   request's own. Under a store per tenant there is no common transaction; each call commits by itself, and point 3 makes
   the repeat safe.
3. **The device makes its token and may repeat the pairing.** The same code with the same token gets the same answer until
   the code would have expired. Nothing secret has to be kept for that: the server compares hashes.
4. **The token is a bearer credential, `{deviceId}.{secret}`, stored as its SHA-256.** The secret has 256 random bits, so a
   fast hash is enough, as for app passwords. The id in front finds the row by its key.
5. **HMAC keys stay, for connections without TLS**, and the host switches them on. Only they need an `IColumnProtector`.
6. **A hardware id is a claim, not a proof.** A chip known from another device is refused, and the operator is told which
   device it is. Only a code issued for that purpose adopts it.
7. **The application's handler pairs.** Elarion maps no endpoint of its own here: the handler is where the application's
   data joins the transaction and where its limits apply.

## Consequences

- `IDevicePairingService`, `IDeviceKeyStore` and `IPairingCodeStore` go. A store of an application's own implements
  `IDevices` as a whole, and `IDeviceCredentials`, which checks a credential.
- A bearer token crosses the wire with each request, where HMAC never sends the key. TLS is therefore required, and a proxy
  that logs headers sees it. In exchange a copy of the database signs in as nobody, which ADR-0262 needs a key ring for.
- Each request of a device costs one statement by primary key. There is no cache, so that a block holds at once.
- A device that chooses a bad token weakens itself. Elarion checks the length and cannot check the randomness; an ESP32's
  generator is a true one while its radio is on, which it is when it pairs.

## Rejected alternatives

- **An app password of a service account per device.** The scheme exists. But an account is something a person names and
  gives roles, an app password names permissions one by one, neither has a pairing code or a hardware id, and a list of
  service accounts with 500 valves in it helps nobody.
- **The form of an app password for the token**, with a prefix and a checksum (ADR-0267). A device makes its own token, and
  firmware is no place for a checksum rule. Without the id in front, importing an existing fleet would need new firmware.
- **The server makes the secret and keeps the answer for a repeat.** It would have to store the secret, if only for
  minutes.
- **A domain event that lets the application join the pairing.** Needed only if Elarion owned the endpoint; the handler is
  simpler. Slice 3, which brings operations, may add it.
- **A certificate or a public key per device.** Stronger, and it needs a certificate authority, or a signature per request
  that every upload library would have to learn. It can become a third credential later.
- **Taking a known chip over by default.** Whoever holds any valid code and knows a hardware id, which is printed on the
  module, could take over that device.
