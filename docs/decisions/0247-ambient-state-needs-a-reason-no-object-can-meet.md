---
type: Architecture Decision Record
title: "ADR-0247: Ambient state needs a reason no object can meet"
description: "State reaches code as a parameter, a field, a scoped service or the registration it resolves; an AsyncLocal is allowed only for a question about the flow itself that no object can answer, that never decides what a caller may do and that fails closed when missing. Five of the eight in the packages go, three stay with their reason, a scope serves one flow at a time, and make check fails on one that is not listed."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-20T21:40:00Z }
status: draft
---
# ADR-0247: Ambient state needs a reason no object can meet

- Status: Proposed
- Date: 2026-12-20
- Related: [ADR-0246](0246-the-way-in-is-a-registration-of-its-own.md) (the first and largest removal),
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md) and
  [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md) (module code, which stays),
  [ADR-0123](0123-after-commit-work.md) (the after-commit queue),
  [spec 0088](../../specs/0088-who-calls-is-decided-by-what-code-resolves.md) (what it must do)

## Context

The packages hold eight `AsyncLocal` values at the head of the stack that builds ADR-0245:

| # | Where | What it carries |
|---|---|---|
| 1 | `ApplicationCall` | whether a caller or the application is calling |
| 2 | `ModuleCode` | which module's code runs now, for the database role of ADR-0172 |
| 3 | `AfterCommitWork` | the open after-commit queue |
| 4 | `InMemoryDomainEventBus` | how deep a publish is nested, to stop a publish cycle |
| 5 | `ScheduleRunInTenant` | that a schedule's job runs in a tenant's store |
| 6 | `DurableObjectRuntime` | the chain of durable object calls that run now, to catch an object that waits for itself |
| 7 | `EventDispatchPump` | that the code runs inside the in-memory pump's own delivery |
| 8 | `ClientConnectionRegistry` | that the code runs inside a connection's observer callback |

A value on the execution flow has no owner. It reaches every piece of code the flow runs, wanted or not; it is
inherited by a timer or a task the code starts; it does not survive a `yield`; and nothing in a signature shows that
a piece of code depends on it. ADR-0246 lists what that cost for the first of the eight. Several were put on the flow
because the reader was a singleton, or a static method, that had no object to ask; the comment on one says so in as
many words.

The owner of the project asked for a rule: an `AsyncLocal` needs a really good reason, most have none, and the other
possibilities are explored first.

## Decision

1. **State does not travel on the execution flow.** A fact a piece of code needs reaches it as a parameter, as a field
   of an object it holds, as a scoped service, or by the registration it resolves (ADR-0246). An `AsyncLocal`, a
   `ThreadLocal` and a `[ThreadStatic]` field are ambient state and are allowed only under point 2.

2. **Ambient state is allowed when all three hold.**
   - **No object can answer.** The question is about the flow itself: is this flow already inside this thing, or which
     code is running. A field, a scoped service or a parameter was tried and gives a different answer in a case that
     matters, and the record of the decision says which case.
   - **It never decides what a caller may do, and it fails closed.** Set, it makes the framework refuse, avoid a wait,
     or attribute. Missing, the framework refuses or takes the narrower right.
   - **What inherits it is decided.** Nothing depends on the value crossing a `yield`, a timer or a task by accident:
     where code outlives the code that set it, the value is cleared on exit, the flow is suppressed, or the
     inheritance is the documented intent.

3. **A scope serves one flow at a time.** The scoped services of the framework hold the state of one call: the SQL
   session, the unit of work, the tenant a scope entered, the after-commit queue. Code that does two things at once
   gives each its own scope. This already holds for everything that touches the database, and it is now said: it is
   what lets a field of a scoped service replace a value on the flow.

4. **Five go.**
   - `ApplicationCall`: replaced by the two registrations of ADR-0246. It fails the second condition: set where it
     should not be, a caller gets in unchecked.
   - The after-commit queue becomes a field of the scoped `AfterCommitWork`. The stages and runtimes that marked and
     discarded through static methods take the scope's instance.
   - The publish depth becomes a field of the scoped domain event bus; its consumers run in the scope that published.
   - The chain of durable object calls becomes a field of the scoped runtime. A call that comes back to its object in
     the scope of the call is refused at once, as today. There the refusal guards the state: the inner call would
     load the stored state without the outer call's changes, and the outer call would write over what the inner one
     saved. A call that comes back through a scope of its own waits for the object and answers `concurrency.locked`
     when the lock timeout ends (5 seconds by default), as a call that comes back through an actor already does.
     Neither call can succeed in any design, so no use is lost. On the flow the chain fails the third condition: work
     a method starts and does not wait for inherits the chain and keeps it for as long as it runs, so a loop started
     inside a call is refused every later call to that object. A field ends with the call.
   - That a schedule's job runs in a tenant's store becomes a fact of the job's scope, and `ITenantLoop` becomes a
     scoped service that reads it there.

