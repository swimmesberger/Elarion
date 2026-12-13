---
type: Plan
title: "Plan for spec 0057: a packaged module's settings"
description: "How a module's setting definitions travel with its composition, how the start check finds a missing settings subsystem, and how ApplyAsync checks pins before writing; with the rejected alternatives."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T12:00:00Z }
status: stable
---
# Plan for spec 0057: a packaged module's settings

Spec: [0057-module-settings.md](0057-module-settings.md).

## A module's definitions travel with its composition (FR-001 to FR-004)

- `Elarion.Abstractions.Settings.ModuleSettingDefinitions`, a sealed record of `Module` and `Definitions`: a marker
  like `ElarionPort`, in Abstractions because both core's start check and `Elarion.Settings`' catalog read it, and
  `Elarion.Settings` references only Abstractions.
- `SettingDefinitionGenerator`, in a module's assembly, emits a `ConfigureSettingDefinitions(IServiceCollection)` on
  the module's generated defaults class (`{Module}ElarionModuleServices`, `ModuleDefaultsEmitter`) that registers one
  `ModuleSettingDefinitions` instance with every container the module owns (the module whose namespace contains the
  container's, as for its other declarations), `internal` ones included. `ConfigureDefaultServices` calls it, so it is gated with the
  module like the other categories (FR-002). A container no module owns stays the application's.
- `SettingDefinitionCatalog` takes `IEnumerable<ModuleSettingDefinitions>` beside `SettingsOptions` and adds their
  definitions after the options', through the same same-instance de-duplication as `SettingsOptions.AddDefinition`
  (FR-003); a different instance with the same key is still the existing duplicate-key failure.
- `ELMOD011` needs no change: it asks for `internal`, which now works. A generator test pins that an internal
  container in a module assembly reports nothing.

## The start check (FR-005)

- `AddElarionSettings` registers a singleton `SettingsSubsystem` marker (Abstractions, beside the record above).
  `ElarionStartCheck.CompositionGaps` lists, for each module with a `ModuleSettingDefinitions` holding at least one
  definition, the spec's sentence when no `SettingsSubsystem` is registered. Checked on the service collection, like
  ports, so the refusal comes before the container's own validation.
- FR-012: `ElarionHostRequirements.All` (spec 0055) adds a requirement of a third kind, `Settings`, per such module,
  with `SettingsSubsystem` as its service, and the start check reads the gap from it, as it does ports and capabilities.
  So the module template's README block lists the subsystem for a module that declares settings. A capability
  (`ElarionCapability.Settings`) was rejected: a capability is used by handlers and names them, and settings are
  declared by the module, not used by a handler. The composition document's `capabilities` list is unchanged.

## `ApplyAsync` (FR-006 to FR-010)

- `SettingChanges`: an ordered list of `SettingChange` entries, each a closure pair over its typed definition (pin
  check and write), so `Set<T>` keeps `T` without reflection.
- `ApplyAsync` is a default interface method on `ISettingsManager`, written on `GetResolvedAsync`, `SetAsync` and
  `ResetAsync`, so a replacement manager gets it unchanged. First pass: for each change, resolve; a change whose
  definition resolves from `SettingSource.Configuration` is pinned; compare with `EqualityComparer<T>.Default`; collect
  the refused keys. Any refused key → one failure, no writes. Second pass: write the rest in order; a write that fails
  for another reason returns that failure (the scope's unit of work decides what persists).
- The environment variable name is `key.Replace(":", "__")`, the .NET environment-variable configuration provider's
  separator.

## Tests

- Generator: snapshot of the emitted `ConfigureSettingDefinitions` for a module with an internal container; no
  `ELMOD011`; a switched-off module contributes nothing (composition test).
- Settings: catalog de-duplication; `ApplyAsync` for every scenario of the spec, pinned through in-memory configuration.
- Start check: the sentence with and without `AddElarionSettings`.

## Rejected alternatives

- **The host lists module containers** (today): forces them `public`, against `ELMOD011`, and every host repeats it.
- **`ElarionSettingDefinitions.All` reads internal containers of referenced assemblies**: it cannot reference an
  `internal` type of another assembly, and it would ignore module switches.
- **The module's generated code calls `AddElarionSettings` itself**: the host would silently get the in-process store
  and lose admin settings on restart; refusing to start is the fail-closed choice.
- **`SetUnlessPinnedAsync` per setting** (the trial's copied helper): the handler computes "changed" itself and cannot
  refuse a form as a whole before it has written part of it.
