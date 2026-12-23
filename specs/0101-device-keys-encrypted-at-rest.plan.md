---
type: Plan
title: "Plan 0101: device keys encrypted at rest"
description: "The changes to Elarion.Devices.PostgreSql that build spec 0101: the columns, the store, the start step and the refusal, the test for each requirement, and the pages that change with the code."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T20:00:00Z }
status: draft
---
# Plan 0101: device keys encrypted at rest

The plan for [spec 0101](0101-device-keys-encrypted-at-rest.md). The decisions and the rejected alternatives are in
[ADR-0262](../docs/decisions/0262-device-keys-are-encrypted-at-rest.md). It needs nothing of
[spec 0100](0100-the-key-ring-in-the-database.md) and can be built before or after it.

## What changes

All in `src/Elarion.Devices.PostgreSql`, unless it says otherwise. No new package reference:
`Elarion.Abstractions.Protection` arrives through `Elarion.Sql`.

- **Migration, version 2** of the stream `Elarion.Devices`:

  ```sql
  ALTER TABLE elarion_device_keys ALTER COLUMN key DROP NOT NULL;
  ALTER TABLE elarion_device_keys ADD COLUMN protected_key text;
  ALTER TABLE elarion_device_keys ADD CONSTRAINT "CK_elarion_device_keys_key"
      CHECK (key IS NOT NULL OR protected_key IS NOT NULL);
  ```

  An older node's `INSERT … ON CONFLICT DO UPDATE SET key = …` keeps working against it.
- **`DeviceKeyRow`**: `Key` becomes `byte[]?`, new `string? ProtectedKey`. It is the text and not a `ProtectedValue`: the
  mapper refuses to read a damaged one, and one such row would end the start step for all the others (FR-014).
- **`DeviceKeyCipher`**: protect, open and rewrite a row, shared by the store and the start step.
- **`PostgreSqlDeviceKeyStore`** takes the `IColumnProtector`.
  - Purpose: `elarion.devices.key/<device id>`. Plaintext: the key as Base64.
  - `PutAsync` writes `protected_key` and sets `key = NULL`, in both branches of the upsert.
  - `GetKeyAsync`: `key` if it is set, else the opened `protected_key`. No row: open a decoy, then answer `null`. The decoy
    is a random key of `DeviceProvisioningOptions.KeySizeBytes`, protected once per process; its purpose is as long as a
    usual one.
  - If the value was in the clear or asks to be protected again, rewrite it with a statement that compares both columns
    with what was read (`IS NOT DISTINCT FROM`). A failed rewrite is logged and does not fail the check.
- **`DeviceKeyProtectionStart : IHostedService`**, registered by `AddElarionPostgreSqlDeviceIdentity`: reads the table in
  pages by `device_id`, one transaction per page, and rewrites in the same way. It is bounded to 30 seconds and logs what
  it did; apart from a missing protector nothing in it fails the start, as in `SettingsReprotectionHostedService`. What
  it does not reach is converted on read or at the next start. It relies on the documented order, migrations registered
  first; a missing table is logged.
- **Refusal**: the start step fails the start without a protector, and the store cannot be constructed without one. For a
  composed host, a new `PostgreSqlDevicesPackageDefaults` adds a `CheckAtStart`, so that the sentence
  stands with the host's other gaps. It checks only when the registered `IDeviceKeyStore` is this package's:

  ```text
  Device keys are stored encrypted, and no IColumnProtector is registered: reference Elarion.DataProtection and call AddElarionColumnProtection(), or register an IColumnProtector.
  ```

- **`Elarion.Devices`**: only the documentation of `IDeviceKeyStore` changes ("raw symmetric bytes" is what the contract
  hands out, not what a store keeps).

## Tests

In `tests/Elarion.Tests/Devices`, on the PostgreSQL container and in both kinds of host (`StoreHost`) the store tests use
today.

| Requirement | Test |
| --- | --- |
| FR-001, SC-001 | after pairing, after a rotation and after the conversion, no column holds the key, its hexadecimal or its Base64 form |
| FR-002 | the value of one row copied to another device throws |
| FR-003 | a protector of the test's own is used, and its scheme is what is stored |
| FR-004 | no protector: a composed host names the gap, a plain host fails to start, rows unchanged; also in Development |
| FR-005 | the key-ring refusals appear for a host that called `AddElarionColumnProtection()` only for its devices |
| FR-006 | the existing tests of the chain, unchanged but for the registered protector |
| FR-007 | a counting protector: an unknown id opens exactly one value, as a known one does |
| FR-008 | a store on another key ring throws `ColumnProtectionException`; the message contains neither the key nor the value |
| FR-009, FR-015 | rows written by version 1 of the stream, migrated and started: every device verifies, `key` is empty, one log line |
| FR-010, FR-011 | the upsert of the older version, as literal SQL, on a new and on a converted row: the new key verifies, then is encrypted |
| FR-012 | revoke all keys, make a new one, start: every value opens and no longer asks to be protected again |
| FR-013 | a pairing between the read and the rewrite; two start steps at once |
| FR-014 | one damaged row among good ones, and a foreign key ring: the host starts, the error names the number, rows unchanged |
| SC-002 | 10,000 rows, with a generous limit in the test and the measured time in the pull request |
| SC-003 | the measurement in the ADR, repeated in `Elarion.Benchmarks` |

The migration test also runs version 2 over the tables an EF Core model created, as
`TheTablesAnEfCoreModelCreated_AreTakenOver_WithTheirRows` does for version 1.

## Pages that change with the code

- [`capabilities/devices.mdx`](../docs/capabilities/devices.mdx): the wiring gets the protector; the "documented trade-off"
  at the end becomes what is protected, what a lost key ring means, the rollout, and old backups.
- [`capabilities/protected-columns.mdx`](../docs/capabilities/protected-columns.mdx) and
  `one-postgresql.mdx` (once that page is published): device keys join the list of what the key ring opens.
- [`capabilities/hosting.mdx`](../docs/capabilities/hosting.mdx) (the refusal) and
  [`reference/packages.mdx`](../docs/reference/packages.mdx).
- `CHANGELOG.md` as a breaking change, with the line to add and the note on rolling deployments; the `elarion` skill's
  section on devices.

## Validation

`make check`, the baseline of `CONTRIBUTING.md`, the website's build and link check.
