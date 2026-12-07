---
type: Architecture Decision Record
title: "ADR-0153: A module declares its required ports and its extension points"
description: "[RequiredPort] marks an interface a module needs exactly one implementation of, and the host refuses to start without it, naming the module and the port; [ExtensionPoint] marks an interface the module consumes as a set of any size; both are discovered at build time and gated with the module's switch."
status: stable
---
# ADR-0153: A module declares its required ports and its extension points

- Status: Accepted
- Date: 2026-12-07
- Related: [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition whose checks
  refuse a missing port), [ADR-0140](0140-the-module-model.md) (modules, contract assemblies, parts and switches),
  [ADR-0070](0070-contract-set-registration.md) (contract sets), [Packaged modules](../packaged-modules.md)
  (sections 6, 7 and 13, step 4), [spec 0026](../../specs/0026-required-ports-and-extension-points.md)

## Context

A module that several applications compose meets its surroundings in four ways (section 6 of
[Packaged modules](../packaged-modules.md)): its contract, which others call; its integration events; an extension
point, to which others add; and a required port, which the host gives it. The first two shipped. The last two had no
declaration: a module could inject `IEnumerable<T>` of an interface or a single `T`, and a host that forgot the
implementation found out when the first handler that needed it was resolved, with the container's message about a
missing service and nothing that named the module.

A packaged module is written by someone other than the host's author, so the host's author learns what the module
needs from the module, not from reading its constructors.

## Decision

**Two attributes** in `Elarion.Abstractions.Modules`, on public interfaces in a module's contract assembly
(`[assembly: ModuleContracts]`), its own assembly or one of its parts (`[assembly: ModulePart]`):

- `[RequiredPort]`: the module needs exactly one implementation, supplied by the host or another module. The
  composition refuses to build a host in which a composed module that is switched on has a required port with no
  implementation or with more than one, one sentence per gap:
  - `Module TimeTracking requires IWorkerDirectory, and no implementation is registered.`
  - `Module X requires exactly one IY, and 2 implementations are registered: A, B.`
- `[ExtensionPoint]`: the module consumes any number of contributions, none included, by injecting
  `IEnumerable<T>`. No contribution is a designed state, never a gap. The owner fixes the payload, the order and
  what many mean; a contributor depends on the owner, never the reverse.

The implementation is registered like any service, for example as a `[Service]`. A port is gated with its module's
switch: a switched-off module requires nothing.

**Discovery at build time.** A port belongs to the module of the assembly that declares it: the module a contract
assembly or a part names, or the module whose namespace holds it. Two ways reach the host's bootstrapper:

- An assembly that runs the generator records each port in its manifest:
  `[assembly: AssemblyMetadata("Elarion.Manifest.Port.v1", "Module|R|global::Namespace.IType")]`, `E` for an
  extension point (`PortManifestGenerator`).
- A contract assembly may run no generator (it holds types only), so the bootstrapper reads the attributes of a
  referenced contract assembly's interfaces from its symbols directly.

The generated composition calls `RequirePort(module, typeof(T))` or `DeclareExtensionPoint(module, typeof(T))` for
every port of a composed module that is switched on. Each registers an `ElarionPort` record in the container, which
the composition's build-time check reads (ADR-0152) and which a diagnostic page or a test can list.

**Diagnostics.** `ELMOD016` (error): a port belongs to no module. `ELMOD017` (error): a port is not public, though
the host and other modules implement it.

## Consequences

- The host's author learns what a module needs at the first build of the host, in one sentence that names the
  module and the port, before any infrastructure is touched.
- A required port with two implementations is refused too: the container would otherwise resolve the last one
  registered, which depends on registration order.
- An extension point is documented in code; adding none is safe, and a module that owns one must show its empty
  state.
- The check counts registrations of the port's service type; a keyed registration does not count, and an
  implementation registered by a factory is named "a factory" in the message.
- The TimeTracking sample uses both: the host implements `IWorkerDirectory`, and the Payroll module contributes a
  rule to `ITimeEntryRule`, which TimeTracking consumes as a set.

## Rejected alternatives

- **Only an analyzer.** An analyzer sees one compilation; the host composes modules from packages and switches them
  by configuration, so only the composition knows which ports must be implemented in this host.
- **A scan of the loaded assemblies at run time.** It breaks trimming and NativeAOT and depends on what happens to be
  loaded; the manifest and the symbols are read at build time.
- **An optional port** (zero or one implementation). It is an extension point whose owner must handle "many", or a
  required port with a hidden default; the module offers one of the two instead.
- **An extension point with a single contributor.** Picking one of many makes the result depend on registration
  order; a module that needs exactly one declares a required port.
