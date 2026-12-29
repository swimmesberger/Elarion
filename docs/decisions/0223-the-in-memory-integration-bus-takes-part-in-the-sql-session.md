---
type: Architecture Decision Record
title: "ADR-0223: The in-memory integration bus takes part in the SQL session"
description: "The in-memory integration bus's per-scope buffer is a participant of the scope's SQL session, so a commit on the session delivers with or without EF Core, a rollback drops and a rollback to a savepoint drops what was published after it; an event published outside any transaction is delivered at once, as the outbox writes its row at once; after a commit the caller's token no longer stops the hand-over; a consumer's hand-over into a full channel goes to an overflow the pump drains, any other waits at most DeliveryChannelWaitTimeout (5 s) and not at all once stopping is requested, and what cannot be taken is dropped with an Error log; the EF Core transaction interceptor stays for a transaction a context runs itself, and the SaveChanges interceptor goes."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T12:00:00Z }
status: stable
---
# ADR-0223: The in-memory integration bus takes part in the SQL session

- Status: Accepted (implemented 2026-12-17)
- Date: 2026-12-17
- Amended by: [ADR-0303](0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md) (the registrations with a context and their interceptor are removed)
- Related: [ADR-0001](0001-event-transaction-phase.md) (integration events are delivered after commit),
  [ADR-0142](0142-the-sql-session-is-the-unit-of-work.md) (the session is the unit of work on both tiers, and its
  participants), [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (part 2, item 3: what
  hung on an EF Core interceptor is a session participant)

## Context

`Elarion.Messaging.InMemory` buffers an integration event in a scoped `EventDispatchScope` and hands it to its delivery
pump after the commit. Only two EF Core interceptors ever flushed that buffer: one after an autocommitted `SaveChanges`,
one after a transaction a context committed. On the SQL session a context enlisted with `AddElarionDbContext` replays
the session's commit through its interceptors, so EF Core hosts delivered. A host without an EF Core context had nothing
that flushed: a unit of work on SQLite or PostgreSQL committed, the scope ended, and the buffer logged that "no
transaction committed in this scope". Every event was lost. A host on `UseInMemory()` lost them the same way: its unit of
work commits nothing and reports nothing.

ADR-0145 moved the settings change notification and the audit trail's promotion off EF Core interceptors and onto the
session as participants. The in-memory bus was not moved with them.

## Decision

1. **The buffer is a session participant.** It enlists in the scope's `ISqlSessionEnlistment` on the first publish,
   the way `SettingsChangeDispatch` does. While the session's transaction is open an event is held. On the commit
   (`LeaveAsync(true)`) the buffer goes to the pump. On a rollback, events published inside the transaction are dropped.
   On a rollback to a savepoint, events published after that savepoint are dropped. Savepoints are tracked by name, so a
   nested unit of work that rolls back drops only its own events. `Elarion.Messaging.InMemory` references
   `Elarion.Sql` for the participant contract.
2. **Outside any transaction an event is delivered at once.** The writes before it have committed, so there is nothing
   to wait for. This is what the outbox does: it writes its row at once, outside a transaction. It is also what the
   settings notifier does when it announces a change at once. The same rule covers `UseInMemory()`: its unit of work has
   no transaction to wait for and rolls nothing back, so its events go at once too.
3. **The EF Core transaction interceptor stays, for a transaction a context runs itself.** This means a context that is
   not on the session (`AddDbContext`), or `Database.BeginTransaction` on any context. The interceptor reports such a
   transaction's start, end and savepoints, and events published inside it wait for its commit. A replay by an enlisted
   context reports no start, so the buffer ignores it. Only the session's report counts, and an event is delivered once.
   `AddElarionInMemoryEventBus<TContext>()` still attaches the interceptor. A new `AddElarionInMemoryEventBus()`
   registers both planes without a context.
4. **The `SaveChanges` interceptor is removed.** It existed to flush after an autocommitted `SaveChanges`. Under rule 2
   no event waits for that: an event published outside a transaction has already gone.
5. **After a commit, the caller's token no longer applies to the hand-over.** This holds on both paths: the session's
   `LeaveAsync` and the commit of a context's own transaction. The writes are durable, so a client that disconnects
   the moment the commit returns must not lose the events. The old EF Core path passed the token, so the commit threw,
   the rows stayed and the event was lost. A publish outside a transaction keeps the caller's token: the event is
   accepted only when the publish returns, so a cancelled caller sees the failure.
6. **The pump, not the caller, bounds every wait for room in a full channel.**
   - **The pump's own flow never waits.** The pump is the channel's only reader, and it awaits each consumer. A consumer
     that waited for room would wait for itself: delivery would stop until a restart, and stopping would wait for the
     host's shutdown timeout. So an event a consumer hands over into a full channel goes to an unbounded overflow. This
     covers a commit, a publish outside a transaction and a synchronous commit, and anything a consumer awaits. The
     pump marks its flow with an `AsyncLocal`, so the rule needs no flag from the caller, and it drains the overflow
     after the envelope it is delivering. Nothing a consumer commits is lost. The overflow grows only with what
     consumers publish while the channel is full.
   - **Any other caller waits while the pump reads, for at most `EventBusOptions.DeliveryChannelWaitTimeout`** (default
     5 seconds, `EventBus:DeliveryChannelWaitTimeout`). The pump makes room one consumer at a time, so a longer wait
     means one consumer is stuck, and a committed request must not hang behind it. Five seconds absorbs a burst behind
     slow consumers and still frees the request long before its own timeout. `Timeout.InfiniteTimeSpan` restores an
     unbounded wait while the pump runs; `TimeSpan.Zero` never waits.
   - **Stopping releases every waiting hand-over at once**, as soon as stopping is requested, even while a consumer
     still runs. It does not wait until the read loop ends.
   - An event that cannot be taken (the pump is not running or is stopping, or the wait timed out) is dropped with an
     Error log naming it. That is the policy a synchronous commit already had.

## Consequences

- A host on the SQL tier without EF Core gets a working in-memory integration bus. The EF Core tier works as before
  inside a unit of work.
- **Behaviour change:** an event published outside any transaction no longer waits for the next `SaveChanges`. For
  example, a background service that publishes and then saves without a unit of work used to have its event held until
  the save, and dropped if the save failed. Now the event is delivered at once, as the outbox would deliver it. To keep
  them together, publish inside a unit of work.
- Under `UseInMemory()` an event of a command that fails is delivered, because its writes are not rolled back either.
- A commit never throws because its caller cancelled after it, and never waits longer than the wait timeout, or at all
  once the host stops. A consumer that publishes never stalls delivery. The price is an event dropped with an Error
  log when the channel stays full behind a stuck consumer or is full at shutdown. That is the in-memory tier's
  best-effort promise; the outbox is the durable choice.
- A known limit of the overflow: the pump delivers it after each event it reads, so an event that work a consumer
  started without awaiting puts there just as the pump goes idle waits for the next event the pump reads.
- The scope-end warning now means "held by a transaction that never committed". A unit of work disposed without a
  commit rolls back, and its events are dropped, as they should be.
- One mechanism now covers both tiers. The interceptor, the generic `TContext` overloads and the package's
  `Microsoft.EntityFrameworkCore.Relational` reference are needed only for a context's own transactions. Removing them
  would break public API, and that is a separate decision.

## Rejected alternatives

- **Hold an event published outside a transaction until the next commit the bus sees**, and drop it with a warning if
  the scope ends first. That was the old EF Core behaviour. On the SQL tier no later commit has to come, because every
  statement outside a transaction autocommits, so an event of a `[NoTransaction]` handler would always be dropped. It
  would also differ from the outbox, whose semantics the best-effort tier should follow as closely as it can.
- **Deliver what is still held when the scope ends.** A DI scope ending is not a commit. An EF Core transaction disposed
  without a commit ends with no callback, so its events would be delivered as if it had committed.
- **Decorate `IUnitOfWork`.** That would miss every transaction begun on the session by code holding it directly, such
  as a context that runs `RunEachInTransactionAsync` through its options extension. A participant sees them all.
- **Dropping a consumer's event when the channel is full**, instead of an overflow. It is simpler, but it would lose
  events whose transaction committed, during exactly the burst that filled the channel.
- **An unbounded wait while the pump runs**, the back-pressure of the first version. A stuck consumer would hold every
  committing request for as long as it stays stuck.
- **A transaction hook on the in-memory unit of work.** It would hold events for a commit that persists nothing and a
  rollback that undoes nothing. A test would then see events gated in a way its writes are not.
