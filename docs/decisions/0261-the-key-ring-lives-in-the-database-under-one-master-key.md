---
type: Architecture Decision Record
title: "ADR-0261: The key ring lives in the database, under one master key"
description: "Elarion.DataProtection.PostgreSql keeps the Data Protection key ring in the application's PostgreSQL, every entry encrypted as a whole with AES-256-GCM under a key derived from one generated master key that stays outside; an entry that does not open refuses the host instead of making a new key ring; a new master key is a second encrypted copy beside the old one, so nodes change over one by one; the key ring a host configured before is taken over. An IXmlEncryptor of our own, re-encrypting in place, a password as master key, a ring key between the two and deriving every other secret from the master key rejected."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T18:00:00Z }
status: stable
---
# ADR-0261: The key ring lives in the database, under one master key

- Status: Accepted (implemented 2026-12-27)
- Date: 2026-12-23
- Amends: [ADR-0227](0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md), which left an encryptor of
  Elarion's own, keyed from a configured secret, for later. This is it, in another shape: the store encrypts, not an
  `IXmlEncryptor`. The rules of ADR-0227 (decisions 1 to 4) stay as they are, for every other place a key ring rests.
- Amended by: [ADR-0306](0306-a-reference-makes-a-default-available-and-a-use-registers-it.md) (point 7: the master key moves the key
  ring, not the reference alone; a host without one that names another place keeps its key ring there)
