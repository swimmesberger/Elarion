---
type: Architecture Decision Record
title: "ADR-0195: An integration event without a consumer is published to no one"
description: "The outbox writes nothing and returns when the application registers no consumer of a published integration event, instead of failing the publishing command, so a packaged module can announce its events in every application that composes it."
status: stable
---
# ADR-0195: An integration event without a consumer is published to no one

- Status: Accepted
- Date: 2026-12-12
- Amends: [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md), "Publishing fails before persistence when the
  event has no registered consumer"
- Amended by: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 20: a
  publish without a consumer still succeeds, but it writes one journal entry, which goes with its retention. The publisher
  does not know the consumers, so a consumer of a newer build gets the event too
- Related: [ADR-0140](0140-the-module-model.md), [ADR-0153](0153-required-ports-and-extension-points.md),
  [spec 0046](../../specs/0046-billing-template-sample.md)

## Context

ADR-0062 made the outbox refuse a publish whose event type has no registered consumer: the command fails with
`InvalidOperationException` before a row is written. The intent was to catch malformed fan-out early. An outbox row
for no consumer could never be delivered, and a missing consumer in one process of a fleet points to a catalog that is
not the same everywhere.

That held while every event's publisher and consumers lived in one application's source tree. A packaged module
([Packaged modules](../packaged-modules.md)) breaks the assumption. It announces what happened in its own contract
assembly, for example the time-tracking module's `TimeBooked`, and it cannot know whether the application that composes
it reacts. Spec 0046 composes such a module into the Billing sample. The module's own reference host composes it alone,
and there every booking failed, because nothing consumed `TimeBooked`. So would any application that adopts the module
without reacting to its events. The module would have to know its consumers, which is the coupling an event exists to
avoid.

Elsewhere the framework already treats "nobody listens" as a designed state. An extension point with no contribution is
no gap (ADR-0153). The in-memory integration bus enqueues an envelope that the pump then delivers to no one, and
domain events with no consumer run nothing.

## Decision

When the application registers no consumer of a published integration event's type, the outbox writes no row and
`PublishAsync` returns. The publish is still counted in the publish telemetry. Everything else ADR-0062 decided stays:

- an event with consumers writes one envelope, or one per role group;
- a consumer without a stable id still fails the publish;
- every process that publishes must register the same generated consumer catalog. A process whose catalog lacks a
  consumer that others have now loses that delivery silently instead of failing. That is the same misconfiguration
  ADR-0062 names, and its remedy is unchanged: one catalog per application.

## Consequences

- A packaged module publishes its integration events without knowing who reacts, and composes into any application,
  its reference host included.
- A misconfigured fleet is no longer caught at publish time for an event with no consumer anywhere in the publishing
  process. A row that the delivery side cannot resolve is still parked for inspection (ADR-0062), and the catalog rule
  stays documented on the event backends page.
- An application that forgets to register its own consumer gets no error at the publish. Its consumer's tests, which
  exercise it through the generated catalog, are what catch that.
- The outbox now behaves like the in-memory tier and the domain plane for an event nobody consumes.

## Rejected alternatives

- **Keep failing and have the module consume its own event.** It works, but every packaged module that announces an
  event would need a consumer that does nothing, and the framework would keep a rule that every module has to work
  around.
- **An option on `OutboxOptions` to allow events without consumers.** One more switch for one behavior, and a packaged
  module could not rely on how the application sets it.
- **Write the row anyway and park it.** It fills the outbox with rows that can never be delivered and costs a write per
  publish for nothing.
- **Mark events that may go unconsumed with an attribute.** The module that declares the event cannot tell either, and
  the attribute would end up on every event of every packaged module.
