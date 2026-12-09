---
type: Architecture Decision Record
title: "ADR-0187: Shared JSON roots are what the modules reach"
description: "An assembly marked [assembly: SharedJsonMetadata] that holds modules shares the types under no module its modules' roots reach, computed in that compilation; an assembly without modules keeps ADR-0180's rule, narrowed to types that can be contracts: no generated type, nothing derived from a System or Microsoft type, nothing implementing a Microsoft interface, and only classes with a public instance property or declared derived types. No per-type marker."
status: stable
---
# ADR-0187: Shared JSON roots are what the modules reach

- Status: Accepted (implemented 2026-12-09)
- Date: 2026-12-09
- Amends: [ADR-0180](0180-shared-json-metadata-is-described-once.md) (the rule for the roots, and the rejected
  alternative "the types modules actually reach")
- Related: [ADR-0149](0149-json-metadata-is-found-and-checked-per-module.md), [ADR-0140](0140-the-module-model.md)
  (membership), [ADR-0006](0006-incremental-source-generator-conventions.md),
  [spec 0041](../../specs/0041-shared-json-metadata.md)

## Context

ADR-0180 gave an assembly marked `[assembly: SharedJsonMetadata]` one generated class for "every public, non-generic
class, record or enum under no module that derives from no framework type and that the planner describes". The rule
was written for a shared-kernel library, which is compiled before the modules that reach its types and so cannot see
them.

An EF Core application moved onto the next generation keeps its modules and its shared types in one assembly. Marked,
it got shared metadata for 78 types: its EF Core entities, its `IEntityTypeConfiguration<T>` classes (a sealed class
with a public parameterless constructor is an object without properties, which the planner describes), its services,
and every type those reach. The generated source grew instead of shrinking. Unmarked, every module described the
types it shares with another module again. Neither was what the attribute promises.

The assembly that holds modules is not in the library's position: its modules' roots are in the same compilation, so
the types they reach are known exactly. The rejected alternative of ADR-0180, "the types modules actually reach", was
rejected as unknowable from a library; it is knowable here.

## Decision

**An assembly with modules shares what its modules reach.** When the assembly that asks for shared metadata declares a
module (`[AppModule]`), its shared roots are the types its modules' roots reach (requests, responses, items, declared
errors, events, actor state, `[SqlJson]` properties, ADR-0149) that the assembly declares under no module, nested
types included, whose definition is not generic. They are computed in that compilation by the planner that writes the
modules' metadata: each module root's closure is walked, stopping at a type another assembly's shared context covers,
and a root whose closure cannot be described contributes nothing, as in the module's own metadata. Accessibility does
not matter: an internal type a module reaches is shared as well, since only this assembly's modules can reach it. The
shared class then describes the closure of these roots, the modules leave them out, and `ELRPC016` runs the same
computation, as before.

**An assembly without modules keeps ADR-0180's rule, narrowed to types that can be contracts.** A root is a public
(along its containing types), non-generic, non-static enum, or a class (a record included) that:

1. is not generated: declared only in generated files, or marked `[GeneratedCode]` or `[CompilerGenerated]`;
2. derives from no type of a `System` or `Microsoft` namespace but `object`, which leaves out attributes, exceptions,
   converters, JSON contexts and an EF Core `DbContext` (ADR-0180 had this);
3. implements no interface of a `Microsoft` namespace, which leaves out an `IEntityTypeConfiguration<T>`, an
   `IDesignTimeDbContextFactory<T>`, a hosted service and an options setup;
4. has a public instance property, its own or inherited (a record's `EqualityContract` does not count), or declares
   derived types with `[JsonDerivedType]`, which leaves out services, handlers and other classes that hold no data, and
   keeps a polymorphic base whose properties are all on its derived types.

An entity under no module still passes: it holds data, and the library cannot know that no module reaches it. A library
that mixes contracts with entities keeps its contracts in an assembly of their own, or announces a hand-written
context, as ADR-0180 already advised.

**No per-type marker.** The reached rule makes the case that needed a marker precise without one; the library rule is
the case where a team can split the assembly or write a context.

## Measurement

`SharedJsonMetadataGeneratorTests.ASingleAssemblyWithModules_SharesTheTypesItsModulesReach_AndDescribesEachOnce`: two
modules and three shared types in one assembly, beside an entity, its configuration, a context and a service under no
module, and an unreached record. Under ADR-0180's rule the shared class described 10 types (the entity and its `Guid`,
the configuration, the service and the unreached record among them); under this rule it describes the 5 the modules
reach (three types, a list of runs and `string`), and no shared type is described twice across the assembly's classes.
The Notebook sample, a kernel without modules, generates the same metadata as before: its types are records and enums
with properties.

## Consequences

- An application whose modules and shared types live in one assembly adds the attribute and gets metadata for what the
  modules exchange, and nothing else; an entity or a configuration class enters the shared metadata only when a contract
  reaches it, in which case a module would describe it anyway.
- A type under no module that only another assembly's modules reach is not shared by an assembly that has modules; those
  modules describe it themselves. Such a type belongs in a library without modules.
- The rule for a library still cannot know which public types modules reach. It is narrower, not exact.
- Adding a module to a library changes its rule: its shared class then describes what its own modules reach, and
  referencing assemblies' modules describe the rest themselves. The published page says so.

## Rejected alternatives

- **An opt-in `[SharedJson]` marker on each type.** Rejected again, as in ADR-0180: every root has to be marked, a
  forgotten mark silently duplicates again, and with the reached rule the assembly that holds modules needs no marks.
  A library that wants a selection writes a context.
- **The reached rule for libraries too, through the modules of referencing assemblies.** The library is compiled first;
  its class cannot depend on what later compilations reach.
- **Share only the types two or more modules reach.** Exact about duplication, but a type a second module starts to
  reach would move from a module's class to the shared class, and the announcement would change with it; sharing what
  any module reaches keeps the shared set stable as modules grow.
- **Exclude entities by recognizing EF Core types (`[Table]`, `DbSet<T>` properties of a context).** Ties a
  JSON rule to one persistence framework; the reached rule already leaves unreached entities out where it can know.
- **Exclude every type that implements any interface.** Contracts implement `IQuery`, `IIntegrationEvent` or
  `IEquatable<T>`; a `Microsoft` interface is the precise signal of infrastructure.
