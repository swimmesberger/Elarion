---
type: Architecture Decision Record
title: "ADR-0227: A key ring outside the file system is encrypted at rest"
description: "Outside Development, the Data Protection column protector refuses to start a host whose key ring is persisted anywhere but the file system without a key encryptor (ProtectKeysWith…), because keys that rest in the database in the clear are read by whoever reads the protected columns; a file-system key ring stays exempt, any other repository needs an encryptor, and there is no switch; documenting only, an encryptor for every repository, refusing the EF Core repository by name and an encryptor of Elarion's own rejected."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T19:34:00Z }
status: stable
---
# ADR-0227: A key ring outside the file system is encrypted at rest

- Status: Accepted (implemented 2026-12-17)
- Date: 2026-12-17
- Amends: [ADR-0206](0206-a-protected-column-holds-a-protected-value-the-application-protects.md), decision 7 (the
  key-ring check at start)
- Related: [ADR-0078](0078-settings-definitions-and-effective-value-resolver.md) (secret settings, fail closed),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (the scale Elarion targets),
  [spec 0056](../../specs/0056-protected-columns.md)

## Context

ADR-0206 refuses a host outside Development whose Data Protection key ring has no configured repository, because the
fallback key ring is lost with the machine. It says nothing about how the keys rest in the repository.

Data Protection encrypts its keys at rest only when it is told how. Once an application sets a repository
(`PersistKeysTo…`), the keys are written in the clear unless it also sets an encryptor (`ProtectKeysWith…`); Data
Protection logs a warning and carries on. The published page showed `PersistKeysToDbContext` with no encryptor, and
that is the setup Elarion's scale suggests: one PostgreSQL the application already runs, and several nodes that must
share one key ring.

With that setup the keys and the payloads they open rest in the same database. A dump, a backup, a read replica, or
an injected statement that reads two tables instead of one, hands out both. A protected column then protects against
a reader of one table only, which is less than "encrypted at rest" says, and nothing told the application so.

## Decision

1. **Outside Development, a key ring that is not on the file system needs an encryptor.** The start check of
   `Elarion.DataProtection` refuses a host whose column protector is the Data Protection one, whose key repository is
   not `FileSystemXmlRepository`, and whose `KeyManagementOptions.XmlEncryptor` is not set, with one sentence that
   names `ProtectKeysWith…`. `NullXmlEncryptor`, Data Protection's own way of writing keys in the clear, counts as not
   set.
2. **A key ring on the file system is exempt.** It rests apart from the database, behind the host's file permissions,
   so a leaked database does not carry it. An encryptor there would usually take its certificate from the same disk,
   which adds a step and no separation.
3. **Every other repository needs the encryptor, not only a database.** The check sees a repository, not where it
   stores: it cannot tell the database that holds the protected columns from another one, nor a cache or a blob store
   from either. What it cannot place, it does not trust.
4. **No switch, and Development stays exempt**, as in ADR-0206 and ADR-0078.
5. **The published page shows the encryptor** in its example of a key ring in the database, and says what the check
   cannot see.

## Consequences

- A host that keeps its key ring in the database provisions a certificate, or a key in a vault or a KMS, outside the
  database (`ProtectKeysWithCertificate`, `ProtectKeysWithAzureKeyVault`, DPAPI on Windows). That is more to set up
  at the smallest scale; a key ring on a file system the nodes share is the way without it.
- The check reads the configuration, not the stored keys. A key written in the clear before an encryptor was set
  stays in the clear, and so does every payload under it, until the application revokes that key, protects the
  values again and removes the key. Protected columns are not released yet, so no released host has such a key.
- The check cannot see a key ring on the disk the database's backups are taken from, nor an encryptor whose own key
  rests in the database. The published page names both.
- A repository an application wrote itself over the file system is refused like any other that is not
  `FileSystemXmlRepository`, until it has an encryptor.
- Secret settings share the key ring and the weakness, and still have no key-ring check (ADR-0206); the published
  settings page now says to encrypt the key ring. The check for settings stays a change of its own.

## Rejected alternatives

- **Documenting `ProtectKeysWith…` and warning in the log.** Data Protection already warns. A default that fails open
  is what ADR-0206 refused for the protector and for the unpersisted key ring, and the documented example was the
  open one.
- **An encryptor for every repository, the file system included.** One rule without an exception, and what Data
  Protection's own guidance asks for. Rejected for now: on the file system the certificate rests beside the keys it
  encrypts, so the smallest hosts would pay a step that separates nothing. Revisable if the exception proves to be
  misread as "the file system is safe".
- **Refusing the EF Core repository by its type name.** It names the case that prompted this, and
  `Elarion.DataProtection` would not need the reference. Rejected: a list of what is refused fails open for every
  repository it does not know, a hand-written one on the SQL tier first of all.
- **Finding out whether the repository's database is the one with the protected columns.** It would make the check
  exact. Rejected: nothing in `KeyManagementOptions` says where a repository stores.
- **An encryptor of Elarion's own, keyed from a configured secret**, so that the database setup is one line and one
  environment variable. Left for later: it is new cryptographic surface to own, and Data Protection's encryptors
  cover the case today.
