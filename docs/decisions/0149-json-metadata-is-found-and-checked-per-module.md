---
type: Architecture Decision Record
title: "ADR-0149: JSON metadata is found and checked per module"
description: "A module's JsonSerializerContext classes are found by the membership rule and contributed by the module's generated registration, so the GetJsonTypeInfoResolver() hook goes; Elarion's generator writes the JSON metadata of the contract shapes it can describe, and ELRPC016 is an error with a code fix for the rest."
status: stable
---
# ADR-0149: JSON metadata is found and checked per module

- Status: Accepted (amended by [ADR-0180](0180-shared-json-metadata-is-described-once.md))
- Date: 2026-12-07
- Amends: [ADR-0023](0023-canonical-json-serialization.md) (the module's resolver hook and the bootstrapper's
  aggregate)
- Related: [spec 0022](../../specs/0022-json-metadata.md), [ADR-0140](0140-the-module-model.md) (membership),
  [ADR-0141](0141-an-operation-requires-its-own-permission-by-default.md),
  [ADR-0006](0006-incremental-source-generator-conventions.md), [next generation](../next-gen.md) (decision 11)

## Context

Every JSON payload Elarion writes goes through the canonical options (ADR-0023), which are AOT-strict: a type no
source-generated context covers has no metadata, and the first call that serializes it throws. A module brought its
metadata through a hook, `public static IJsonTypeInfoResolver GetJsonTypeInfoResolver() => XJsonContext.Default`,
that the generated registration and the bootstrapper's aggregate both called. Two things were wrong with it.

- **The hook said nothing the code did not already say.** The context lies in the module's namespace; the hook only
  repeated that, and a module without it compiled and failed on its first call.
- **A missing type was found at run time.** `ELRPC016` was a warning on a handler type that no context listed. The
  samples compiled with types missing; one handler type of a sample failed only when it was first called.

Decision 11 of the next-generation plan keeps JSON metadata source-generated on every host tier and shrinks the
hand-written list in two stages. Stage one finds the context and makes a missing line a build error. Stage two has
Elarion's generator write the metadata itself, so the list keeps only what it cannot describe.

## Decision: stage one

**A module's contexts are found by the membership rule.** A `JsonSerializerContext` belongs to a module the way any
type does (ADR-0140): its namespace lies under the module's `[AppModule]` namespace in the module's assembly, the
longest namespace winning, or it is declared in a module part (`[assembly: ModulePart]`). The module's generated
registration, `ConfigureDefaultServices`, contributes the `Default` instance of each, inside the module's switch,
through `ConfigureElarionJson`; several contexts are contributed in the ordinal order of their full names. A context
is found when System.Text.Json gives it a `Default` (a partial, non-generic, non-abstract class with at least one
`[JsonSerializable]`) and the registration can name it (public or internal, as is every type around it).

**The hook goes, and so does the bootstrapper's aggregate.** `GetJsonTypeInfoResolver()` is no longer a module hook,
the manifest drops its flag (`Elarion.Manifest.Module.v3`), and the generated bootstrapper no longer has
`GetAllJsonTypeInfoResolvers()`: `AddElarion` registers the accessor and each module contributes its own contexts.

**Two places are not searched.** A context in a `[assembly: ModuleContracts]` assembly is not found: that assembly
bundles no generator, and finding it would mean scanning the type trees of referenced assemblies on every build. Its
types go into a context of the assembly whose handlers use them. A context under no module is the host's, contributed
with `ConfigureElarionJson`, as a shared kernel's is.

