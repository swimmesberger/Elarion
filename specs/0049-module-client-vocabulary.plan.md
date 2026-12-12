---
type: Plan
title: "Plan 0049: a module's client carries its capability vocabulary"
description: "How spec 0049 is built: the vocabulary emitter of the session client is shared and takes the fallback of an empty axis, a new vocabulary-source module writes vocabulary.ts for a schema with a module, the CLI and API gain the file name option, generator tests pin the output and type-check it under NodeNext, and the TimeTracking UI package switches to it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T22:00:00Z }
status: stable
---
# Plan 0049: a module's client carries its capability vocabulary

How [spec 0049](0049-module-client-vocabulary.md) is built. The decision is
[ADR-0200](../docs/decisions/0200-a-module-schema-s-client-writes-its-vocabulary.md).

## State

Implemented 2026-12-12, not yet merged. Regenerating the Billing application's client and the TimeTracking module's
client changes no existing file; the module's gains `vocabulary.ts` (FR-009, SC-003).

## Modules that change

- `src/elarion-client-generator/src/session-client-source.ts`: `vocabularySection` moves to a new
  `vocabulary-source.ts` and takes the type of an empty axis (`string` for the session client, as today, `never` for a
  module). The session client's output stays byte-identical (FR-009, SC-003).
- New `src/elarion-client-generator/src/vocabulary-source.ts`: `generateVocabularySource` writes the header, the
  module's `Modules`/`ModuleName` from the schema's top-level `module` (its entry in `capabilities.modules` gives the
  flags), `Permissions`, `Flags`, `Roles` from `capabilities`, and `ModuleVocabulary` (FR-002 to FR-007). It imports
  nothing, so `--import-extension` does not touch it.
- `src/elarion-client-generator/src/generate.ts` and `schema.ts`: `vocabularyFileName` option (default
  `vocabulary.ts`), `vocabularyFileName`/`vocabularySource` on the result, set only when `schema.module` is present
  (FR-001, FR-008).
- `src/elarion-client-generator/src/cli.ts`: `--vocabulary <file>`, written like the other optional files, and the
  help text.
- `samples/Billing/suite/time-tracking/web`: `npm run gen:rpc` writes `src/generated/vocabulary.ts`; `src/index.ts`
  drops its hand-written `ModuleName`/`PermissionName`, binds `createContributionKit<ModuleVocabulary>()`, uses
  `Modules.TimeTracking` and `Permissions.timeTracking.listEntries`, and re-exports the generated `ModuleName` and
  `PermissionName` types it exported before (FR-010).

## Why the module name comes from `module`

A module schema's `capabilities.modules` holds the module only when it is enabled at export; the top-level `module` is
always there and is what `rpcModule` is written from. Using it keeps `ModuleName` and `rpcModule` the same name.

## Tests

In `src/elarion-client-generator/tests/generate.test.ts`, each named `spec 0049, <story> <n>` after the spec's story
(bind the kit, flags and roles, joins the application, unchanged) and its acceptance scenario:

- The `when` clauses are type-checked under `strict`, `module`/`moduleResolution: NodeNext` against a stand-in of
  `@swimmesberger/elarion-contributions` (its `Vocabulary`, `Extract` axis, `WhenClause`, `ModuleManifest` and
  `createRouteGuards`): the generator's tests do not depend on that package. `@ts-expect-error` marks a misspelled
  permission, a foreign module, and, for a module without flags and roles, a flag and a role.
- Unchanged 1 and 2 generate from the Billing sample's committed schemas with the source labels of their `gen:rpc`
  scripts and compare every file with the committed `src/generated`: the application's session client and core files,
  and the module's core files and `vocabulary.ts`. A sample regenerated with an older generator fails them, which is
  what a stale committed client is.
- FR-007: every file of a module schema type-checks under NodeNext, with `.ts` imports and a renamed vocabulary file.

The real kit is checked by the sample: regenerate, `npm run typecheck` in the UI package,
`npm --prefix samples/Billing/Billing.Web run build`.

## Documentation

- `docs/capabilities/transports/typescript-client.mdx`: `vocabulary.ts` in the file table and the module schema
  section.
- `docs/packaged-modules.md` section 8.2: the example imports from `./generated/vocabulary.js`, and the paragraph
  says the generated file carries the vocabulary.
- ADR-0200, listed in `docs/decisions/index.md`, with a `docs/log.md` entry.
- `CHANGELOG.md`: the generator writes `vocabulary.ts` for a module schema.
