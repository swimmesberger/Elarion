---
type: Specification
title: "Spec 0057: a packaged module's settings"
description: "A module's settings are registered by its composition, internal containers included; a host without the settings subsystem refuses to start with a sentence naming the module; and an admin operation applies several settings at once, skipping a pinned setting it leaves as it is and refusing one it would change."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Spec 0057: a packaged module's settings

This spec changes [settings](../docs/concepts/settings.mdx) as a packaged module meets them. Today a module's
`[SettingDefinitions]` container reaches the host's catalog only when it is `public`, which `ELMOD011` forbids in a
module's implementation assembly; a host that forgot `AddElarionSettings` fails in dependency-injection validation,
not with a sentence; and every admin settings page writes its own "write unless pinned" helper. How it is built is in
the [plan](0057-module-settings.plan.md).

## Intent

A packaged module declares its settings the way an application does and keeps them internal. The host composes the
module and gets its settings with it, without naming them; a host that has no settings subsystem is told at start which
module needs one and what to call. An admin operation that saves a form of settings hands the whole form to the
settings manager, which skips a pinned setting the form leaves as it is, refuses the form when it would change a pinned
one (naming the configuration keys and environment variables that pin them), and otherwise writes every change.

## User scenarios

### A module's settings come with the module (P1)

- Given a module whose implementation assembly declares an `internal static partial` `[SettingDefinitions]` container,
  when a host composes the module and calls `AddElarionSettings()` without naming the container, then every definition
  of the container is in the catalog, and `ISettingsManager` reads and writes it.
- Given the same container, when the module's assembly is built, then no `ELMOD011` is reported for it.
- Given a module the host switches off through configuration, then its definitions are not in the catalog.
- Given a module with a `public` container that the host also registers through `ElarionSettingDefinitions.All`, then
  the catalog holds each of its definitions once.

### A host without settings is told (P1)

- Given a host that composes a module declaring settings and never calls `AddElarionSettings`, when the host is built,
  then it refuses to start, and the message lists, with the composition's other gaps:
  `Module AiGateway declares settings, and the settings subsystem is not registered: call AddElarionSettings (Elarion.Settings), and AddElarionSqlSettings (Elarion.Settings.Sql) to keep them in the database.`
- Given a host whose modules declare no settings, then no such gap is reported.
- Given a module that declares settings, when its host requirements are listed (spec 0055), then the list names the
  settings subsystem, provided or not as the host registers it.

### An admin form applies several settings (P1)

- Given a form of three settings, none pinned, when the operation applies `new SettingChanges().Set(a, 1).Set(b,
  "x").Reset(c)`, then all three are written and the result names each key as written.
- Given setting `a` pinned to `5` by deployment configuration, when the form applies `Set(a, 5)` with other changes,
  then `a` is skipped without error, the others are written, and the result names `a` as left unchanged.
- Given setting `a` pinned to `5`, when the form applies `Set(a, 6)` or `Reset(a)` with other changes, then nothing is
  written and the result is one `settings.pinned` failure whose message names `a`'s key and its environment variable
  (`AiGateway:Llm:BudgetTimeZone` and `AiGateway__Llm__BudgetTimeZone`), and whose payload lists every such key.
- Given two pinned settings the form would change, then the one failure names both.

## Requirements

- **FR-001**: The host's composition MUST register the definitions of every `[SettingDefinitions]` container of a
  module that is switched on with the settings catalog, whether the container is `public` or `internal`, without the
  host naming the container.
- **FR-002**: A module that is switched off MUST contribute no definition.
- **FR-003**: A definition registered both through its module and through `ElarionSettingDefinitions.All` MUST be in
  the catalog once.
- **FR-004**: `ELMOD011` MUST NOT be reported for an `internal` `[SettingDefinitions]` container, and nothing in this
  change MAY require a module's container to be `public`.
- **FR-005**: When a module that is switched on declares at least one setting and the settings subsystem is not
  registered, the host MUST refuse to start, listing with the composition's other gaps the sentence of the scenario
  above for each such module.
- **FR-006**: `Elarion.Settings` MUST offer `SettingChanges`, to which a caller adds `Set(definition, value)` and
  `Reset(definition)` in order, and an `ApplyAsync(SettingChanges, SettingsScope? scope = null, CancellationToken)`
  on `ISettingsManager` returning `Result<SettingChangesApplied>`.
- **FR-007**: `ApplyAsync` MUST skip, without a failure, a `Set` whose definition is pinned in the scope and whose
  value equals the definition's effective value under the equality of its type.
- **FR-008**: `ApplyAsync` MUST refuse the whole change, writing nothing, when it holds a `Set` of a pinned definition
  with another value or a `Reset` of a pinned definition: one `SettingErrorCodes.Pinned` failure of kind
  `BusinessRule`, whose message names each such definition's key and environment variable (the key with `:` replaced by
  `__`) and whose payload, `SettingChangesFailure`, lists the keys.
- **FR-009**: `ApplyAsync` MUST check every change before it writes any, and MUST write the remaining changes in the
  order they were added, through the same store writes as `SetAsync` and `ResetAsync`.
- **FR-010**: `SettingChangesApplied` MUST name the keys written and the keys left unchanged.
- **FR-011**: The module template's README and the published settings and packaged-module pages MUST say that a
  module's settings are internal, come with the module, and need `AddElarionSettings` on the host.
- **FR-012**: `ElarionHostRequirements` MUST list, for a module that is switched on and declares at least one
  setting, the settings subsystem as a host requirement of kind `Settings`, with the remedy of FR-005's sentence, and
  the start check MUST read FR-005's gap from that requirement.

## Success criteria

- **SC-001**: The trial AI-gateway module keeps its settings container `internal`, its reference host calls only
  `AddElarionSettings()` and `AddElarionSqlSettings()`, and its settings handler uses `ApplyAsync` in place of the
  copied "set unless pinned" helpers.
- **SC-002**: The generator suite, the settings tests and the start-check tests cover every scenario above.

## Out of scope

- A durable store chosen for the host: the in-process store stays the default of `AddElarionSettings`.
- Per-user or per-tenant scopes beyond what `SetAsync` already allows; `ApplyAsync` takes one scope for the whole form.
- Optimistic concurrency per change; `ApplyAsync` writes unconditionally, like `SetAsync` without `expectedVersion`.
