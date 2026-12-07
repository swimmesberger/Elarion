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

## Success criteria

- **SC-001**: Every sample builds with zero warnings and its tests pass, with no module hook for JSON.
- **SC-002**: The generator tests show a module's, a module part's and a nested-namespace context contributed, and a
  context under no module not contributed.
- **SC-003**: The analyzer tests show the error for a missing request, response and collection response, and none
  for a listed, reached, framework or in-process type; the code fix tests show both fixes.

## Out of scope

- Finding a context in a contract assembly (ADR-0149 says why).
- Reflection-based metadata on any host tier (decision 11 rejects it).

## Decisions

- Contexts are contributed by the module's registration, not by the bootstrapper, so a test host that composes one
  module gets its metadata.
- The created context is `internal sealed`: nothing outside the module names it.
