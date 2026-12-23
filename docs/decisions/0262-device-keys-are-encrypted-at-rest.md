---
type: Architecture Decision Record
title: "ADR-0262: Device keys are encrypted at rest"
description: "The PostgreSQL device key store keeps each device's HMAC key as a protected value, through the host's IColumnProtector and bound to the device id; a host without a protector does not start; keys stored in the clear are encrypted at start and when they are read, without pairing a device again; an unknown device id costs the same decryption as a known one. An unprotected fallback, a conversion inside the migration, a switch for the rollout and a protocol in which the server holds no usable key rejected."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T20:00:00Z }
status: stable
---
# ADR-0262: Device keys are encrypted at rest

- Status: Accepted (implemented 2026-12-23)
- Date: 2026-12-23
- Amends: [ADR-0054](0054-device-identity-and-provisioning.md), which stores a device's key as raw bytes and documents
  that as a trade-off. The key stays symmetric and the server still computes the MAC; what changes is how the durable
  store keeps it.
- Related: [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md) (protected values and
  `IColumnProtector`), [ADR-0227](0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md) (where the key ring
  may rest), [ADR-0261](0261-the-key-ring-lives-in-the-database-under-one-master-key.md) (proposed: the key ring in the
  database), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md),
  [spec 0101](../../specs/0101-device-keys-encrypted-at-rest.md)

## Context

`elarion_device_keys` holds the HMAC key of every paired device in the clear. Whoever reads the table, a backup, a replica
or a dump can sign in as every device. ADR-0054 accepted that because the server has to compute the same MAC as the
device, so a hash, as used for app passwords and pairing codes, is not enough.

The server needs the key, but the database does not. Since then the framework has gained a way to keep a secret in a
row: a protected value, encrypted with a key that rests elsewhere. The VAPID private key, secret settings and protected
columns use the same idea. Device keys are the one secret of a framework store that a dump still gives away.

Measured with the shipped `DataProtectionColumnProtector` and `HmacChallengeVerifier` in a scratch program (.NET 11, Apple
silicon, keys in memory, no database):

| | Time | Allocated |
| --- | --- | --- |
| Verify a response, key in the clear | 0.6 µs | 0.9 KB |
| Verify a response, key as a protected value | 2.4 µs | 2.4 KB |
| Verify a response for an unknown device id, nothing to decrypt | 0.4 µs | 0.1 KB |
| Encrypt a key | 6.3 µs | |

A protected value of a 32-byte key takes 189 characters. A value of one device did not open for another. After all keys of
the key ring were revoked, a value still opened and asked to be protected again.

## Decision

1. **The store keeps the key as a protected value.** `PostgreSqlDeviceKeyStore` encrypts on write and decrypts on read,
   through the `IColumnProtector` the host registered. The purpose names the store and the device id, so a value copied
   onto another device's row does not open. `IDeviceKeyStore`, the verifier, pairing and the devices do not change.
2. **The package depends on the contract, not on Data Protection.** The host references `Elarion.DataProtection` and
   calls `AddElarionColumnProtection()`, or registers a protector of its own. Without one it **does not start**, in
   Development too, with a sentence that names both. There is no unprotected fallback, as for the VAPID key and secret
   settings.
3. **The rules for the key ring stay where they are.** A host composed with `AddElarion` that protects with Data
   Protection is refused outside Development when its key ring is not persisted, or rests off the file system in the
   clear (ADR-0206, ADR-0227). That check already covers a protector the host registered itself.
4. **Keys in the clear are encrypted without pairing again.** A migration adds the column `protected_key` and lets the
   old column `key` be empty. After the migrations, a start step encrypts every key still in the clear and empties the
   old column. Reading such a row does the same, so a key an older node writes during a rollout is encrypted as soon as
   its device connects, or at the next start.
5. **If a row holds both, the key in the clear is the newer one.** The new version always empties `key` when it writes.
   Only an older node leaves both, when it stores a new key for a device that was already converted.
6. **A value under a retired or revoked key of the key ring is encrypted again** by the same step and the same read.
   Every rewrite applies only if the row is still the one that was read, so a new key from a pairing always wins.
