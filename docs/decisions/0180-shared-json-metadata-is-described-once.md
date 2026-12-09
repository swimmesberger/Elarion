---
type: Architecture Decision Record
title: "ADR-0180: Shared JSON metadata is described once"
description: "An assembly marked [assembly: SharedJsonMetadata] gets one generated ElarionSharedJsonMetadata for every public type under no module that Elarion's generator can describe, announced with [assembly: SharedJsonContext]; a module of any assembly leaves the types a shared context covers out of its own generated metadata and contributes the context instead, once; ELRPC016 counts them as covered, and ELRPC030 refuses an announcement no module can contribute."
status: stable
---
# ADR-0180: Shared JSON metadata is described once

- Status: Accepted (implemented 2026-12-09; the rule for the roots amended by
  [ADR-0187](0187-shared-json-roots-are-what-the-modules-reach.md))
- Date: 2026-12-09
- Amends: [ADR-0149](0149-json-metadata-is-found-and-checked-per-module.md) (stage two: the closure of a module's
  roots)
- Related: [ADR-0023](0023-canonical-json-serialization.md) (the canonical options, first match wins),
  [ADR-0140](0140-the-module-model.md) (membership), [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md)
  (generation on reference), [ADR-0006](0006-incremental-source-generator-conventions.md),
  [spec 0041](../../specs/0041-shared-json-metadata.md)

## Context

Since stage two of ADR-0149, Elarion's generator writes `{ModuleClass}ElarionJsonMetadata` for each module: its roots
and every type they reach. An application on the next generation has 24 modules that each reach the same 13
formatted-text types of a shared library; every module's class described those 13 types again. Only one copy is used
at run time, since the canonical options take the first resolver that answers for a type, so the other 23 are generated
code, compile time and registration for nothing.

A module's class described the whole closure because the generator had no way to know that another resolver would
answer for a type. The question was whether it may leave a type out at all.

## The premise

It may. Metadata written with `JsonMetadataServices` names the type of a property, a collection's element, a
dictionary's key, a nullable's underlying value, a derived type and a constructor parameter, but does not hold their
`JsonTypeInfo`: System.Text.Json resolves each through the options the metadata was created for, which for the
canonical options is the whole resolver chain. A module's class that leaves type T out still describes a property of
type T, a `List<T>`, a `T?` and a polymorphic base T with its derived types, and the chain finds T's metadata in
another resolver, for writing and for reading.

`SharedJsonMetadataPremiseTests` holds it for every shape the planner describes: the module's generated metadata with
the shared types filtered out, chained before a System.Text.Json context of only those types, writes and reads what a
context of the whole closure writes, through a constructor parameter, a settable property, a list, a read-only list of
a polymorphic base, a nullable reference, a nullable enum and a dictionary key; without the second resolver it throws.
No shape failed, so no shape is kept per module for this reason.

## Decision

**An assembly asks for shared metadata with `[assembly: SharedJsonMetadata]`.** The generator then writes one
`{RootNamespace}.ElarionSharedJsonMetadata`, a public `JsonSerializerContext` like a module's class, for its shared
roots: every public, non-generic class, record or enum the assembly declares under no module (nested types included),
that derives from no framework type (an attribute, an exception, a converter, a context) and that the planner of ADR-0149
describes, with every type they reach. A root the planner does not describe is skipped; a module that reaches it
describes it or reports it, as before. The class describes its whole closure, including a type another shared context
covers, so it depends on no other resolver: a module that contributes it needs nothing more.

**The class announces itself.** Its file carries `[assembly: SharedJsonContext(typeof(ElarionSharedJsonMetadata),
typeof(…), …)]`, listing the types of its closure that are declared in the assembly or are arrays, collections or
nullables of them (`List<Run>`, `RunStyle?`). A primitive, a `List<string>`, is every module's own: a module that reaches
only those depends on no shared context. The attribute is public, in `Elarion.Abstractions.Serialization`, and is read
from the referenced assembly's metadata.

**A hand-written context can be announced the same way.** `[assembly: SharedJsonContext(typeof(FormattingJsonContext))]`
in a library makes the context shared: it covers the types its own `[JsonSerializable]` attributes list (and any the
attribute lists), under the same rule. Such a library needs only `Elarion.Abstractions`. A type the context reaches but
does not list is not counted: computing System.Text.Json's closure from metadata could only be broader than what it
generated, and a type wrongly counted as covered fails at run time.

**A module leaves covered types out.** When the planner walks a module's root and meets a type a shared context covers,
it does not describe it and does not walk past it, and the module's registration contributes that context after the
module's own contexts and class, guarded with `if (!o.TypeInfoResolvers.Contains(X.Default))`; the canonical options
also compose each instance once. Every module that reaches a shared type contributes the context, so a test host that
composes one module alone still resolves it. A module whose types are all covered gets no class of its own. A context
is usable when it is a public, non-generic, non-abstract `JsonSerializerContext` with a public static `Default`; a
module ignores any other and describes the types itself.

