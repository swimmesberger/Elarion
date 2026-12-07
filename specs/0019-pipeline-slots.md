---
type: Specification
title: "Spec 0019: pipeline stages and slots"
description: "The handler pipeline has fixed framework stages, the transaction stage included; an application decorator names a slot with [HandlerDecorator] and wraps every handler in its scope; a host-wide decorator wraps the handlers of every referenced assembly; decorator lists and named pipelines are gone."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-06T20:00:00Z }
status: stable
---
# Spec 0019: pipeline stages and slots

This spec changes what the published page [Decorator pipelines](../docs/concepts/decorator-pipelines.mdx) described
before it, which is the baseline: the framework's decorators at fixed positions around an application-owned
`[DecoratorList]`, applied by a pipeline attribute on the assembly, a module or a handler, where the most specific
one replaced the others, and a `TransactionDecorator` the application listed itself. It builds slice B of
[The next generation](../docs/next-gen.md) (decisions 5 and 6). Why it is shaped this way, and what was rejected, is in
[ADR-0146](../docs/decisions/0146-pipeline-stages-and-slots.md).

## Intent

A developer writes a decorator once, marks it with the slot it belongs in, and every handler in its scope gets it;
the framework places its own stages, the transaction among them, so no application lists or orders them. A host
puts a decorator around every handler it composes, those of referenced module assemblies included, without
reflection. A command runs in a transaction because it is a command, not because the application remembered to
list a transaction decorator.

## User scenarios

### A command runs in a transaction without a declaration (P1)

A host registers a unit of work; an assembly declares a command, a `[NoTransaction]` command, an `[Idempotent]`
command, a query, a domain-event consumer, an inboxed integration-event consumer and an `[AllowDuplicates]` one.

- Given the plain command, when its pipeline is built, then the transaction stage wraps it.
- Given the `[AllowDuplicates]` consumer, when its pipeline is built, then the transaction stage wraps it.
- Given the `[NoTransaction]` command, the `[Idempotent]` command, the query, the domain-event consumer and the
  inboxed consumer, when their pipelines are built, then the transaction stage wraps none of them.
- Given a host without a unit of work, when the plain command is called, then it runs without a transaction step.
- Given the plain command declared as a singleton, when the assembly is built, then `ELSG013` is reported.
- Given the plain command, when its error contract is published, then it declares `concurrency.conflict`,
  `concurrency.contended` and `concurrency.locked`.

### A decorator names its slot (P1)

An assembly declares decorators marked `[HandlerDecorator(PipelineSlot.Outer)]`, `[HandlerDecorator(PipelineSlot.Admitted)]`
and `[HandlerDecorator(PipelineSlot.Inner)]`, two of them in the `Inner` slot with different `Order`.

- Given a command with a validated request and an authorization requirement, when its pipeline is resolved, then
  the `Outer` decorator runs outside authorization, the `Admitted` decorator between validation and the transaction,
  and the `Inner` decorators inside the transaction, the one with the lower `Order` outermost.
- Given a decorator whose generic constraints exclude a handler, when that handler's pipeline is built, then the
  decorator is not in it.
- Given a decorator with an `AppliesTo` predicate that answers false for a handler, when that handler's pipeline is
  built, then the decorator is not in it.
- Given a decorator implementing `IStreamHandler<,>`, when the pipelines are built, then it wraps the stream handlers
  in its scope and no unary handler.

### A decorator wraps its scope (P1)

An assembly declares two modules, `Sales` and `Billing`, and a decorator in each scope.

- Given a decorator outside every module namespace, when the pipelines are built, then it wraps every handler of
  the assembly.
- Given a decorator in the `Sales` namespace, when the pipelines are built, then it wraps the handlers of `Sales` and
  no handler of `Billing`.

### A host-wide decorator wraps every handler the host composes (P1)

A host references two module assemblies and declares `[HandlerDecorator(PipelineSlot.Outer, HostWide = true)]` on a
decorator.

- Given a handler of a referenced assembly, when it is called through the host, then the host-wide decorator wraps
  it.
- Given a handler of the host's own assembly, when it is called, then the host-wide decorator wraps it, outside the
  assembly's own decorators of the same slot.
