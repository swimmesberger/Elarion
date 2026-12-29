---
type: Specification
title: "Spec 0100: the key ring in the database"
description: "A database dump, one master key and the server's roles restore an application with every secret it stored; a wrong or missing master key stops the host instead of losing the secrets silently; the master key can be changed while the application runs; an existing key ring is taken over."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-23T18:00:00Z }
status: stable
---
# Spec 0100: the key ring in the database

## Intent

An Elarion application keeps everything in one PostgreSQL, so its backup should be a dump of that database. Today it is
not: secret settings, protected columns and the Web Push key pair are encrypted with a key ring that rests elsewhere,
usually in a directory. Whoever restores the dump without that directory has lost those secrets, and often learns it
weeks later.

After this feature, an operator keeps one value, the **master key**, in a password manager. It does not expire and is not
replaced by itself. The dump, the master key and the server's roles restore the application on an empty server. The dump
alone opens no secret. If the master key is missing or wrong, the application says so before it serves anything, and
loses nothing.

Terms: [Key ring, Master key, Master key id](../GLOSSARY.md). The design and the rejected alternatives are in
[ADR-0261](../docs/decisions/0261-the-key-ring-lives-in-the-database-under-one-master-key.md).

## User scenarios

### An operator restores the application on an empty server (P1)

- **Given** an application with a secret setting, a protected column, a Web Push key pair and a signed-in user, whose
  key ring is in its database,
  **when** an operator restores a dump of the database on an empty server with the same roles, and starts the application
  there with the same master key, in another directory and without any other file of the old server,
  **then** the setting and the column can be read, a push message is accepted by a browser subscribed before, and the user
  is still signed in.
- **Given** the restored database,
  **when** the operator runs the check command before starting the application,
  **then** it says that every entry of the key ring opens, and exits with 0.
- **Given** a dump without the master key,
  **when** somebody searches it for the key ring,
  **then** they find no key in it that opens a secret, and no master key.

### An operator starts the application with the wrong master key (P1)

- **Given** a restored database whose key ring was encrypted under master key A,
  **when** the host starts with master key B,
  **then** it refuses to start with a message that names the ids of A and B and neither key, and the key ring in the
  database is unchanged.
- **Given** that refusal,
  **when** the host starts again with master key A,
  **then** every secret can be read.
- **Given** a host outside Development without a master key and without another place for its key ring,
  **when** it starts,
  **then** it refuses to start, says which configuration key is missing and which command makes a master key.
- **Given** a host outside Development that uses the package for protected columns, keeps its key ring in a place of its own
  (`PersistKeysTo…`) and has no master key,
  **when** it starts on a database without a key ring,
  **then** it starts and its key ring stays where it is; **when** the database holds a key ring, **then** it refuses to start.
- **Given** a master key that lost its last character when it was copied,
  **when** the host starts,
  **then** the message says that the key is damaged, not that it is the wrong one.
- **Given** a password as the master key,
  **when** the host starts,
  **then** it refuses it and names the command that makes a master key.

### An operator changes the master key while two nodes run (P1)

- **Given** nodes 1 and 2 that run with master key A,
  **when** node 1 is restarted with B as the master key and A as the previous one, while node 2 keeps running,
  **then** both nodes read what the other protects, before and after the change, and node 2 can be restarted with A alone.
- **Given** the same state,
  **when** a new key of the key ring is made on either node,
  **then** both nodes can use it after they have read the key ring again.
- **Given** both nodes run with B alone,
  **when** the operator retires the old master key,
  **then** no entry in the database opens with A any more, and both nodes go on working.
- **Given** a key ring in which an entry has no copy under the current master key,
  **when** the operator retires the old master key,
  **then** the command refuses, names the entry and deletes nothing.

### A team moves an existing key ring in (P1)

- **Given** an application whose key ring rests in a directory, with stored secrets,
  **when** the team adds the package and a master key, leaves the old configuration of the key ring in place and starts the
  application,
  **then** every secret can still be read, and new keys are written to the database.
- **Given** that application after the takeover,
  **when** the team removes the old configuration and the directory,
  **then** every secret can still be read.
