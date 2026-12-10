---
type: Architecture Decision Record
title: "ADR-0140: The module model"
description: "A type belongs to the module whose [AppModule] namespace contains it inside the declaring assembly, or to the module its assembly names with [assembly: ModulePart] or [assembly: ModuleContracts]; dependencies between modules are derived from injected types; only the modules the host names in [assembly: SwitchableModules] can be switched off, and the host refuses to start a composition in which an enabled module depends on a disabled one."
status: stable
---
# ADR-0140: The module model

- Status: Accepted
- Date: 2026-12-06
- Related: [The next generation of Elarion](../next-gen.md) (decisions 1 to 4, slice A),
  [Packaged modules](../packaged-modules.md), [ADR-0014](0014-cross-assembly-generator-composition.md)
  (the manifest), [ADR-0008](0008-bounded-contexts-and-the-graduation-path.md) (`[ModuleContract]` and `ELMOD002`),
  [spec 0013](../../specs/0013-module-model.md)

## Context

A module was a namespace. Every generator matched types to modules by namespace prefix, also across assemblies,
and that broke the shape a module takes once it grows or ships as a package: its contract in one assembly, its
implementation in another, a provider in a third. A service in a provider assembly sat under no module's namespace,
so nothing registered it with the module, and nothing switched it off with it.

Three more things were declared by the module's author and could disagree with the code:

- `[AppModule(DependsOn = "…")]` ordered the modules. It was a string beside the constructors that actually needed
  the other module, and `ELMOD008` existed only to warn when the two disagreed.
- `AppModuleKind.Core` made a module impossible to switch off. Whether an application can run without a module is
  the application's decision; the author of a packaged module cannot know it.
- `Modules:{Name}:Enabled` switched off any module that was not Core. Switching off a module whose contract another
  enabled module injected started the host and failed at the first resolution.

## Decision

**1. Membership.** A type belongs to the module whose `[AppModule]` namespace contains it, inside the assembly that
declares the module; or to the module its assembly names with `[assembly: ModulePart("Name")]` or
`[assembly: ModuleContracts("Name")]`, whatever its namespace. Namespaces never match across assemblies: a handler
of the host under a referenced module's namespace belongs to no module. One project with namespace modules is the
same model with every assembly attribute left out.

- A **module part** is an implementation assembly of a module that does not declare it. Its generators treat the
  whole assembly as the module and emit one registrar, `{RootNamespace}.{Module}ModulePartElarionModuleServices`,
  which the manifest publishes (`Elarion.Manifest.ModulePart.v1`). The host calls it inside the module's switch,
  after the module's own generated registrations and before its `ConfigureServices`.
- A **module contract assembly** references only `Elarion.Abstractions`, so no generator runs in it and it has no
  manifest. The generators read `[assembly: ModuleContracts]` from its metadata.
- An assembly has at most one of the three roles (declares modules, is a part, is a contract); `ELMOD015` is an
  error otherwise.

**2. Dependencies are derived.** A module depends on every other module a type of it injects a type of, through an
instance constructor parameter, generic arguments and array elements included. A part's injections count for its
module. The manifest records each module's dependencies (`Elarion.Manifest.Module.v2`) and each part's
(`ModulePart.v1`). The bootstrapper orders the modules by them, ties by ordinal name; modules that depend on each
other initialize together, by name, and are reported (`ELMOD009`, Info). A dependency on a module the application
does not compose is a build error (`ELMOD012`), and a part of such a module too (`ELMOD013`). `DependsOn` and
`ELMOD008` are removed.

**3. The host names the switchable modules.** `AppModuleKind` is removed. A module is always on unless the host's
bootstrapper assembly names it in `[assembly: SwitchableModules("A", "B")]`; then `Modules:{Name}:Enabled = false`
switches it off. A name no composed module carries is a warning (`ELMOD014`). At the start of `AddElarion` the
bootstrapper calls `ModuleSwitches.EnsureStartable` (`Elarion.Modules`), which refuses to start, naming every
problem at once, when configuration switches off a module the host did not name, or when an enabled module depends
on a module that is switched off. `IsModuleEnabled` answers `true` for an always-on module and `false` for a name no
composed module carries. A disabled module's migration steps still run and its tables stay; its operations, jobs,
consumers and endpoints are off, as before.

**4. One export rule per boundary.** Inside an assembly: `[ModuleContract]` and `ELMOD002`, unchanged. Across
assemblies: the `[assembly: ModuleContracts]` assembly is the export. `ELMOD002` now also reports a type of another
module's implementation assembly (known from the part attribute or from that assembly's manifest), and `ELMOD011`
reports a public top-level type in an implementation assembly of a module that has a contract assembly (one that
declares the module while referencing its contract assembly, or a part). The module class and `[ModuleEndpoints]`
classes are exempt, because the host's generated code calls them; generated code is not analyzed.

### Details decided here, revisable

- **The switchable surface is an assembly attribute of the host**, read at build time. Configuration alone could not
  tell a typo from a decision, and an `AddElarion` option could not be seen by the generator that gates the
  registrations. It also survives the removal of `[GenerateModuleBootstrapper]` in slice C: the attribute stays on
  the host assembly.
- **Configuration that switches off an always-on module refuses to start** rather than being ignored. Ignoring it
  would leave the operator believing a module is off.
- **Only constructor parameters count as dependencies**: they are what the container resolves, and what fails when
  the owning module is off. A field, a property or a request type sent through `IHandlerSender` is not a dependency;
  sending to an operation of a disabled module fails as an unknown operation, as before.
- **Request and response types of a split module's operations belong in its contract assembly.** The host names them
  when it maps the operations, so they must be public, and the contract assembly is the one place a public type is
  allowed. Handlers, services and the JSON context stay internal in the implementation assembly.
- **A part contributes no JSON context of its own.** The module's context, in its implementation assembly, covers
  the contract types every operation of the module uses.

## Consequences

- A module can ship as a contract package, an implementation package and provider packages; the host adds package
  references and names the modules it wants to switch.
- Every module the host does not name is on. An application that switched modules off by configuration names them
  in `[assembly: SwitchableModules]`, or its host refuses to start and says so.
- Module order can change for an application that relied on Core-first ordering without injecting the Core module's
  types: the order is now the derived dependencies, then the name.
- A handler in the host compilation under a referenced module's namespace is no longer that module's; it is reported
  as under no module (`ELHTTP003`, `ELRPC001`) and mapped ungated.
- The manifest's module entry changes key (`Module.v2`); an assembly built before this change has no module entries
  a current host reads, and is rebuilt with the current generator.

## Rejected alternatives

- **Matching namespaces across assemblies** (the old rule for transports): a provider assembly's services fall
  outside their module, and a host type joins a module it does not belong to by its namespace alone.
- **Keeping `DependsOn` as an override**: two sources that can disagree, which is what `ELMOD008` papered over.
- **A module kind chosen by the module's author**: a packaged module cannot know which application needs it.
- **Every module switchable by default, the host pinning the ones it needs** (the first wording of next-gen
  decision 3): the safe default is the one that cannot strand an application half-composed, and a switch the host
  did not ask for is configuration surface nobody reviewed.
- **Reporting every public type of every module assembly**: the one-project layout keeps its handlers and requests
  public for the host, so the rule applies only once a module has a contract assembly to export through.
