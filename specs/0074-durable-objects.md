---
type: Specification
title: "Spec 0074: durable objects"
description: "[DurableObject] on a class makes it a thing with a key, typed methods, a state and one alarm: each call that may change it is a database transaction under its lock, on any node, commits with the caller's command when there is one, and keeps nothing in memory between calls."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-17T20:00:00Z }
status: stable
---
# Spec 0074: durable objects

## Intent

[Spec 0068](0068-durable-jobs.md) and [spec 0073](0073-durable-primitives.md) are the baseline. Some things have a key,
several operations, rules between those operations, and a moment at which they act by themselves: a pairing code that
expires, a quota that starts over each day, a countdown that each new event moves. Today such a thing is spread over
several handlers that share a table, a lock and a job, or it is an actor, which forgets its timers with its process.
After this change it is one class. Its methods read like ordinary code, run one at a time across all nodes, and either
take effect as a whole or not at all.

```csharp
[DurableObject("devices.pairing")]                           // the stored name; it never changes
public sealed class Pairing(IDurableObjectContext<Guid, Pairing.Pending> self, IJobs jobs, TimeProvider time)
    : IDurableAlarm {
    public sealed record Pending(string Code, DateTimeOffset ExpiresAt, int WrongAttempts);
    public enum Outcome { Paired, WrongCode, Expired }

    public ValueTask<Result> StartAsync(string code, CancellationToken ct) {
        var expiresAt = time.GetUtcNow().AddMinutes(10);
        self.State = new Pending(code, expiresAt, WrongAttempts: 0);
        self.SetAlarm(expiresAt);                            // replaces the one of an earlier start
        return new(Result.Success());
    }

    public async ValueTask<Result<Outcome>> RedeemAsync(string code, CancellationToken ct) {
        if (self.State is not { } pending || time.GetUtcNow() >= pending.ExpiresAt)
            return Outcome.Expired;                          // the clock decides; the alarm may be late
        if (code != pending.Code) {
            if (pending.WrongAttempts >= 4) self.Clear();    // five tries, also across nodes
            else self.State = pending with { WrongAttempts = pending.WrongAttempts + 1 };
            return Outcome.WrongCode;                        // a success, so the count is saved
        }
        self.Clear();                                        // state and alarm
        await jobs.EnqueueAsync(new WelcomeDevice.Command(self.Key), ct);   // commits with the pairing
        return Outcome.Paired;
    }

    [ReadsOnly]
    public ValueTask<Result<DateTimeOffset?>> ExpiresAtAsync(CancellationToken ct) => new(self.State?.ExpiresAt);

    public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
        self.Clear();                                        // nothing of it stays behind
        return new(Result.Success());
    }
}

// in any handler; the interface IPairing is generated
var outcome = await objects.Get<IPairing>(command.DeviceId).RedeemAsync(command.Code, ct);
```

## User scenarios

### One at a time, on any node (P1)

- Given two nodes that redeem the same code at the same moment, then one of them pairs the device.
- Given calls to two objects, then neither waits for the other.
- Given a node that dies during a call, then the object is as it was before the call, and the next call works on any
  node without waiting for a failover.
- Given a key nobody has used, when it is called, then the object exists with an empty state, and nothing had to create
  it.

### A busy object harms nobody else (P1)

- Given hundreds of callers of one object on one node, when a request that has nothing to do with it needs the database,
  then it does not wait for them.

### All or nothing (P1)

- Given a method that changes its state, sets an alarm and enqueues a job, when it succeeds, then all three have
  happened; when it answers with an error or throws, then none.
- Given a command that writes its own table and calls an object, when the command fails afterwards, then the object is as
  it was.
- Given a command that calls two objects, then both change or neither does.
- Given a caller that got its answer, when the process dies right afterwards, then the change is still there.

### The object acts by itself (P1)