7. **An unknown device id costs a decryption too.** The store decrypts a decoy, so timing still does not tell which ids
   exist, as `HmacChallengeVerifier` promises.
8. **A key that does not open is an error, not an unknown device.** The store throws, the connection is refused, and the
   start step logs how many keys do not open. Answering "unknown" would invite an application to pair the device
   again and hide that the key ring is wrong. A failed start step does not stop the host: a single damaged row must
   not keep every other device offline.

## Consequences

- A dump, a backup or a replica taken after the conversion no longer contains a usable device key, as long as the key
  ring rests elsewhere or is encrypted.
- **Older backups still contain the keys in the clear, and those keys still work.** Encrypting changes only the row. A
  host that must assume a backup was read pairs those devices again. The start step says so once, when it converts.
- **Losing the key ring now loses every device.** Before, a dump alone was enough to bring the fleet back; now it takes
  the key ring as well, or each device has to be paired again, possibly by a person standing in front of it. That
  raises the value of ADR-0261, but does not depend on it.
- **Breaking.** A host that stores device keys does not start after the upgrade until it registers a protector. A released
  host, which still has the EF Core stores, adds that line when it moves to `Elarion.Devices.PostgreSql`.
- **During a rolling deployment an older node cannot verify a converted device.** The handshake fails with an exception
  and no wrong device gets in; open connections stay. The device gets in when it reaches a new node. The same holds
  after a rollback to the older version: the keys are not lost, but only the new version reads them.
- Each connection attempt costs about 2 µs more, next to the statement that reads the key. No cache is added.
- After `revoke-keys` (ADR-0261) devices stay paired. If the key ring itself leaked together with a dump, the device keys
  leaked with them, and only pairing again replaces them.
- Whoever can write to the table can still store a key of their own. They could before, and they can insert a pairing code
  just as well, so accepting a key in the clear gives them nothing new.
- The key is Base64 text for a moment, because a protected value holds text. A .NET string cannot be cleared. The key was
  in the process's memory before.

## Rejected alternatives

- **A warning instead of a refusal, with keys in the clear as before.** No break. Rejected: it fails open, and the hosts
  that ignore the warning are the ones the change is for.
- **`Elarion.Devices.PostgreSql` references `Elarion.DataProtection` and registers it.** The upgrade would need no new
  line. Rejected: every device host would carry Data Protection, also one with a vault, and a framework store would pick
  a provider the host did not name. Revisable: it changes one line and no stored value.
- **`ISettingValueProtector`, as the VAPID store uses.** Rejected: it brings the settings subsystem to a host that may
  have none. `IColumnProtector` is in `Elarion.Abstractions` and carries its scheme in the value.
- **Converting inside the migration.** One place, once. Rejected: a migration would need the key ring, which under
  ADR-0261 is itself in a table the same run creates; and a key an older node writes after the migration would stay in
  the clear.
- **Two releases: write both columns first, empty the old one later.** Older nodes and a rollback would keep working.
  Rejected: the keys would stay in the clear for a whole release, and the second step would rest on every host taking
  the releases in order. A switch that delays the conversion was rejected for the same reason: a switch that fails open
  stays on.
- **Pairing every device again.** Clean, and it also replaces the keys in old backups. Rejected as the way to upgrade:
  somebody may have to visit each device. It stays the answer to a leak.
- **A protocol in which the server stores nothing usable.** With a public key per device, or a stored verifier in the
  manner of SCRAM, a dump would give nothing away, whatever happens to the key ring. This is the stronger design.
  Rejected here because every device would need new firmware. If a second scheme is added, it should be this one.
- **Deriving each device's key from one secret and the device id.** Nothing to store. Rejected: replacing the secret would
  replace every device's key at once, and pairing one device again would need a stored counter anyway.
- **Hashing the key.** Rejected: with plain HMAC the server needs the key itself.
- **`pgcrypto`.** Rejected: the key would travel to the server it must stay away from, and extensions are optional
  (ADR-0056).
