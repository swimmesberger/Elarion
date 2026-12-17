---
type: Architecture Decision Record
title: "ADR-0206: A protected column holds a protected value the application protects"
description: "An entity or SQL record keeps a secret in a ProtectedValue property, a type that holds only the stored payload and maps to a text column on both tiers; the application turns plaintext into one and back through IColumnProtector with a purpose it names, Elarion.DataProtection implements it over the Data Protection key ring secret settings use, and a host refuses to start when a composed module injects the protector and none is registered, or when the key ring is not persisted outside Development; a transparent [Protected] string, reusing ISettingValueProtector, deterministic encryption and a switch for plaintext rejected."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T14:00:00Z }
status: stable
---
# ADR-0206: A protected column holds a protected value the application protects

- Status: Accepted (implemented 2026-12-13)
- Date: 2026-12-13
- Related: [ADR-0078](0078-settings-definitions-and-effective-value-resolver.md) (secret settings, protected at rest
  behind a seam, fail closed), [ADR-0144](0144-mapped-types-are-generated-conversions.md) (the SQL tier's mapped
  types), [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (capabilities a composed module uses refuse a host
  without their provider), [spec 0056](../../specs/0056-protected-columns.md)
- Amended by: [ADR-0227](0227-a-key-ring-outside-the-file-system-is-encrypted-at-rest.md) (decision 7: a key ring
  persisted anywhere but the file system must also be encrypted at rest)

## Context

Elarion protects secret settings at rest (ADR-0078): a `Secret = true` definition is encrypted through
`ISettingValueProtector`, which `Elarion.Settings.DataProtection` implements over ASP.NET Core Data Protection, and a
host without a protector does not start. An entity column has nothing of the kind. A module that keeps a credential
per row (an upstream service's API key, an OAuth refresh token, a webhook signing secret) writes its own codec. The
trial that moved an LLM gateway into a packaged module wrote a Data Protection `ValueConverter` inside its
`DbContext`, and the application it came from had a codec of its own.

The trial's converter also shows the trap a hand-written one falls into: EF Core builds a context type's model once
and caches it for the process, so a converter that captures the first context's protector keeps it for every later
context, including those of another host in the same process (the test fixtures run several). EF Core gives a value
converter no access to the context's services. The SQL tier is stricter still: a SQL record's mapper is a static,
generated singleton, and its converters are static methods (`ISqlConverter<TValue, TProvider>`), so nothing in a read
or a bind can reach a key ring that lives in a service provider.

Encryption at rest with a randomized scheme (Data Protection's authenticated encryption) also changes what a column
can do: two protections of one plaintext differ, so `WHERE api_key = @key` matches nothing, and reading a list of
rows decrypts every value in it whether the caller needs it or not.

## Decision

1. **A protected column holds a `ProtectedValue`.** The property's type says the column is protected: `ProtectedValue`
   (in `Elarion.Abstractions.Protection`), a sealed class that holds the stored payload and nothing else. It has no
   member that answers plaintext, its `ToString()` answers a fixed placeholder, and it compares by its payload, so EF
   Core's change tracking sees a new value when one is assigned. It is a storage type, not a wire type: it is meant for
   entities and SQL records, never for a request or a response.
2. **The application protects and unprotects, explicitly, through `IColumnProtector`.** `Protect(purpose, plaintext)`
   answers a `ProtectedValue`; `Unprotect(purpose, value)` answers the plaintext and whether the payload should be
   protected again (`ColumnUnprotectResult`). A handler or a service injects the protector where it needs a secret, so
   decryption happens only where a plaintext is used, the key ring is reached through the scope's services on both
   tiers, and nothing ambient or static holds it. A payload that cannot be unprotected (tampered with, malformed, of an
   unknown scheme, under a key the ring no longer has, or protected for another purpose) throws
   `ColumnProtectionException`, whose message never contains a value.
3. **The purpose is the caller's, and binds the payload.** A payload protected for one purpose does not unprotect for
   another. The documented purpose is the column and the row's key (`"ai_gateway.upstreams.secret/{id}"`), so a
   payload copied onto another row, or into another column, does not decrypt; Elarion's client-assigned keys are known
   before the first write. The protector nests every purpose under a root of its own, so a column payload never
   unprotects as a secret setting and a setting's never as a column.
4. **The payload carries its scheme.** The stored text is `"{scheme}:{payload}"` (`aspnet-dp.v1:` and URL-safe base64
   of the Data Protection ciphertext, which carries the key id). ADR-0078 kept the scheme in a column of its own because
   a setting's value column holds plaintext and payloads alike; a protected column holds only payloads, and a second
   column per protected column would double the schema for the one case (a change of scheme) that the prefix already
   tells apart. `ProtectedValue.FromStored(text)`, for tier code, refuses a text that is not of that form, so a
   plaintext wrapped by mistake fails before it is written.
5. **Both tiers map it as text, with no conversion of their own.** On the EF tier the generated `ConfigureElarion`
   configures each `ProtectedValue` property of the context's discovered entities with `ProtectedValueConverter`
   (public, for an entity configured by hand). On the SQL tier the generator maps it as a converted type, through
   `ProtectedValueSqlConverter`, in the mapper, the key statements, `Set`, the inserts of many rows, the copy and an
   interpolated statement's bind. Neither tier encrypts or decrypts: a tier only moves the payload.
6. **`Elarion.DataProtection` implements it over the key ring secret settings use.** The package registers
   `IColumnProtector` over the application's `IDataProtectionProvider`, the one `Elarion.Settings.DataProtection`
   uses, so one persisted key ring protects both. It publishes package defaults, so a host that references it gets the
   protector as soon as a composed module uses protected columns; `AddElarionColumnProtection()` registers it
   explicitly. A payload under a retired or revoked key still unprotects and reports `RequiresReprotection`, as a
   secret setting does, so the application writes it back under the current key.
7. **Fail closed, at start.** A type of a composed module that injects `IColumnProtector` records the capability
   `ElarionCapability.ProtectedColumns`; a host with no `IColumnProtector` refuses to start, naming the module and the
   type. There is no unprotected fallback and no switch for one. And because a protected column is durable data that
   every node reads, the Data Protection protector refuses to start a host outside the Development environment whose
   key ring has no configured repository (`PersistKeysTo…`): Data Protection's fallback keeps keys per machine, or in
   memory in a container, and every payload is lost with them.

## Consequences

- A module stores a credential with one property and two calls, on either tier, and its tests run several hosts in
  one process without sharing a key ring by accident.
- The property no longer holds the plaintext, so a handler that needs it says so (`Unprotect`), and a list query
  decrypts nothing. Assigning a string to the property is a compile error, and serializing an entity never writes a
  plaintext.
- A protected column cannot be searched or sorted. A lookup by a secret (an API key a caller presents) needs a keyed
  hash in a column of its own, which this decision does not provide.
- Rotation needs no step of the framework's: the ring keeps retired keys for decryption. Moving payloads to the current
  key is the application's, row by row, when `RequiresReprotection` says so; there is no bulk re-protection job.
- A host outside Development must persist its Data Protection key ring before a module with a protected column starts.
  Secret settings do not have this check yet; adding it there is a change of its own.
- An existing plaintext column becomes protected through a migration code step that protects each value; until then
  `FromStored` refuses the plaintext and the read fails.

## Rejected alternatives

- **A transparent `[Protected] string` property (or `HasProtection()`), encrypted by a value converter.** It reads best,
  and the trial asked for it. Rejected: neither tier has a place for it. An EF Core value converter cannot reach the
  context's services and is cached with the model for the process, and a SQL record's mapper and converters are
  static; both would need an ambient, process-wide key ring, which two hosts in one process (every test fixture) would
  share and overwrite. It also decrypts every row read, keeps the plaintext in every loaded entity, and lets
  `Where(x => x.Secret == key)` compile and silently match nothing. Interceptors that decrypt after materialization
  and encrypt before `SaveChanges` would reach the services on the EF tier only, and leave the change tracker
  comparing plaintext with ciphertext.
- **Reusing `ISettingValueProtector`.** It has the right shape, and Web Push already protects its VAPID key through it.
  Rejected for columns: a module would reference `Elarion.Settings` to store a row, the seam's vocabulary (scheme as
  store metadata, purposes of scope, owner and key) is the settings store's, and it lives outside
  `Elarion.Abstractions`, where both tiers' contract must be. Moving secret settings onto `IColumnProtector`, or both
  onto a shared seam, is left for later.
- **Deterministic encryption, so a protected column can be compared.** Rejected: equal plaintexts become visibly equal
  rows, and Data Protection has no deterministic mode. A keyed hash beside the payload is the better tool for lookups.
- **A scheme column per protected column**, as secret settings keep one. Rejected in decision 4.
- **An option to store plaintext when no protector is registered, or to skip the key-ring check.** Rejected, as in
  ADR-0078: a switch that exists will be set in production.
- **A framework job that re-protects every protected column.** Rejected for now: with the purpose bound to the row, only
  the application knows each payload's purpose, and Data Protection keeps retired keys readable.