- Related: [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (framework stores on the SQL
  session), [ADR-0160](0160-a-store-per-tenant-on-the-sql-tier.md) (catalog and tenant stores),
  [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md) and
  [ADR-0230](0230-secret-settings-need-the-key-ring-protected-columns-need.md) (what the key ring protects, and the
  checks at start), [ADR-0226](0226-postgresql-first-sqlite-second.md) (PostgreSQL first),
  [ADR-0229](0229-a-sealed-audit-trail.md) (the other secret a host may have to keep),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (package defaults),
  [spec 0100](../../specs/0100-the-key-ring-in-the-database.md)

## Context

Elarion's premise is one PostgreSQL, and a dump of it as the backup. Secret settings, protected columns and the Web Push
key pair break that: they are encrypted with the ASP.NET Core Data Protection key ring, which usually rests on a file
system. Whoever restores the dump without those files has lost every secret in it.

A dump that decrypts itself protects nothing, so one secret has to stay outside. The goal is exactly one, that does not
change by itself, so that a person saves it once in a password manager.

Data Protection offers this today with `PersistKeysToDbContext<T>()` and `ProtectKeysWithCertificate(…)`. It takes an EF
Core context that exists for the keys alone, and a certificate somebody creates, stores and renews.

### What Data Protection does

The design rests on the behavior of `Microsoft.AspNetCore.DataProtection` 11.0.0, read in the shipped assembly and, where
the table says so, run against it in a scratch application, under the JIT and published with NativeAOT.

| Question | Answer | Checked |
| --- | --- | --- |
| What happens when no stored key can be decrypted? | It retries for about two seconds, logs one warning, **writes a new key** and goes on. Old payloads then fail one by one, at their use. | run: the repository held 1 key before, 2 after, and `Protect` threw nothing |
| Does its own start-up service stop the host? | No. It catches the failure and logs it at information level. | run |
| What if the repository throws while it is read? | `Protect` and `Unprotect` throw, and **no key is written**, whichever code asked first. | run |
| Is a key in the repository that is not encrypted refused when an encryptor is configured? | No. A key somebody else wrote there in the clear is used, and as the newest one becomes the default key. | run: whoever wrote it decrypted the next payload |
| What does a custom `IXmlEncryptor` store? | The assembly-qualified name of its decryptor type, **with the assembly's version**. Data Protection removes the version from its own type names only. | run: a name with a higher version than the assembly's does not load |
| Does a custom decryptor survive trimming? | Not by itself: it is found by name at run time. | run: under NativeAOT the stored key did not open (`MissingMethodException`) |
| What sees the encryptor? | The secret element alone, without the key's id or dates, so it cannot bind the ciphertext to them. | read |
| Do two nodes agree on the first key? | No. Each makes one. A node that read before the other wrote does not know the other key, and rereads by itself only in its first two minutes, then after up to 24 hours. | read |
| What if a store does not keep a key it was handed? | Data Protection reads the ring again after storing, and takes a usable key it finds there. | run |
| What else is in a payload's purpose? | The application name, and without `SetApplicationName` the **content root path**. | run: the same key ring under another path opened nothing |

The last row matters as much as the keys. A host restored under `/app` that ran under `/srv/app` has the right key ring
and reads nothing.

## Decision

### 1. A package of its own, registered by reference

`Elarion.DataProtection.PostgreSql` keeps the key ring in the application's database. A host composed with `AddElarion`
references the package and sets `Elarion:KeyRing:MasterKey` (as an environment variable `Elarion__KeyRing__MasterKey`).
It writes no line of code: storing the key ring is all the package does, so referencing it is the choice, as with
`Elarion.Caching.PostgreSql`. A host without `AddElarion`, or one that takes the key from a vault in code, calls
`services.AddElarionPostgreSqlKeyRing(configuration, options => …)`. Configuration wins over code, as for jobs, so an
operator changes the key without a release.

### 2. The store is a framework store in the catalog

- One table in a migration stream of its own (ADR-0145), in the **catalog** under a store per tenant: the key ring
  belongs to the application, and it is read before a tenant is known.
- **Never part of a caller's unit of work.** Each access opens a session of its own on the catalog and starts without
  the caller's execution flow. A key that a caller's rollback took back would already have encrypted something.
- **Synchronous over asynchronous.** `IXmlRepository` is synchronous and the SQL session is not, so the store blocks
  on a task of its own. The host loads the key ring while it starts, and Data Protection refreshes it on a background
  thread, so a request does not wait for it.
- **Two nodes, one first key.** A new key is stored under a transaction-scoped advisory lock. If another node stored a
  usable key since this node read the ring, this node's key is not stored; Data Protection reads again and takes the
  other node's key.
- **Start order.** The key ring is loaded after the migrations. Whatever reads it earlier (Data Protection's own
  start-up service does when a host adds authentication before migrations) finds no table, gets an exception and
  changes nothing.

### 3. The store encrypts whole entries

- The store encrypts every element Data Protection hands it, keys and revocations alike, as a whole. No
  `IXmlEncryptor` or `IXmlDecryptor` of Elarion's own is involved, so no type name is stored and there is nothing to
  rename, trim or load in the wrong version.
- **An entry that is not authenticated under a master key the host holds is refused.** Whoever can write the table
  cannot slip in a key they know.
- The master key is 32 random bytes. HKDF-SHA-256 derives two values from it, each under a purpose of its own: the
  AES-256-GCM key, and the **master key id**, 8 bytes that name the master key beside each entry and in messages. The
  id says nothing about the key: both are outputs of a one-way function over 256 random bits.
- The authenticated data is the format version, the entry's name, the master key id and the application name. An
  entry copied under another name, or into the key ring of another application, does not open.
- An encrypted entry starts with a **version byte**. Version 1 fixes the algorithm, the derivation, the nonce (12 random
  bytes), the tag (16 bytes) and the authenticated data. A later format gets the next number and is read beside this
  one. A build that finds a version it does not know refuses to start and says that a newer version wrote it.
- Only .NET's own `HKDF`, `AesGcm`, `RandomNumberGenerator` and `SHA256`, which `Elarion.WebPush` already uses.

### 4. The master key is generated, never chosen

`dotnet run -- key-ring new-master-key` makes it: `elmk1_` and 48 URL-safe characters, which hold the 32 bytes and a
checksum. The host accepts no other form. A password, a short text or the result of another generator is refused with
the command to run, and a key that lost a character on the way out of the password manager is called damaged, not
wrong. The prefix lets secret scanners find it.

### 5. A master key that does not fit refuses the host

- Outside Development, a host without a master key, or with one of the wrong form, refuses to start before it touches
  the database.
- After the migrations, a host opens every entry of the key ring. **If one does not open, it refuses to start**, names the
  ids of the master keys the entry was encrypted with and the ids it holds, and writes nothing.
- The refusal is in the store itself, not only in the start check. Reading a key ring that does not open throws, and
  Data Protection does not make a key when reading throws. It holds for every start order and while the host runs.
- **The application name is recorded with the key ring.** A host that sets none uses a fixed name instead of its content
  root. A host whose name differs from the recorded one refuses to start and says which name to set.
- **Development**: without a master key the package leaves Data Protection's key ring on the machine, as today, and does
  not touch the table. If the database already holds a key ring, a warning says that its secrets cannot be read here.
  With a master key, Development behaves like every other environment.

### 6. A new master key is a second copy

An entry can be stored once per master key. A host may hold two: `Elarion:KeyRing:MasterKey` and
`Elarion:KeyRing:PreviousMasterKey`.

1. Deploy with the new key as `MasterKey` and the old one as `PreviousMasterKey`. The first node that starts adds a copy
   of every entry under the new key and leaves the old copies. New entries are written under both. Nodes that still
   have only the old key go on working.
2. Once every node holds both, deploy without `PreviousMasterKey`. Every entry has a copy under the new key, and from now
   on nothing is written under the old one. A node that still held only the old key would refuse the next new entry.
3. Run `key-ring retire-master-key`. It deletes the copies under every key but the current one, and refuses if an entry
   has no copy under it. Until then the old key still opens the database, and `key-ring check` says so.

Deleting is a command and not a side effect of a start, because only a person knows that the last node on the old key
is gone.

**A leaked master key is a different case.** Whoever has it and one old dump has every key in that dump and can read
every secret in it, for good; a second copy changes nothing about that. The remedy is, in this order: a new master key as
above, `key-ring revoke-keys` (all Data Protection keys are revoked and a new one is made, which ends every sign-in),
a restart of every node, protecting the stored secrets again, and replacing the secrets themselves where they were issued.
The published page says so and does not call the change of the master key a remedy.

### 7. An existing key ring is taken over

The package takes over the key ring the host configured before. While `PersistKeysTo…` is still called, the store reads
that repository too, decrypts what `ProtectKeysWith…` had encrypted, and adds every entry it does not have yet. The host
adds the package, deploys, and removes the old calls in a later release. This is one path for the file system, for
`PersistKeysToDbContext` and for every other repository, and it needs no command and no import format.

- An entry of the old key ring that cannot be decrypted refuses the host, naming it.
- A host that never called `SetApplicationName` is refused once, with the line to add: its payloads carry the old
  content root as their application name, and only that name opens them.

### 8. One secret, and what else a host keeps

| Secret | Where it is today | With this decision |
| --- | --- | --- |
| Data Protection key ring: secret settings, protected columns, Identity's cookies and tokens, antiforgery | outside, or in the database under a certificate | in the database, under the master key |
| VAPID key pair | in the database, encrypted with the key ring; or `WebPushOptions.PrivateKey` in configuration | nothing to do; a configured pair can be imported into the store |
| Audit sealing key (ADR-0229) | outside, needed for as long as the trail holds a seal it signed | stays outside for now, see below |
| Database login | outside | not kept: a new server gets a new one |
| Credentials of other systems (a model endpoint's key, the agent runtime's token, SMTP, an identity provider, Azure storage) | configuration, or a secret setting | cannot be derived, because others issue them. As a secret setting they are in the dump; in configuration they are replaced at their issuer |
| App passwords, API tokens, pairing codes, user passwords | in the database, as hashes | nothing to do |
| Device keys (ADR-0054) | in the database, in the clear | not a secret outside, but every dump exposes them; [ADR-0262](0262-device-keys-are-encrypted-at-rest.md) encrypts them with the key ring |

So a host that does not seal its audit trail has one secret to keep. For one that does, the sealing key could join, but
**not derived from the master key**: seals must verify for years, and the master key must be replaceable at any time. The
better shape is a random sealing key stored as an entry of the key ring, encrypted like the others, which survives a
change of the master key. That is left for a change of its own that amends ADR-0229, and as an option, not the default.
A sealed trail is evidence, and a host may want its key held by somebody else than the operator who restores backups.

**One leaked key then opens everything** the key ring protects. By itself the master key opens nothing: it takes the
database as well, as it took the key files and the database before. What gets worse is that one value in one place is
easier to copy than a directory, and that it is the same for years. What gets better is that the key is no longer in the
backup of the server's disk by accident. Everything added under the master key raises what one leak costs, which is the
second reason to add the sealing key only on request.

### 9. The commands

| Command | Does | Needs |
| --- | --- | --- |
| `key-ring new-master-key` | makes a master key | nothing |
| `key-ring check` | says whether this host opens every entry of this database's key ring, with ids, dates and the application name; changes nothing | the database |
| `key-ring retire-master-key` | ends a change of the master key | the database |
| `key-ring revoke-keys` | revokes every key and makes a new one | the database, `--force` outside Development |

`new-master-key` prints the key only to a terminal. When its output goes to a file or a pipe, as in a pipeline, a job or
a container without a terminal, it prints nothing, fails, and names `--output <file>`, which creates a file only its
owner can read and overwrites none. No other command, log line or exception contains a master key or a decrypted entry;
they name ids.

### 10. PostgreSQL only

On SQLite the package refuses the host by name outside Development. A single-node application on SQLite has its database
as a file already and backs its key files up beside it, under the rules of ADR-0227. Nothing in the design needs
PostgreSQL but the lock, so support can follow when an application asks (ADR-0226).

## Consequences

- A `pg_dump`, the master key and the server's roles restore the application, secrets included, on another machine and
  under another path. The dump alone opens none of them.
- Elarion now owns a small cryptographic format: one derivation, one cipher, one version byte. It needs known-answer
  tests, so that a refactoring cannot change it unnoticed.
- **A lost master key loses every secret**, with no way back. The certificate had the same property, and a certificate
  was harder to keep.
- Every host outside Development that references the package needs the master key to start, a worker without web
  requests included.
- A copy of production for testing needs production's master key, or its secrets stay closed. Outside Development the host
  says so at start; that is the point, and it will surprise somebody.
- The store proves that nobody without the master key wrote an entry. It does not prove that all entries are there:
  whoever can write the table can delete a key or a revocation, or put back an older copy. A key ring without any entry
  looks like a new one, so the host logs a warning when it makes the first key of a database.
- Data Protection logs a key element it cannot process at trace level. With an encryptor that element is encrypted; here
  Data Protection holds it decrypted. A host that logs `Microsoft.AspNetCore.DataProtection` at trace level could write
  a key to its log.
- To stop Data Protection's warning that keys may rest in the clear, the store registers an encryptor that marks the
  element as handled and leaves the encryption to the store. The start check verifies that the store and this marker
  are installed together, because the marker alone would satisfy the check of ADR-0227.
- Only a key ring the host configured is taken over. One that Data Protection placed itself, in the home directory of the
  account, is not: people sign in again once, and a developer who sets a master key later loses the secrets of the
  development database unless `PersistKeysToFileSystem` names that directory for the first start.
- After `revoke-keys` a running node keeps its key ring until it refreshes, up to 24 hours later. The command says that
  every node must be restarted.
- Under a store per tenant, a tenant's exported database does not contain the key ring. It opens only in an installation
  with this catalog's key ring.

## Rejected alternatives

- **An `IXmlEncryptor` and `IXmlDecryptor` of Elarion's own**, as ADR-0227 sketched and as Data Protection intends.
  It works with every repository, and the existing check accepts it as it is. Rejected for four reasons, each seen in
  the table above: the stored type name carries the assembly's version, so in a rolling deployment the older node
  cannot open a key the newer one wrote; the decryptor has to be kept from the trimmer by hand; the ciphertext cannot be
  bound to its key id; and a key written in the clear by somebody else is still accepted.
- **`PersistKeysToDbContext` with a certificate, better documented.** No new code. Rejected: it needs an EF Core
  context on hosts that have none, a certificate is more to keep than one line in a password manager, and none of the
  silent failures above goes away.
- **An explicit call, `elarion.UseKeyRing(…)`.** It shows in `Program.cs` where the keys are. Rejected: package
  defaults exist so that a host does not repeat what the reference says (ADR-0152), and the call would carry no choice.
  Revisable: if hosts are surprised that a reference moves the key ring, a call can be required.
- **Part of `Elarion.DataProtection`.** One package fewer. Rejected: every host with protected columns would get the
  migrations and the table, also one that keeps its key ring in a vault, and a host with secret settings alone does not
  reference that package.
- **Re-encrypting the entries in place when the master key changes.** One copy per entry. Rejected: the first new node
  would lock every old node out of the key ring in the middle of a rolling deployment, unless a deployment before it
  taught all nodes the new key. That makes three deployments, and the order cannot be checked.
- **A ring key between the two**: a random key encrypts the entries, and the master key encrypts that key. A change
  then rewrites one row. Rejected: whoever had the old master key and a dump keeps the ring key, and opens every
  key made later. The key ring has a handful of entries, so there is nothing to save.
- **Deleting the old copies automatically** once no node reports the old master key. Rejected: it needs a register of
  nodes, and a mistake there locks a node out.
- **A password as the master key, stretched with PBKDF2.** Easier to remember. Rejected: a dump can be attacked offline
  for years, and no work factor saves a chosen password. The value is stored in a password manager either way.
- **Any 32 bytes in Base64.** `openssl rand -base64 32` would do, without the application. Rejected: the host could not
  tell 32 random bytes from 32 typed ones, nor a damaged key from a wrong one. Revisable for hosts whose secret store
  generates values itself.
- **Starting with a new key ring, and a loud log, when the old one does not open.** The application is up. Rejected: it
  is Data Protection's behavior today, and every secret written afterwards deepens the damage.
- **An import command for an existing key ring.** Rejected: it needs the old configuration to decrypt the entries, so it
  has to run inside the host anyway, and it leaves a window in which the host runs without the old keys.
- **Refusing an empty key ring when the database already holds protected values.** It would catch a host that dropped
  its old key ring instead of taking it over. Left out: only the application knows its protected columns, so the check
  would promise more than it sees. Nothing is lost in that case as long as the old key ring exists: adding the old
  call again takes it over.
- **Deriving every secret from the master key.** Rejected in decision 8.
- **`pgcrypto`.** Rejected: the key would travel in statements to the server it must stay away from, and extensions are
  optional (ADR-0056).
- **A key management service.** It is the stronger answer: the key never leaves the service, and its use is logged. It
  stays available through `ProtectKeysWith…` and `PersistKeysTo…`. Not the default: it is a second system to operate.
