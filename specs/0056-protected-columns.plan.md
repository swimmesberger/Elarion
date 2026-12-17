---
type: Plan
title: "Plan 0056: protected columns"
description: "How spec 0056 is built: ProtectedValue, IColumnProtector and ColumnProtectionException in Elarion.Abstractions, ElarionCapability.ProtectedColumns recorded by the module registration for every module type that injects the protector, the EF generator configuring ProtectedValue properties of discovered entities with ProtectedValueConverter, the SQL generator mapping ProtectedValue through ProtectedValueSqlConverter, and the new Elarion.DataProtection package with the Data Protection protector, its package defaults and the key-ring start check."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T14:00:00Z }
status: stable
---
# Plan 0056: protected columns

How [spec 0056](0056-protected-columns.md) is built. The decision is
[ADR-0206](../docs/decisions/0206-a-protected-column-holds-a-protected-value-the-application-protects.md).

## Contract (`Elarion.Abstractions`, namespace `Elarion.Abstractions.Protection`)

- `ProtectedValue`: sealed class, `IEquatable<ProtectedValue>`, ordinal equality and hash on `Stored`.
  `public string Stored { get; }` with `[JsonIgnore]` (a storage type, so an accidental serialization writes `{}`);
  `public static ProtectedValue FromStored(string stored)` checks the form `^[a-z0-9][a-z0-9.-]*:[A-Za-z0-9_-]+$`
  (scheme, colon, URL-safe base64) and throws `ArgumentException` without echoing the text; `ToString()` answers
  `"[protected]"`. `FromStored` is `[EditorBrowsable(Never)]`: tier code and migration steps use it, applications use
  `Protect`. `const string SchemeSeparator = ":"` and a `Scheme` property (the text before the separator) for a
  protector that dispatches on it. FR-001 to FR-003.
- `IColumnProtector`: `ProtectedValue Protect(string purpose, string plaintext)` and
  `ColumnUnprotectResult Unprotect(string purpose, ProtectedValue value)`; thread-safe, singleton. FR-004.
- `readonly record struct ColumnUnprotectResult(string Plaintext, bool RequiresReprotection)`, with a `ToString()` that
  hides the plaintext (the record's generated one would print it).
- `ColumnProtectionException : InvalidOperationException`, as `SettingProtectionException` is.
- `ElarionCapability.ProtectedColumns` appended to the enum (its order is the generator's order of `CapabilitiesOf`;
  append keeps existing values).

## Start check (`Elarion` core and `Elarion.Generators`)

- `ElarionComposition.ProviderOf(ProtectedColumns)` → `(typeof(IColumnProtector), "reference Elarion.DataProtection or
  register an IColumnProtector")`; `Describe` → `"protects columns"`. The gap sentence is built from
  `ElarionCapabilityUse.Handler`; for this capability the generated use carries the type that injects the protector,
  so the sentence becomes "Type UpstreamSecrets of module AiGateway protects columns, and no IColumnProtector is
  registered: …". The sentence builder picks "Type" over "Handler" for this capability. FR-014.
- `Elarion.Generators`: a syntax provider over type declarations with a non-static constructor (the candidate filter
  of `ModuleDependencyDiscovery`) that reads whether a parameter's type is
  `Elarion.Abstractions.Protection.IColumnProtector`; the result is combined with the modules and emitted as
  `services.AddSingleton(new ElarionCapabilityUse { Capability = ProtectedColumns, Module, Handler = TypeName })` in
  the module's generated registration (beside the handlers' capabilities in `GenerateModuleAggregation`, or a filler of
  its own through `ModuleDefaultsEmitter` when the module has no handler). Equatable model, tracking name, generator
  test for: a handler, a `[Service]`, a primary constructor, a type outside any module (no use), and incrementality.
  A packaged module's assembly carries the same registration, so a host composing it from NuGet sees the use.

## EF Core tier

- `Elarion.EntityFrameworkCore`: `public sealed class ProtectedValueConverter : ValueConverter<ProtectedValue, string>`
  (`v => v.Stored`, `s => ProtectedValue.FromStored(s)`), `Instance`, and the value comparer EF needs for a reference
  type with value equality (the default compares by `Equals`, which is the payload: enough). FR-011.
- `Elarion.EntityFrameworkCore.Generators/DbContextGenerator`: `EntityInfo` gains
  `EquatableArray<string> ProtectedProperties`, the public instance properties (declared and inherited) of type
  `ProtectedValue` or `ProtectedValue?`, read from the entity's symbol. `ConfigureElarion` emits, after the
  configurations and seams and before the client-assigned keys pass,
  `modelBuilder.Entity<global::E>().Property<global::Elarion.Abstractions.Protection.ProtectedValue>("Secret")
  .HasConversion(global::Elarion.EntityFrameworkCore.ProtectedValueConverter.Instance);` unless the property already
  has a converter (a hand-written one wins; checked at model-build time as the keys pass does). Without it EF Core would
  take a class-typed property for a navigation; the explicit `Property` replaces the convention's guess. FR-010.
- No interceptor, no options extension, no runtime scan.

## SQL tier

- `Elarion.Sql`: `public sealed class ProtectedValueSqlConverter : ISqlConverter<ProtectedValue, string>`
  (`[EditorBrowsable(Never)]`).