- **Given** an application that keeps its key ring in its database through EF Core, encrypted with a certificate,
  **when** the team does the same two steps,
  **then** the result is the same, and the certificate and the context are no longer needed.
- **Given** an old key ring with an entry that cannot be decrypted,
  **when** the application starts,
  **then** it refuses to start and names the entry.
- **Given** an application that never set an application name,
  **when** it starts with the old key ring configured,
  **then** it refuses to start and shows the name to set, and starts with every secret readable once the name is set.

### Two nodes start for the first time (P1)

- **Given** an empty database,
  **when** two nodes start at the same moment,
  **then** the database holds one key, and each node reads at once what the other protects.

### An operator makes a master key (P1)

- **Given** a terminal,
  **when** the operator runs the command that makes a master key,
  **then** it prints a new one, and says to store it in a password manager. It needs no database and no configuration.
- **Given** a pipeline that captures output,
  **when** it runs the same command,
  **then** no key is printed, the command fails, and it names the option that writes the key to a file.

### A developer works on the application (P2)

- **Given** the Development environment without a master key,
  **when** the developer starts the application on an empty database,
  **then** it starts, and the key ring stays on their machine as today.
- **Given** the Development environment without a master key and a copy of a database that holds a key ring,
  **when** the developer starts the application,
  **then** it starts with a warning that the secrets of this database cannot be read, and the key ring in the database is
  unchanged.

### An operator answers a leaked key (P2)

- **Given** a master key that leaked,
  **when** the operator has changed the master key, revokes all keys and restarts every node,
  **then** nothing is encrypted with an old key any more, everybody has to sign in again, and stored secrets can still be
  read so that they can be protected again and replaced.

## Requirements

### Storage

- **FR-001**: An application MUST be able to keep its key ring in its PostgreSQL database without an EF Core context and
  without a certificate.
- **FR-002**: A host composed with `AddElarion` MUST get this from a package reference and one configuration value. A host
  without `AddElarion` MUST get it from one call.
- **FR-003**: Under a store per tenant, the key ring MUST be in the tenant catalog.
- **FR-004**: Reading and writing the key ring MUST NOT be part of a caller's unit of work: a key that was handed out
  stays when the caller rolls back.
- **FR-005**: When several nodes make the first key at the same time, exactly one MUST be stored, and every node MUST use it
  from the start.
- **FR-006**: The key ring MUST be ready before the host accepts requests, if the host applies its migrations at start.
- **FR-007**: If the key ring is read before its table exists, the read MUST fail and MUST NOT lead to a new key. If the
  table is still missing at the end of the start, the host MUST refuse to start and name the missing migration step.

### Encryption

- **FR-008**: Every entry of the key ring MUST be stored encrypted and authenticated as a whole. Only an id, the name
  of the application, the master key id and the time of storing MAY be readable without the master key.
- **FR-009**: An entry that was not encrypted under a master key the host holds, was changed, or was copied from another
  entry or another application's key ring MUST NOT be used.
- **FR-010**: Each stored entry MUST name the master key it was encrypted under by an id from which the master key cannot
  be found.
- **FR-011**: The stored form MUST carry a version, so that a later version of Elarion can change it and still read the
  old one. A host that finds a version it does not know MUST refuse to start and say that a newer version wrote it.
- **FR-012**: A stored entry MUST stay readable after an update or a rollback of Elarion that knows its version, in a
  trimmed application and in a NativeAOT application.

### Master key

- **FR-013**: A master key MUST be made by the application's command from 32 random bytes. The host MUST refuse any other
  text as a master key, and MUST tell a damaged master key from a text that never was one.
- **FR-014**: Outside Development, a host without a master key MUST refuse to start, unless it configured another place for its
  key ring and the database holds none. Then its key ring MUST stay in that place.
- **FR-015**: A host MUST refuse to start when an entry of the key ring does not open with the master keys it holds.
  The message MUST name the master key ids in the database and the ones the host holds.
- **FR-016**: While an entry does not open, the host MUST NOT write to the key ring, neither at start nor while it runs.
- **FR-017**: In Development without a master key, the host MUST start, MUST NOT read secrets from or write to the key
  ring in the database, and MUST log a warning if there is one. In Development with a master key, FR-013, FR-015 and
  FR-016 apply.
