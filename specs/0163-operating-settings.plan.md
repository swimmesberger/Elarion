---
type: Plan
title: "Plan 0163: operating settings"
description: "How spec 0163 is built: a described field generated beside each setting definition, limits checked in SettingsManager, a write by key and JSON, the audit change added by the manager, an opt-in module in Elarion.Settings with three operations, and its UI package; with the choices made, the test seams, the slices and every file outside this plan that changes."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T19:00:00Z }
status: stable
---
# Plan 0163: operating settings

Needs the opt-in module of [plan 0165](0165-operating-workflows.plan.md), slice 1. Relies on
[ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md),
[ADR-0078](../docs/decisions/0078-settings-definitions-and-effective-value-resolver.md),
[ADR-0128](../docs/decisions/0128-decimal-bounds-and-scale-are-declared-from-decimals.md) (validation attributes) and
[ADR-0239](../docs/decisions/0239-a-handler-can-be-audited-without-requiring-a-trail.md).

## Decided, and open to change

1. **One setting per call.** One change is one audit record whose resource id is the key, so the history of a setting is
   the audit trail's list for that key, and a conflict concerns one value. *Instead:* a form that saves many at once
   with `ApplyAsync`. The record would name no single setting, and the operation could not know which of an application's
   settings are only valid together. A module that knows writes that operation.
2. **The limits are checked in `SettingsManager`, not in the operation.** A limit that only the page keeps is broken by
   the first handler that writes the setting. This changes existing behavior for a setting whose declaration carries a
   validation attribute, which has no effect today.
3. **A limit is no reason to refuse a stored or a deployed value on reading.** A host that does not start or a handler
   that throws because somebody tightened a range is worse than a value out of range. The list marks it.
4. **The field is generated, not computed at run time.** The JSON schema export reflects and runs at build time only
   (`OperationSchemaExporter`), so it cannot serve an application published with native AOT. *Instead:* put the settings
   into `rpc-schema.json` and let the page read it. The page would then know the settings of the build and not those of
   the modules that are on, and every application's schema would hold its settings.
5. **`OperatorEditable = false` and no permission per setting.** An application that guards a setting with an operation
   of its own must not have that guard passed by the general one. One flag says it. A permission name on the setting
   would be a second way to authorize, beside the operation's.
6. **The manager adds the change to the audit scope.** Then `settings.set` and an application's own operation record the
   same thing (FR-026), and the rule for secrets is in one place. `IAuditScope` is in Abstractions; the manager gets it
   optionally and does nothing while the scope is not active.
7. **In a tenant of a shared store reading is refused too.** The jobs module lets a tenant look at queues; a queue's
   length is harmless, and an application's settings are not the tenant's to see.
8. **Global scope only.** The list has no scope argument. Adding one later is a member more on the requests.
9. **No client event.** A page that is open while somebody else changes a setting learns it from the conflict
   (FR-017, FR-033). Settings change a few times a month.

## What changes

### `Elarion.Abstractions`

- `SettingAttribute.OperatorEditable` (default true), carried to `SettingDefinition.IsOperatorEditable`.
- `SettingDefinition.Field` of the new type `ValueField`: kind, required, minimum, maximum, minimum and maximum length,
  pattern, choices, and members for a record value (name, JSON name, description, field). Data only, and not named after
  settings, because the value of a workflow's signal is described by the same type (plan 0165).
- `SettingDefinition.Limits`: the validation attributes of the declaration, as instances the generator constructs with
  `AttributeArgumentRendering`, which the validation generator uses already.
- `[Setting]` properties may carry `ValidationAttribute`s. A `[Setting]` whose constant default breaks its own limits is a
  build error, in the diagnostics range of the settings generator.

### `Elarion.Generators`

- `SettingDefinitionGenerator` reads the attributes of the property and, for a record value, of its members, and emits
  `Field` and `Limits`. The record type becomes a root of `ValidationResolverGenerator`, as a `[ValidationRoot]` type is.
- Choices: the names of an enum as the JSON options write them, and `[AllowedValues]`.

### `Elarion.Settings`

