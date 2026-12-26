---
type: Plan
title: "Plan for spec 0119: what a module no longer writes by hand"
description: "Generic accessors for the JSON metadata, a framework adapter of the client generator, typed snapshot contributors in the schema, and labels through the schema's per-parse error map."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: stable
---
# Plan for spec 0119

Four commits, one per part, each with its tests, page and changelog entry. They do not depend on each other.

## JSON metadata

- `JsonMetadataPlanner.ObjectShape` and `DescribeProperty` stop refusing a closed generic class, as the type itself
  or as its base. Refused still: a type that reaches itself with ever deeper arguments (`Node<List<T>>` in `Node<T>`),
  which has no end, and a nested type that repeats a type parameter name of its container. `RootsOf` does not change.
- `JsonMetadataEmitter` writes the setters of a generic type into one generic holder class per type definition
  (`static class Accessors_n<T>` with `[UnsafeAccessor]` over `OffsetPage<T>`). Checked on .NET 11: an accessor whose
  signature names the closed type throws `InvalidProgramException`, the generic holder works. The holder repeats the
  definition's constraints.
- Tests: the parity tests with System.Text.Json for both page types and an application's generic record, `ELRPC016`, a
  shared item type, and a paged operation in `Elarion.AotHost` with its smoke test.
- The contexts of the two samples that list pages go.

## Client hook

- `module-client-source.ts` beside `start-adapter-source.ts`; `--framework` gains `elarion-ui`. The generator knows which
  blocks it wrote, so it imports exactly those (`rpcLimits`, `rpcSortKeys`, `rpcMaxSortLevels`, `rpcPresets`,
  `decisionQuestion`).
- The row types in `Elarion.Jobs`' `client.ts` move to `types.ts`.
- The `elarion-module` template does not use the UI packages (spec 0051) and stays as it is.
- Tests: snapshot, type check against the headless package, both schemas with and without each block.

## Session sections

- `IClientSnapshotContributor` is replaced by `IClientSnapshotContributor<TSection>` with a static `SectionName` and
  `ValueTask<TSection?> GetSectionAsync`; registration is
  `AddElarionClientSnapshotContributor<TContributor, TSection>(resolver)`. It leaves a descriptor (name, type) that the
  exporter reads, so no contributor is constructed for the export.
- The schema gets `capabilities.sections`: name to JSON schema. The generated client gets `ClientSnapshotSections`, and
  `getSection<K extends keyof ClientSnapshotSections>(name: K)`.
- Rejected: a hand-kept TypeScript type in an npm package. It covers one section, and nothing notices when it differs from
  the C# record.

## Validation messages

- `elarion-ui-headless` only: `validateWithSchema` passes an error map per parse where the schema offers it. Zod 4 asks a
  schema's own message first, then this map, which is the order FR-015 needs (checked with 4.6.7), and hands the map the
  input, which tells a missing value from a wrong one. Without such a function it validates through Standard Schema and
  keeps the messages (FR-017). The package still imports no schema library.
- Upload refusals carry their code and limits in the issue's `params`; they are worded after the parse.
- `createForm` takes the labels as a function, so a changed locale is used from the next validation on.
- `src/elarion-ui` is not touched, so the branch that changes `FormField` and the dialogs merges without conflict there;
  `labels.ts` gets a separate block of keys.
