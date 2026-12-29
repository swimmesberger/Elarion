---
type: Plan
title: "Plan 0100: the key ring in the database"
description: "The package, the types, the table, the encrypted form, the start sequence and the commands that build spec 0100, the order to build them in, the test for each requirement, and the pages that change with the code."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T18:00:00Z }
status: stable
---
# Plan 0100: the key ring in the database

The plan for [spec 0100](0100-the-key-ring-in-the-database.md). The decisions and the rejected alternatives are in
[ADR-0261](../docs/decisions/0261-the-key-ring-lives-in-the-database-under-one-master-key.md). The names
are those of the code.

## Package

`src/Elarion.DataProtection.PostgreSql`, trimmable and AOT-compatible. References: `Elarion`, `Elarion.Sql`,
`Elarion.Migrations`, `Microsoft.AspNetCore.DataProtection` (already
pinned). It references neither `Elarion.DataProtection` nor `Elarion.Settings.DataProtection`, and they do not reference it:
all three meet in ASP.NET Core's `KeyManagementOptions`.

| Type | Visibility | Does |
| --- | --- | --- |
| `KeyRingOptions` | public | `MasterKey`, `PreviousMasterKey`; section `Elarion:KeyRing`, configuration wins over code. No timeout of its own: the connection string's applies |
| `KeyRingServiceCollectionExtensions.AddElarionPostgreSqlKeyRing(configuration, configure)` | public | the registration without `AddElarion`; a second call adds nothing |
| `DataProtectionPostgreSqlPackageDefaults` | public (`IElarionPackageDefaults`) | registers on `UsePostgreSql`, does nothing on `UseInMemory`, adds the refusal on SQLite with a master key |
| `MasterKey`, `MasterKeys` | internal | parse, checksum, generate, derive; `ToString` gives the id; the current and the previous one |
| `KeyRingCipher` | internal | version 1 of the encrypted form |
| `SqlKeyRingStore` | internal | the statements, on a catalog session of its own |
| `OpenedKeyRing` | internal | the rows opened with the master keys of a host, and the sentence it refuses them with; the commands use it too |
| `SqlKeyRingRepository : IXmlRepository` | internal | the synchronous side, the refusal, the takeover, the rule for the first key |
| `HandledByTheStoreEncryptor : IXmlEncryptor` | internal | hands the element back with `NullXmlDecryptor`; see "Start check" |
| `KeyManagementSetup`, `KeyRingApplicationName`, `KeyRingConfiguration` | internal | put the store into Data Protection's options, name a host that sets no name, and check the configuration at start |
| `KeyRingStart : IHostedService` | internal | loads the key ring after the migrations |
| `KeyRingMigrations` | internal | the stream |
| `KeyRingCommands` | internal (`IElarionCommand`) | the four commands |

## Table

Stream `Elarion.DataProtection`, `MigrationStore.Catalog`, history table `elarion_data_protection_schema_history`:

```sql
CREATE TABLE elarion_key_ring (
  name             text        NOT NULL,  -- key-<guid>, revocation-<guid>, revocation-<date>
  master_key_id    text        NOT NULL,  -- 16 hexadecimal digits
  application_name text        NOT NULL,
  payload          bytea       NOT NULL,
  stored_at        timestamptz NOT NULL,
  PRIMARY KEY (name, master_key_id)
);
```

- `name` is derived from the element itself, not from the friendly name Data Protection passes, so the same element
  taken over twice has the same name. A mass revocation is named by its date.
- All rows have the same `application_name`. A row with another one is a refusal, not a second key ring.
- Insert with `ON CONFLICT DO NOTHING`; nothing is ever updated.

## Encrypted form, version 1

- Master key text: `elmk1_` + Base64Url(32 random bytes ‖ first 4 bytes of their SHA-256). 54 characters.
- `HKDF.DeriveKey(SHA256, key, 32, salt: none, info)` with info `Elarion.DataProtection key ring v1 encryption`; the id is 8
  bytes with info `Elarion.DataProtection key ring v1 id`, written in hexadecimal.
- Payload: `0x01 ‖ nonce (12) ‖ ciphertext ‖ tag (16)`. The plaintext is the element as UTF-8 without formatting.
- Authenticated data: the version byte, then name, master key id and application name, each as UTF-8 with its length as
  a 4-byte big-endian number in front.