- `ISettingsManager.SetJsonAsync(SettingDefinition, string json, scope, expectedVersion, ct)`: canonicalizes with
  `TryCanonicalizeJson`, checks, writes. The typed `SetAsync<T>` and `ApplyAsync` go through the same check. A record's
  members are checked by `IRequestValidator`; a host that declares such a setting without a validator is refused at start,
  with the sentence a handler's gets.
- `ResetAsync` checks nothing beyond today.
- `SettingDescription` gets `Module`, `Field`, `ChangedAt`, `EnvironmentVariable`, `ConfigurationKey`, `OutOfLimits` and
  `IsOperatorEditable`. `ModuleSettingDefinitions` has the module's name.
- The audit change: field = key, from and to = the canonical JSON; for a secret, from and to are `null` and the detail
  `secret` is `set`, `replaced` or `removed`.
- `Operations/SettingsModule.cs` (`[AppModule("Settings", OptIn = true)]`), `ListSettings`, `SetSetting`, `ResetSetting`,
  `SettingsOperationErrors`. `[Auditable(RequiresTrail = false)]` on the two that change, with
  `IAuditScope.SetResource("settings", key)`.
- `SettingsPackageDefaults`: the start check of FR-005, only when the module's handlers are registered, as
  `DevicesPackageDefaults` does it.
- Tenants: `TenantLabel` from `src/Shared/AmbientTenant`; "is there a store per tenant" as `JobStores` asks it
  (`IStoreLoop`).
- One new reference, `Elarion` (core). The list is not paged, since an application has tens or a few hundred settings.

### `src/Elarion.Settings/web`

`@swimmesberger/elarion-settings`: manifest (navigation item in `elarion.operations`, `order: 95`; record page for
`settings`; search provider over key and description), routes, labels, generated client. A form renderer maps a
`ValueField` to the inputs of `@swimmesberger/elarion-ui` (`Field`, `SecretInput`, the number, choice and switch inputs).
It moves there when the workflows page uses it for a signal, as its second consumer (ADR-0271). Labels of an
application's settings use the label keys `settings.<key>.label` and `.description`.

## Test seams

- `SettingsManager` against the in-memory store: limits for every writer, secrets, the audit change.
- The generator: snapshot of a container with every kind of field, and the build error for a default.
- The operations over the generated pipeline with an authorization seed, on PostgreSQL for the version, the store per
  tenant and FR-023 with two hosts on one database.
- `tests/Elarion.AotHost` names the module and its smoke script lists and sets a setting (FR-015).
- The page: component tests of the package against a fake transport, one per acceptance scenario of the page and of the
  empty state.
- A test that runs every scenario with a secret and searches answers, the audit table and the log for its value (SC-002).

## Slices

1. Limits and field: Abstractions, generator, manager, docs. Useful without a page.
2. The module and its operations, the audit change.
3. The UI package and the page in the Billing sample.

## Needs from others

- **`node-signals`**: a settings change reaches every node after its commit, on by default where the host is on
  PostgreSQL, also from a tenant's store. Today it is in process unless the host calls
  `AddElarionPostgreSqlSettingsChanges`. FR-023 and SC-003 cannot hold without it. If that design lands later, slice 2
  registers the existing source in `SettingsPackageDefaults` when the module is composed.
- **`package-map`**: a core package such as `Elarion.Settings` may carry an opt-in module and a UI package, and reference
  `Elarion`.

## Edits outside this change's documents

| File | Change |
| --- | --- |
| `docs/concepts/settings.mdx` | Limits on a declaration, `OperatorEditable`, the module in place of "Elarion ships no handlers for it" |
| `docs/capabilities/operating-settings.mdx` (new), `meta.json` | The operations, the sets, tenants, the page |
| `docs/reference/attributes.mdx`, `diagnostics.mdx`, `packages.mdx`, `configuration.mdx` | The attribute's members, the new diagnostic, the package's new content |
| `docs/capabilities/tenant-stores.mdx` | What the operations do per store |
| `CHANGELOG.md` | Validation attributes on a setting now apply to every writer |
| `.agents/skills/elarion/` | How to declare limits and name the module |
| `samples/Billing` | Two settings with limits and the page |
| `package.json` (workspaces), `ci.yml`, `publish.yml` | The new UI package |
