---
type: Architecture Decision Record
title: "ADR-0146: The handler pipeline has fixed stages and named slots"
description: "The framework places its own pipeline stages, the transaction stage included; an application decorator names a slot with [HandlerDecorator] and wraps every handler in its scope; a host-wide decorator reaches the handlers of referenced assemblies through one generated pipeline contributor; decorator lists and named pipelines are removed."
status: stable
---
# ADR-0146: The handler pipeline has fixed stages and named slots

- Status: Accepted
- Date: 2026-12-06
- Related: [ADR-0140](0140-the-module-model.md) (the scope of a decorator is the module or the assembly),
  [ADR-0138](0138-a-concurrency-failure-has-a-default-answer.md) (the codes the transaction stage declares),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the unit of work the stage opens),
  [ADR-0006](0006-incremental-source-generator-conventions.md) (generator conventions),
  [The next generation](../next-gen.md) (decisions 5 and 6, slice B),
  [spec 0019](../../specs/0019-pipeline-slots.md)

## Context

A generated handler factory wraps the handler in decorators. The framework placed its own decorators
(observability, authorization, feature gate, validation, cache, resilience, idempotency, preview and others) at
fixed positions, and an application declared the rest in a list: a pipeline attribute class carrying
`[DecoratorList(typeof(A<,>), typeof(TransactionDecorator<,>), …)]`, applied with `[assembly: DefaultPipeline]`, or
on a module or a handler, where the most specific attribute replaced the others. That had four costs:

- **The transaction was the application's job.** Every application listed `TransactionDecorator` itself, and a
  command ran without a transaction when it forgot to. The decorator's `AppliesTo` predicate decided where it
  belonged (commands and `[AllowDuplicates]` consumers), a rule the framework already knew.
- **A named pipeline replaced the default.** A module that needed one more decorator copied the whole list, and the
  copy drifted from the default.
- **The list could not reach across assemblies.** A pipeline attribute lived in the assembly that declared it, so a
  host could not put its logging or tenancy decorator around the handlers of a referenced module assembly.
- **The order was a list position.** Whether a decorator ran before or after authorization, or inside or outside the
  transaction, depended on where the framework inserted its own decorators around the list, which a reader had to
  look up.

## Decision

**The pipeline has fixed stages.** The framework places every stage it owns at a fixed position, and the
application neither lists nor orders them. The **transaction stage** is one of them: it wraps a command, and an
`[AllowDuplicates]` integration-event consumer, in one unit of work, unless the handler is `[NoTransaction]` or an
outer stage owns the unit of work (`[Idempotent]`, the inbox of an integration-event consumer). Queries and
domain-event handlers are never wrapped. A singleton command with the stage is `ELSG013`, as any scope-dependent
stage is.

**Application decorators name a slot.** `[HandlerDecorator(PipelineSlot.X)]` on an open generic
`IHandler<TRequest, TResponse>` makes it an application decorator. Three slots sit between the stages, outermost
first:

| Slot | Position | For |
| --- | --- | --- |
| `Outer` | inside observability, the after-commit runner and the audit observer; outside authorization | logging and tenancy that must see every call, refused ones included |
| `Admitted` | after authorization, visibility, the feature gate and validation; outside cache invalidation, resilience, idempotency, preview and the transaction | rules for admitted calls that must see whether the transaction committed |
| `Inner` | inside the transaction; outside the audit recorder, the cache and the upload limits | work that must commit or roll back with the handler |

The full order is observability, after-commit, audit observer, **Outer**, authorization, visibility, feature
gate, validation, **Admitted**, cache invalidation, resilience, idempotency, preview, transaction, **Inner**, audit
recorder, cache, upload limits, handler. A stream handler's pipeline has observability, **Outer**, authorization,
feature gate, validation, **Admitted**, **Inner**, handler; a decorator implementing `IStreamHandler<,>` wraps
streams, one implementing `IHandler<,>` wraps unary handlers.

**A decorator's scope is where it is declared.** A decorator in a module's namespace, or in an assembly that is a
part of a module, wraps the handlers of that module. Any other decorator wraps every handler of its assembly. Its
generic constraints and its static `AppliesTo(HandlerMetadata)` predicate narrow it further. Within a slot, `Order`
ascending runs outermost first, and ties break by the full type name so the order never depends on discovery.
There is no opt-out on a handler: a decorator that must skip some handlers says so in `AppliesTo`.

**A host-wide decorator wraps every handler the host composes.** `HostWide = true` on a decorator in the host
assembly (the one with `[assembly: GenerateModuleBootstrapper]`) makes it wrap the handlers of referenced assemblies
as well. The bootstrapper generates one `IHandlerPipelineContributor` with a static instance and registers it. The
generated pipeline of every handler outside the host's assembly asks the registered contributor once per handler
and provider, keeps the answer in a static cache on the factory, and at each slot lets it add its decorators. The
contributor constructs the decorators with the request and response types of the asking handler, in generated code
with no reflection, and evaluates their `AppliesTo` predicates once per handler. In the host's own assembly the
generator attaches host-wide decorators directly. In both cases they run outside the assembly's own decorators of the
same slot. A host-wide decorator may not constrain its type parameters (`ELPIPE006`), because the contributor
constructs it for every request and response type and a constraint cannot be checked there; it may not be a stream
decorator (`ELPIPE005`); and only the host may declare one (`ELPIPE007`). The `[ProducesError]` codes of a host-wide
decorator are added to the contracts of referenced operations in the host's manifest.

**Removed:** `[DecoratorList]`, pipeline attribute classes, `[assembly: DefaultPipeline]`, the "most specific
pipeline replaces the default" rule and `TransactionDecorator.AppliesTo`.

The following details are decided here as revisable:

- **The transaction stage attaches only when an `IUnitOfWork` is registered**, as a conditional step, so a host
  without a database keeps running its commands. Rejected: failing the start (a host may use commands with no
  store).
- **Decorators of referenced, non-host assemblies are not discovered.** A library ships a decorator; an application
  that wants it composes it inside one of its own. Rejected: scanning referenced assemblies (a package would change
  every pipeline it is referenced by).
- **One contributor per host, asked once per handler.** Rejected: a service per decorator (one resolution per
  decorator per request) and a contributor per assembly.
- **Decorator diagnostics are reported once**, by the handler registration generator; the stream and bootstrapper
  generators skip an invalid decorator silently.

## Consequences

- Every command without `[NoTransaction]` runs in a transaction and declares the three `concurrency.*` codes, also in
  an application that never listed a transaction decorator.
- An application declares a decorator where it is written and nowhere else; adding a decorator to one module no
  longer copies a list.
- A host's logging, tenancy or auditing decorator reaches the handlers of every module assembly it composes.
- A handler built outside the host asks for the contributor at each resolution: one `GetService` and a cache read per
  resolution when no contributor is registered. The handler pipeline benchmarks measure it
  (`ResolveScopedAndCall`, `ResolveScopedWithHostWideDecorator`).
- The position of a decorator relative to authorization, validation and the transaction is its slot, readable on
  the class.

## Rejected alternatives

- **Keeping decorator lists beside slots.** Two ways to say the same thing, and the list still could not reach
  across assemblies.
- **Constructing open generic host-wide decorators at run time** with `MakeGenericType`. Not trimming- or
  AOT-safe.
- **A second, non-generic interceptor shape for host-wide decorators.** Two ways to write a decorator.
- **A transaction decorator the application lists**, as before. The framework knows where a unit of work belongs.