**`ELRPC016` is an error.** It is reported on a module's `[Handler]` on a transport whose request or response type
no context of the module lists or reaches (through properties and fields, type arguments, array elements, base types
and `[JsonDerivedType]`, as System.Text.Json's generator walks). It checks the types the module declares, in its
assembly or its contract assembly; a framework or shared-kernel type is another context's to list. A handler under no
module is not checked: no context is the module's.

**A code fix adds the line.** It lives in a new analyzer assembly, `Elarion.Generators.CodeFixes`, bundled into the
`Elarion` package beside the generators (a code fix needs the Workspaces API, which a generator assembly must not
reference). It adds `[JsonSerializable(typeof(T))]` to the module's first context, with a `TypeInfoPropertyName` made
of the containing types' names for a nested type (`CreateInvoice.Command` gets `CreateInvoiceCommand`), or creates
`internal sealed partial class {Module}JsonContext : JsonSerializerContext` in a new file beside the module class.

## Decision: stage two

**Elarion's generator writes the metadata of a module's contract types.** System.Text.Json's generator cannot be
driven by another generator, but the API it writes against, `JsonMetadataServices`, is public and is the documented
surface for generated metadata. The module defaults generator calls it directly: for each module it emits
`public sealed class {ModuleClass}ElarionJsonMetadata : JsonSerializerContext` (`ClientsModuleElarionJsonMetadata` for
`ClientsModule`), with a `Default` instance, in the module's namespace, and the module's registration contributes it
after the module's contexts. A type a context lists keeps the context's metadata (first match wins); the generated
class serves the rest.

**The roots are the types the framework serializes for the module**: the request and response of each handler
(`Result<T>` unwrapped), the request and item of each stream handler, every `IIntegrationEvent` and `IClientEvent` the
module declares, the state type behind each `IActorState<T>` an actor of the module takes, and each `[SqlJson]`
property of the module's `[SqlRecord]` types. The metadata covers each root and every type it reaches, the closure
System.Text.Json's generator would walk.

*Amended by [ADR-0180](0180-shared-json-metadata-is-described-once.md):* the closure stops at a type a shared JSON
context covers (`[assembly: SharedJsonContext]`, generated under `[assembly: SharedJsonMetadata]` or written by hand);
the module's registration contributes that context instead, and `ELRPC016` counts the type as covered.

**It describes the shapes System.Text.Json's generator describes, in the same calls.** Classes and records with a
public parameterless, single public or `[JsonConstructor]` constructor, `init` and `required` members, settable and
read-only properties; enums and nullable value types; the primitives and framework value types System.Text.Json ships
converters for; arrays, lists, sets, dictionaries keyed by a primitive or an enum, and their read-only and interface
forms; `[JsonPropertyName]`, `[JsonIgnore]`, `[JsonRequired]`, `[JsonPropertyOrder]`, `[JsonNumberHandling]`,
`[JsonInclude]`, `[JsonConverter]` on a type or a property, and `[JsonPolymorphic]` with `[JsonDerivedType]`; nullable
annotations, recorded as System.Text.Json's generator records them. A non-public setter of an `init` or
`[JsonInclude]` property is reached through an `[UnsafeAccessor]`, as System.Text.Json's generator does, so nothing
reflects.

**A root that reaches anything else is not described at all.** Structs, interfaces, unions,
public fields, `[JsonExtensionData]`, `[JsonUnmappedMemberHandling]`, `[JsonObjectCreationHandling]`, a type the module
cannot name, a framework type System.Text.Json has no built-in converter for, and `[JsonInclude]` on a type from
another assembly (whose non-public accessor metadata import hides) stay a hand-written context's to list. Describing a
root partly would split its metadata across two resolvers, so the root goes whole to the context.

**`ELRPC016` checks what the generator leaves.** One planner decides both what the generator describes and what the
analyzer counts as covered, so they cannot disagree. The error now covers every checked root the generator cannot
describe and no context of the module lists or reaches: handler and stream handler contracts on a transport, events,
actor state and `[SqlJson]` properties. Its message says why the generator refused the type. The code fix is
unchanged.

## Consequences

- A module declaration is `[AppModule("X")] public static partial class XModule;` when it has no services of its
  own. A missing contract type fails the build where the handler is written, and the fix is one keystroke.
- The samples gained the types the error found; their modules lost the hook.
- After stage two, a module whose contract types are ordinary records, classes, enums and collections has no
  hand-written context. Every sample lost its module contexts; the types the generated metadata found but no context
  listed (an event a sample published) no longer fail on first use.
- The generated metadata matches System.Text.Json's for the shapes both describe: the parity tests compare property
  descriptors and round trips, and a benchmark through the canonical options measured the same time and allocation.
  The metadata-driven path is the only one the canonical chain runs (it is a combined, modifier-wrapped resolver), so
  the generated class carries no serialize fast path.
- The generator now follows System.Text.Json's metadata API. A new shape System.Text.Json's generator learns is
  unsupported here until Elarion's planner learns it; the type then goes to a context, which `ELRPC016` names.
- A context moved out of the module's namespace stops being contributed; the host then contributes it with
  `ConfigureElarionJson`, as before for a shared kernel.

## Rejected alternatives

- **Keep the hook as an override.** Two ways to say one thing, and a hook that names a context out of the module's
  namespace is the case `ConfigureElarionJson` already covers.
- **Search the contract assembly.** Its contexts are invisible to the generator without walking referenced
  assemblies' symbol trees on every build, which the incremental generator conventions (ADR-0006) rule out.
- **Generate the context.** System.Text.Json's generator does not see attributes another generator emits, so a
  generated `[JsonSerializable]` produces nothing. A build task that writes the context before compilation is a
  second discovery path beside the generators (rejected in decision 11).
- **Describe every shape.** Structs, fields and extension data need converter paths (`JsonMetadataServices` overloads
  for each struct shape, field getters) that none of the samples' contracts use. They stay a context's; the planner
  grows when a contract needs one. It grew once: closed generic classes were on this list, until every module that
  returned `OffsetPage<T>` had to write a context for it
  ([spec 0119](../../specs/0119-what-a-module-no-longer-writes.md)). Their init-only setters stand in a generated
  generic class with the definition's type parameters, because the runtime refuses an accessor whose signature names
  the closed type.
- **Describe a root partly.** A root whose closure holds one unsupported type could be described except for that type,
  served by the next resolver. Its metadata would then come from two resolvers with two option snapshots; the root
  goes whole to the context instead.
- **One generated class for the assembly.** The class is per module so a test host that composes one module gets
  that module's metadata, as with its contexts.
- **Keep `ELRPC016` a warning.** A warning let the samples ship with types missing.
