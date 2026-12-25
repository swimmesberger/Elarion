---
type: Research note
title: "Typed APIs for a durable queue and a durable log: what developers write, and what they get wrong"
description: "How MassTransit, Wolverine, NServiceBus, Rebus, Brighter, the Service Bus, Kafka and NATS clients, Orleans, Spring, Watermill, Cloudflare Queues, Encore and Effect declare messages, consumers, batches and tests; which mistakes each shape allows; and a complete C# proposal for the queue and the journal of ADR-0268."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T17:45:00Z }
status: draft
---

# Typed APIs for a durable queue and a durable log: what developers write, and what they get wrong

Question: [ADR-0268](../decisions/0268-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md)
sketches a public API for a queue and a journal. What does a really good typed API for the two look like, judged by how
developers use it? How MassTransit, Wolverine and NServiceBus store and retry work is in three earlier notes
([MassTransit](2026-12-16-masstransit-durable-work.md), [Wolverine](2026-12-16-wolverine-durable-work.md),
[NServiceBus](2026-12-16-nservicebus-durable-work.md)) and is not repeated.

Method: documentation, source code and issues of the projects, read on 2026-12-25. Each claim about a project carries
the key of its source under [Sources](#sources). A sentence marked "(inferred)" is a conclusion of this note. What the
note says about Elarion today comes from this repository. Two things were run, both small programs outside the
repository with .NET SDK 11.0.100: the behavior of System.Text.Json in [section 4](#4-identity-and-evolution), also
published with NativeAOT, and the [proposal](#the-proposal), which was compiled with stubs for the new types.

| Project | What was read |
|---|---|
| MassTransit | documentation of v9; source at v8.5.13 |
| Wolverine | documentation and source at `484797dd`; latest release 7.4.3 |
| NServiceBus | documentation at `d71bd477`, source at `37a8704a`; latest release 10.2.11 |
| Rebus | source at `965a3791`; latest tag 8.11.0 |
| Brighter | documentation of V10 at `7618bd97`; latest release 10.8.2 |
| Azure.Messaging.ServiceBus | source at `588fca9f`, 7.21.0 |
| Confluent.Kafka | source at `e236400f`; latest release 2.16.0 |
| NATS.Net | source at `9e256159`; latest release 3.4.1 |
| .NET, Orleans | documentation at `25862682` and learn.microsoft.com; .NET 11 |
| Spring for Apache Kafka | documentation at `6b9112bc`; latest tag 4.2.1 |
| Spring Modulith | documentation at `9115f1d8`; latest release 2.2.0 |
| Watermill | source and documentation at `462225d7`; latest release 1.5.3 |
| Cloudflare Queues, AWS Lambda | documentation of the day; no version |
| Encore for TypeScript | documentation at `60eb09d2`; latest release 2.0.6 |
| Effect | source at `ca5495d5`, package 4.2.2; its queue is marked unstable |

## The short version

- **A receiver and a reader should be handlers** (`IHandler<MakeThumbnail>`, `IHandler<Batch<OrderEntry>>`), not new
  interfaces. `[Job]` and `[ConsumeEvent]` are already built this way. `IReceiver`, `IBatchReceiver`, `IReader`,
  `Receipt`, `Entry<T>` and the page then disappear, and `Batch<T>` is the one new shape.
- **The end of a message is what the handler returns.** `Result` already says all four answers of `Receipt`. An API
  without an acknowledge method has no forgotten and no double acknowledgement.
- **A batch that fails is run again in parts by the framework.** The handler names a message only where a rollback
  cannot undo the effect, as with a bulk call to another system.
- **What both sides must agree on stands on the message, tuning on the handler, limits in `appsettings`, and nothing at
  registration.** The sketch has this right for the message.
- **The verb must not be `SendAsync`.** In Elarion `IHandlerSender.SendAsync` runs a handler now. `IQueue<T>.EnqueueAsync`
  says "later", as `IJobs.EnqueueAsync` does.
- **An entry type needs a stored name of its own.** The sketch gives it none, and a rename would strand entries.
- **`IQueue<T>`, `IJournal<T>`, the attributes on the message and `Key` with `InOrder` stand.**

## 1. Where the configuration is

| Place | Who does it | What goes wrong |
|---|---|---|
| The message type | Wolverine's identity [wolverine-messages]; Encore and Effect, where the topic or queue is a value that both sides import [encore-pubsub] [effect-queue] | Tuning placed here makes a change of a retry a change of the contract (inferred) |
| The consumer | Spring's listener annotation names topic and group [spring-listener]; an implicit subscription in Orleans [orleans-streams] | The sender cannot see it. A key that matters at the send is declared where the sender does not look (inferred) |
| Registration | Routing in NServiceBus [nsb-routing]; batches in Wolverine [wolverine-batching] and MassTransit [mt-consumer-config]; Wolverine's outbox [wolverine-durability] | It is forgotten, and mostly nothing says so |

**Registration fails silently.** Wolverine needs three separate settings before a handler has an outbox: a message store,
durable endpoints and the transactional middleware [wolverine-durability]. A user found that the automatic transactions
applied to nothing once two providers were registered [w-4631]. NServiceBus throws for a command without a route, which
is better, but only when the message is sent [nsb-router].

**Producer and consumer in different modules** need the same three facts, and they need them at different moments:

- *The stored name.* By default it is the .NET type name in MassTransit [mt-messages], Wolverine [wolverine-messages],
  NServiceBus [nsb-typedetection] and Rebus [rebus-topic]. Two copies of a type in two namespaces then do not meet:
  MassTransit does not consume the message [mt-messages].
- *The key and its order.* ADR-0268 takes the lock for the key at the send. So the sender's side has to know the key,
  even when the consumer's module is not in the same assembly (inferred). Encore solves it with a type of its own: an
  `OrderedTopic` takes the key as a required second argument of `publish` [encore-pubsub].
- *Who handles it.* A command has one consumer and an event many; NServiceBus checks the rule at run time
  [nsb-messages], and a check while compiling has been asked for since [nsb-6866]. In MassTransit two services that
  listen on one queue move each other's messages to a `_skipped` queue [mt-1860].

**Answer** (inferred):

| What | Where | Why |
|---|---|---|
| Name, former names, key, order, days to keep | The message or journal type | Both sides read them, and they are stored |
| Batch size, attempts, a reader's name and start | The handler | Only it knows them; changing them concerns nobody else |
| Limits per node and across nodes, pause, weight | `appsettings`, by queue name | An operator changes them without a build |
| Nothing | Registration | The generator reads the rest |

The key could move to the send, as Encore does. It would be visible there, but each sender could give another one. On
the type it is stated once.

## 2. How the end of a message is said

### One message

| Shape | Who | Mistakes it allows |
|---|---|---|
| **A call on the message** | Service Bus `Complete`, `Abandon`, `DeadLetter`, `Defer` [asb-receiver]; NATS `Ack`, `Nak`, `AckProgress`, `AckTerminate` [nats-msg]; Spring's `Acknowledgment` [spring-container] | Forgotten: the message comes back after its lock. Twice, or both ways: NATS and Service Bus find out on the wire (inferred), Watermill returns `false` [watermill-message], Cloudflare ignores the second call in silence [cf-batching]. Acknowledged before the work is stored: lost |
| **A number committed** | Kafka's `Commit` and `StoreOffset` [kafka-consumer] | The overload for a result adds one, the overload for an offset does not [kafka-consumer], so an offset copied from a message reads it again (inferred). Storing by hand needs automatic storing switched off [kafka-consumer] |
| **An exception** | MassTransit, Wolverine, NServiceBus, Rebus; Service Bus's processor, which completes on return and abandons on a throw [asb-options]; Modulith [modulith-events] | A caught and logged exception is a success (inferred). Everything that is no fault needs a special exception: Brighter defers, rejects and holds back a message by throwing [brighter-failure] |
| **A return value** | Watermill returns an error [watermill-router]; Effect the success or failure of the effect [effect-queue]; Encore and Cloudflare the promise [encore-pubsub] [cf-batching] | An error dropped on the way is a success; in C# an ignored `Result` is the same mistake (inferred) |

**The default decides more than the shape.** Brighter acknowledges and drops a message when its handler throws, unless
the application says otherwise [brighter-failure]. Cloudflare deletes a message after three retries unless a dead letter
queue is configured [cf-batching]. Modulith keeps a failed publication but does not try it again on its own
[modulith-events]. For Elarion: a throw is a failed attempt, a message out of attempts is kept, and neither can be
switched off by leaving something out, which is what ADR-0268 says (inferred).

**Control by exception costs a translation.** NServiceBus was asked for a ready exception that means "do not retry". One
objection was that business code would then have to catch its own exceptions only to rethrow that one [nsb-6421].

### A batch in which some fail

| Shape | Who | What it asks of the user |
|---|---|---|
| Return a list of the failed ids | AWS Lambda for SQS [lambda-batch] | Catch everything. On a FIFO queue stop at the first failure and return all that follow [lambda-batch] |
| Mark each message | Cloudflare: `ack()` and `retry()` per message; the return acknowledges the rest, a throw retries the rest [cf-batching] | Mark before the throw. The first call wins, later ones are ignored in silence [cf-batching] |
| Throw with an index | Spring: what lies before the index is committed, the record and the rest come again [spring-errors] | The right index: it has pointed to the wrong record after a filter; without the exception the whole batch is retried [spring-errors] |
| Throw with the messages | Wolverine: one factory method each for "run the others again", "the others are done" and a mix [wolverine-batching] | Know whether the good ones are committed when choosing the method |
| Nothing | Wolverine's isolation: each member runs again in a batch of one, by type of exception or after a number of failures [wolverine-batching] | One setting |

The last row is the best idea of the five, because the user of a batch often cannot say which message failed: one
statement wrote all of them, and the database refused one row. In PostgreSQL the transaction is then gone for all, so a
partial answer after a database error is not possible anyway (inferred).

Other traps of batches:

- Wolverine settles the members before the batch runs unless their listener is durable, so a crash loses them
  [wolverine-batching].
- MassTransit waits for the time limit when the prefetch is smaller than the batch [mt-consumers].
- In Wolverine before 7.0 a handler for the single message silently switched off the one for the batch; now both run
  [wolverine-batching].

**Answer** (inferred). `Result`, not `Receipt`. The four answers exist, with rules Elarion's users know from jobs:

| `Receipt` in the sketch | `Result` | Transaction |
|---|---|---|
| `Done` | success | commits, with the end |
| `RetryAfter(delay)` | `AppError.RetryAfter(delay)`, today `JobError.RetryAfter` | rolls back |
| `Failed(error)` | an exception, an internal or a `concurrency.*` error | rolls back, next attempt later |
| `Dead(error)` | any other error, for example `NotFound` | rolls back, kept with its error |

`Receipt` also leaves a question open that `Result` answers: whether the writes of a handler that returns `Failed` are
committed. The pipeline's transaction stage already commits on a success and rolls back on an error.

For a batch:

1. Success ends all of them.
2. An error or a throw rolls all of them back. The framework runs the batch again in halves until it has found the
   message that fails alone. Only that one uses up an attempt. In a queue with order the later messages of its key wait.
   A transient error, such as a lost connection, repeats the whole batch first and is not searched.
3. `batch.Fail(message, error)` marks one message when the rollback would not help, because the effect is in another
   system that reported the refusal. The rest commits. It takes the message object, not an index; a second mark or a
   message of another batch throws.

One cost remains: a handler that writes for a message and then marks it has committed the write. And in a queue with
order, a mark also has to return the later messages of that key, whose effects may already exist. Encore documents the
same for its ordered topics on one cloud [encore-pubsub].

## 3. One handler concept or several

**One concept:** Wolverine, Rebus (`IHandleMessages<T>`) and NServiceBus have one shape for commands and events; the
difference is in the send [wolverine-batching] [rebus-handle] [nsb-messages]. MassTransit uses its consumer interface
for a batch as well, over `Batch<T>` [mt-batch]. **Several:** Orleans has an observer for streams beside its grain calls
[orleans-streams]; Watermill has processors for commands, for events and for groups of events that keep their order
[watermill-cqrs].

**For new interfaces** (`IReceiver<T>`, `IReader<T>`):

- The signature can carry what only a message has: id, attempt, time.
- The class says what it is without a look at the message type.
- Stages for callers (authorization, caching) are not even thinkable on it.
- A stored message that a new validation rule refuses cannot die in a stage the author forgot.

**For `IHandler`:**

- Elarion has made this choice twice: `[Job]` and `[ConsumeEvent]` are attributes on a handler. A third and fourth way
  to react would be the exception a reader has to learn.
- The stages are what a receiver needs: transaction, telemetry, retries of a serialization failure, `[NoTransaction]`,
  a module's switch. New interfaces need a second pipeline or go without.
- The test is the one developers know: create the class, call `HandleAsync`.
- Jobs, events and a user's own layer are then built on one shape. Moving work from a job to a queue changes one
  attribute.
- One `Batch<T>` serves queue and journal. The failing entry of a journal becomes a queue message (ADR-0268, point 12),
  and the same class handles it as a batch of one.

**Answer** (inferred): handlers. Three of the four arguments against have a smaller answer than an interface:

- The metadata comes as a parameter. `IHandler<MakeThumbnail>` when it is not needed, `IHandler<Message<MakeThumbnail>>`
  when it is. This is also better than an injected context, which throws or is empty outside of a message.
- Validation runs at the send, where the caller can still react, and not at the handling.
- The build refuses `[RequireResource]` and `[Idempotent]` on such a handler, as `ELJOB005` does for jobs.

The fourth, that the class does not say what it is, is a real loss for the queue. An event consumer needs an attribute
because an event has many. A queue message has exactly one handler, so the build knows it without one and reports two of
them or, where it can see the whole application, none.

**What does not fit a handler** is a reader the application drives itself: a loop that reads a journal from a position,
as `ChannelReader<T>.ReadAllAsync` does [dotnet-channels]. The sketch does not offer it and should not until someone needs
it. It would return `IAsyncEnumerable<T>`, and then the word "reader" is free for it.

## 4. Identity and evolution

**The .NET name as the stored name breaks on a rename.** Wolverine says that a renamed type strands stored messages, and
offers `[MessageIdentity]` with a version, and aliases [wolverine-messages]. NServiceBus writes the assembly-qualified
name into a header, and recommends a stable assembly version for shared contracts [nsb-sharing]; when the versions
differ, a subscriber to a base type can get the base type in place of the event [nsb-6779]. Rebus's default topic is the
type name with the assembly [rebus-topic].

**Versions** are new types nearly everywhere: NServiceBus describes a second type beside the first with a handler each
[nsb-evolving]. Its variant with inheritance calls both handlers for one message [nsb-evolving]. MassTransit warns against
consuming a base class and expecting polymorphism [mt-messages].

**Several types in one stream** is the case that needs care. Watermill's group processor puts the handlers of several
event types behind one subscriber, so that the order holds; an event nobody handles is an error unless a setting says it
should be skipped [watermill-cqrs].

**System.Text.Json's own polymorphism is the wrong tool for a stored log:**

- `$type` must come first unless an option allows otherwise [stj-poly]. PostgreSQL's `jsonb` does not keep the order of
  keys, while `json` and `text` do [pg-json].
- One type cannot have two discriminators, so a former name has no place. Tried: registering `B` as `b` and as
  `former-b` throws `InvalidOperationException` when the metadata is built, with source generation and under NativeAOT.
- An unknown discriminator is a `JsonException` in the middle of a batch (tried), without a hint which name is missing in
  a form a program can use.
- .NET 11 can derive the list from a `closed` hierarchy, but then the simple type name is the stored name [stj-poly].

**What works** (tried with source generation, and published with NativeAOT): the name is a column beside the payload, the
payload is the JSON of the concrete type, and a table built by the generator maps name to `JsonTypeInfo`. Two names can
point to one type. A nullable member with a default that is missing in old data gets the default.

**Answer** (inferred):

- Every entry type carries `[JournalEntry("placed", Aliases = ["…"])]`; the build refuses a journal type without one. The
  name counts inside its journal, so it stays short.
- The journal type is a `closed record`. C# 15 allows direct subtypes in the same assembly only, and a `switch` over all
  of them needs no default [cs-closed]. So the generator sees every entry type, and a new one shows the readers that do
  not handle it: a warning at each `switch`, an error where warnings are errors.
- A change that adds a nullable member is the same entry. Any other change is a new entry type with a new name.
- A name the running code does not know stops the reader and is reported. It is never skipped: an old node that runs
  beside a new one during a deployment must not move the position past an entry it cannot read.
- A queue message is one concrete type. A base class as a queue message is refused by the build. Wolverine
  7.2 deleted raw SQS messages whose declared type had handlers for its subtypes only, and logged it as information
  [w-6914].

## 5. Sending in the transaction

| Project | In the transaction | Beside it, by mistake |
|---|---|---|
| NServiceBus | `IMessageHandlerContext` in a handler; `ITransactionalSession`, opened and committed by hand, elsewhere [nsb-txsession] | `IMessageSession` injected into a handler [nsb-send] |
| MassTransit | the scoped `IPublishEndpoint` and `ISendEndpointProvider` | the singleton `IBus` [mt-outbox] |
| Wolverine | the `IMessageBus` passed to the handler method | one resolved by a constructor or a factory in the wrong scope [w-256] [w-1695] |
| Brighter | `DepositPost` with the transaction provider, then `ClearOutbox` with the ids | `Post`; or a forgotten provider [brighter-outbox] |
| Rebus | a `RebusTransactionScope`, found through ambient state [rebus-scope] | any send outside the scope |
| Modulith | the application's own event publisher; the registry is written in the business transaction | an asynchronous listener without the module annotation, which loses the event when it fails [modulith-events] |

The pattern is the same: **two objects can send, both compile, and the wrong one works until a transaction rolls back**
(inferred). The issues in [section 8](#8-mistakes-an-api-could-have-prevented) are nearly all of this kind.

**Answer** (inferred). The sketch is right and stronger than all of them. There is one `IQueue<T>`, it is scoped, and it
writes a row on the scope's `ISqlSession`. There is no second object. Outside a transaction the row commits on its own,
which is correct: nothing else was promised. Three ways to be wrong remain, and the page has to name them:

- `[NoTransaction]`: a write and a send are two commits. An application that wants both together opens a unit of work.
- A send that is not awaited. NServiceBus reports it as a build error because messages were lost [nsb-analyzer]. The
  compiler warns for a `ValueTask` in an async method only; an analyzer closes the rest.
- A singleton that takes `IQueue<T>`. The container's scope validation refuses it, where it is on.

## 6. Testing

| Project | What a test does | What hurts |
|---|---|---|
| NServiceBus | Calls the handler with a testable context and reads its lists of sent and published messages; a saga scenario moves time [nsb-testing] | It shows what the handler asked for, not what was stored (inferred) |
| Brighter | The same with a spy for the command processor [brighter-testing] | The same |
| MassTransit | Starts a harness in memory and asks "was any `T` consumed" [mt-testing] | "No" is known only after a timer runs out [mt-testing] |
| Modulith | A scenario: publish, wait for an event or a state [modulith-testing] | That an event did not come takes the full waiting time [modulith-testing] |
| Wolverine | A tracked session waits until all activity has ended; since 7.0 it lets time pass on the host's `FakeTimeProvider`, and plays what falls due in order [wolverine-testing] | Timeouts still bound a session [wolverine-testing] |
| Service Bus | A factory creates received messages, whose constructor is not public [asb-mocking] | Mocks of receiver and sender by hand |
| Spring Kafka | An embedded broker, or mock consumer and producer [spring-testing] | A broker per test run, or no broker behavior |

Wolverine's passing of time and Elarion's `host.Jobs.RunDueAsync` agree on the best shape: **the test itself runs what is
due, until nothing is due, and then "nothing was sent" is a fact and not a timeout** (inferred). `AdvanceAsync(by)` moves
the clock. Elarion has both for jobs, against a real PostgreSQL.

**Answer** (inferred): widen that and add no fake in memory.

- `host.RunDueAsync()` and `host.AdvanceAsync(by)` run jobs, queue messages and journal readers together.
- `host.Queue<T>().WaitingAsync()` and `host.Journal<T>().EntriesAsync()` list what was stored.
- `Batch.Of(a, b)` is public, so that a handler for a batch is tested by calling it. A type a user cannot create is a
  known complaint in the making; Service Bus needed a factory for it [asb-mocking].

## 7. Names

| Word | What developers know | Verdict (inferred) |
|---|---|---|
| **Receiver** (`IReceiver<T>`) | `ServiceBusReceiver`: an object the application *calls* to get messages [asb-receiver] | Misleads. The sketch means the opposite, a class that is called |
| **Reader** (`IReader<T>`) | `ChannelReader<T>.ReadAsync` and `DbDataReader.ReadAsync`: the caller pulls the next item [dotnet-channelreader] [dotnet-dbreader] | Misleads for the same reason; `ReadAsync` even has the same name |
| **Consumer** | MassTransit's class that is called; Kafka's and NATS's object that is pulled [mt-consumers] [kafka-consumer] [nats-consumer] | Known, used both ways, and already in the glossary as the code that reacts to an event. Use it for all three, in attributes: `[ConsumeEvent]`, `[ConsumeQueue]`, `[ConsumeJournal]` |
| **Send** | A command to one receiver [nsb-messages]; in Elarion, `IHandlerSender.SendAsync` runs the handler now | Collides. Use `EnqueueAsync`, as `IJobs` and `Queue<T>` do |
| **Queue** (`IQueue<T>`) | `Queue<T>`, and every broker | Stands. No `Dequeue` on it makes the difference clear |
| **Journal, entry, append** | Bookkeeping, databases; rarely the public name of a .NET library | Stand. "Log" means `ILogger`, "stream" means `System.IO.Stream`, and the glossary has other streams |
| **Page** | `Page<T>` in `Elarion.Abstractions`, a part of a list a user pages through | Collides. A reader's portion is a batch |
| **Batch** | `Batch<T>` in MassTransit [mt-batch], batch handlers in Wolverine, Spring, Cloudflare | Use it for queue and journal |
| **Receipt** | At Amazon SQS the handle to delete a message with; here also a document of the Billing sample | Drop the type |
| **Position** | `IConsumer.Position` in Kafka, the offset of the *next* record [kafka-consumer]; `Stream.Position` | Stands for operators. The handler does not see it |
| **Offset, partition, group** | Kafka | Avoid. They promise a number and Kafka's rules; the glossary already avoids "partition key" |
| **Slice** | `Span<T>.Slice`; the glossary has *catalog slice* | Internal only. No setting needs it if the default is right |
| **Start** | `AutoOffsetReset`, which also applies when the position is out of range [librdkafka] | `Start = JournalStart.Beginning` stands. It counts once; the summary has to say so |

`IQueue<T>` and `IJournal<T>` are right against one `IQueues` with a generic method, although `IJobs` and the event bus
have that form (inferred). `queue.EnqueueAsync<T>(T)` compiles for every class, and then needs a check. With
`IQueue<T>` the constructor shows what a class sends, and for a journal the type of the *journal* is fixed: a generic
`AppendAsync(new OrderPlaced(…))` would infer `OrderPlaced`, not `OrderEntry`.

## 8. Mistakes an API could have prevented

The titles and texts of issues were searched, not counted. "Most" means that the same mistake came up again and again.

| Mistake | Where | What prevents it (inferred) |
|---|---|---|
| **Sent beside the transaction** | NServiceBus: the session inside a handler [nsb-3749] [nsb-5650] [nsb-6331]. MassTransit: an endpoint resolved too early or in another scope [mt-5829] [mt-5911]. Wolverine: constructor, factory, cascaded message [w-256] [w-719] [w-1695] [w-2304] | One object that sends, writing on the session of the scope |
| **Configured, but without effect** | Wolverine: transactions that apply to nothing [w-4631]; a non-public handler that is skipped, now an analyzer [wolverine-analyzers]. MassTransit: two outboxes with one name and different rules [mt-6119] | No setting to forget; the build reports what it does not use |
| **A message nobody handles disappears** | Wolverine, for a declared base type [w-6914]; MassTransit's `_skipped` queue [mt-1860] | The build knows the one handler; an unknown name stops loudly |
| **Command and event mixed up** | NServiceBus, found at run time [nsb-6866] | Two types of sender: the queue has one handler, the event bus many |
| **A rename or a new version cuts the contact** | NServiceBus: assembly versions [nsb-6779] | A stored name in an attribute, required |
| **One slow or failing handler harms another** | NServiceBus: handlers of one message are one unit and all run again [nsb-handlers]; a queue per handler is asked for [nsb-7327] | A queue per message type, one message per consumer of an event |
| **Not awaited** | NServiceBus made it a build error [nsb-analyzer]; Wolverine has an analyzer for a task inside a tuple [wolverine-analyzers] | An analyzer for `EnqueueAsync` and `AppendAsync` |
| **Options that are hard to read** | NServiceBus: `SendOptions` looks empty, because the destination is set by an extension method [nsb-3572] | Options are plain properties with an overload without them |

## The proposal

New public types: `[Queue]`, `[ConsumeQueue]`, `IQueue<T>`, `EnqueueOptions`, `[Journal]`, `[JournalEntry]`,
`[ConsumeJournal]`, `JournalStart`, `IJournal<T>`, `Message<T>`, `Batch<T>` with its factory `Batch`, and
`AppError.RetryAfter`. The code below was compiled against the built Elarion assemblies with warnings as errors and with
stubs for these types, without the tests and the wiring. The mark for one message, a second mark and a message of
another batch were run.

### A queue message with a key in order, and its send

```csharp
[Queue("media.make-thumbnail", Key = nameof(ImageId), InOrder = true)]
public sealed record MakeThumbnail(Guid ImageId, int Width);

public sealed class AddImage(ISqlSession db, IQueue<MakeThumbnail> thumbnails) : IHandler<AddImage.Command> {
    public sealed record Command(Guid ImageId, string Path) : ICommand;

    public async ValueTask<Result> HandleAsync(Command command, CancellationToken ct) {
        await db.ExecuteAsync($"INSERT INTO images (id, path) VALUES ({command.ImageId}, {command.Path})", ct);
        await thumbnails.EnqueueAsync(new MakeThumbnail(command.ImageId, 320), ct);
        return Result.Success();
    }
}
```

*The sketch stands* for the attribute, the key and `IQueue<T>`. `Key` without `InOrder` means "one at a time", so the two
say different things. *Changed:* `EnqueueAsync`, because `SendAsync` means "now" in Elarion; `Aliases` on `[Queue]`, as
on `[Job]`; `EnqueueOptions` with `Delay` and `DueAt`, as in `JobOptions`; and `EnqueueManyAsync` beside it.

### A receiver

```csharp
public sealed class ThumbnailMaker(ISqlSession db, IImages images) : IHandler<MakeThumbnail> {
    public async ValueTask<Result> HandleAsync(MakeThumbnail message, CancellationToken ct) {
        var bytes = await images.ResizeAsync(message.ImageId, message.Width, ct);
        if (bytes is null) return AppError.NotFound($"Image {message.ImageId} is gone.");   // dead: kept, not tried again

        await db.ExecuteAsync(
            $"INSERT INTO thumbnails (image_id, width, bytes) VALUES ({message.ImageId}, {message.Width}, {bytes})", ct);
        return Result.Success();                                                            // ends with the insert
    }
}
```

*Beats the sketch:* no new interface, no `Receipt`, the pipeline and the tests as they are, and it is clear what
commits. Tuning is an optional `[ConsumeQueue(MaxAttempts = 5)]`. A handler that needs the id or the attempt implements
`IHandler<Message<MakeThumbnail>>`.

### A batch receiver with partial failure

```csharp
[Queue("search.index-change")]
public sealed record IndexChange(Guid DocumentId, string Text);

[ConsumeQueue(BatchSize = 500)]
[NoTransaction]                                                    // the engine is another system: at least once
public sealed class SearchIndexer(ISearchEngine engine) : IHandler<Batch<IndexChange>> {
    public async ValueTask<Result> HandleAsync(Batch<IndexChange> batch, CancellationToken ct) {
        var refusals = await engine.IndexAsync([.. batch.Select(m => m.Body)], ct);
        foreach (var (index, reason) in refusals)
            batch.Fail(batch[index], AppError.BusinessRule(reason));   // these are dead, the others are done
        return Result.Success();
    }
}
```

`Batch<T>` is a read-only list of `Message<T>` (`Id`, `Body`, `At`, `Attempt`). The error of a mark follows the table of
[section 2](#a-batch-in-which-some-fail): `AppError.RetryAfter` brings the message back later. A handler that only writes
to its own database never calls `Fail`.

*Beats the sketch:* one `Receipt` for a whole list cannot say that three of 500 were refused, and it lets one bad message
take 499 with it. `Message<T>` is a class and compared by reference, so two equal messages stay two.

### A journal with two entry types

```csharp
[Journal("orders", Key = nameof(OrderId), KeepDays = 90)]
public closed record OrderEntry(Guid OrderId);

[JournalEntry("placed")]
public sealed record OrderPlaced(Guid OrderId, DateOnly Day, decimal Total) : OrderEntry(OrderId);

[JournalEntry("cancelled", Aliases = ["withdrawn"])]
public sealed record OrderCancelled(Guid OrderId, DateOnly Day, decimal Total) : OrderEntry(OrderId);

// In a handler, with IJournal<OrderEntry> orders:
await orders.AppendAsync(new OrderPlaced(command.OrderId, command.Day, command.Total), ct);
```

*The sketch stands* for `[Journal]`, `IJournal<T>` and `AppendAsync`. *Changed:* a stored name per entry type, which the
sketch lacks, and `closed` in place of `abstract`.

### A reader

```csharp
[ConsumeJournal("sales-by-day", Start = JournalStart.Beginning)]
public sealed class SalesByDay(ISqlSession db) : IHandler<Batch<OrderEntry>> {
    public async ValueTask<Result> HandleAsync(Batch<OrderEntry> batch, CancellationToken ct) {
        var days = batch
            .Select(m => m.Body switch {
                OrderPlaced e => (e.Day, Amount: e.Total),
                OrderCancelled e => (e.Day, Amount: -e.Total),
            })
            .GroupBy(change => change.Day, change => change.Amount);

        foreach (var day in days)
            await db.ExecuteAsync(
                $"""
                 INSERT INTO sales_by_day (day, total) VALUES ({day.Key}, {day.Sum()})
                 ON CONFLICT (day) DO UPDATE SET total = sales_by_day.total + excluded.total
                 """, ct);
        return Result.Success();
    }
}
```

The attribute is required here, because its name is the name of the position and a journal has many consumers.

*Beats the sketch:* `ReadAsync` returns nothing, so the sketch has no way to learn *which* entry failed, and point 12
(move the failing entry and the later ones of its key to the queue) needs exactly that. The halving of
[section 2](#a-batch-in-which-some-fail) finds it, and `batch.Fail` names it. The class is the same for an entry that
comes back from the queue.

### Tests

```csharp
[Fact]
public async Task An_image_gets_a_thumbnail() {
    await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IHandlerSender>()
        .SendAsync(new AddImage.Command(ImageId, "cat.png"), ct).AsTask(), Ct);
    (await host.Queue<MakeThumbnail>().WaitingAsync(Ct)).Should().ContainSingle()
        .Which.Body.Should().Be(new MakeThumbnail(ImageId, 320));

    var runs = await host.RunDueAsync(Ct);

    runs.Should().ContainSingle().Which.Succeeded.Should().BeTrue();
}

[Fact]
public async Task A_refused_document_fails_alone() {
    var batch = Batch.Of(new IndexChange(First, "short"), new IndexChange(Second, "too long"));

    var result = await new SearchIndexer(new RefusesSecond()).HandleAsync(batch, Ct);

    result.IsSuccess.Should().BeTrue();
    batch.Failed.Keys.Should().Equal(batch[1]);
}

[Fact]
public async Task A_cancelled_order_leaves_no_sales() {
    await host.Journal<OrderEntry>().AppendAsync(
        [new OrderPlaced(OrderId, Day, 40m), new OrderCancelled(OrderId, Day, 40m)], Ct);

    await host.RunDueAsync(Ct);

    (await SalesOfAsync(Day)).Should().Be(0m);
}
```

*The sketch has no tests.* The first and the last run against PostgreSQL through the claim, the transaction and the
position. The second needs no database.

### Wiring

```csharp
builder.AddElarion(e => e.UsePostgreSql(connectionString));
builder.Services.AddElarionMigrations();
```

```json
{ "Elarion": { "Queues": { "media.make-thumbnail": { "PerNode": 4 } } } }
```

Nothing names a queue, a handler or a reader. The limits have the form they have for jobs today.

### What the build reports

All errors: two handlers for one queue message; a queue message without a handler, in an application; a key that is no
member; an entry type without a stored name; a name used twice; a base class as a queue message; an `EnqueueAsync` or
`AppendAsync` that is not awaited; a handler of `Batch<OrderEntry>` without `[ConsumeJournal]`; `[Idempotent]` or
`[RequireResource]` on a consumer.

### What this leaves open

- **Halving and attempts.** A batch that kills its process has to count for all members, or it comes back for ever. The
  rule "only the one that fails alone uses an attempt" needs an exception for a lost lease.
- **A mark inside an ordered key** returns the later messages of the key although their effects may exist. To refuse
  `Fail` on ordered queues would be stricter; the note does not recommend it, because the effects of such a handler
  happen at least once anyway.
- **`Batch<T>` in the pipeline.** Every stage and generator that reads the request's type has to accept it. Not tried.
- **A job and a queue message now look alike.** The first sentence of the page has to tell them apart: a job has a record
  that a person looks at, a message is gone when it is done.

## Could not verify

- **How often users make each mistake.** Trackers show what is reported, and the search was by words. Nothing here is a
  count.
- **The proposal at work.** It compiles, and the marks of a batch were run. The generator, the pipeline over `Batch<T>`,
  the halving, the test host's new members and the build errors do not exist.
- **What NATS and Service Bus answer to a second acknowledgement.** It was read from the client's source that nothing
  prevents the call, not tried against a server.
- **MassTransit 9 in source.** Its documentation describes v9, the source read is v8.5.13.
- **Whether the names hold with real developers.** The verdicts rest on what the words mean elsewhere. The trial in a
  sample that ADR-0268 asks for is still needed, now for `Batch<T>` and `[ConsumeJournal]`.
- **Closed hierarchies in the generator.** The compiler accepts `closed record` and the full `switch`. Whether Elarion's
  generators read the modifier through the Roslyn version they build against was not checked.

## Sources

Documentation and source:

- [asb-mocking] <https://github.com/Azure/azure-sdk-for-net/blob/588fca9ffb8bda39cc5a595a60c325ef06caaddd/sdk/servicebus/Azure.Messaging.ServiceBus/samples/Sample15_MockingClientTypes.md>
- [asb-options] <https://github.com/Azure/azure-sdk-for-net/blob/588fca9ffb8bda39cc5a595a60c325ef06caaddd/sdk/servicebus/Azure.Messaging.ServiceBus/src/Processor/ServiceBusProcessorOptions.cs>
- [asb-receiver] <https://github.com/Azure/azure-sdk-for-net/blob/588fca9ffb8bda39cc5a595a60c325ef06caaddd/sdk/servicebus/Azure.Messaging.ServiceBus/src/Receiver/ServiceBusReceiver.cs>
- [brighter-failure] <https://github.com/BrighterCommand/Docs/blob/7618bd97b7fb32129b733322d1586dcbf9d62ea6/contents/HandlerFailure.md>
- [brighter-outbox] <https://github.com/BrighterCommand/Docs/blob/7618bd97b7fb32129b733322d1586dcbf9d62ea6/contents/BrighterOutboxSupport.md>
- [brighter-testing] <https://github.com/BrighterCommand/Docs/blob/7618bd97b7fb32129b733322d1586dcbf9d62ea6/contents/TestDoubleOptions.md>
- [cf-batching] <https://github.com/cloudflare/cloudflare-docs/blob/6cdcdb14a92307223ac579c9ccf0f36e0513b801/src/content/docs/queues/configuration/batching-retries.mdx>
- [cs-closed] <https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/keywords/closed>
- [dotnet-channelreader] <https://learn.microsoft.com/en-us/dotnet/api/system.threading.channels.channelreader-1.readasync>
- [dotnet-channels] <https://github.com/dotnet/docs/blob/25862682b8bbf636580ab70f6b28eb39bac8b08a/docs/core/extensions/channels.md>
- [dotnet-dbreader] <https://learn.microsoft.com/en-us/dotnet/api/system.data.common.dbdatareader.readasync>
- [effect-queue] <https://github.com/Effect-TS/effect/blob/ca5495d5670a1a870b9bfc1cf25c9460d181016a/packages/effect/src/persistence/PersistedQueue.ts>
- [encore-pubsub] <https://github.com/encoredev/encore/blob/60eb09d2ff79e6b3ffa8f5e5bea8af5480fc3f76/docs/ts/runtime/pubsub.mdx>
- [kafka-consumer] <https://github.com/confluentinc/confluent-kafka-dotnet/blob/e236400f4f731ff56b06c6f20958239b67877cab/src/Confluent.Kafka/IConsumer.cs>
- [lambda-batch] <https://docs.aws.amazon.com/lambda/latest/dg/services-sqs-errorhandling.html>
- [librdkafka] <https://github.com/confluentinc/librdkafka/blob/master/CONFIGURATION.md>
- [modulith-events] <https://github.com/spring-projects/spring-modulith/blob/9115f1d89ff292f97c2d5db7f771d3611af9834b/src/docs/antora/modules/ROOT/pages/events.adoc>
- [modulith-testing] <https://github.com/spring-projects/spring-modulith/blob/9115f1d89ff292f97c2d5db7f771d3611af9834b/src/docs/antora/modules/ROOT/pages/testing.adoc>
- [mt-batch] <https://github.com/MassTransit/MassTransit/blob/42e28676e3037acdf496b36b35b959bfe6318802/src/MassTransit.Abstractions/Contracts/Batch.cs>
- [mt-consumer-config] <https://masstransit.massient.com/configuration/consumers>
- [mt-consumers] <https://masstransit.massient.com/concepts/consumers>
- [mt-messages] <https://masstransit.massient.com/concepts/messages>
- [mt-outbox] <https://masstransit.massient.com/configuration/middleware/outbox>
- [mt-testing] <https://masstransit.massient.com/guides/unit-testing>
- [nats-consumer] <https://github.com/nats-io/nats.net/blob/9e2561595ef923624a544076e410c00970efc342/src/NATS.Client.JetStream/INatsJSConsumer.cs>
- [nats-msg] <https://github.com/nats-io/nats.net/blob/9e2561595ef923624a544076e410c00970efc342/src/NATS.Client.JetStream/NatsJSMsg.cs>
- [nsb-analyzer] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/operations/nservicebus-analyzer.md>
- [nsb-evolving] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/evolving-contracts.md>
- [nsb-handlers] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/handlers/index.md>
- [nsb-messages] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/messages-events-commands.md>
- [nsb-router] <https://github.com/Particular/NServiceBus/blob/37a8704ad0e95fcd55e368f1a6396dc0e288e36c/src/NServiceBus.Core/Routing/UnicastSendRouter.cs>
- [nsb-routing] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/routing.md>
- [nsb-send] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/send-a-message.md>
- [nsb-sharing] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/sharing-contracts.md>
- [nsb-testing] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/testing/index.md>
- [nsb-txsession] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/transactional-session/index.md>
- [nsb-typedetection] <https://github.com/Particular/docs.particular.net/blob/d71bd4777c91296dd1ccb46c18979e08a7be206b/nservicebus/messaging/message-type-detection.md>
- [orleans-streams] <https://github.com/dotnet/docs/blob/25862682b8bbf636580ab70f6b28eb39bac8b08a/docs/orleans/streaming/streams-programming-apis.md>
- [pg-json] <https://www.postgresql.org/docs/18/datatype-json.html>
- [rebus-handle] <https://github.com/rebus-org/Rebus/blob/965a3791e062ffc86e884520b7352c24bdf53fba/Rebus/Handlers/IHandleMessages.cs>
- [rebus-scope] <https://github.com/rebus-org/Rebus/blob/965a3791e062ffc86e884520b7352c24bdf53fba/Rebus/Transport/RebusTransactionScope.cs>
- [rebus-topic] <https://github.com/rebus-org/Rebus/blob/965a3791e062ffc86e884520b7352c24bdf53fba/Rebus/Topic/DefaultTopicNameConvention.cs>
- [spring-container] <https://github.com/spring-projects/spring-kafka/blob/6b9112bce83e62db95231dbb3a30a75d1509e11c/spring-kafka-docs/src/main/antora/modules/ROOT/pages/kafka/receiving-messages/message-listener-container.adoc>
- [spring-errors] <https://github.com/spring-projects/spring-kafka/blob/6b9112bce83e62db95231dbb3a30a75d1509e11c/spring-kafka-docs/src/main/antora/modules/ROOT/pages/kafka/annotation-error-handling.adoc>
- [spring-listener] <https://github.com/spring-projects/spring-kafka/blob/6b9112bce83e62db95231dbb3a30a75d1509e11c/spring-kafka-docs/src/main/antora/modules/ROOT/pages/kafka/receiving-messages/listener-annotation.adoc>
- [spring-testing] <https://github.com/spring-projects/spring-kafka/blob/6b9112bce83e62db95231dbb3a30a75d1509e11c/spring-kafka-docs/src/main/antora/modules/ROOT/pages/testing.adoc>
- [stj-poly] <https://github.com/dotnet/docs/blob/25862682b8bbf636580ab70f6b28eb39bac8b08a/docs/standard/serialization/system-text-json/polymorphism.md>
- [watermill-cqrs] <https://github.com/ThreeDotsLabs/watermill/blob/462225d7ef4f23f6ee40c3be7b6bad5723f50856/docs/content/docs/cqrs.md>
- [watermill-message] <https://github.com/ThreeDotsLabs/watermill/blob/462225d7ef4f23f6ee40c3be7b6bad5723f50856/message/message.go>
- [watermill-router] <https://github.com/ThreeDotsLabs/watermill/blob/462225d7ef4f23f6ee40c3be7b6bad5723f50856/message/router.go>
- [wolverine-analyzers] <https://github.com/JasperFx/wolverine/tree/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/analyzers>
- [wolverine-batching] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/handlers/batching.md>
- [wolverine-durability] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/durability/index.md>
- [wolverine-messages] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/messages.md>
- [wolverine-testing] <https://github.com/JasperFx/wolverine/blob/484797dd532c99a49357fe6e2ad7d74d47e445a4/docs/guide/testing.md>

Issues and discussions, reports by users unless a maintainer answered:

- [mt-1860] <https://github.com/MassTransit/MassTransit/issues/1860>
- [mt-5829] <https://github.com/MassTransit/MassTransit/issues/5829>
- [mt-5911] <https://github.com/MassTransit/MassTransit/discussions/5911>
- [mt-6119] <https://github.com/MassTransit/MassTransit/issues/6119>
- [nsb-3572] <https://github.com/Particular/NServiceBus/issues/3572>
- [nsb-3749] <https://github.com/Particular/NServiceBus/issues/3749>
- [nsb-5650] <https://github.com/Particular/NServiceBus/issues/5650>
- [nsb-6331] <https://github.com/Particular/NServiceBus/issues/6331>
- [nsb-6421] <https://github.com/Particular/NServiceBus/issues/6421>
- [nsb-6779] <https://github.com/Particular/NServiceBus/issues/6779>
- [nsb-6866] <https://github.com/Particular/NServiceBus/issues/6866>
- [nsb-7327] <https://github.com/Particular/NServiceBus/issues/7327>
- [w-256] <https://github.com/JasperFx/wolverine/issues/256>
- [w-719] <https://github.com/JasperFx/wolverine/issues/719>
- [w-1695] <https://github.com/JasperFx/wolverine/issues/1695>
- [w-2304] <https://github.com/JasperFx/wolverine/issues/2304>
- [w-4631] <https://github.com/JasperFx/wolverine/issues/4631>
- [w-6914] <https://github.com/JasperFx/wolverine/issues/6914>
