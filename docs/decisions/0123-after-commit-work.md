---
type: Architecture Decision Record
title: "ADR-0123: After-commit work runs once the outermost handler succeeded, and a handler may choose its isolation level"
description: "A handler, or a service it calls, enqueues best-effort in-process work on IAfterCommit; an auto-attached decorator outside every unit-of-work owner runs it after the outermost handler of the scope succeeded, so it runs after the commit, never on a rollback, a failed result, a preview or an idempotent replay; [TransactionIsolation] chooses the isolation level of the framework transaction."
status: draft
---
# ADR-0123: After-commit work runs once the outermost handler succeeded, and a handler may choose its isolation level

- Status: Proposed (implemented 2026-11-29)
- Date: 2026-11-29
- Related: [ADR-0001](0001-event-transaction-phase.md) (integration events are delivered after commit),
  [ADR-0003](0003-decorator-attachment-predicates.md) (decorator attachment),
  [ADR-0015](0015-ef-core-transaction-participation.md) (stores ride the caller's transaction),
  [ADR-0021](0021-idempotency.md) (the idempotency decorator owns its unit of work),
  [ADR-0104](0104-previewable-commands.md) (the preview decorator owns its unit of work),
  [ADR-0025](0025-distributed-scheduler-coordination.md) (scale positioning)

## Context

`TransactionDecorator` wraps a command in one unit of work: it commits on a successful `Result` and rolls back
otherwise. Some work must run only once those writes are durable, and must not be able to undo them:

- rendering a document that shows a number the commit allocated (an invoice PDF after the invoice is finalised);
- a call to an external system that must not see an id that may still roll back;
- warming a cache or sending a notification about the committed state.

The framework has no place for such a step. An application that needs one leaves the framework transaction
(a named pipeline without `TransactionDecorator`) and writes its own transaction shell: begin, run the handler body,
commit, clear the change tracker, then the follow-up. One consuming application did this for eleven handlers. Each
shell re-implements what the decorator already does (commit on success, the uncancellable commit, the failure
translators), and each handler has to know whether it runs inside the shell or not.

Integration events (ADR-0001) are the after-commit channel for business facts, and the outbox is the durable one. Both
deliver on another scope, to another handler, possibly on another node. The work here belongs to the request: it needs
the request's services and values, and the caller often wants its result before the response returns (the rendered
document is part of what "finalise" means to the user).

A second reason applications leave the framework transaction is the isolation level. `UnitOfWorkOptions` carries a lock
timeout and nothing else, so a command that needs `Serializable` (a closing that must read a coherent snapshot across
modules) opens its own transaction. The retry or conflict answer that goes with it already has a seam:
`IUnitOfWorkFailureTranslator` turns a serialization failure, from a statement or from the commit, into a failed
`Result`, and `[Resilient]` runs outside the transaction and can retry the whole unit of work.

### What the existing decorators constrain

- Three decorators own a unit of work: the application's `TransactionDecorator` (in its `[DecoratorList]`), the
  `IdempotencyDecorator` (and the inbox, which is the same decorator) and the `PreviewDecorator`. A step that runs "after
  the commit" must run outside all three, or it would have to be taught to each.
- A nested transactional handler (sent through `IHandlerSender` in the same scope) joins the outer transaction with a
  savepoint. Its "commit" releases the savepoint; only the outermost scope commits. A nested handler can also fail and
  roll back to its savepoint while the outer handler still succeeds.
- An idempotent replay returns the stored answer without running the handler. A preview runs the handler and rolls back,
  yet returns a successful `Result`.
- `TransactionDecorator` treats a response that is not an `IResultLike` as a failure and rolls back.

## Decision

### 1. `IAfterCommit`

`Elarion.Abstractions.Pipeline.IAfterCommit` is a scoped service with one method:

```csharp
public interface IAfterCommit {
    void Enqueue(Func<CancellationToken, ValueTask> work);
}
```

A handler, or any scoped service it calls, enqueues work while the handler runs. The name says when the work runs, from
the caller's point of view; where no transaction is open, "commit" means "the handler succeeded" (section 2).

### 2. When the work runs

An auto-attached `AfterCommitDecorator` sits just inside the observability decorator, outside every other decorator and
so outside every unit-of-work owner. Its rules:

- **The outermost handler of the scope owns the queue.** When a handler is dispatched while another handler of the same
  scope is running (`IHandlerSender`, a domain-event handler), its work joins the running handler's queue.
