---
type: Specification
title: "Spec 0013: the module model"
description: "A module can span assemblies (a contract assembly, its implementation, provider parts), its dependencies on other modules are derived from the types it injects, and the host decides which modules configuration may switch off and refuses to start an inconsistent composition."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T18:00:00Z }
status: stable
---
# Spec 0013: the module model

This spec changes what the published page [Modules](../docs/concepts/modules.mdx) describes, which is the baseline:
a module is the namespace of its `[AppModule]` class, matched by prefix also across assemblies; `DependsOn` orders
modules; `AppModuleKind.Core` keeps a module on; every other module is switched by `Modules:{Name}:Enabled`. Why this
changes, and what was rejected, is in [ADR-0140](../docs/decisions/0140-the-module-model.md).

## Intent

A developer can split a module into a contract assembly, an implementation assembly and provider parts, and a host
composes it with nothing but references. Which module a type belongs to follows one rule in every layout. A module
that uses another module's contract depends on it without declaring anything, the host starts them in that order,
and the host decides which modules configuration may switch off. A composition that cannot work, because an enabled
module needs a module that is off or missing, does not build or does not start, and says which modules are involved.

## User scenarios

### A module spans assemblies (P1)

A module `TimeTracking` has a contract assembly (`[assembly: ModuleContracts("TimeTracking")]`), an implementation
assembly that declares `[AppModule("TimeTracking")]`, and a provider assembly
(`[assembly: ModulePart("TimeTracking")]`) whose namespace is not the module's.

- Given the host references the three assemblies, when it calls `AddElarion`, then the part's services and handlers
  are registered with the module, after the module's own generated registrations and before its
  `ConfigureServices`.
- Given configuration switches the module off and the host names it switchable, when the host starts, then neither
  the module's nor the part's services, handlers or endpoints exist.
- Given the host references the part but not the assembly that declares the module, when the host builds, then the
  build fails with `ELMOD013` naming the module.
- Given an assembly that is a part and also declares an `[AppModule]` or is a contract assembly, when it builds,
  then the build fails with `ELMOD015`.

### Dependencies are derived (P1)

- Given module `Payroll` injects a type of `TimeTracking`'s contract assembly, when the host builds, then
  `TimeTracking` initializes before `Payroll`, although `Payroll` sorts first by name.
- Given two modules of one assembly where one injects the other's `[ModuleContract]`, when the host builds, then the
  injected module initializes first.
- Given modules that inject each other's contracts, when the host builds, then they initialize together, ordered by
  name, and `ELMOD009` (Info) names them.
- Given `Payroll` injects a type of `TimeTracking`'s contract and the host does not compose `TimeTracking`, when the
  host builds, then the build fails with `ELMOD012` naming both modules.
- Given a part of a module injects another module's contract, when the host builds, then the part's module depends
  on that module.

### The host decides which modules can be switched off (P1)

- Given the host declares `[assembly: SwitchableModules("Payroll")]`, when configuration sets
  `Modules:Payroll:Enabled` to `false`, then Payroll is off and every other module is on.
- Given a module the host does not name, when the host starts, then the module is on and none of its registrations
  is behind a switch.
- Given configuration sets `Modules:{Name}:Enabled` to `false` for a module the host does not name, when the host
  starts, then it refuses to start and names the module.
- Given `Payroll` depends on `TimeTracking` and configuration switches `TimeTracking` off while `Payroll` is on, when
  the host starts, then it refuses to start and names both modules; switching both off starts.
- Given `[assembly: SwitchableModules]` names a module the application does not compose, when the host builds, then
  `ELMOD014` warns with the name.
- Given a disabled module, when the migration plan runs, then the module's migration steps run and its tables stay.

### One export rule per boundary (P2)

- Given two modules in one assembly, when one injects a type of the other that is not a `[ModuleContract]`, then
  `ELMOD002` reports it, as before.
- Given a module injects a type of another module's implementation assembly or part, then `ELMOD002` reports it; a
  type of the other module's contract assembly is allowed.
- Given an implementation assembly of a module that has a contract assembly, or a part, when it declares a public
  top-level type other than the module class or a `[ModuleEndpoints]` class, then `ELMOD011` reports it.
- Given a module in one assembly without a contract assembly, when it declares public handlers and request types,
  then `ELMOD011` reports nothing.

## Requirements

- FR-001: A type MUST belong to the module whose `[AppModule]` namespace contains it inside the assembly that
  declares the module, or to the module its assembly names with `[assembly: ModulePart]` or
  `[assembly: ModuleContracts]`; a namespace MUST NOT match a module of another assembly.
- FR-002: The services, handlers and other generated registrations of a module part MUST be registered with its
  module, inside the module's switch, after the module's own generated registrations and before its
  `ConfigureServices`.
- FR-003: The generators MUST read `[assembly: ModuleContracts]` from a referenced assembly that has no Elarion
  manifest.
- FR-004: A module MUST depend on every other module a type of it, or of one of its parts, injects a type of through
  a constructor parameter, generic arguments and array elements included.
- FR-005: The bootstrapper MUST initialize a module after the modules it depends on, and otherwise in ordinal name
  order; modules that depend on each other MUST be placed together and reported with `ELMOD009`.
- FR-006: A dependency on a module the application does not compose MUST fail the build with `ELMOD012`; a part of
  such a module MUST fail the build with `ELMOD013`.
- FR-007: An assembly that has more than one of the roles "declares a module", "is a part", "is a contract
  assembly" MUST fail its build with `ELMOD015`.
- FR-008: `[AppModule]` MUST NOT carry `DependsOn` or a kind; `AppModuleKind` and `ELMOD008` MUST NOT exist.
- FR-009: A module MUST be switchable only when the host's bootstrapper assembly names it in
  `[assembly: SwitchableModules]`; every other composed module MUST be always on and its registrations MUST NOT be
  behind a switch.
- FR-010: The host MUST refuse to start, naming the modules, when configuration switches off a module the host does
  not name, or when an enabled module depends on a module that is switched off or not composed; it MUST report every
  such problem in one failure.
- FR-011: `IsModuleEnabled` MUST answer `false` for a name no composed module carries.
- FR-012: A name in `[assembly: SwitchableModules]` that no composed module carries MUST be reported with `ELMOD014`.
- FR-013: `ELMOD002` MUST report a type of another module's implementation assembly or part on a module type's
  dependency surface, and MUST allow a type of that module's contract assembly.
- FR-014: `ELMOD011` MUST report a public top-level type in a part, or in an assembly that declares a module whose
  contract assembly it references, except the module class and `[ModuleEndpoints]` classes.
- FR-015: Switching a module off MUST NOT stop its migration steps.

## Success criteria

- SC-001: A module split into a contract, an implementation and a part is composed by a host that adds references
  and one attribute, with no registration code.
- SC-002: No module dependency is written down anywhere but in the constructors that need it.
- SC-003: Every inconsistent composition the host can detect is refused before the first request, with the names of
  the modules involved.

## Out of scope

- Dependencies through `IHandlerSender`, fields, properties or anything but a constructor parameter.
- A JSON context contributed by a part.
- Removing `[GenerateModuleBootstrapper]` and the host surface of slice C of the next-generation concept.
- Packaging a module (`.nupkg` layout, versioning between a contract and its implementation).

## Decisions

- [ADR-0140](../docs/decisions/0140-the-module-model.md)
- [ADR-0014](../docs/decisions/0014-cross-assembly-generator-composition.md) (the manifest)
