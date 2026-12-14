---
type: Plan
title: "Plan 0026: required ports and extension points"
description: "How spec 0026 is built: the two attributes, port discovery shared by the manifest generator and the bootstrapper, the generated declarations gated per module, the composition's check, the TimeTracking sample and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: draft
---
# Plan 0026: required ports and extension points

How [spec 0026](0026-required-ports-and-extension-points.md) is built. The decision and its rejected alternatives are
in [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md). Built on 2026-12-07.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `Modules/RequiredPortAttribute`, `Modules/ExtensionPointAttribute` |
| `src/Elarion` | `Hosting/ElarionPort`; `ElarionComposition.RequirePort` and `DeclareExtensionPoint`; the port gaps in `ElarionStartCheck.CompositionGaps` |
| `src/Elarion.Generators` | `PortDiscovery` (collection, module assignment, `ELMOD016`, `ELMOD017`) and `PortManifestGenerator`; `HostReferences` reads `Elarion.Manifest.Port.v1`, `PortDiscovery.ReferencedContracts` the symbols of contract assemblies; the bootstrapper's `Compose` declares the ports of every composed module, gated |
| `samples/TimeTracking` | `IWorkerDirectory` (`[RequiredPort]`) and `ITimeEntryRule` (`[ExtensionPoint]`) in the contract; the host's `StaffDirectory`; Payroll's `NoBlockBeyondADay`; `RecordTime` returns `NotFound` for an unknown worker |
| `tests/Elarion.Tests` | `Hosting/RequiredPortTests.cs` and the generator tests of port discovery |

## Discovery

- `PortDiscovery.Collect` is one `ForAttributeWithMetadataName` provider per attribute. A port's module is the
  assembly's `[assembly: ModuleContracts]` or `[assembly: ModulePart]` name, otherwise the longest module namespace
  that contains the port's; without one, `ELMOD016`. A port that is not public is `ELMOD017`.
- `PortManifestGenerator` writes `[assembly: AssemblyMetadata("Elarion.Manifest.Port.v1", "Module|R|global::T")]`
  (`E` for an extension point) for each port of its compilation.
- `HostReferences` reads the manifest entries of every reference. `PortDiscovery.ReferencedContracts` walks the
  public interfaces of every referenced `[assembly: ModuleContracts]` assembly and reads their attributes from the
  symbols, since no generator writes a manifest in such an assembly. The bootstrapper adds its own compilation's ports from
  `PortDiscovery.Collect`.
- The ports are sorted by module and type name, so the generated composition is deterministic.

## The check

- The generated `Compose` calls `RequirePort` or `DeclareExtensionPoint` inside the module's switch gate; each
  registers an `ElarionPort` instance.
- `CompositionGaps` takes the distinct required ports and counts the non-keyed registrations of each port's type;
  zero and more than one are gaps, the latter naming each implementation type (or "a factory").

## Tests

| Scenario | Test |
|---|---|
| No implementation; two implementations; one; module off | `Hosting/RequiredPortTests.cs`; TimeTracking `AHostWithoutTheRequiredPort_RefusesToStart_NamingTheModuleAndThePort`, `TheRequiredPort_IsTheHostsImplementation` |
| Extension point with a contribution; contributor off; none | TimeTracking `PayrollsContributionToTheExtensionPoint_RefusesABlockBeyondADay`, `WithPayrollOff_TheExtensionPointHasNoContribution_AndTheModuleRecordsOnItsOwnRules`; `Hosting/RequiredPortTests.cs` |
| Port in a contract assembly, a module assembly, a part | the port discovery generator tests |
| `ELMOD016`, `ELMOD017` | the port discovery generator tests |
| Port records in the container | `Hosting/RequiredPortTests.cs` |
