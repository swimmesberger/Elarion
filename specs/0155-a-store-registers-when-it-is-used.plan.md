---
type: Plan
title: "Plan 0155: A store registers when it is used"
description: "Uses recorded outside the module's switch, the attribute that names a contract's capability, the generator that reads it, the host's statement, the gate of each default, and the tests that hold the rule."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# Plan 0155: A store registers when it is used

Creates [ADR-0306](../docs/decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md). It is the first step
of the order in [plan 0154](0154-fewer-packages-with-closed-internals.plan.md) and useful without the merges.

## Interfaces

```csharp
// Elarion.Abstractions.Hosting
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class)]
public sealed class UsesCapabilityAttribute(ElarionCapability capability) : Attribute {
    public ElarionCapability Capability { get; }
}

[UsesCapability(ElarionCapability.Jobs)]
public interface IJobs { … }

public interface IElarionBuilder {
    bool Uses(ElarionCapability capability);        // as today, plus what the host states
    void DeclareUse(ElarionCapability capability);  // new: a use the build cannot see
}

public sealed record ElarionCapabilityUse {
    public const string Host = "<Host>";                // new: the Module of a kernel service, a host class and DeclareUse
    public Type? Contract { get; init; }                // new: the contract a type injects, for the refusal
    public bool IsModuleSwitchedOff { get; init; }      // new: a refusal skips it, Uses does not
    public bool IsRequired { get; }                     // new: neither optional nor of a switched-off module
}
```

- `IsModuleSwitchedOff` says the unusual case, because a module compiled earlier does not set it. Such a module records its uses only when it
  is on, so `false` is right for it (FR-007).
- A refusal says "The host: …" where the module is `ElarionCapabilityUse.Host`.
- New values of `ElarionCapability`, each taken when it is built, from 18 on (17 is client commands): agents, client calls, publishing of
  integration events, settings, app passwords, resource grants, devices, device updates. Mail, webhooks and their receivers have 26 to
  28 (ADR-0311 to ADR-0313).
- The attribute goes on these. The test of FR-014 finds what is missing here:

| Capability | Contracts |
|---|---|
| Jobs | `IJobs`, `ISchedules`, `IJobStore`, and the internal readers of the jobs module (`JobBrowser`, `JobQueues`) |
| Queues | `IQueue<T>`, `IQueueControl`, `IQueueStore`, `IOutsideConsumer<T>` |
| Journals | `IJournal<T>`, `IJournalReader<T>`, `IJournalControl`, `IJournalStore` |
| Integration events | `IIntegrationEventBus` |
| Workflows, durable objects | `IWorkflows`; `IDurableObjects`, `IDurableObjectCalls` |
| Client commands, client calls | the contract of client commands; `IClientCalls` |
| Settings | `ISettingsManager`, `ISettingResolver`, `ISettingsStore` |
| App passwords, resource grants | `IAppPasswords`, `IServiceAccounts`; `IResourceGrantStore` |
| Devices | `IDevices`, `IDeviceCommands`, `IDeviceConfigurations`, `IDeviceCalls`, `IDeviceCredentials`, `IDeviceLinks` |
| Device updates | `IDeviceReleases` |
| Agents | `AgentSessions`, `AgentModelCatalog` |
| Protected columns, idempotency, audit trail | `IColumnProtector`; `IIdempotencyStore`; `IAuditTrail` |

- A use that is no constructor parameter is recorded by the generator that reads the declaration: a setting by `SettingDefinitionGenerator`,
  a resource filter with `Shared = true` by the generator of contract uses, from the attribute.
- A package that builds on another registers it with the other's own method, which is idempotent: jobs, devices and web push call the one
  of queues, workflows the one of jobs, integration events those of journals and queues, devices the one of client calls.

## What changes

- **`Elarion.Generators`, where a use is written.** Seven places write one today, all inside the module's registration or behind its switch:
  `HandlerRegistrationGenerator.Modules`, `StreamHandlerRegistrationGenerator`, `OutsideConsumerGenerator`, `WorkflowRegistrationGenerator`,
  `DurableObjectRegistrationGenerator`, `ProtectedColumnUseGenerator` and the operations of `AppModuleDiscoveryGenerator`. All write into one
  generated method per module, `RecordUses(services, isSwitchedOff)`, which the bootstrapper calls for every composed module, outside
  `IsModuleEnabled`. A module without the method was compiled earlier and records as before.
- **`Elarion.Generators`, contracts.** `ProtectedColumnUseGenerator` becomes the generator of all contract uses. For each constructor
  parameter of a module's type, a kernel service or a class of the host, it reads the attribute of the parameter's type (of the
  definition, for `IQueue<T>`; of `T`, for `IEnumerable<T>`) and records one use per type and contract, optional when the parameter is
  nullable or has a default value. The requirement of a module is met by the capability's provider, or by a registration of each contract
  its types inject: a host may bring just the one it needs. It keeps values only, no symbols (ADR-0006).
- **`Elarion`**: `ElarionBuilder` keeps the stated uses. `ElarionHostRequirements` skips uses of modules that are off, and so does the check
  of policies in the rate limiter's default, which reads the same records. The requirement kind `Settings` and `SettingsSubsystem` go:
  settings are a capability. `ElarionComposition.ProviderOf` names the provider of each new one.
- **Options.** Queues, journals, jobs and workflows read their section of the configuration when their options are resolved, from the
  host's `IConfiguration`; the parameter `configuration` of their methods goes. So do the ones of app passwords and WebDAV. All read it through `src/Shared/SectionOptions`,
  where the section wins over code. The options of idempotency and of the audit trail have no section; each call configures the one instance.
  Whether a worker runs is asked by the worker at its start,
  not by the registration (`QueuesRegistration.AddOrRemoveWorker` today).
