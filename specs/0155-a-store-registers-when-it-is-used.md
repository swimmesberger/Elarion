---
type: Specification
title: "Spec 0155: A store registers when it is used"
description: "Referencing a package gives a host no table, worker or connection. The default registers when a module, a kernel service or a type of the host uses the capability, when a package that is used builds on it, or when the host names it. The key ring is the only exception."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T17:30:00Z }
status: stable
---
# Spec 0155: A store registers when it is used

## Intent

The baseline is [Hosting](../docs/capabilities/hosting.mdx). A host gets the defaults of the packages it references. Some ask
whether a module uses the capability; others create tables and start workers because the package is there. After this change
the application's code decides: what it uses is registered, with its tables, and what it does not use costs nothing.

## User scenarios

### A reference costs nothing (P1)

Given a host on PostgreSQL that references every Elarion package and uses none of them:

- When it starts, then its database has the tables of the key ring, of the migrations' own history and of the batteries on the
  written list of exceptions, and no others.
- When it runs, then no worker of a battery outside that list polls the database.
- When a contributor adds a default that registers a table or a worker for an unused capability, then a test fails and names it.

### A use registers (P1)

- When a composed module has a job, a queue consumer, an `[Idempotent]` or an `[Auditable]` handler, a declared setting or a
  resource filter with shares, then the store it needs is registered with its tables, and the host adds no line.
- When a type of a module, a kernel service or a class of the host injects `IJobs`, `ISettingsManager`, `IDeviceCommands` or another
  contract of a battery, alone or as `IEnumerable<T>`, then that is a use.
- When the parameter may be missing (`IJobs? jobs = null`), then the store is registered where its package is referenced, and a host
  without the package starts.
- When a module uses jobs, then the queue that jobs build on is there, whether or not a module uses a queue.
- When a contributor adds a contract to a battery without naming its capability, then a test fails and names the contract.

### The order does not matter (P1)

- When the configuration limits the concurrency of a queue, then the limit holds, whether devices, jobs, web push or the host registered
  the queue, and in whatever order.
- When a consumer of integration events runs on a bus that the host registers after `AddElarion`, then its inbox is there.

### The build cannot see the use (P2)

- When a minimal API of the host takes `IJobs` as a parameter and nothing else uses jobs, then the host declares the use in one
  line, and the page of the composition shows it with the other places the build does not see.

### A switched-off module (P1)

Given two nodes on one database, and a module that uses jobs and is switched off on one of them:

- When both start, then both know the same migration streams, and neither refuses the other's database.
- When the package of the store is not referenced, then the node on which the module is switched on refuses to start, and the
  node on which it is off starts.
- When the module comes from a package that was compiled against an earlier version, then the host is refused for its missing provider as
  before.

### Something is missing that only the host knows (P1)

- When the module of device updates is on and the host gave no signing key, then the host is refused at start with a sentence that
  names the key. When the module is off, then the host starts, and its database has the tables of device updates.
- When the store of a used capability can be registered from what the host already said, then the host is not asked to call it.
- When a capability is used and its package is not referenced, then the refusal names the package and a type that uses it: with its
  module, or as a type of the host.

### The host brings its own (P1)

- When a host registers its own `IAppPasswordStore` before `AddElarion` or in its callback, then that store is used, and the database
  has no table for app passwords.

### An application stops using a capability (P2)

- When the last `[Idempotent]` handler goes, then the next start registers no store for it, drops no table and refuses nothing.
- When one comes back, then its store continues with the tables that are there.

## Requirements

- FR-001: A package default MUST NOT register a migration stream, a hosted service or a connection of its own unless the
  capability is used, except the key ring. The composed module of a battery counts as a use of it.
- FR-002: These MUST count as a use: a declaration in a composed module, a constructor parameter of a type of a composed module, of
  a kernel service or of the host's own assembly, a used package that builds on the capability, and a statement of the host. A
  parameter of type `IEnumerable<T>` MUST count as one of `T`.
- FR-003: The host MUST be able to state a use of any capability in one call that is the same for all of them.
- FR-004: A use in a module that is composed and switched off MUST count for what is registered and MUST NOT count for what the
  host is refused for.
- FR-005: A default MUST register what it can register from what the host has said. A refusal MUST name what is missing and the
  one place to say it. A missing option MUST be reported at start, and only for a module that is on.
- FR-006: The package that brings a missing capability MUST be named in the refusal, with a type that uses it and the module or the host
  the type belongs to.
- FR-007: A capability's value MUST NOT change or return with another meaning, and a use recorded by an earlier compiled module MUST
  count as one of a module that is on.
- FR-008: A store that is no longer registered MUST leave its tables and its history untouched.
- FR-009: The registration of a capability and the options it runs with MUST NOT depend on the order in which packages are referenced,
  defaults are called or the host registers its services.
- FR-010: Reading a use MUST NOT need reflection at run time: a trimmed host MUST register the same as one that is not trimmed.
- FR-011: A test MUST fail when a referenced and unused package registers something FR-001 forbids.
- FR-012: A use that may go without its provider MUST register a referenced one and MUST NOT refuse the host.
- FR-013: A store the host registered before the defaults run MUST stay, and the default MUST NOT add a table or a worker for it.
- FR-014: Every contract of a battery that application code can inject MUST name its capability, and a test MUST fail when one does not.
  Batteries that only the host's own call can register (WebDAV, Web Push, blobs) are excepted.

## Success criteria

- SC-001: A host that references every package and uses none has the tables of the key ring and of the written exceptions, and no others of a
  battery; today the defaults of ten packages add tables, and those of nine start a worker. The operator modules are opt-in
  (ADR-0317), so the only exceptions are agents and webhooks, whose modules a reference composes.
- SC-002: None of the samples and the project template need a new line in their hosts.
- SC-003: No package refuses a host with an instruction it could have carried out.

## Out of scope

- Which modules a reference composes. The operator modules of batteries are opt-in with ADR-0317, and a host that names one uses its battery. Agents
  are an exception: the package exists for its module. So are webhooks, whose module is the way to an endpoint.
- Dropping tables of capabilities that are no longer used.
- Seeing a use inside a lambda, in a method parameter or through the service provider, which the host states (FR-003).
- A store that is registered after `AddElarion`: it is used, and the tables of the default stay.
- Choosing between two providers of one capability, which stays the host's choice.

## Decisions

[ADR-0306](../docs/decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md).