- Given a host-wide decorator with an `AppliesTo` predicate and a `[ProducesError]` code, when the host is built,
  then the decorator wraps only the handlers the predicate accepts, and the operations of the referenced assemblies
  declare the code.
- Given a host without host-wide decorators, when it starts, then a handler of a referenced assembly runs with its
  own pipeline only.

### Mistakes are reported at build time (P2)

- Given a host-wide decorator in an assembly that gets no bootstrapper (no executable, a test project, or
  `ElarionBootstrapper=false`; spec 0025), when it is built, then `ELPIPE007` is reported.
- Given a host-wide decorator with a generic constraint, when it is built, then `ELPIPE006` is reported and the
  decorator wraps nothing.
- Given a `[HandlerDecorator]` class that is abstract, has other than two type parameters, does not implement
  `IHandler<,>` or `IStreamHandler<,>` over its own type parameters, or is a host-wide stream decorator, when it is
  built, then `ELPIPE005` is reported.

## Requirements

- **FR-001**: The transaction stage MUST wrap every command and every `[AllowDuplicates]` integration-event
  consumer when an `IUnitOfWork` is registered, and MUST NOT wrap a `[NoTransaction]` command, an `[Idempotent]`
  command, an inboxed integration-event consumer, a query or a domain-event consumer.
- **FR-002**: A command the transaction stage wraps MUST declare the three `concurrency.*` codes in its error contract.
- **FR-003**: `[HandlerDecorator(slot)]` MUST place the decorator at that slot of every handler in its scope: `Outer`
  outside authorization, `Admitted` between validation and the transaction stage, `Inner` inside the transaction
  stage.
- **FR-004**: The scope of a decorator MUST be the module whose namespace or module part declares it, otherwise its
  whole assembly.
- **FR-005**: A decorator's generic constraints and its `AppliesTo(HandlerMetadata)` predicate MUST narrow the
  handlers it wraps.
- **FR-006**: Within a slot, decorators MUST run by `Order` ascending, outermost first, with ties broken by full
  type name.
- **FR-007**: A host-wide decorator MUST wrap every handler the host composes, those of referenced assemblies
  included, outside the assembly's own decorators of the same slot.
- **FR-008**: Host-wide decorators MUST be attached by generated code, without reflection over types.
- **FR-009**: The `[ProducesError]` codes of a host-wide decorator MUST reach the error contracts of the operations it
  can wrap.
- **FR-010**: The generator MUST report `ELPIPE005` for a `[HandlerDecorator]` it cannot construct, `ELPIPE006` for a
  constrained host-wide decorator and `ELPIPE007` for a host-wide decorator outside the host.
- **FR-011**: `[DecoratorList]`, pipeline attribute classes, `[assembly: DefaultPipeline]` and
  `TransactionDecorator.AppliesTo` MUST be removed, with no obsolete alias.
- **FR-012**: A host without host-wide decorators SHOULD pay no more than one service lookup and one cache read per
  handler resolution for the ability to have them.

## Success criteria

- **SC-001**: The Billing sample builds and its tests pass without a pipeline declaration file, and its published
  schema does not change.
- **SC-002**: The TimeTracking sample proves that a host-wide decorator wraps handlers of every referenced module
  assembly.
- **SC-003**: Resolving and calling a handler without host-wide decorators costs at most a few nanoseconds more than
  before the change, measured by the handler pipeline benchmarks.

## Out of scope

- Discovering decorators in referenced, non-host assemblies; a package's decorator is composed inside an
  application's.
- An opt-out from a decorator on a single handler.
- Host-wide stream decorators.
- What the transaction stage does with an isolation level, a lock timeout or a contended transaction; that is
  a spec of its own.

## Decisions

- [ADR-0146](../docs/decisions/0146-pipeline-stages-and-slots.md): the stages, the slots, the scopes and the host
  pipeline contributor.
- [ADR-0140](../docs/decisions/0140-the-module-model.md): which module a type belongs to.
- [ADR-0138](../docs/decisions/0138-a-concurrency-failure-has-a-default-answer.md): the codes the transaction stage
  declares.