- **The defaults**: the table of ADR-0306, one package at a time. Each asks first whether the host registered the store (FR-013).
  `JobsPackageDefaults.AddModuleUses` and the placeholders of the device modules go.
- **What stays (FR-013)**: a battery's own method replaces what it finds, because a call the host writes is meant to win. Its default is not
  such a call, so it puts the host's registrations back (`src/Shared/HostRegistrations`), for each contract beside the store as well.
- **Consumers of events**: a handler with an inbox and the relay of an actor's method use the event consumers. Every consumer of an
  integration event also uses the bus, optionally: without one nothing is delivered and nothing fails. The relay of a journal uses the journals.
- **The key ring's check** counts an optional use too, against the letter of FR-012: the host has the protector, and what it encrypts
  is lost with the keys. A module that is switched off protects nothing on the node, and does not count.
- **Idempotency**: used by `[Idempotent]` handlers and by every consumer of integration events with an inbox. The start check keeps accepting a
  transactional bus without an inbox, for hosts without the store.
- **Device updates**: `AddElarionDeviceUpdates` no longer throws; `DeviceUpdateOptions.Problem()` moves to the start check of a module that
  is on. The default registers the store without options.

## Tasks

Each is a pull request after which every host works. No gate lands before task 1: a gate without it would take the tables from a node
whose module is off.

1. `RecordUses` in all seven places, `IsModuleSwitchedOff`, and the two checks that skip it (FR-004, FR-007). Nothing registers
   differently yet, except for the defaults that ask already.
2. The attribute, `DeclareUse` and the generator of contract uses, with `IColumnProtector` as the first contract (FR-002, FR-003, FR-006,
   FR-010, FR-012).
3. The two tests: the empty host, red for the defaults of ADR-0306, and the contracts of each battery. Each has a list of entries that a later
   task takes away (FR-001, FR-011, FR-014).
4. Options read by the store itself (FR-009).
5. Queues, journals, jobs, integration events, workflows, durable objects, client commands, bottom up (FR-001).
6. Idempotency (FR-001, FR-008).
7. Agents, client calls (FR-001).
8. Settings, app passwords, resource grants, devices, device updates register by themselves (FR-005, FR-013). Jobs and the two
   device packages leave the exception list when their modules are opt-in (ADR-0317). If that is built first, they are never on it.
9. WebDAV, Web Push: the host's one call brings the store (FR-005). For WebDAV that is the registration of a source, because an
   application with live sources alone needs no store.
10. The published pages and the changelog, with each task.

**Built**: all ten. The key ring moves into the database with the master key and not with the reference, because
[merge 6 of plan 0154](0154-fewer-packages-with-closed-internals.plan.md) put its store beside the protected columns: a host that references the package for
those keeps the place it chose for its key ring. A migration plan without any step is valid now: a host whose last store goes would not start
otherwise (FR-008).

Mail and webhooks (ADR-0311 to ADR-0313) landed first and follow the same rule. Their modules use them, a type that injects `IMailer` or
`IWebhookPublisher` does, a `[WebhookReceiver]` does, and so do the mails of ASP.NET Core Identity, as an optional use that
`AddElarionIdentityMails` records. One default depends on the order by name: `Elarion.Mail` asks for a receiver only when its settings say that
Resend tells what became of a mail, and `Elarion.WebhookReceivers.AspNetCore` comes after it. Their methods keep the `configuration` parameter,
because that decision is made while the services are registered; the defaults pass it also when the host called the method before.

The channel for hints between nodes (ADR-0300, plan 0150, slice 1) goes first where both touch the same default. Client events need
nothing here: they have no store, and their PostgreSQL package goes with it.

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001, FR-011 | One host with every package referenced; the registered streams and hosted services equal a written list |
| FR-002, FR-012 | Generator tests: module type, kernel service, host class, generic contract, `IEnumerable<T>`, an optional parameter, a declared setting, a filter with shares, a type outside all of them |
| FR-003 | A host with a minimal API that takes `IJobs`, with and without `DeclareUse` |
| FR-004 | One switched-off module per place that records a use: two hosts on one database, then the missing package in both |
| FR-005, FR-006 | The refusal texts of devices, updates and a missing provider, for a module and for a class of the host; device updates without a key, on and off |
| FR-007 | A test that pins the number of each capability; a record without the new field refuses the host |
| FR-008 | A database with the idempotency tables, a host without the use, then with it again |
| FR-009 | The defaults called in both orders give the same registrations; `Elarion:Queues` holds for devices alone, web push alone, and devices with jobs; a bus registered after `AddElarion` |
| FR-010 | `tests/Elarion.AotHost`, which CI publishes and calls |
| FR-013 | A host with its own store, per battery: no stream of the default. A host with its own service beside the store: it answers, over the battery's store |
| FR-014 | Each battery registered in an empty collection; its public contracts against the attribute |
| SC-002 | The samples and the template build and pass with unchanged hosts |

## Edits outside `src/` and `tests/`

- `docs/capabilities/hosting.mdx` (what a reference does, `DeclareUse`, what refuses a host, the places the build does not see and what each
  looks like, a store of the host's own) and the pages of settings, app
  passwords, devices and idempotency, where a registration line goes.
- `docs/reference/packages.mdx`, second paragraph: "registered because the package is referenced" becomes "because it is used".
- `.github/instructions/framework.instructions.md`: the rule for a package default, with the exception list.
- `CHANGELOG.md`: hosts that use a battery only in a minimal API or through the provider add one line; the methods of queues, journals, jobs
  and workflows lose their configuration parameter.