- `Elarion.Sql.Generators/SqlRecordMapperGenerator.Types.cs` `ResolveValue`: between step 2 (the assembly's converter)
  and step 3 (a type that converts itself), a `ProtectedValue` resolves to `ProtectedValueSqlConverter` as if the
  assembly declared it (`register: true`), so the mapper, the key statements, `Set`, `InsertMany`, `CopyIn` and the
  interpolated-statement registration (`SqlValueConversions.Register`) all follow the converted-type path that exists.
  A property's own `[SqlConverter]` still wins. The schema drift check expects `text`. FR-012, FR-013.
- A `ProtectedValue` cannot be a key or a foreign key, and an array of them is refused: `ELSQL013`/`ELSQL001` with the
  existing messages, since protected payloads are not comparable.

## `Elarion.DataProtection` (new package)

- References `Elarion.Abstractions` and `Microsoft.AspNetCore.DataProtection` (already in `Directory.Packages.props`
  through `Elarion.Settings.DataProtection`). `IsAotCompatible`.
- `DataProtectionColumnProtector : IColumnProtector`: root protector `"Elarion.Columns.v1"` (settings use
  `"Elarion.Settings.v1"`, FR-009), a child per purpose; `Protect` → `"aspnet-dp.v1:" + Base64Url(ciphertext)`;
  `Unprotect` checks the scheme, decodes, `IPersistedDataProtector.DangerousUnprotect(…, ignoreRevocationErrors: true,
  out requiresMigration, out wasRevoked)` as the settings protector does, and maps `CryptographicException` and
  `FormatException` to `ColumnProtectionException`. Child protectors cached per purpose in a bounded way is not needed:
  `CreateProtector` is cheap; measure before caching.
- `AddElarionColumnProtection(this IServiceCollection, Action<ColumnProtectionOptions>? = null)`: `AddDataProtection()`
  (a no-op when the host configured it), `TryAddSingleton<IColumnProtector, DataProtectionColumnProtector>()`, and the
  key-ring start check. No option disables the check (FR-017); the options bag exists for an application name to share
  with `SetApplicationName` only if needed, otherwise it is left out.
- `DataProtectionPackageDefaults : IElarionPackageDefaults` registers it when `elarion.Uses(ProtectedColumns)`. FR-015.
- Key-ring check, a start check the package adds (`ElarionStartCheck`'s package checks reading the built provider):
  unless `IHostEnvironment.IsDevelopment()`, `IOptions<KeyManagementOptions>.Value.XmlRepository` must be set;
  otherwise the gap "Protected columns need a persisted Data Protection key ring: call PersistKeysToDbContext,
  PersistKeysToFileSystem or another PersistKeysTo… on AddDataProtection()". Every `PersistKeysTo…` sets
  `XmlRepository`. FR-016.
- The same check, second gap (ADR-0227): when `XmlRepository` is set and is not `FileSystemXmlRepository`,
  `XmlEncryptor` must be set and not `NullXmlEncryptor`; otherwise the gap "Protected columns need a Data Protection
  key ring that is encrypted at rest outside Development, unless it is kept on the file system: call
  ProtectKeysWithCertificate or another ProtectKeysWith…". Every `ProtectKeysWith…` sets `XmlEncryptor`; with a
  repository set and no encryptor, Data Protection writes the keys in the clear. An allow-list of the one repository
  type the package can name, so `Elarion.DataProtection` needs no reference to the EF Core repository. FR-019.

## Documentation

- New published page `docs/capabilities/protected-columns.mdx` (title, description, `meta.json` entry): the property, the
  purpose (column and row key), both tiers, the start checks, rotation (`RequiresReprotection`), migrating a plaintext
  column with a code step, and what a protected column cannot do (search, sort; a keyed hash for lookups).
- `docs/concepts/settings.mdx` "Secrets": one line pointing at protected columns for per-row secrets, same key ring.
- `docs/capabilities/sql-mapping.mdx` "Mapped types": `ProtectedValue` row.
- `docs/reference/packages.mdx`: `Elarion.DataProtection`.
- `GLOSSARY.md` (Persistence and files): **Protected column**, **Protected value** (the payload type), **Column
  protector**.
- `CHANGELOG.md` (Unreleased, Added), `docs/decisions/index.md`, `docs/log.md`.

## Tests (`tests/Elarion.Tests`)

| Spec | Test |
| --- | --- |
| Keep a credential in an EF Core entity | `Protection/ProtectedColumnEfTests` on SQLite in memory and on PostgreSQL (the existing Testcontainers fixture): round-trip, raw column ≠ and not containing plaintext, two protections differ, model maps `Secret` to text with no app configuration, change tracking on reassign |
| Keep a credential in a SQL record | `Protection/ProtectedColumnSqlTests` on SQLite and PostgreSQL: insert/find, raw text, `Set`, `InsertManyAsync`, `CopyInAsync` (PostgreSQL), null, hand-written bind |
| Refuse a host that cannot protect | `Protection/ProtectedColumnStartTests`: composition gap naming module and type; package defaults register it; Production without repository refuses; `PersistKeysToFileSystem` and Development start; Production with a repository that is not the file system refuses without an encryptor and with `NullXmlEncryptor`, starts and round-trips with `ProtectKeysWithCertificate`, and starts in Development |
| Bind a payload to its purpose | `Protection/DataProtectionColumnProtectorTests`: other purpose, altered payload, never-protected text, `FromStored` refusing plaintext, settings payload not readable as column; messages contain neither payload nor plaintext |
| Rotate the key | same class, with a key manager over an in-memory `IXmlRepository`: retired key, revoked key, other key ring |
| Generators | `Generators/…`: EF generator emits the conversion for declared and inherited properties and skips other types; SQL generator maps `ProtectedValue` (mapper, `Set`, registration) and refuses it as a key; module registration records the capability use |

## Validation

`make check`, the .NET baseline from `AGENTS.md` (restore, build Release, test, pack). No benchmark: nothing on a
request path changes unless a record maps a `ProtectedValue`, and then the cost is one converter call per column.
