---
type: Specification
title: "Spec 0101: device keys encrypted at rest"
description: "The keys of paired devices rest encrypted in the database, so a dump signs nobody in; an existing fleet is converted without pairing a device again; a host that cannot encrypt them does not start; a key that does not open is reported, not mistaken for an unknown device."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T20:00:00Z }
status: stable
---
# Spec 0101: device keys encrypted at rest

## Intent

Every paired device has a [device key](../GLOSSARY.md), and the database holds all of them in the clear. Somebody who gets
hold of one backup can sign in as every device of the installation, and nobody notices.

After this feature the database holds each key encrypted, under a key that rests elsewhere. A backup alone signs nobody
in. Devices notice nothing: they keep their keys, and nobody has to visit them.

The design and the rejected alternatives are in
[ADR-0262](../docs/decisions/0262-device-keys-are-encrypted-at-rest.md).

## User scenarios

### Somebody reads a backup (P1)

- **Given** an installation with paired devices,
  **when** somebody reads a dump of its database without the key ring,
  **then** they find no device key with which a sign-in succeeds.
- **Given** write access to the table,
  **when** the stored key of one device is copied to another device,
  **then** no sign-in as the other device succeeds.

### A team upgrades an installation with paired devices (P1)

- **Given** devices paired with the version before, and a host that can encrypt,
  **when** the new version starts,
  **then** every device signs in with the key it has, and the database holds no key in the clear any more.
- **Given** the same database and a host that registered nothing to encrypt with,
  **when** the new version starts,
  **then** it refuses to start and says what to add, and the stored keys are unchanged.
- **Given** two nodes, one still on the version before,
  **when** a device is paired through the older node after the newer one converted the keys,
  **then** the device signs in at the newer node, and its key is encrypted from then on.
- **Given** the conversion found keys in the clear,
  **when** the operator reads the log,
  **then** it says how many were encrypted, and that older backups still contain them.

### An operator starts with the wrong key ring (P1)

- **Given** encrypted device keys and a key ring that does not open them,
  **when** the host starts,
  **then** the log says as an error how many keys do not open, and the stored keys are unchanged.
- **Given** that host,
  **when** a device tries to sign in,
  **then** it is refused, and the application gets an error and not the answer for an unknown device.
- **Given** the right key ring again,
  **when** the host starts,
  **then** every device signs in without being paired again.

### An operator revokes the keys of the key ring (P2)

- **Given** paired devices,
  **when** all keys of the key ring are revoked, a new one is made and the host starts again,
  **then** every device still signs in, and every stored device key is encrypted under the new key.

## Requirements

### Storage

- **FR-001**: The durable store MUST NOT write a device key to the database in the clear.
- **FR-002**: A stored key MUST open only for the device it was stored for.
- **FR-003**: The host MUST be able to choose what encrypts the keys, in the same way as for protected columns.
- **FR-004**: A host that uses the durable store and registered nothing to encrypt with MUST refuse to start, in every
  environment, and MUST say what to add.
- **FR-005**: Outside Development, the rules that hold for the key ring of protected columns MUST hold for a host composed
  with `AddElarion` that encrypts device keys with it.

### Devices and applications

- **FR-006**: Pairing, the sign-in protocol, and the contracts an application uses for them MUST NOT change. A paired device
  MUST NOT need a new key or new firmware.
- **FR-007**: The time a check takes MUST NOT tell whether a device id exists.
- **FR-008**: When a stored key does not open, the check MUST NOT succeed, and the application MUST get an error that differs
  from "unknown device". The error MUST NOT contain the key or its stored form.

### Existing keys

- **FR-009**: Every key in the clear MUST be encrypted when the host starts, after its migrations, without an action of the
  operator.
- **FR-010**: A key in the clear that appears later MUST still open, and MUST be encrypted when it is read or at the next
  start.
- **FR-011**: When a row holds a key in the clear beside an encrypted one, the one in the clear MUST be used.
- **FR-012**: A key encrypted under a retired or revoked key of the key ring MUST be encrypted again under the current one,
  at start or when it is read.
- **FR-013**: Encrypting a stored key again MUST NOT overwrite a key that was stored in the meantime, on any node.
- **FR-014**: If the conversion fails, or some keys do not open, the host MUST start, MUST log an error with the number of
  keys that do not open, and MUST leave those rows unchanged.
- **FR-015**: When keys in the clear were converted, the host MUST log how many, and that older backups still contain them.

## Success criteria

- **SC-001**: After the first start of the new version, a search of the dump for the raw, hexadecimal and Base64 form of
  every device key finds nothing.
- **SC-002**: A fleet of 10,000 devices is converted in less than 30 seconds on one node, and no device is paired again.
- **SC-003**: Checking a response takes at most 10 µs more than before, without the database.

## Out of scope

- Replacing keys that an older backup already exposed. The operator pairs those devices again.
- A sign-in protocol in which the server stores no usable key.
- Older nodes that check devices the new version already converted, and a return to the older version.
- The in-memory store, and stores an application wrote itself.
- Where the key ring rests ([spec 0100](0100-the-key-ring-in-the-database.md)).

## Decisions

Confirmed with the approval of this spec on 2026-12-23. Each has its reasons in the ADR.

- A host without something to encrypt with does not start, also in Development. This breaks released hosts until they add
  the registration.
- The conversion runs at once and not over two releases, so older nodes refuse converted devices during a rollout.
- A key that does not open does not stop the host.
