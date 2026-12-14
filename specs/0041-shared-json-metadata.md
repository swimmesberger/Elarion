---
type: Specification
title: "Spec 0041: shared JSON metadata"
description: "A type many modules reach is described once: an assembly marked [assembly: SharedJsonMetadata] gets one generated metadata class for its shared-kernel types, a hand-written context can be announced with [assembly: SharedJsonContext], and every module leaves the types a shared context covers out of its own generated metadata and contributes the context instead."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-09T12:00:00Z }
status: stable
---
# Spec 0041: shared JSON metadata

This spec changes the generated JSON metadata of [spec 0022](0022-json-metadata.md), described on the published
[Serialization](../docs/capabilities/serialization.mdx) page. The decision is
[ADR-0180](../docs/decisions/0180-shared-json-metadata-is-described-once.md); how it is built is in the
[plan](0041-shared-json-metadata.plan.md).

## Intent

A module's generated JSON metadata describes every type its contracts reach. When many modules reach the same
shared-kernel types, each describes them again, though the canonical options use only the first copy: an application
with 24 modules reaching 13 formatted-text types generated 24 copies of them. With this change a shared-kernel assembly
asks once for its metadata, or announces a context it wrote, and every module leaves those types out and contributes
the shared metadata instead, so a type is described once however many modules reach it.

## User scenarios

### A shared assembly describes its types once (P1)

- Given an assembly marked `[assembly: SharedJsonMetadata]` with public records and enums under no module, when it
  builds, then it holds one `ElarionSharedJsonMetadata` in its root namespace describing them and every type they
  reach, announced with `[assembly: SharedJsonContext]`.
- Given the same assembly without the attribute, when it builds, then it holds no shared metadata.
- Given a public type of it the generator cannot describe, an internal type, a generic type, a static class, an
  attribute or an exception, when it builds, then the shared metadata does not describe it as a root.
- Given such an assembly without modules that also holds an `IEntityTypeConfiguration<T>` class, a `DbContext`
  subclass, a service without properties, a record without properties and a `[GeneratedCode]` type, when it builds, then
  none of them is a root, and an enum, a record with properties and a polymorphic base without properties are.

### An assembly with modules shares what they reach (P1)

- Given one assembly marked `[assembly: SharedJsonMetadata]` with two modules, shared types under no module both reach,
  and an entity, its configuration, a context, a service and a record under no module no contract reaches, when it
  builds, then the shared metadata describes the reached types and what they reach, and nothing else, and no shared type
  is described in more than one generated class of the assembly.

### A module leaves the shared types out (P1)

- Given a module of another assembly whose request reaches shared types as a property, a constructor parameter, a list
  element, a nullable, a dictionary key and a polymorphic base, when it builds, then its generated metadata describes
  none of the shared types and its registration contributes the shared metadata.
- Given that module composed alone into the canonical options, when a request is read and written, then the JSON is
  what the whole metadata writes, and the shared types' metadata is the shared class's.
- Given two modules that reach the shared types composed together, then the shared metadata is in the options once.
- Given a module whose types are all shared, when it builds, then it gets no metadata class of its own and still
  contributes the shared metadata.
- Given modules in the assembly that holds the shared types, when it builds, then they leave those types out too.
- Given a shared library without the attribute, when a module builds, then the module describes the types itself.

### A hand-written context is shared (P2)

- Given a library that announces a public context with `[assembly: SharedJsonContext(typeof(Context))]`, when a module
  reaches a type the context lists, then the module leaves it out and contributes the context.
- Given an announced context a module of another assembly cannot contribute, then the module describes its types
  itself, and the library's build fails with `ELRPC030`.

### The build check agrees (P1)

- Given a module record that reaches a shared type only the shared assembly can describe, when it builds, then
  `ELRPC016` is not reported; without the shared metadata it is.
- Given a module record that reaches a type the shared metadata does not describe, when it builds, then `ELRPC016` is
  reported, as before.

## Requirements

- **FR-001**: An assembly marked `[assembly: SharedJsonMetadata]` MUST get one generated `ElarionSharedJsonMetadata` in
  its root namespace, a public `JsonSerializerContext` with a public static `Default`, describing its shared roots
  (FR-012, FR-013) whose closure the generator describes, with every type of those closures.
- **FR-002**: The shared metadata MUST be announced with `[assembly: SharedJsonContext]` listing the types of its closure
  that are declared in the assembly or are arrays, collections or nullables of them, and no other type.
- **FR-003**: A module MUST leave a type a usable shared context covers out of its generated metadata, and MUST NOT
  describe the types reached only through it.
- **FR-004**: A module whose generated metadata leaves out a type of a shared context MUST contribute that context
  through its registration, after its own contexts and metadata, at most once in the canonical options however many
  modules contribute it.
- **FR-005**: A module whose types are all covered MUST get no generated metadata class.
- **FR-006**: The modules of the assembly marked `[assembly: SharedJsonMetadata]` MUST leave its shared types out as the
  modules of a referencing assembly do.
- **FR-007**: A hand-written context announced with `[assembly: SharedJsonContext]` MUST cover the types its
  `[JsonSerializable]` attributes and the attribute list, under the rule of FR-002.
- **FR-008**: An announced context that is not a public, non-generic, non-abstract `JsonSerializerContext` with a public
  static `Default` MUST be ignored by modules, and MUST be reported as `ELRPC030`, an error, where it is announced.
- **FR-009**: `ELRPC016` MUST count a type a usable shared context covers as covered, the same way the generator leaves
  it out.
- **FR-010**: Reading and writing a module's contract through the canonical options MUST give the same JSON with the
  shared types left out as with them described by the module, for every shape the generator describes.
- **FR-011**: The shared metadata MUST work in an application published with NativeAOT and trimming.
- **FR-012**: In an assembly that declares a module, the shared roots MUST be the types the modules' roots reach that the
  assembly declares under no module and whose definition is not generic, computed in that compilation, and no other
  type (ADR-0187).
- **FR-013**: In an assembly that declares no module, the shared roots MUST be its public, non-generic, non-static
  enums, and its public, non-generic, non-static classes and records under no module that are not generated (only in
  generated files, or marked `[GeneratedCode]` or `[CompilerGenerated]`), derive from no `System` or `Microsoft` type but
  `object`, implement no `Microsoft` interface, and hold a public instance property or declare `[JsonDerivedType]`
  (ADR-0187).

## Success criteria

- **SC-001**: For five modules that each reach the same ten shared types, the generated metadata describes each shared
  type once instead of five times, and the generated code shrinks by more than half.
- **SC-002**: A module compiled against a shared library and composed alone reads and writes its contract with the
  same JSON as before.
- **SC-003**: Every sample builds with zero warnings and its tests pass.

## Out of scope

- Finding the types modules of a referencing assembly reach from the shared assembly, which is compiled before them.
- Marking single types as shared; the assembly is the unit (ADR-0187 rejects a per-type marker again).
- Sharing between module assemblies through a `[assembly: ModuleContracts]` assembly, where no generator writes JSON metadata.
- Counting the types a hand-written shared context reaches without listing them.

## Decisions

- [ADR-0180](../docs/decisions/0180-shared-json-metadata-is-described-once.md): the opt-in, the rule for the roots, the
  announcement and the rejected alternatives; it amends
  [ADR-0149](../docs/decisions/0149-json-metadata-is-found-and-checked-per-module.md).
- [ADR-0187](../docs/decisions/0187-shared-json-roots-are-what-the-modules-reach.md): the roots of an assembly with
  modules are what its modules reach, and those of a library are narrowed to types that can be contracts; it amends
  ADR-0180.