- **The work runs after the outermost handler returned a successful `Result`**, in the order it was enqueued, and before
  the response is returned. By then every unit-of-work owner inside has committed. Where nothing opened a transaction (a
  query, a `[NoTransaction]` command, a handler that commits by hand), the work runs after the handler succeeded, so the
  code that enqueues does not need to know which case it is in.
- **Nothing runs on a failure.** A failed `Result`, a response that is not an `IResultLike` (the transaction decorator
  rolled it back), or an exception discards the queue. A commit that fails is one of these: it throws, or a failure
  translator turns it into a failed `Result`.
- **A nested handler that fails discards only its own work.** The queue remembers its length when the nested handler
  starts and cuts back to it when that handler fails or throws, which mirrors the savepoint rollback of its writes.
- **A preview runs nothing.** The preview decorator discards the work enqueued under it when it rolls back, a successful
  preview included.
- **An idempotent replay runs nothing.** The replay does not run the handler, so nothing is enqueued.
- **The token is not the request's.** The work gets the host's stopping token
  (`IHostApplicationLifetime.ApplicationStopping`, or `CancellationToken.None` without a host): committed stays
  committed, and a client that disconnects does not abandon the follow-up halfway.
- **An exception in the work is logged and never changes the answer.** The next item still runs. A cancellation by the
  stopping token stops the remaining items and is logged once.
- **The work runs after the queue is closed.** A handler the work dispatches is the outermost handler of its own run, so
  it gets its own transaction and its own after-commit work. Enqueueing directly from inside after-commit work is an
  error (there is no running handler to own it).
- **Enqueueing outside a handler throws** `InvalidOperationException`. Work that nothing would ever run is a bug to
  report, not to swallow.

The work runs in the request's scope. The `DbContext` still tracks what the handler loaded; the commit flushed it, so
every entry is `Unchanged`, and a `SaveChanges` in the work commits on its own, outside any transaction. Work that writes,
or reads data the commit may have changed through raw SQL, calls `ChangeTracker.Clear()` first, or dispatches a handler.
The framework does not clear the tracker: core knows no `DbContext`, and a clear would detach entities the work may want.

### 3. How the queue finds its owner

The current queue is an `AsyncLocal` frame that names the scoped `IAfterCommit` instance that opened it. A decorator joins
the frame when it belongs to its own scope's instance and opens a new frame otherwise. So:

- two messages dispatched concurrently on one reused connection scope get separate frames (an `AsyncLocal` does not flow
  between sibling tasks), and neither runs or discards the other's work;
- a handler dispatched into a new scope from inside another handler opens its own frame, because its transaction is its
  own.

### 4. What it is not

After-commit work is **best-effort and in-process**. It runs once, on the node that handled the request, and is lost if
the process dies between the commit and the work. Anything that must happen, such as a mail that must be sent or a
document that must exist, is written in the transaction as durable work instead: the outbox (an integration event) or
the leased-work queue. A pattern that combines both is to write the durable record in the transaction and enqueue an
after-commit attempt that does it at once; the durable worker finds the record already done, or does it after a crash.

### 5. `[TransactionIsolation]`