- Random nonces are safe here: a master key encrypts a handful of entries a year, far below the 2³² limit.
- Clear derived keys and plaintext buffers after use where .NET allows it. The `XElement` Data Protection gets cannot be
  cleared.

## Repository

`GetAllElements`:

1. Read all rows on a new scope's `ISqlCatalogDatabase.OpenSessionAsync`, inside `OwnFlow`, on the thread pool; block on
   the task. A missing table becomes an exception that names the migration step.
2. Group by name. Open every copy under a master key the host holds. If a group has none, or one of them does not open, throw
   `KeyRingException` with the names and ids: a damaged copy shows while the other one is still there. Check the application
   name.
3. Take over: if a source repository was captured, read it, decrypt each entry that has `encryptedSecret` through
   `IActivator` and its `IXmlDecryptor`, and insert those without a row.
4. If a previous master key is set, insert the missing copies under the current one. The previous one gets the copies it
   lacks as well, so that a rollback works.
5. Remember the names seen and the time, for the rule in `StoreElement`.

`StoreElement`: one transaction with a transaction-scoped advisory lock (a new entry in `AdvisoryLockKey.Scopes`).

- Read the rows again. If one does not open, throw and store nothing.
- If the element is a key, this node read the ring less than 30 seconds ago, and a key is there now that was not there then,
  is not revoked and covers the time the new one is for, store nothing. Data Protection reads again and takes that key.
  `revoke-keys` needs no exception: its process has not read the ring, and every key before it is revoked.
- Otherwise insert one copy per master key held.

## Options and start

- `PostConfigure<KeyManagementOptions>` captures an `XmlRepository` and `XmlEncryptor` already set as the source, then
  sets the package's own. It must run after `KeyManagementOptionsPostSetup`, which handles
  `ReadOnlyDataProtectionKeyDirectory`; a test holds the order.
- The fixed application name comes from an `IApplicationDiscriminator` in place of Data Protection's own, so a host that names
  itself after its content root, as FR-028 tells it to, is told from one that sets no name. With a source that has entries the
  database lacks, the fixed name is the refusal of FR-028.
- In Development without a master key, none of this is done; the start step only looks whether the table has rows.
- `CheckAtStart` (no infrastructure): form of the master keys, master key missing without another place, previous equal to current, SQLite.
  Whether the database holds a key ring of a host that names another place is checked after the migrations.
- **Start check of the pair**: repository and encryptor in the final options are both the package's. If a host's later
  `PostConfigure` replaced one, refuse. `KeyRingRest` (ADR-0227) sees a repository with an encryptor and passes; its rule
  is unchanged.
- The hosted step runs after the migrations when they are registered first, as the documentation asks. When they are
  registered later, it finds no table and runs them itself, so the key ring is ready before the host takes requests. It
  calls `IKeyManager.GetAllKeys`, then protects an empty value so that the first key exists. The repository logs a warning when it
  makes the first key of a database.
- Data Protection's own hosted service may run earlier. It fails, logs at information level and does not cache; the hosted
  step loads the ring afterwards. A test holds that nothing is written in between.

## Commands

Group `key-ring`, in the pattern of `src/Elarion.Jobs/Commands/JobCommands.cs`. Exit codes: 0 done or opens, 1 does not
open or refused, 2 could not be run.

- `new-master-key [--output <file>]`. `Console.IsOutputRedirected` decides; a file is opened with `FileMode.CreateNew` and
  `UnixCreateMode` 0600. The hint to store it goes to standard error. It must run while `KeyRingOptions` is empty, so
  nothing in the registration may validate.
- `check [--json]`. Reads only: no takeover, no copies, no key. Also reports copies under other master keys.
- `retire-master-key`. In one transaction under the lock: every name must have a copy that opens with the current master
  key, then delete the others.
- `revoke-keys [--force]`. `IKeyManager.RevokeAllKeys` and `CreateNewKey`.

## Order of work

Each step is one reviewable commit or pull request, green by itself.

1. `MasterKey` and `KeyRingCipher` with known-answer tests.
2. Stream, store, repository, registration, start step, refusals. After this the restore scenario passes.
3. Takeover and application name.
4. Previous master key.
5. Commands.
6. Pages, changelog, skill. No sample: none of them encrypts anything, so a master key there would protect nothing.
   `tests/Elarion.AotHost` uses the package.