- Given an alarm in three days and a deployment in between, when the time comes, then the alarm runs.
- Given a call that moves the alarm at the moment it is due, then it does not run for the old time.
- Given a call that moves the alarm on every event, then the alarm runs once, after the last one.
- Given an alarm whose process dies in the middle, then it runs again, and its change is there once.
- Given an alarm that fails for good, then an operator finds it as a failed job and can run it again, and the object says
  that no alarm is set.

### Showing an object (P1)

- Given a page that shows an object while a call changes it, then the page does not wait and shows the last committed
  state.

### Done and gone (P2)

- Given an object that clears itself, then nothing of it is left in the database, and a later call finds it empty.

### Two versions of the code run at once (P1)

- Given a new version that adds a member to the state, when a node with the old version changes the object, then the new
  member keeps its value.

### A wrong use is caught (P1)

- Given a field in the class that a method changes, then the build warns that nothing is kept between calls.
- Given a class that sets an alarm and has no method for it, or changes the state in a `[ReadsOnly]` method, then the build
  fails.
- Given object A that calls B, which calls A again, then the call throws and names both.

### A test of an object (P1)

- Given a test with its own clock, when it starts a pairing, moves the clock and runs what is due, then the object is
  empty, without a worker and without waiting.

## Requirements

### Declaring

- **FR-001**: `[DurableObject("name")]` on a non-abstract, non-generic, top-level class with one public constructor MUST
  make it a durable object; anything else, and a missing, invalid or repeated name, is a build error (`ELDUR001`).
- **FR-002**: The name MUST be the stored identity. There are no former names; the documentation MUST say that a new name
  is a new object and how to migrate the data.
- **FR-003**: The generator MUST write an interface with the public methods of the class except `OnAlarmAsync`, and
  `IDurableObjects.Get<TInterface>(key)` MUST answer a handle for it without touching the database.
- **FR-004**: A public method MUST return a `ValueTask` or `Task` of a `Result` or `Result<T>`, and take values that can be
  passed across a module's contract; anything else is a build error (`ELDUR002`).
- **FR-005**: The key MUST be a string, a `Guid` or an integral value, and an object MUST belong to the tenant of its
  caller.
- **FR-006**: The build MUST warn on a field or property of the class that can change after construction (`ELDUR003`).

### Calls

- **FR-007**: At most one call of an object MUST run at a time across all nodes, except `[ReadsOnly]` ones.
- **FR-008**: A call MUST run in a transaction: the caller's, if one is open, and otherwise one of its own that has
  committed before the caller gets the answer. A `[ReadsOnly]` call opens none.
- **FR-009**: The state and the alarm MUST be saved when the method succeeds, without a call by the method. When it
  answers a failed result or throws, its state, its alarm, what it wrote in the database and the work it planned for after
  the commit MUST be undone, also when the caller goes on.
- **FR-010**: A successful call inside a transaction MUST keep the object to itself until that transaction ends. A failed
  one MUST let go of it.
- **FR-011**: A call MUST wait for the object no longer than the lock timeout and then answer `concurrency.locked`, also
  inside an `[Idempotent]` command.
- **FR-012**: Callers that wait on one node for an object MUST NOT each hold a database connection, unless they wait inside
  a transaction that was already open.
- **FR-013**: A `[ReadsOnly]` method MUST NOT wait for other calls and MUST see the last committed state, or the state
  the caller's own transaction has saved. Changing the state or the alarm in it MUST be a build error where the build sees
  it (`ELDUR004`) and throw otherwise.
- **FR-014**: A call to an object whose method is still running further up in the same call chain MUST throw and name
  both objects.
- **FR-015**: A new instance of the class MUST be made for every call, with services from the caller's scope, and its code
  MUST run as its own module's.

### State

- **FR-016**: `IDurableObjectContext<TKey, TState>` MUST offer the key and the state, which is empty for an object that
  has never saved one.
- **FR-017**: A change saved by another transaction in between MUST NOT be overwritten unnoticed, whatever the isolation
  level of the caller; the transaction then ends as a `concurrency.*` conflict.