`UnitOfWorkOptions` gains `IsolationLevel` (`System.Data.IsolationLevel?`, null keeps the provider's default).
`[TransactionIsolation(IsolationLevel.Serializable)]` on a handler makes `TransactionDecorator` open its unit of work at
that level; the decorator reads the attribute through the `HandlerMetadata` the generator already passes to decorators.

- The EF Core unit of work opens the transaction at the requested level. A nested scope cannot change the level of the
  physical transaction it joins, so a nested scope that asks for a level other than the ambient one throws
  `InvalidOperationException` instead of silently running weaker than declared.
- The SQL-tier unit of work does the same. The in-memory unit of work ignores it, as it ignores the lock timeout.
- The answer to a serialization failure stays where it is today: an `IUnitOfWorkFailureTranslator` turns SQLSTATE 40001
  into a `Conflict`, or `[Resilient]` with a policy that handles it retries the whole unit of work (it sits outside the
  transaction decorator).

## Consequences

- An application that needed a transaction shell only for a post-commit step, or only for the isolation level, goes back
  to the default pipeline. The handlers stop knowing which shell they run in.
- Every scoped handler gets one more decorator. A nested call costs an `AsyncLocal` read; an outermost call also opens a
  frame, and writing the `AsyncLocal` copies the execution context. Measured with `HandlerPipelineBenchmarks`
  (`DecoratedWithAfterCommit` against `Decorated`, short job, net11.0, Apple M-series): 55 ns and 104 B against 34 ns and
  0 B without a trace listener, 247 ns and 896 B against 187 ns and 672 B with one. Next to one database round trip this
  is noise; the work list itself is allocated only on the first `Enqueue`. Singleton handlers get no decorator (they cannot depend on a
  scoped service), and stream handlers none (they have no single point of success).
- The response waits for the work. That is the point for work whose result the caller expects (the document exists when
  the call returns), and the reason slow or optional work belongs in the outbox or a background job instead.
- The decorator attaches only when `IAfterCommit` is registered. The generated `AddElarion` registers it, so an
  application gets it by default; a hand-built container without it keeps its pipelines unchanged.

## Rejected alternatives

- **Teach each unit-of-work owner to run the work after its commit.** Three owners (transaction, idempotency, preview),
  and an application decorator can be a fourth. Each would need the nesting rule, and the "no transaction" case would
  need a fifth place.
- **Hook the EF Core transaction (a `DbTransactionInterceptor.TransactionCommitted`),** as the in-memory integration bus
  does. It sees the physical commit exactly, also of a transaction a handler opened by hand, but it is EF-only (core and
  the SQL tier have none), it does not fire where no transaction is open, and it would run the work inside the
  `CommitAsync` of whichever decorator committed, before that decorator returned its answer.
- **A method on `IUnitOfWorkScope`** (`scope.OnCommitted(work)`). The handler does not hold the scope; the decorator
  does. Passing it down is the shell this decision removes.
- **Fire-and-forget on the thread pool.** The response would not wait, but the work would outlive the scope its services
  come from, failures would have no request context, and tests could not observe it deterministically. A background job
  is the honest form of that.
- **Run the work with the request's token.** A client that hangs up after the commit would cancel a step whose
  precondition is already durable, which is exactly what a hand-written shell avoids by passing no token.
- **Clear the change tracker before the work.** Core has no `DbContext`; an EF-specific step in the EF unit of work would
  clear it at every nested commit too. Documented instead.
- **A per-handler retry option on the transaction decorator.** `[Resilient]` already retries the whole unit of work from
  outside it; a second retry loop inside would retry with a stale change tracker.

## Adoption in a consuming application

An outgoing-invoice "finalise" command used a hand-written shell: a named pipeline without `TransactionDecorator`, then
`OutgoingInvoiceUnitOfWork.ExecuteAsync(work, afterCommit, ct)`, which begins a ReadCommitted transaction, runs the work,
commits on success, clears the change tracker and renders the documents. With this decision the handler returns to the
default pipeline:

```csharp
[Handler("invoices.finalise")]          // default pipeline: TransactionDecorator owns the unit of work
public sealed class FinaliseInvoice(AppDbContext db, InvoiceNumbers numbers, IAfterCommit afterCommit,
    InvoiceDocuments documents) : IHandler<FinaliseInvoice.Command, Result<InvoiceDocument>> {
    public async ValueTask<Result<InvoiceDocument>> HandleAsync(Command command, CancellationToken ct) {
        var invoice = await db.Invoices.SingleAsync(i => i.Id == command.InvoiceId, ct);
        invoice.Finalise(await numbers.NextAsync(invoice.Series, ct));
        // ledger postings …
        afterCommit.Enqueue(async stopping => {
            db.ChangeTracker.Clear();                 // render from what is committed, not from the tracker
            await documents.RenderAsync(invoice.Id, stopping);
        });
        return InvoiceDocument.From(invoice);
    }
}
```

One behavior changes and is deliberate: the shell loaded the detail it answers *after* rendering, so the answer showed
the documents as rendered; here the answer is computed before the commit and cannot change afterwards (section 2), so
it shows them as pending. The client re-reads the invoice after the command anyway (its queries are invalidated, ADR-0124),
and a render that failed is visible on that read as it was before.

The shell class and its `[UnitOfWorkPipeline]` attribute go away for these handlers; a settlement command that needs
`Serializable` declares `[TransactionIsolation(IsolationLevel.Serializable)]`, takes its advisory lock in the handler as
before, and maps the serialization failure with one global `IUnitOfWorkFailureTranslator`.
