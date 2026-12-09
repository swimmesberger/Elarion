---
type: Specification
title: "Spec 0022: JSON metadata"
description: "A module's JSON contexts are found by the membership rule instead of a hook, a handler contract type in no context fails the build with a code fix, and Elarion's generator emits the metadata of the contract shapes it supports so a hand-written context remains only for the rest."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T10:00:00Z }
status: stable
---
# Spec 0022: JSON metadata

This spec builds decision 11 of the [next generation](../docs/next-gen.md): JSON metadata stays source-generated on
every host tier, and the hand-written list shrinks in two stages. The decisions are in
[ADR-0149](../docs/decisions/0149-json-metadata-is-found-and-checked-per-module.md); the published page is
[Serialization](../docs/capabilities/serialization.mdx).

## Intent

A developer who adds a handler to a module should not have to tell the framework where its JSON metadata is, and
should learn at build time, not on the first call, that a contract type has none. Stage one finds the module's
contexts and makes a missing line an error with a fix. Stage two removes the line for the shapes Elarion's generator
can describe itself.

## User scenarios

### A module's context is contributed without a hook (P1)

**Given** a module `Clients` and a `ClientsJsonContext` under its namespace, **when** the host calls `AddElarion`,
**then** the canonical options resolve the context's types, and the module class declares no
`GetJsonTypeInfoResolver()`.

**Given** a module part assembly with a context, **when** the part's registration runs, **then** the context is
contributed under the part's module switch.

**Given** a context under no module's namespace, **when** the host does nothing, **then** it is not contributed; the
host contributes it with `ConfigureElarionJson`.

### A missing contract type fails the build (P1)

**Given** a handler of a module on a transport whose request type no context of the module lists or reaches, **when**
the assembly compiles, **then** `ELRPC016` is an error on the handler that names the type and the module.

**Given** that error, **when** the developer applies the code fix, **then** the module's context gains
`[JsonSerializable(typeof(T))]` (with a `TypeInfoPropertyName` for a nested type), or, when the module has none,
`{Module}JsonContext` is created beside the module class, and the build passes.

### A module of ordinary records needs no context (P1)

**Given** a module whose handlers take and return records, classes, enums and collections of them, and no
`JsonSerializerContext`, **when** the host calls `AddElarion`, **then** the canonical options read and write every
request and response, and the build reports no `ELRPC016`.

**Given** a module that publishes an integration event, keeps actor state, or stores a `[SqlJson]` property of a
record type, **when** the framework serializes it, **then** the generated metadata serves it without a context.

**Given** a contract type System.Text.Json writes as `{"id":1,"name":"a"}` from its own generated context, **when**
it is written through the generated metadata, **then** the output is the same, and reading it back gives an equal
value; a payload System.Text.Json's metadata refuses (a missing required member, a null for a non-nullable member) is
refused the same way.

### A shape the generator cannot describe stays a context's (P2)

**Given** a handler whose response is a struct (or reaches a field, extension data, a generic object type), and no
context lists it, **when** the assembly compiles, **then** `ELRPC016` is an error that says why the generator does not
describe it, and the code fix adds it to a context.

**Given** a type a context lists that the generator also describes, **when** it is resolved, **then** the context's
metadata wins.

## Requirements

- **FR-001**: The generated registration of a module contributes the `Default` instance of every
  `JsonSerializerContext` that belongs to the module by the membership rule (ADR-0140), in the ordinal order of the
  contexts' full names, inside the module's switch.
- **FR-002**: A context of a module part assembly is contributed by the part's registration.
- **FR-003**: A context in a `[assembly: ModuleContracts]` assembly or under no module is not contributed.
- **FR-004**: `GetJsonTypeInfoResolver()` is not a module hook; the bootstrapper emits no
  `GetAllJsonTypeInfoResolvers()`; the module manifest carries no hook flag.
- **FR-005**: `ELRPC016` is an error on a module's `[Handler]` on a transport whose request or response type
  (`Result<T>` unwrapped), declared in the module's assembly or contract assembly, no context of the module lists or
  reaches.
- **FR-006**: A code fix for `ELRPC016` adds the missing `[JsonSerializable]` to the module's first context, or
  creates `{Module}JsonContext` in the module's namespace when it has none.
- **FR-007**: The samples declare no `GetJsonTypeInfoResolver()` and build without `ELRPC016`.
- **FR-008**: For every module, the module defaults generator emits `{ModuleClass}ElarionJsonMetadata`, a public sealed
  `JsonSerializerContext` in the module's namespace with a `Default` instance, holding `JsonMetadataServices` metadata
  for each root of the module (handler and stream handler contracts, integration and client events, actor state,
  `[SqlJson]` properties) whose whole closure the generator describes, and nothing when no root qualifies.
- **FR-009**: The module's registration contributes the generated metadata after the module's contexts, so a type a
  context lists keeps the context's metadata.
- **FR-010**: The generated metadata matches System.Text.Json's generated metadata for the shapes both describe:
  property names and order, required and nullable members, constructor binding with defaults, `init` and
  `[JsonInclude]` setters without reflection, number handling, converters, enums and polymorphism.
- **FR-011**: A root that reaches a shape the generator does not describe is not described at all; `ELRPC016` reports
  it, when no context of the module lists or reaches it, for a handler or stream handler on a transport, an event, an
  actor state or a `[SqlJson]` property, with the reason in the message.
- **FR-012**: The samples have no hand-written module context.

## Success criteria

- **SC-001**: Every sample builds with zero warnings and its tests pass, with no module hook for JSON.
- **SC-002**: The generator tests show a module's, a module part's and a nested-namespace context contributed, and a
  context under no module not contributed.
- **SC-003**: The analyzer tests show the error for a missing request, response and collection response, and none
  for a listed, reached, framework or in-process type; the code fix tests show both fixes.
- **SC-004**: The parity tests write and read the same JSON, and describe the same properties, through the generated
  metadata as through a System.Text.Json context, and refuse the same payloads.
- **SC-005**: Every sample builds and passes its tests with no module context; Billing's exported schema is
  unchanged; the EF-free sample publishes with NativeAOT with no trim or AOT warning and serves its endpoints.
- **SC-006**: Reading and writing a contract through the canonical options costs the same time and allocation with
  the generated metadata as with a System.Text.Json context.

## Out of scope

- Finding a context in a contract assembly (ADR-0149 says why).
- Reflection-based metadata on any host tier (decision 11 rejects it).
- Describing structs, generic object types, interfaces, unions, fields and extension data (ADR-0149 says why).
- The serialize fast path System.Text.Json's generator writes: the canonical chain never runs it.

## Decisions

- Contexts are contributed by the module's registration, not by the bootstrapper, so a test host that composes one
  module gets its metadata.
- The created context is `internal sealed`: nothing outside the module names it.
- The generated metadata class is `public`: a test or a client composes it by name, as the samples' tests do.
- [Spec 0041](0041-shared-json-metadata.md) narrows FR-008: a module's generated metadata leaves out the types a shared
  JSON context covers, and its registration contributes that context.
