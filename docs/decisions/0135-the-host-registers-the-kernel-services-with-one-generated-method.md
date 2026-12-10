---
type: Architecture Decision Record
title: "ADR-0135: The host registers the kernel services with one generated method"
description: "A [Service] under no module is a kernel service; the host declares one [GenerateKernelServiceRegistration] partial method per assembly and the generator registers every kernel service in it, never gated; ELSG021 warns about a kernel service that nothing registers."
status: deprecated
superseded_by: 0152
---
# ADR-0135: The host registers the kernel services with one generated method

> **Superseded by [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md).** The composition
> entry registers the kernel services of every referenced assembly through its generated
> `ElarionAssemblyServices.Register`; `[GenerateKernelServiceRegistration]` and `ELSG021` to `ELSG023` are
> removed. The record below is kept as written.

- Status: Superseded by [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md)
- Date: 2026-12-05
- Related: [ADR-0070](0070-contract-set-registration.md) (contract sets, whose partial-method anchor this reuses),
  [ADR-0006](0006-incremental-source-generator-conventions.md)

## Context

`[Service]` registration is module-shaped: `ModuleServiceRegistrationGenerator` emits a per-service
`Add{ServiceName}Service()` helper for every `[Service]` class and calls it from the aggregation of the module whose
namespace is the longest prefix of the service's own. A `[Service]` class under no `[AppModule]` got its helper and
nothing else: no aggregation called it, no diagnostic said so, and the first sign was a failed resolution at run time.
The published page told users to keep `[Service]` classes inside a module.

That advice cannot be followed for a service two modules share. The boundary analyzer (`ELMOD002`) makes everything
inside a module module-internal, and the documented answer for a shared, intent-only capability is a port and an
adapter placed outside every module (the shared kernel, a platform-capability port). Exactly those classes were the
ones discovery did not reach. A consuming application in the field registered 31 such services by hand in one
infrastructure extension method, which is the hand-maintained central list `[Service]` exists to remove.

ADR-0070 rejected "module-less `[Service]` aggregation" for contract sets, because widening the *automatic*,
module-gated aggregation would change the gating everyone relies on. This decision does not do that: no module
aggregation changes, and the new registration is pulled by the host, as a contract set is.

## Decision

A `[Service]` class whose namespace lies under no `[AppModule]` is a **kernel service**. The host declares one
`static partial` extension method per assembly and the generator implements it:

```csharp
public static partial class KernelServices {
    [GenerateKernelServiceRegistration]
    public static partial IServiceCollection AddKernelServices(this IServiceCollection services);
}
```

- **Same registration as a module's.** The body calls the per-service helpers the module aggregation calls, so scope,
  explicit and inferred contracts, `AsSelf` and the hosted-service forwarder behave identically, and the
  `ELSG001`–`ELSG003` checks apply unchanged. Placement uses the same rule (`ModuleScanner.FindBest`), so a service is
  either a module's or the kernel's, never both.
- **Pulled, never gated.** No bootstrapper calls the method and no `Modules:{Name}:Enabled` switch gates it: a kernel
  service belongs to no module that could be switched off.
- **Compilation-local, one per assembly.** The generator sees one compilation; each assembly with kernel services
  declares its own method. A second declaration is `ELSG023` (error) and is implemented empty, so the author sees
  one error rather than a cascading CS8795; a wrong shape is `ELSG022` (error), the shape rule shared with contract
  sets (`RegistrationMethodShape`).
- **Its own opt-in.** The method works without `[assembly: UseElarion]`/`[GenerateModuleServices]`; it then emits the
  helpers of the kernel services only. With the trigger, the module aggregation is unchanged.
- **`ELSG021` (warning)** for each kernel service in an assembly that has the trigger and declares no method. It does
  not fire when a declaration exists but is invalid (`ELSG022` already says what is wrong), nor without the trigger
  (the assembly then never asked Elarion to register services).
- **The per-service helpers are not a registration API.** They are public because generated code in other namespaces
  calls them, but the published page already said "you never call these directly". An application that registers a
  kernel service by hand on purpose suppresses `ELSG021` for that class, as `ELSG020` is suppressed where a class is
  registered as itself by hand. Detecting calls to the helpers would mean an invocation scan of the whole
  compilation on every edit, for a pattern no published page offers.

## Rejected alternatives

- **Register kernel services automatically from the bootstrapper.** No method to declare, but the host would no
  longer see or place the call, the registration would run once per bootstrapped assembly in an order the host does
  not choose, and an application that keeps such classes out of DI on purpose would get them anyway.
- **`[GenerateServiceRegistration]` as the attribute name.** It reads as "the service registration" and would be
  confused with the module aggregation; the glossary already names the types under no module the shared kernel, so
  "kernel service" says which services the method registers.
- **`TryAdd` semantics, so calling the method twice is harmless.** The module aggregation uses `Add`, and a kernel
  service should behave as a module service does; changing both is a separate decision. The method is called once.
- **Several methods per assembly, each selecting a namespace.** No need in the field, and a selector string is the
  convention-by-name registration ADR-0070 rejected.
- **Silence instead of `ELSG021`.** The silent case is the defect this decision removes.

## Consequences

- An application registers its shared services with one declaration and one call per assembly, and a new shared
  `[Service]` needs no hand-written line.
- Upgrading surfaces `ELSG021` on every `[Service]` that was silently unregistered before, which is a warning and,
  with warnings as errors, a build failure until the method is declared or the warning suppressed.
- A `[ConsumeEvent]` method, a scheduled job or an actor under no module still needs a module; their own
  "not in any module" warnings stay.