- **FR-018**: An object without state and without an alarm MUST leave nothing in the store, and
  `IDurableObjectContext.Clear()` MUST bring it there.
- **FR-019**: A top-level member of the stored state that the running code does not know MUST keep its value when the code
  saves.
- **FR-020**: A stored state that cannot be read MUST fail the call, name the object and the key, and stay as it is.
- **FR-021**: A state of more than 1 MB as stored MUST be refused, and the error MUST say that such data belongs in a
  table.

### Alarm

- **FR-022**: An object MUST have at most one alarm. `SetAlarm(time)` MUST replace the one that is set and `ClearAlarm()`
  MUST remove it.
- **FR-023**: `AlarmAt` MUST answer the time of an alarm that will still run, and nothing after the alarm has failed for
  good or an operator has cancelled it.
- **FR-024**: A due alarm MUST call `IDurableAlarm.OnAlarmAsync` as a call of the object, in the object's tenant and
  without a user. `AlarmAt` MUST be empty in it, and it MAY set the next alarm.
- **FR-025**: An alarm that was moved or removed before its call got hold of the object MUST NOT run for the old time.
- **FR-026**: What an alarm changes in the database MUST take effect exactly once; retries, crashes and shutdowns MUST
  follow spec 0112, and an alarm that is set anew MUST start with a fresh number of attempts. A failed alarm MUST be found
  and sent again like any other dead message.
- **FR-027**: Setting an alarm in a class without `IDurableAlarm` MUST be a build error (`ELDUR005`).

### Composition

- **FR-028**: Durable objects MUST come with `Elarion.DurableObjects`, on PostgreSQL, with and without Entity Framework
  Core, under a store per tenant and under NativeAOT. The first version does not support SQLite: a host on SQLite with a
  durable object MUST refuse to start, with a message that names the object and the database, and the published page MUST
  say so. SQLite is added when an application needs it.
- **FR-029**: An object MUST NOT be reachable from outside the application. A handler calls it, and authorization stays
  with the handler.
- **FR-030**: Every call MUST be recorded as a trace span with the object's name and method, and the time spent waiting
  for the object as a metric by name. A key MUST NOT become a label of a metric.
- **FR-031**: The test support MUST run due alarms on request with the test's clock.

### Guidance

- **FR-032**: The published page MUST open with the choice between a table, a durable object, an actor, a job and a
  workflow, with an example and a sign of the wrong choice for each.
- **FR-033**: It MUST show how to count wrong attempts, which an error as the answer would undo; that the clock and not the
  alarm decides what is still allowed; that a call to another system belongs in a job; and that one object for everything
  is a bottleneck.
- **FR-034**: It MUST say that an object called in a command with a stricter isolation level than *read committed* fails
  often when it is busy, and that nested members of the state are not covered by FR-019.

## Success criteria

- **SC-001**: The pairing above is correct on two nodes, and its code contains no lock, no version, no retry, no table and
  no background loop.
- **SC-002**: A test that kills processes at random during 1,000 calls on 20 objects with alarms ends with every answered
  call in the state and every alarm run once.
- **SC-003**: With 200 callers of one object on one node, an unrelated query takes no longer than without them.
- **SC-004**: In the Billing sample the dunning of a client becomes a durable object, whose state, event and reminder
  commit together.

## Out of scope

- Memory, timers or sockets that live between calls. That is an actor. An actor with durable state on top of an object is a
  direction in ADR-0231 and needs a spec of its own.
- Listing or searching objects by their state. That is a table.
- The state without an object around it.
- Tables of an object's own, several alarms, streaming methods and `[ConsumeEvent]` on a method. An event's handler calls
  the object, in the same transaction.
- Calls from a browser or another application.

## Decisions

- [ADR-0231](../docs/decisions/0231-a-durable-object-is-a-class-whose-calls-are-transactions.md): a durable object is a
  class whose calls are transactions.
- [ADR-0225](../docs/decisions/0225-the-job-row-is-the-one-durable-wake-up.md): the job row is the one durable wake-up.