- **FR-018**: Log lines, exceptions, health reports and command output MUST NOT contain a master key or a decrypted entry.
  The one exception is the command that makes a master key (FR-030).

### Application name

- **FR-019**: What was protected under a key ring MUST stay readable when the application runs in another directory or on
  another machine.
- **FR-020**: The key ring MUST record the application name it is used with. A host with another name MUST refuse to start
  and say which name to set.

### Changing the master key

- **FR-021**: A host MUST accept a previous master key beside the current one, and MUST then make every entry readable
  under both.
- **FR-022**: While nodes with the old master key alone and nodes with both run together, every node MUST be able to read
  every entry, whichever node wrote it.
- **FR-023**: Changing the master key MUST take configuration changes and restarts only: no change of code, and no time
  in which the application is down.
- **FR-024**: Entries under an old master key MUST be deleted only by an explicit command. It MUST refuse, and delete
  nothing, when an entry would no longer open with the current master key.
- **FR-025**: An operator MUST be able to revoke every key and make a new one with one command. It MUST ask for an explicit
  confirmation option outside Development, and MUST say that every node has to be restarted.

### Taking over a key ring

- **FR-026**: While a host with a master key still configures another place for its key ring, every entry there that the database does not
  have MUST be taken over at start, whichever place it is and however it was encrypted. The old place MUST NOT be changed.
- **FR-027**: If an entry of the old key ring cannot be decrypted, the host MUST refuse to start and name it.
- **FR-028**: When an old key ring is taken over and the host never set an application name, the host MUST refuse to start
  and show the name that keeps the stored secrets readable.
- **FR-029**: The takeover MUST be repeatable: a second start, or two nodes at once, MUST lead to the same key ring.

### Commands

- **FR-030**: The command that makes a master key MUST run without a database and without a configured master key. It MUST
  print the key only to a terminal. Otherwise it MUST print no key and fail, unless it was told to write a file; that
  file MUST be readable by its owner only, and an existing file MUST NOT be overwritten.
- **FR-031**: A command MUST check whether the configured master key opens every entry of the key ring, without changing
  anything. It MUST show the ids, the dates and the application name, MUST offer a machine-readable form, and MUST tell
  "opens", "does not open" and "could not be checked" apart by its exit code.

### Databases

- **FR-032**: On SQLite, a host outside Development with a master key MUST refuse to start and name what to use instead.

## Success criteria

- **SC-001**: A restore on an empty server needs three things: the dump, the server's roles and one value of less than 80
  characters. No file of the old server is needed.
- **SC-002**: A host with a wrong master key has stopped before it accepts its first request, and the key ring is, byte for
  byte, the one from before.
- **SC-003**: During a change of the master key on two nodes, no request fails because of the key ring.
- **SC-004**: Moving a key ring in takes a package reference and a configuration value, plus one line for a host that
  never set an application name.
- **SC-005**: The restore, the wrong key and the change of the master key are each covered by a test against a real
  PostgreSQL, and the encrypted form also by a check in a NativeAOT binary.

## Out of scope

- The sealing key of the audit trail. It stays a secret of its own; the ADR says how it could follow.
- Secrets issued by other systems that a host reads from configuration. They can be stored as secret settings today.
- Server roles and their passwords, TLS certificates, and blobs kept outside the database.
- Encrypting whole dumps or the database's files.
- Protecting stored secrets again after a leak. The application does it with what it has.
- Detecting that somebody with write access to the database deleted entries or put back older copies.
- Support for SQLite.

## Decisions

Confirmed with the approval on 2026-12-27. Each has its reasons in the ADR.

- Referencing the package and setting a master key moves the key ring; there is no call to make. Until 2026-12-28 the reference
  alone did. It changed when the store went into the package of protected columns
  ([ADR-0306](../docs/decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md), point 7), whose hosts may keep
  their key ring elsewhere.
- Only a generated master key is accepted, not one from `openssl` or a vault's generator.
- The old copies are deleted by a command, not by themselves.
- In Development a host without a master key starts.
- The sealing key of the audit trail does not join now.