The modules of the assembly that asks for shared metadata leave its types out as well: the planner computes the shared
closure first and counts it as covered, in the generator and in the analyzer alike.

**`ELRPC016` stays in step.** The analyzer runs the same planner with the same coverage, so a root whose closure reaches
a covered type is described up to it, and the error falls on what neither the module's metadata nor a shared context
covers. A type only the shared assembly can describe now counts: a private setter `[JsonInclude]` includes is invisible
from another assembly's metadata, and the shared assembly describes it with its own `[UnsafeAccessor]`.

**`ELRPC030`** is an error on an `[assembly: SharedJsonContext]` that names a type no module of another assembly can
contribute (not public, generic, abstract, no `JsonSerializerContext`, no public static `Default`). Without it the
announcement would be ignored without a word, and the types it names described again in every module. It runs where
the attribute is written, when that assembly references the `Elarion` package.

## Measurement

`SharedJsonMetadataGeneratorTests.FiveModulesReachingTenSharedTypes_DescribeThemOnce`: five modules, each a handler
whose request reaches every type of a ten-type formatted-text library (two enums, eight records, four read-only lists
of them), in one assembly, compiled against the library without and with `[assembly: SharedJsonMetadata]`.

| | Types described | Generated lines | Generated characters | IL image |
|---|---:|---:|---:|---:|
| Before: five module classes | 100 | 6,265 | 359,220 | 120,832 B (modules) + 14,848 B (library) |
| After: five module classes | 10 | 915 | 49,840 | 30,720 B |
| After: the library's shared class | 18 | 1,155 | 66,538 | 46,080 B |
| After, in total | 28 | 2,070 | 116,378 | 76,800 B |

The generator and the emit of the modules' assembly took a median of 195 to 229 ms before and 57 to 64 ms after (nine
runs, Roslyn in process, two sessions). Composing the five modules into fresh canonical options and reading and writing
each request once, in a fresh load context so the generated code is compiled cold, took a median of 31.4 to 32.0 ms
before and 30.6 ms after (fifteen runs, two sessions): within the noise. Each type's `JsonTypeInfo` was already created
once at run time, first match wins, so the saving is code size and compile time, not registration.

## Consequences

- The application of the report adds one line to its formatted-text library and its 24 module classes lose 13 types
  each; the library gains one class.
- A shared library that holds many public types the modules never serialize gets metadata for those too. The rule
  cannot know which public types modules reach; such a library keeps its contract types in an assembly of their own,
  or announces a hand-written context instead.
- The generated class of a shared assembly is a new public type, `ElarionSharedJsonMetadata`, in its root namespace;
  a test composes it by name like a module's class.
- The coverage is read from attributes of referenced assemblies through their symbols, as the module membership of
  ADR-0140 already is; nothing walks a referenced assembly's types.
- A module now depends, at run time, on the shared context being in the chain, which its own registration ensures. A
  host that composes JSON by hand, without the module's registration, contributes the shared context as well.

## Rejected alternatives

- **Every public type of every assembly that references Elarion, without asking.** Generation on reference (ADR-0152)
  runs in hosts, test projects, tools and libraries of services alike; describing every public type the planner accepts
  there (test classes, options classes, entities) would write more code than the duplication it removes, and a module's
  metadata would silently start depending on a test project's.
- **A marker on each shared type.** Precise, but every root has to be marked, and a forgotten mark silently duplicates
  again. The assembly is the unit a team reasons about here; a hand-written context covers a selection.
- **The types modules actually reach.** Unknowable from the shared assembly, which is compiled before the modules.
- **A manifest entry (`AssemblyMetadata`) with type names.** A string cannot name a constructed type
  (`IReadOnlyList<Run>`) the planner can resolve without parsing; a public attribute with `typeof` arguments carries
  symbols, and a hand-written context can use it too.
- **Let each module re-plan the shared assembly instead of reading an announcement.** A module sees the shared types
  through metadata, where a non-public setter is invisible, so its plan would differ from what the shared class holds.
- **Count the whole closure of a hand-written shared context.** Broader than what System.Text.Json generated in edge
  cases; a type wrongly counted as covered fails at run time, so only the listed types count.
- **Register the shared class through the assembly's `ElarionAssemblyServices`.** The composition entry calls it, but a
  test host that composes one module does not; the module's own registration is the one place that always runs.
- **Let one shared class skip another's types.** A module would then need to contribute the second class too, which
  only the shared class knows; describing the closure whole keeps one contribution per covered type.