## Tests

PostgreSQL runs in the container the other store tests use. "Two nodes" are two service providers on one database.

| Requirement | Test |
| --- | --- |
| FR-001, FR-002 | a composed host and a host without `AddElarion`, both without EF Core, protect and read |
| FR-003 | with a store per tenant, the table is in the catalog and in no tenant's database |
| FR-004 | protect for the first time inside a unit of work that rolls back; the key is still there |
| FR-005 | two nodes behind a barrier on an empty database, repeated: one row, each reads the other's value |
| FR-006, FR-007 | hosted services in both orders; no migrations; `ApplyOnStartup` off: exception, no key, message |
| FR-008 | no stored column contains the element, its key id excepted, in the clear |
| FR-009 | a flipped byte, a renamed row, a row from another application, a key in the clear: refused |
| FR-010, FR-011 | known-answer vectors for id and payload; a payload with version 2 is refused with its message |
| FR-012 | a payload stored as a literal in the test opens; `Elarion.AotHost`, published with NativeAOT in CI, writes one and another process of it reads it |
| FR-013 | every wrong form with its message: empty, password, Base64 of 32 bytes, one character lost, one changed |
| FR-014, FR-015, FR-016 | host start per environment; rows compared byte for byte before and after; the same while running |
| FR-017 | Development, with and without a master key, on an empty and on a filled table |
| FR-018 | the fixture searches every log line down to debug of every node, every refusal with its causes and the output of every command for the master keys and for a decrypted entry; a `MasterKey` prints as its id |
| FR-019, FR-020 | each node has another content root, and SC-001 restores into another directory; another application name is refused with the line to add |
| FR-021 to FR-023 | the change on two nodes step by step, with a new key made by each side in between |
| FR-024 | retire with and without a missing copy |
| FR-025 | after `revoke-keys` a cookie payload fails, a secret setting still reads, `--force` is demanded |
| FR-026 to FR-029 | sources: a directory, EF Core with a certificate, a read-only directory; an entry without its certificate; two nodes at once; the source unchanged |
| FR-030, FR-031 | commands with redirected output, `--output` on a new and an existing file, file mode, each exit code |
| FR-032 | SQLite in each environment |
| SC-001 | `pg_dump` and `pg_restore` into a second database, second host in another directory: setting, column, VAPID key, cookie |
| SC-002 to SC-005 | the tests of FR-015 and FR-016, FR-021 to FR-023, FR-026, and FR-012 |

Three behaviors of Data Protection carry the design and are not promised by its documentation: a repository that throws
leads to no new key, the ring is read again after a store, and a failed start-up load is not cached. Each gets a test of
its own that names it, so that an update of the package that changes one fails there.

## Pages that change with the code

- [`capabilities/protected-columns.mdx`](../docs/capabilities/protected-columns.mdx): "Where the key ring rests" names this
  as the default, then the vault and the file system.
- A new page `capabilities/key-ring.mdx`: set up, restore, change the master key, a leaked key, moving in, limits.
- [`concepts/settings.mdx`](../docs/concepts/settings.mdx) ("Secrets"),
  [`capabilities/web-push.mdx`](../docs/capabilities/web-push.mdx),
  [`capabilities/tenant-stores.mdx`](../docs/capabilities/tenant-stores.mdx) (the catalog holds the key ring),
  [`concepts/auditing.mdx`](../docs/concepts/auditing.mdx) (the sealing key stays outside).
- [`capabilities/hosting.mdx`](../docs/capabilities/hosting.mdx) (refusals),
  [`capabilities/migrations.mdx`](../docs/capabilities/migrations.mdx) (the stream),
  [`reference/commands.mdx`](../docs/reference/commands.mdx),
  [`reference/packages.mdx`](../docs/reference/packages.mdx),
  the configuration reference.
- `CHANGELOG.md`, the `elarion` skill, "Framework store" in `GLOSSARY.md`, the package list in `Elarion.slnx`.

## Validation

`make check`, the baseline of `CONTRIBUTING.md`, the website's build and link check. No benchmark: Data Protection keeps
the key ring in memory, and nothing here is on the path of a request.
