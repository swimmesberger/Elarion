---
type: Specification
title: "Spec 0049: a module's client carries its capability vocabulary"
description: "The TypeScript client generator writes vocabulary.ts when it generates from a module schema: the module's name, permissions, flags and roles as constants and literal unions, and a ModuleVocabulary that binds a packaged UI module's contribution kit, so its when clauses are checked against the operations the module has."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T22:00:00Z }
status: stable
---
# Spec 0049: a module's client carries its capability vocabulary

This spec changes what the TypeScript client generator writes for a schema exported for one module, described on the
published [TypeScript client](../docs/capabilities/transports/typescript-client.mdx) page (the module schema section)
and in [Packaged modules](../docs/packaged-modules.md) section 8.2. The decision and its rejected alternatives are in
[ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md). How it is built is in the [plan](0049-module-client-vocabulary.plan.md).

## Intent

A packaged UI module binds its contribution kit to its module's capability vocabulary, so that its `when` clauses
name only the module and the permissions its operations have. Today the generator writes that vocabulary only into
`session-client.ts`, which it emits only for a schema that exposes `elarion.session`; a module schema never does, so
the generator run over it writes no vocabulary, and the UI package declares its module name and a union of its
permissions by hand. A renamed or removed operation then leaves a `when` clause that still compiles and hides an item
for good. With this change the generator writes `vocabulary.ts` for a module schema: the module's name, permissions,
flags and roles as constants and literal unions, and a `ModuleVocabulary` the contribution kit takes as it is. After a
regeneration, a `when` clause naming a capability the module no longer has fails to compile.

## User scenarios

### Bind a UI package's contribution kit to its module's vocabulary (P1)

1. Given a module schema with `"module": "TimeTracking"` and the permissions `timeTracking.book` and
   `timeTracking.listEntries`, when the generator runs over it, then it writes `vocabulary.ts`, which exports
   `Modules` with `TimeTracking`, `ModuleName` as `"TimeTracking"`, `Permissions.timeTracking.book` and
   `Permissions.timeTracking.listEntries`, `PermissionName` as the union of both, and `ModuleVocabulary`.
2. Given a manifest defined with `createContributionKit<ModuleVocabulary>()`, when a `when` clause names
   `{ permission: "timeTracking.listEntrys" }` or `{ module: "Invoicing" }`, then it does not compile.
3. Given that manifest and a `when` clause `{ permission: Permissions.timeTracking.listEntries }`, when the module's
   operation is removed and the schema exported and generated again, then the clause does not compile.

### A module with flags and roles (P2)

1. Given a module schema whose module exposes the flag `timeTracking.rounding` and whose handlers require the role
   `approver`, when the generator runs over it, then `vocabulary.ts` exports `Flags` and `FlagName` with the flag and
   `Roles` and `RoleName` with the role.
2. Given a module schema that declares no flag and no role, when the generator runs over it, then `vocabulary.ts`
   exports neither `Flags` nor `Roles`, `FlagName` and `RoleName` are `never`, and a `when` clause naming any flag or
   role does not compile.

### The manifest still joins the application (P2)

1. Given a packaged UI module whose manifest is bound to its generated `ModuleVocabulary`, when an application
   composes it with `elarionUiModules()`, then the application builds and its registry holds the manifest.

### Every other schema is unchanged (P3)

1. Given a schema exported for a whole host (no `module`), when the generator runs over it, then it writes no
   `vocabulary.ts` and every other file it writes is byte-identical to before.
2. Given a module schema, when the generator runs over it, then `rpc-types.ts`, `rpc-schemas.ts` and `rpc-client.ts`
   are byte-identical to before.

## Requirements

- FR-001: The generator MUST write `vocabulary.ts` when the schema names a module (the top-level `"module"`), and
  MUST NOT write it otherwise.
- FR-002: `vocabulary.ts` MUST export `Modules`, a constant object holding the schema's module name as key and value,
  and `ModuleName`, the literal type of that name.
- FR-003: `vocabulary.ts` MUST export the schema's permissions as `Permissions`, a constant object nested by resource
  and then verb whose values are the permission names, and `PermissionName`, the union of those names.
- FR-004: `vocabulary.ts` MUST export the flags the schema's module exposes as `Flags` and `FlagName`, and the
  schema's roles as `Roles` and `RoleName`, each a constant object keyed and valued by name and the union of its
  values.
- FR-005: For an axis the schema declares no name on, `vocabulary.ts` MUST NOT export the constant object and MUST
  export the type as `never`.
- FR-006: `vocabulary.ts` MUST export `ModuleVocabulary`, with `module`, `permission`, `flag` and `role` typed as
  `ModuleName`, `PermissionName`, `FlagName` and `RoleName`, which `createContributionKit` and
  `createRouteGuards` of `@swimmesberger/elarion-contributions` accept as their vocabulary.
- FR-007: `vocabulary.ts` MUST import nothing and MUST compile under `strict` with `moduleResolution: NodeNext`.
- FR-008: The generator's command line MUST take `--vocabulary <file>` to name the file, and the API the matching
  option, as it does for its other files.
- FR-009: Writing `vocabulary.ts` MUST NOT change any other file the generator writes for the same schema.
- FR-010: The TimeTracking UI package of the Billing sample MUST bind its contribution kit to its generated
  `ModuleVocabulary` and name its module and permission in `when` clauses through the generated constants, and the
  Billing application MUST build with it.

## Success criteria

- SC-001: A packaged UI module declares no capability name by hand: its module name and every permission, flag and
  role in its `when` clauses come from the generated file.
- SC-002: A misspelled or removed capability in a packaged UI module's `when` clause is reported by the type check of
  the UI package, before the application is built.
- SC-003: Regenerating the client of an application's own schema produces no diff.

## Out of scope

- The vocabulary of an application's schema: `session-client.ts` keeps carrying it, unchanged.
- A check that a module's vocabulary is contained in the composing application's vocabulary; the application's
  registry stays typed with the default vocabulary every module's vocabulary is assignable to (ADR-0165).
- Writing the UI module marker of `package.json` from the generated module name, or checking that the manifest's
  `name` matches it; a UI package may spell its manifest's `name` with the generated constant.
- A session client for a module schema: a packaged UI module reads capabilities through the shell, not its own
  snapshot.

## Decisions

- [ADR-0032](../docs/decisions/0032-frontend-contribution-model.md): the typed capability vocabulary.
- [ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md): the module schema and its client; this
  spec amends its decision 6, which held that nothing new is generated for a module schema.
- [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md): the packaged UI module and the
  application's registry.
- [ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md): a module schema's client writes its vocabulary to `vocabulary.ts`.
