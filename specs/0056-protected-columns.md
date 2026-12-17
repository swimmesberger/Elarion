---
type: Specification
title: "Spec 0056: protected columns"
description: "An EF Core entity or a SQL record keeps a secret in a ProtectedValue property, stored as a text column that only ever holds a payload; the application protects and unprotects it through IColumnProtector with a purpose bound to the column and the row; Elarion.DataProtection implements it over the Data Protection key ring secret settings use; a host refuses to start without a protector, or outside Development with a key ring that is not persisted, or that is persisted anywhere but the file system without being encrypted at rest."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T14:00:00Z }
status: stable
---
# Spec 0056: protected columns

A new feature. Secret settings are protected at rest today (the published [settings](../docs/concepts/settings.mdx#secrets)
page); a column of an entity or a SQL record is not. The decision and its rejected alternatives are in
[ADR-0206](../docs/decisions/0206-a-protected-column-holds-a-protected-value-the-application-protects.md), and that
on how the key ring rests in
[ADR-0227](../docs/decisions/0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md). How it is built is in
the [plan](0056-protected-columns.plan.md).

## Intent

A module that keeps a credential per row (an upstream service's API key, an OAuth refresh token, a signing secret)
today writes its own encryption, on each tier, and is one cached EF Core model away from sharing a key ring between
hosts by accident. With this change it declares the property as a `ProtectedValue`, and the column, on the EF Core tier
and on the SQL tier alike, only ever holds a payload encrypted with the application's Data Protection key ring, the one
secret settings already use. The application turns a plaintext into a `ProtectedValue` and back through
`IColumnProtector`, with a purpose that binds the payload to its column and row, so decryption happens only where the
plaintext is used. There is no unprotected fallback: a host whose composed modules use the protector and that has none
refuses to start, and so does a host outside Development whose key ring would be lost with the machine, or would rest
in the clear in a store such as the database the protected columns are in.

## User scenarios

### Keep a credential in an EF Core entity (P1)

An entity `Upstream` with a client-assigned `Guid` key and a property `ProtectedValue? Secret`, configured by an
`[EntityConfiguration]` of a `[GenerateDbSets]` context, on PostgreSQL and on SQLite; the host references
`Elarion.DataProtection`.

- Given a handler that sets `upstream.Secret = protector.Protect($"gw.upstreams.secret/{id}", "sk-live-123")` and saves,
  when the row is read back with `Unprotect` and the same purpose, then the plaintext is `sk-live-123`.
- Given the saved row, when its `secret` column is read as text with a hand-written statement, then it is not
  `sk-live-123` and does not contain it.
- Given two rows protected from the same plaintext, when their columns are compared, then they differ.
- Given the context, when its model is built, then the `Secret` property maps to a text column without any
  configuration the application wrote.
- Given a tracked entity, when a new `ProtectedValue` is assigned to `Secret` and the context saves, then the column is
  updated; when nothing is assigned, it is not.

### Keep a credential in a SQL record (P1)

A `[SqlRecord]` `Upstream` with `[SqlKey] Guid Id` and `ProtectedValue? Secret`, on PostgreSQL and on SQLite.

- Given an insert of a row whose `Secret` was protected, when `FindAsync(Upstream.ByKey(id))` reads it and the
  application unprotects it, then the plaintext round-trips.
- Given the inserted row, when its `secret` column is read as text, then it is not the plaintext and does not contain it.
- Given `Upstream.Set.Secret(value)` by key, `InsertManyAsync` and `CopyInAsync`, when each writes a protected value,
  then each reads back and unprotects to its plaintext.
- Given a row whose `Secret` is null, when it is written and read, then it is null.
- Given a hand-written statement `UPDATE upstreams SET secret = {value} WHERE id = {id}`, when it runs, then the column
  holds the payload.

### Refuse a host that cannot protect (P1)

- Given a composed module with a handler or service that injects `IColumnProtector`, and a host that neither
  references `Elarion.DataProtection` nor registers an `IColumnProtector`, when the host starts, then it refuses with
  a sentence naming the module, the type and how to add a protector.
- Given the same module and a host that references `Elarion.DataProtection` without calling anything, when the host
  starts, then the protector is registered and the host starts.
- Given a host in the Production environment that references `Elarion.DataProtection` and configures no key repository
  for Data Protection, when it starts, then it refuses with a sentence saying how to persist the key ring.
- Given the same host with `PersistKeysToFileSystem(…)`, or in the Development environment, when it starts, then it
  starts.
- Given a host in the Production environment whose key repository is not the file system (a database, as
  `PersistKeysToDbContext` sets) and that configures no key encryptor, or `NullXmlEncryptor`, when it starts, then it
  refuses with a sentence saying how to encrypt the key ring.
- Given the same host with `ProtectKeysWithCertificate(…)` (or any other `ProtectKeysWith…`), when it starts, then it
  starts, and a value it protects unprotects to its plaintext; in the Development environment it starts without an
  encryptor.

### Bind a payload to its purpose (P2)

- Given a value protected for `gw.upstreams.secret/A`, when it is unprotected for `gw.upstreams.secret/B`, then
  `ColumnProtectionException` is thrown and its message contains neither the payload nor the plaintext.
- Given a payload whose text was altered, or a text that was never protected, when it is unprotected, then
  `ColumnProtectionException` is thrown.
- Given `ProtectedValue.FromStored("sk-live-123")`, a text that is not of the stored form, when it runs, then it throws.
- Given a payload written by the secret-settings protector, when it is unprotected as a column value with the same
  purpose string, then `ColumnProtectionException` is thrown.

### Rotate the key (P2)

- Given a value protected under a key that has since been retired (a newer default key exists) or revoked, when it is
  unprotected, then the plaintext is answered with `RequiresReprotection` true; under the current key it is false.
- Given a protected value and a host with a second key ring, when the value is unprotected there, then
  `ColumnProtectionException` is thrown.

## Requirements

- **FR-001**: `Elarion.Abstractions` MUST provide `ProtectedValue`, a type that holds a stored payload, with no public
  member that answers a plaintext, and whose `ToString()` MUST NOT answer the payload.
- **FR-002**: Two `ProtectedValue`s MUST be equal exactly when their stored payloads are equal.
- **FR-003**: `ProtectedValue.FromStored(text)` MUST refuse a text that is not of the stored form `scheme:payload`, and
  `ProtectedValue.Stored` MUST answer the stored text.
- **FR-004**: `Elarion.Abstractions` MUST provide `IColumnProtector` with `Protect(purpose, plaintext)`, answering a
  `ProtectedValue`, and `Unprotect(purpose, value)`, answering a `ColumnUnprotectResult` of the plaintext and
  `RequiresReprotection`.
- **FR-005**: A stored payload MUST NOT contain its plaintext, and two protections of one plaintext MUST differ.
- **FR-006**: A value protected for one purpose MUST NOT unprotect for another; the attempt MUST throw
  `ColumnProtectionException`.
- **FR-007**: Unprotecting a payload that is malformed, altered, of an unknown scheme, or under a key the key ring does
  not have MUST throw `ColumnProtectionException`, whose message MUST NOT contain the payload or a plaintext.
- **FR-008**: Unprotecting a payload under a retired or revoked key MUST answer its plaintext with
  `RequiresReprotection` true.
- **FR-009**: The package `Elarion.DataProtection` MUST implement `IColumnProtector` over the application's ASP.NET Core
  Data Protection provider, the one secret settings use, under a purpose of its own, so that a column payload and a
  secret-setting payload never unprotect as each other.
- **FR-010**: A `ProtectedValue` or nullable `ProtectedValue` property of an entity configured by an
  `[EntityConfiguration]` of a `[GenerateDbSets]` context MUST map to a text column through `ConfigureElarion` without
  configuration the application writes.
- **FR-011**: `Elarion.EntityFrameworkCore` MUST provide `ProtectedValueConverter`, for a `ProtectedValue` property of an
  entity the application configures itself.
- **FR-012**: A `ProtectedValue` or nullable `ProtectedValue` property of a `[SqlRecord]` MUST map to a text column in
  the record's mapper, key statements, `Set`, insert of many rows and copy, and a `ProtectedValue` in an interpolated
  statement of an assembly that maps one MUST bind as its stored text.
- **FR-013**: A tier MUST NOT encrypt, decrypt or change a payload; a value written MUST read back equal.
- **FR-014**: A host whose composed module has a type that injects `IColumnProtector`, and that has no
  `IColumnProtector` registered, MUST refuse to start with a message naming the module, the type and the remedy.
- **FR-015**: A host that references `Elarion.DataProtection` MUST get its protector registered when a composed module
  uses protected columns, without a call of its own; `AddElarionColumnProtection()` MUST register it explicitly.
- **FR-016**: Outside the Development environment, a host with the Data Protection protector and no configured Data
  Protection key repository MUST refuse to start, with a message naming how to persist the key ring.
- **FR-017**: There MUST NOT be an option that stores a plaintext in a protected column or skips the start checks of
  FR-014, FR-016 and FR-019.
- **FR-018**: The published documentation SHOULD show a purpose made of the column and the row's key.
- **FR-019**: Outside the Development environment, a host with the Data Protection protector whose key repository is
  not the file system and that has no key encryptor configured (`NullXmlEncryptor` counts as none) MUST refuse to
  start, with a message naming how to encrypt the key ring.

## Success criteria

- **SC-001**: A module that keeps a credential per row adds a protected column with one property and two calls, on
  either tier, and writes no encryption code of its own.
- **SC-002**: No test or scenario can make a protected column hold a plaintext through the framework's API.
- **SC-003**: A host that cannot protect, would lose its keys, or would keep them in the clear beside the columns
  they open, is refused at start with one sentence, never at the first request.
- **SC-004**: Several hosts in one process each use their own key ring.

## Out of scope

- Looking a row up by a protected value, sorting by it, or comparing it in a query (a keyed hash in a column of its own
  is the tool, and not part of this spec).
- Deterministic encryption.
- A framework job that re-protects every protected column after a key rotation.
- Migrating an existing plaintext column; the published page describes the migration code step that does it.
- A `ProtectedValue` on the wire (a request, a response, an event).
- Payloads other than text (bytes, a typed value as JSON).
- A key per tenant, and protectors other than Data Protection (a KMS or a vault implements `IColumnProtector`).
- Moving secret settings onto `IColumnProtector`, and the key-ring checks of FR-016 and FR-019 for secret settings.
- Finding keys that were stored in the clear before an encryptor was configured, and protecting again what they
  protected.

## Decisions

- [ADR-0206](../docs/decisions/0206-a-protected-column-holds-a-protected-value-the-application-protects.md): a protected
  column holds a protected value the application protects (this spec).
- [ADR-0227](../docs/decisions/0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md): a key ring outside
  the file system is encrypted at rest (FR-019).
- [ADR-0078](../docs/decisions/0078-settings-definitions-and-effective-value-resolver.md): secret settings, the
  protection this one follows.
- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): a capability a composed module
  uses refuses a host without its provider.
