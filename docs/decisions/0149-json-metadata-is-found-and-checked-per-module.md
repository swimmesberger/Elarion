---
type: Architecture Decision Record
title: "ADR-0149: JSON metadata is found and checked per module"
description: "A module's JsonSerializerContext classes are found by the membership rule and contributed by the module's generated registration, so the GetJsonTypeInfoResolver() hook goes; ELRPC016 is an error with a code fix that adds the missing line or creates the module's context."
status: stable
---
# ADR-0149: JSON metadata is found and checked per module

- Status: Accepted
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
hand-written list in two stages. This ADR is stage one: find the context, and make a missing line a build error.

## Decision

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

## Consequences

- A module declaration is `[AppModule("X")] public static partial class XModule;` when it has no services of its
  own. A missing contract type fails the build where the handler is written, and the fix is one keystroke.
- The samples gained the types the error found; their modules lost the hook.
- A context still has to be written. Stage two of decision 11 is the next step.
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
- **Keep `ELRPC016` a warning.** A warning let the samples ship with types missing.