5. **Three stay, each with its reason at the declaration.**
   - **`ModuleCode`** says which module's code runs, as `Activity.Current` says which span is open. The SQL session
     reads it below code the framework does not call. It never decides what a caller may do: it narrows what the
     application's own code may touch, and missing, the code runs under the application's role, which holds no
     module's private tables (ADR-0172). What inherits it is decided: the work a module's hosted service starts runs
     as that module (ADR-0181), and each step of a sequence enters it again.
     [ADR-0248](0248-a-module-role-belongs-to-a-connection-not-to-the-code-that-runs.md), accepted after this record
     was written, deletes the value with the role switch that reads it. Two values stay then, and both detect a flow
     that waits for itself.
   - **The pump's own delivery** answers whether a publish comes from the flow that reads the pump's channel. That
     flow must not wait for room in the channel, because it is the only reader. A marker in the delivery's scope was
     tried: a consumer that publishes from a scope of its own would wait, and its event would be dropped when the wait
     ends. Set by mistake, the value puts an event into the overflow queue; it never loses one.
   - **A connection's observer callback** answers whether a promotion or an unregistration of a connection comes from
     that connection's own callback, which would wait for itself. A flag on the registration cannot tell the
     callback's flow from another flow, which may wait. The value only throws, and it is cleared when the callback
     ends, so a task the callback started cannot trip it.

6. **The list is closed, and the build keeps it closed.** Each of the three carries a comment that starts with
   `// Ambient state (ADR-0247):` and names its reason. `make check` fails on an `AsyncLocal`, a `ThreadLocal` or a
   `[ThreadStatic]` under `src/` without that comment, or in a file that is not on the list the check holds. A fourth
   needs a decision record that shows the three conditions and what was tried instead. `AGENTS.md` and the C# pattern
   rule carry the rule.

## Consequences

- A fact a piece of code depends on is visible in its constructor or its signature again.
- `ITenantLoop` is resolved from a scope. A singleton that took it creates a scope first, as a hosted service does
  for every scoped service.
- A durable object that calls itself through a scope of its own is told after the lock timeout, not at once, and by
  the answer `concurrency.locked`, which a busy object gives too. The page of durable objects says so. Work a method
  started is no longer refused when it calls the object later.
- Two flows in one scope are not supported, and nothing detects them in general. The pages say so where a reader
  would send two handlers at once.
- Suppressing the flow where the framework starts a timer or a task for itself (`Elarion.Jobs`, the PostgreSQL
  hints, an actor's loop, the TCP writer's drainer) stays right: it is how a value on the flow is kept from being
  inherited. An actor's loop used to start on the flow of the code that reached the actor first and kept that code's
  values for the whole activation; spec 0086, FR-042, ended that, and the values that stay depend on it.
- Reading `Activity.Current` is not covered: it is the runtime's own, and tracing is what it is for.

## Rejected alternatives

- **Forbid ambient state outright.** The three that stay ask about the flow, and no object knows the answer. Without
  them an event is lost, an observer waits for itself until its connection closes, or every module names itself
  wherever it takes a session.
- **Keep all eight.** Five of them have an object that knows the answer; the flow was used because a static method
  or a singleton was at hand.
- **A session bound to its module, in place of `ModuleCode`.** The generated registrations would hand a module's
  handlers and services a session that carries the module, and the role would follow the object that issues a
  statement. That removes the contract forwarders, the wrappers around sequences and about twenty places that enter
  module code. It is not chosen here, for three costs that each need a decision of their own. The framework's stores
  are written inside every module's transaction and run as the calling module today; bound to the application they
  would switch the role inside the transaction, which adds statements on the request path and changes the grants of
  ADR-0172. A scope a hosted service creates by hand would have to name its module. Code that several modules share
  would need the session passed in. `ModuleCode` passes the three conditions, so it stays; this alternative is the
  one to take up if a forgotten entry, which shows as "permission denied", turns out to cost more than those three.
  Two more facts belong to that decision. A session would keep its module wherever it is used, while on the flow a
  lazy sequence, a delegate or any other deferred value runs as whoever calls it later, as the remarks of the
  generated contract forwarder say. And the binding reaches only code the generator constructs: a service registered
  by hand, an open generic and a factory would get the application's session and have to name their module, where
  today they run as the module that calls them. It is the move of ADR-0246, who code is follows from what it
  resolves. It is decided by building it for one sample that enforces module boundaries, counting what the
  application had to change and measuring the request path, not by this record. ADR-0248 took a third answer, which
  needs neither the value nor the bound session: no statement switches roles, and a host that is to be refused by
  the database runs as one module.
- **A marker in the delivery's scope for the pump**, and **a flag on the registration for the connection registry**:
  point 5 says where each gives the wrong answer.
- **Keep the durable object chain on the flow** for the call that comes back through a scope of its own. The lock
  timeout already refuses it, and a call that comes back through an actor was never seen by the chain. Kept, the
  chain would need a mark that ends with the call, as the connection registry has, so that work a method started
  does not inherit it. That keeps a value on the flow for an earlier and clearer error about a call that cannot
  succeed either way.
