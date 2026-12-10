---
type: Specification
title: "Spec 0026: required ports and extension points"
description: "A module marks an interface [RequiredPort] when it needs exactly one implementation from the host or another module, and [ExtensionPoint] when it consumes any number of contributions; the host refuses to start without a required port, naming the module and the port; both follow the module's switch."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: stable
---
# Spec 0026: required ports and extension points

This spec adds two ways for a module to meet its surroundings that the published page
[Cross-module communication](../docs/concepts/cross-module-communication.mdx) did not describe: before it, a module
injected a single interface or an `IEnumerable<T>` of one, and a host that registered no implementation found out
when the first handler that needed it was resolved. It builds step 4 of [Packaged modules](../docs/packaged-modules.md)
(section 6). Why it is shaped this way, and what was rejected, is in
[ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md).

## Intent

A module that other people compose says what it needs from them and where they may add to it, in its contract. The
host's author learns what is missing at the first build of the host, in a sentence that names the module and the
port, not when a user first calls the operation. A module that offers a place to add to works with nothing added.

## User scenarios

### A host without a required port refuses to start (P1)

A module declares `[RequiredPort] public interface IWorkerDirectory` in its contract assembly and injects it.

- Given a host that composes the module and registers no `IWorkerDirectory`, when the service provider is built,
  then it refuses with "Module TimeTracking requires IWorkerDirectory, and no implementation is registered."
- Given a host that registers two implementations, when the service provider is built, then it refuses, naming the
  module, the port, the count and both implementations.
- Given a host that registers exactly one, when a handler that injects the port runs, then it gets the host's
  implementation.
- Given the module switched off, when the host starts without an implementation, then it starts.

### A module consumes an extension point (P1)

A module declares `[ExtensionPoint] public interface ITimeEntryRule` and consumes `IEnumerable<ITimeEntryRule>`; a
second module contributes one rule.

- Given both modules on, when an entry breaks the contributed rule, then the owning module refuses it with the
  rule's message.
- Given the contributing module off, when an entry is recorded, then the owning module records it on its own rules,
  and the host starts.
- Given no contribution at all, when the host starts, then it starts.

### A port is declared where the module is (P2)

- Given a port in the module's contract assembly, in its own assembly or in one of its parts, when the host is
  built, then the port belongs to that module, whether or not the declaring assembly runs the generator.
- Given a port in an assembly that belongs to no module, when it is built, then `ELMOD016` is reported.
- Given a port that is not public, when it is built, then `ELMOD017` is reported.
- Given a composed host, when its provider is built, then every declared port of a module that is on can be listed
  from the container.

## Requirements

- **FR-001**: `[RequiredPort]` and `[ExtensionPoint]` MUST be attributes in Abstractions that apply to interfaces.
- **FR-002**: A port MUST belong to the module of the assembly that declares it: the module a contract assembly or a
  part names, otherwise the module whose namespace holds it.
- **FR-003**: Building the service provider of a host MUST refuse a composed module that is on and has a required
  port with no implementation, or with more than one, with one sentence per gap that names the module and the port.
- **FR-004**: An extension point MUST accept any number of contributions, none included, without a gap.
- **FR-005**: The ports of a module that is switched off MUST NOT be checked.
- **FR-006**: Ports MUST be discovered at build time, from the manifest of an assembly that runs the generator and
  from the symbols of a contract assembly that does not, without reflection at run time.
- **FR-007**: The generator MUST report `ELMOD016` for a port that belongs to no module and `ELMOD017` for a port that
  is not public.
- **FR-008**: The composition MUST register a record of every checked port in the container.

## Success criteria

- **SC-001**: The TimeTracking sample's host implements a required port of its module, its Payroll module
  contributes to an extension point of TimeTracking, and its tests cover the four scenarios of the two P1 stories.
- **SC-002**: A host that misses a required port fails at its first build of the provider, before any hosted service
  starts.

## Out of scope

- Ports on the frontend: the shell contract's services and `defineExtensionPoint` (section 8 of Packaged modules).
- Optional ports (zero or one implementation).
- Ordering the contributions of an extension point; the owner orders them.

## Decisions

- [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md): the attributes, the check and discovery.
- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): the composition whose
  build-time check refuses the gap.
- [ADR-0140](../docs/decisions/0140-the-module-model.md): which module an assembly or a type belongs to.
