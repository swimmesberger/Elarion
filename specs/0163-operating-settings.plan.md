---
type: Plan
title: "Plan 0163: operating settings"
description: "How spec 0163 is built: a field described from each setting's type and declaration, limits checked in SettingsManager, a write by key and JSON, the audit change added by the manager, an opt-in module in Elarion.Settings with three operations, and its UI package; with the choices made, the test seams, the slices and every file outside this plan that changes."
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
4. **The field is made at run time from the type's JSON metadata.** The metadata System.Text.Json generates has the names,
   the required members, the nullability, and through its attribute providers the validation attributes and descriptions,
   also in an application published with native AOT (tried before this was chosen). *Instead:* a field generated beside
   the definition, as this plan first had it. The generator would have to guess what only the JSON options know, such as
   the naming policy, a converter of the application or how an enum is written, and a second user of the field, the value
   of a workflow's signal, would need the same code in a second generator. *Or:* put the settings into `rpc-schema.json`
   and let the page read it. The page would then know the settings of the build and not those of the modules that are on,
   and every application's schema would hold its settings.
5. **`OperatorEditable = false` and no permission per setting.** An application that guards a setting with an operation
   of its own must not have that guard passed by the general one. One flag says it. A permission name on the setting
   would be a second way to authorize, beside the operation's.
6. **The manager adds the change to the audit scope.** Then `settings.set` and an application's own operation record the
   same thing (FR-026), and the rule for secrets is in one place. `IAuditScope` is in Abstractions; the manager gets it
   optionally and does nothing while the scope is not active. A secret's change has no values, and its kind says what
   happened: `Added` for set, `Modified` for replaced, `Deleted` for removed. A detail named `secret` would hold one
   setting of an operation that changes several.
7. **In a tenant of a shared store reading is refused too.** The jobs module lets a tenant look at queues; a queue's
   length is harmless, and an application's settings are not the tenant's to see.
8. **Global scope only.** The list has no scope argument. Adding one later is a member more on the requests.
9. **No client event.** A page that is open while somebody else changes a setting learns it from the conflict
   (FR-017, FR-033). Settings change a few times a month.

## What changes

### `Elarion.Abstractions`

- `SettingAttribute.OperatorEditable` (default true), carried to `SettingDefinition.IsOperatorEditable`.
- `SettingDefinition.Limits`: the validation attributes of the declaration, as instances the generator constructs with
  `AttributeArgumentRendering`, which the validation generator uses already. `LimitedRecord`: the record whose members
  have limits, the value's type or that of a list's items. `IsNullable`: whether the declared type takes `null`.
- `[Setting]` properties may carry `ValidationAttribute`s. A `[Setting]` whose constant default breaks its own limits is a
  build error, `ELSDEF009`.

### `Elarion`

- `ValueField` in `Elarion.Fields`: kind, required, minimum, maximum, minimum and maximum length, decimal places, pattern,
  choices, and members for a record value. Data only, and not named after settings, because the value of a workflow's
  signal is described by the same type (plan 0165). `ValueFields.Describe` makes it: choices are the members of an enum as
  the JSON options write them, or the values of `[AllowedValues]`.

### `Elarion.Generators`

- `SettingDefinitionGenerator` reads the attributes of the property and emits `Limits`, `LimitedRecord` and the rest. The
  record type becomes a root of `ValidationResolverGenerator` for the module of the container, as a `[ValidationRoot]`
  type is one of its own.

### `Elarion.Settings`

- `ISettingsManager.SetJsonAsync(SettingDefinition, string json, scope, expectedVersion, ct)`: reads the text as the type,
  names a missing or wrong member as a request's refusal does (`RequestBodyRefusal`), checks, writes. The typed `SetAsync<T>` and `ApplyAsync` go through the same check. A record's
  members are checked by `IRequestValidator`; a host that declares such a setting without a validator is refused at start,
  with the sentence a handler's gets.
- `ResetAsync` checks nothing beyond today.
- `SettingDescription` gets `Module`, `Field`, `ChangedAt`, `EnvironmentVariable`, `ConfigurationKey`, `IsOutOfLimits` and
  `IsOperatorEditable`. `ModuleSettingDefinitions` has the module's name.
- The audit change: field = key, from and to = the canonical JSON; for a secret, from and to are `null` and the change's
  kind says that it was set, replaced or removed, which the audit page shows in words.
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
`settings`; search provider over key and description), routes, labels, generated client. The form of a
`ValueField` is `ValueFormField` of `@swimmesberger/elarion-ui`, with its schema, limits and text in the headless package: it
binds a framework contract, one of the two reasons to be there (ADR-0271), and the workflows page uses it for a signal.
Labels of an application's settings use the label keys `settings.<key>.label` and `.description`.

## Test seams

- `SettingsManager` against the in-memory store: limits for every writer, secrets, the audit change.
- The generator: the declaration's attributes on the definition, the record as a validation root, and the build error for a default.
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
  `AddElarionPostgreSqlSettingsChanges`. FR-023 and SC-003 cannot hold without it. Until that
  design lands, `ISettingsManager` reads the store at each call, so a change is in force on every node after its commit;
  watches and options hear of it on another node only with that call, and the published pages say so.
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
