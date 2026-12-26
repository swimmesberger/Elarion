---
type: Architecture Decision Record
title: "ADR-0232: An integration event is delivered as one job per consumer"
description: "On a host with the job store, publishing an integration event writes one job per consumer in the publisher's unit of work and the job store delivers it; the outbox table and its worker go, and these consumers need no inbox. Built on 2026-12-23 and replaced by ADR-0275: it records what was read, measured and counted, and how the open questions were answered."
status: deprecated
superseded_by: 0275
---
# ADR-0232: An integration event is delivered as one job per consumer

> Superseded: an event is one entry of a journal, whoever listens, and each consumer gets a message of a queue for it
> ([ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 20). What stays is
> that consumers fail and retry alone, that a delivery ends in the consumer's transaction, and that the outbox is gone.

- Status: Superseded by [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md);
  accepted on 2026-12-19 and built on 2026-12-23
  ([spec 0104](../../specs/0104-events-roles-and-order-in-the-job-store.md))
- Date: 2026-12-17
- Related: [ADR-0022](0022-inbox-idempotent-event-consumers.md) (the inbox),
  [ADR-0145](0145-framework-stores-are-written-once-against-the-sql-session.md) (the outbox on the SQL session),
  [ADR-0195](0195-an-integration-event-without-a-consumer-is-published-to-no-one.md) (no consumer, nothing written),
  [ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md) (durable jobs),
  [ADR-0225](0225-the-job-row-is-the-one-durable-wake-up.md) (the job row is the one durable wake-up),
  [ADR-0231](0231-a-durable-object-is-a-class-whose-calls-are-transactions.md) (durable objects)
- Amended by: [ADR-0260](0260-the-job-store-is-the-queue-and-its-claim-stops-waiting-for-the-store.md)
  (open question 2: claims share the store's lock)
- Amends: ADR-0022 (a consumer on the job store needs no inbox), ADR-0145 (the outbox store is gone) and
  [ADR-0062](0062-role-affine-routing-and-outbox-delivery.md) (a delivery is bound to a role as a job, one per consumer
  instead of one per target role)

## Context

For the author of an application a job and an integration event are two things, and the difference is who knows whom.
A job is an instruction to one handler: the caller names the work. An integration event is a fact for any number of
consumers: the publisher knows none of them. The published page on jobs says when to use which.

Underneath, the two are one mechanism that exists twice. Both stores

- insert a row on the SQL session inside the caller's unit of work (`OutboxStore`, `SqlJobs`),
- claim with `FOR UPDATE SKIP LOCKED` in the order of a time and an id (`OutboxStore`, `JobStoreWorker`),
- guard every later write with a token of the owner: `lock_id` in the outbox, the worker and the attempt in a job,
- retry with a delay that doubles up to one hour and is stored as a time on the row,
- read the tenant from the caller and enter it for the run, and do the same with the trace,
- purge in batches of 1,000 and poll every second.

Each wrote these on its own. Only two source files are shared (`StoreDatabase`, `EveryStore`). The delay that doubles
exists three times, the third in the leased work package.

ADR-0022 already named the relation: "With exactly one consumer, claiming + working + marking in one transaction does
work — that is a single-table job queue, `FOR UPDATE SKIP LOCKED`. Fan-out pub/sub is what forces the two-ledger
split." An inbox row has the grain of a job, one per event and consumer, and is completed in the consumer's own
transaction. That is what the completion stage of a job does. ADR-0225 then decided: "No other feature gets a table
that is polled or a timer that must survive a restart." The outbox is such a table.

Of the two, the outbox is the weaker one:

| | Outbox with inbox | Job store |
|---|---|---|
| Lease | one of two minutes for a batch of up to 100, never renewed | of the worker process, renewed every 10 seconds |
| Runs on one node | one delivery group after another | up to `MaxConcurrentJobs` at once |
| One consumer of three fails | the whole group is delivered again; the inbox absorbs the two that had succeeded | does not apply: one row per handler |
| Which failures are retried | every exception, the same way for every event | only those where trying again can help, by a policy per job |
| A failed one | a row with all attempts used; no call finds or retries it | a failed job, kept 90 days, found and retried by id |
| Wake-up | the next poll, up to a second later | the commit wakes the worker of the same process |
| Database | PostgreSQL | PostgreSQL and SQLite |

ADR-0221 rejected "jobs as outbox messages", and that stays right: an hour of encoding under a batch lease delays every
event. The opposite direction, events on the job store, was not examined there.

Other frameworks cut it in one of three ways
([Wolverine](../research/2026-12-16-wolverine-durable-work.md),
[MassTransit](../research/2026-12-16-masstransit-durable-work.md),
[NServiceBus](../research/2026-12-16-nservicebus-durable-work.md), [Oban](../research/2026-12-16-oban-durable-work.md),
[River](../research/2026-12-16-river-durable-work.md), [Inngest](../research/2026-12-16-inngest-durable-work.md)):

- Message buses have one concept, the message. A job is a command message to one handler. For work that is long or must
  be controlled, each needed a second mechanism: job consumers built from three state machines, actors, or timeouts
  that cannot be cancelled.
- Job libraries have one concept, the job, and no events. Fan-out is left to the application.
- Inngest joins them from the side of the job: an event only triggers, and each function that listens runs on its own,
  with its own retries.

This record takes the third way and keeps both concepts in the API.

## Decision

Points 1 to 9 are the design; point 10 said what had to hold before it was built.

1. **Two concepts stay in the API.** `IJobs` and `[Job]` for an instruction to one handler, `IIntegrationEventBus` and
   `[ConsumeEvent]` for a fact for any number of consumers. There is no common message type. No publisher and no
   consumer changes.

2. **Publishing writes one job per consumer**, in the caller's unit of work, on a host that has the job store. The
   job's command is the event with its message id and its correlation id. An event without a consumer writes nothing
   (ADR-0195). The consumers are those the publishing node knows.

3. **A delivery is a job.** The generator emits one job descriptor per consumer; its name is derived from the consumer
   id. A consumer in the handler form completes its job in its own transaction, so its writes and the end of the
   delivery commit together. A consumer in the method form has no pipeline and so no transaction stage: its end is
   written after the method returned, as for a `[NoTransaction]` job, and it runs at least once, as today.

4. **Each delivery fails, waits and is retried alone**, by the rules of jobs. A failed delivery is a failed job: it is
   kept, and `IJobs` finds and retries it. A consumer that returns an error where trying again cannot help fails at
   once instead of after ten attempts.

5. **Deliveries have room of their own.** They run in the queue `events`, and that queue's room is not part of
   `MaxConcurrentJobs`. Otherwise ten long jobs on a node would hold back every event, which is the fault ADR-0221 found
   in the opposite design.

6. **`[ConsumeEvent(Order = …)]` applies to domain events only.** Consumers of an integration event are independent
   of each other. `Order` on a consumer of an integration event gets a diagnostic.

7. **A job can name a role.** The job row gets a nullable role, and a worker claims a job with a role only while its
   process holds that role lease. A delivery to an actor consumer names the role that was resolved when the event was
   published, as an outbox row does today. The alarm of an actor with a home needs the same (ADR-0231).

8. **The outbox goes**: the table `elarion_outbox_messages`, its delivery worker, its lease, its retry delay, its purge
   and the package `Elarion.Messaging.Outbox`. Its consumers write no inbox row: their pipeline has the
   completion stage in the inbox's place. The message id is still seeded as the idempotency key of the scope, so a
   consumer that calls another system reads it as before. The inbox stays for HTTP requests with `[Idempotent]` and for a backend that cannot complete a delivery
   in the consumer's transaction: the in-memory bus and a broker, where the mark is an acknowledgement.

9. **Events become durable on SQLite**, with the semantics jobs have there.

10. **Not before durable jobs are released.** The second condition of this point, a cheaper claim, is met since
    2026-12-22: with ten nodes and consumers that do nothing, one database starts 2,700 to 3,200 jobs per second, a
    little more than the outbox delivers at one node (open question 2), and like for like a transactional job delivers
    about three times as much as the outbox at one node (open question 1). The application's jobs and all deliveries
    share that ceiling, and more nodes do not raise it.

## Evidence

Read in the code and measured on 2026-12-17 and 2026-12-18, on the branches of spec 0068.

### What depends on the order of consumers

Nothing in `src/` or `samples/` sets `Order` on a consumer of an integration event. The generator of actors passes the
value through. Tests of the generator and of the outbox's catalog and dispatcher use it. The page on events
says integration consumers run "without an ordering guarantee"; the page on the backends says the consumers of one
event are invoked in order. So one published sentence would change.

### What depends on roles

Only generated actor consumers resolve a role: the one role of an actor with a single home, or the role of the shard
that the event's key falls into. Five files of the outbox package implement the routing: a column, a filter in the
claim, and a check before the dispatch that releases a group whose role the process lost. ADR-0231 states the same need
for jobs: "The alarm of an actor with a home has to run there, which needs a role on the job."

### What the method form gets

Today the generator attaches the inbox to consumers in the handler form only. A consumer in the method form runs
without it and can run twice. On the job store it gets the path of a `[NoTransaction]` job, which has the same
guarantee.

### Measured: load with the real workers

The benchmark project got a load mode for this question
([pull request 314](https://github.com/swimmesberger/Elarion/pull/314); the figures and their conditions are in the
section "Load, measured" of the plan of spec 0068). These are the figures of 2026-12-18, with the claim as it was then;
the ones of the cheaper claim follow below. It enqueues 50,000 jobs through `IJobs`, then starts the hosted
worker of one, three and ten service providers on one database with the default options and lets them run the backlog
to the end. For the outbox it publishes 50,000 events with one consumer and lets the delivery service of as many
providers deliver them. Three runs of each cell, lowest to highest, on a quiet machine: PostgreSQL 17.12 in a
container, one statement and its answer take 0.26 ms.

| Per second | 1 node | 3 nodes | 10 nodes |
|---|---|---|---|
| Job, transactional, handler does nothing | 1,179 to 1,499 | 1,831 to 1,860 | 1,816 to 1,829 |
| Job, `[NoTransaction]`, handler does nothing | 1,431 to 1,665 | 1,950 to 1,958 | 1,895 to 1,898 |
| Outbox, one consumer that does nothing | 2,514 to 2,593 | 5,452 to 5,666 | 10,868 to 11,065 |
| Job, transactional, handler waits 5 ms | 836 to 875 | 1,800 to 1,802 | 1,772 to 1,778 |
| Job, `[NoTransaction]`, handler waits 5 ms | 931 to 944 | 1,873 to 1,914 | 1,887 to 1,921 |
| Outbox, one consumer that waits 5 ms | 128 | 379 to 381 | 1,379 to 1,386 |

| From the commit to the start of the run | Median | 99th percentile |
|---|---|---|
| Job, enqueued while the workers run | 3 to 6 ms | 4 to 9 ms, one run 28 ms |
| Outbox | 510 to 890 ms | 1,000 ms |

What the figures say:

- **A worker takes five jobs per claim when runs are short**, neither one nor ten. Every run that ends wakes the
  worker, so the next claim starts while jobs of the last one still run, and its room is ten less those. One node with
  a handler that waits 5 ms takes three per claim.
- **A claim takes about 2.7 ms, and one runs at a time per database.** The claim transaction sends about ten
  statements one after another under its advisory lock: the lock, the renewal of the worker, the worker's running
  jobs, the sweep, the claim of each queue, the cancel requests and the commit. At three and ten nodes the claims
  follow one another without a gap. That gives the ceiling: 1,800 to 1,950 starts per second for one database.
- **The ceiling does not fall with more nodes, and it does not rise.** The rate goes up from one node to three and
  stays there at ten.
- **Which store delivers more depends on what the consumer does.** With a consumer that does nothing the outbox
  delivers 1.5 to 2.2 times as much at one node and six times as much at ten, because its claim is one statement for 100
  events and every node claims on its own. With a consumer that waits 5 ms the job store delivers seven times as much
  at one node, five times at three and 1.3 times at ten, because a node runs ten jobs at once and the outbox one
  event after another. Where the two are equal at one node, between nothing and 5 ms, is not measured.
- **A job starts milliseconds after its commit**, because the commit wakes the worker of its node. An event waits for
  the outbox's next poll.

What limits them:

- The outbox consumer ran as the bare descriptor, without the inbox and without a transaction. A consumer in the
  handler form has both. This favours the outbox.
- The outbox ran without the index of its version 3, so each of its about 500 claims sorted the backlog that was
  left. This works against the outbox.
- The nodes share one process and its cores, and the database runs in a virtual machine on the same computer. The
  figures compare the two stores. They are no capacity of a deployment.
- One consumer per event. With *k* consumers the job store claims *k* times as many rows.

### Measured: the cheaper claim, and like for like

Measured on 2026-12-22 on the same computer, which other programs used too: the former and the new claim ran in turns
with 10,000 jobs per run, and the table has the four to six runs of each cell that were quiet right before and right
after, lowest to highest. The conditions and every row are in the plan of spec 0068, section "With the cheaper claim".
The consumer does nothing:

| Per second | 1 node | 10 nodes |
|---|---|---|
| Job, transactional, former claim | 1,152 to 1,440 | 1,165 to 1,397 |
| Job, transactional, new claim | 2,256 to 2,372 | 2,721 to 3,102 |
| Job, `[NoTransaction]`, former claim | 1,287 to 1,577 | 1,180 to 1,415 |
| Job, `[NoTransaction]`, new claim | 2,445 to 2,613 | 2,805 to 3,249 |
| Outbox, one bare consumer | 2,553 to 2,865 | not measured again |
| Outbox, inbox and the consumer's transaction | 663 to 744 | not measured |

- **The new claim takes ten jobs instead of five and sends about half the statements.** It leaves out the sweep, the look
  for jobs without a run and the cancel requests when the poll's read found nothing of them, takes the lock and renews
  the worker in one statement, and counts the free places once it holds the lock.
- **The job store at ten nodes passes the outbox at one node by a small margin**: the medians by 3 % (transactional) and
  11 % (`[NoTransaction]`), while the ranges overlap.
- **The inbox and the transaction cost the outbox about three quarters of its rate**, because it delivers one event after
  another and each then has a commit of its own.

### Measured: the statements replayed

Before the load mode existed, the statements of both stores were replayed with pgbench against PostgreSQL 18.7 on one
machine, a connection standing for a node, three runs of ten seconds per cell on tables with 300,000 rows waiting.
The machine was busy with other work, so the figures spread widely. What the replay adds to the measurement above is
the inbox, three consumers per event, and the index of the outbox's claim:

| Deliveries per second | 1 node | 3 nodes | 10 nodes |
|---|---|---|---|
| Outbox and inbox before version 3, one consumer | 1,200 to 1,800 | 1,800 to 4,100 | 2,400 to 3,900 |
| Outbox and inbox with the index of version 3, one consumer | 3,000 to 4,400 | 3,400 to 8,000 | 5,300 to 11,500 |
| The same, three consumers per event | 2,600 to 3,500 | 6,200 to 8,900 | 4,500 to 9,000 |

- **The outbox sorted its whole backlog for every claim** until version 3 of its migration stream. Its claim index
  started with the role and the claim orders by time and id, so PostgreSQL read every pending row and sorted them:
  0.1 ms with 100 rows pending, 2 ms with 10,000, 81 ms with 100,000 and 164 ms with 800,000. The index on time and id
  removes it (0.1 ms with 800,000 pending).
- **The replay's rows for the job store are withdrawn.** It gave 900 to 3,100 deliveries per second with one job per
  claim and 4,100 to 10,400 with ten, from a claim of 0.3 ms. The real claim sends about ten statements and takes
  2.7 ms, so those rows overstated the job store.

### Measured: write-ahead log per event

The log a path writes does not depend on how busy the machine is. Measured after a checkpoint on one connection, over
20,000 deliveries or publishes each, with a payload of about 180 bytes. One delivery is one run of one consumer:

| Bytes of log | Outbox and inbox | Job store |
|---|---|---|
| Publishing an event with one consumer | 600 | 640 |
| Publishing an event with three consumers | 600 | 1,820 |
| One delivery, event with one consumer | 2,520 | 1,520 to 1,590 |
| One delivery, event with three consumers | 1,700 | 1,520 to 1,590 |
| **An event with one consumer, published and delivered** | **3,120** | **2,160 to 2,230** |
| **An event with three consumers, published and delivered** | **5,700** | **6,380 to 6,590** |

With one consumer the job store writes about 30 % less. With three it writes about 14 % more, because the payload is
stored three times. The transactions per second of a publish spread too widely on the busy machine to compare: 5,300
to 11,700 for one outbox row and 6,100 to 12,600 for one job row, on one connection.

### Counted: rows written per event

With *k* consumers of one event, from the statements of the three stores:

| | Outbox and inbox | Job store |
|---|---|---|
| Rows inserted | 1 + *k* | *k* |
| Row versions written until all consumers are done | 3 + 2*k* | 3*k* |
| Copies of the payload | 1 | *k* |
| Commits after the publisher's | about 1 + *k* | between 1.1*k* and 2*k* |

Up to three consumers the job store writes no more row versions than the outbox with its inbox; from four on it writes
more. The payload is stored once per consumer.

## Consequences

Good:

- One store, one worker, one lease, one retry rule and one purge for everything that runs later. About 1,270 lines of
  the outbox package go, and the documentation explains one mechanism.
- The three duplicate windows of ADR-0022 close for consumers in the handler form: a sibling that fails, a crash before
  the finalize, and a lease that ends while consumers still run.
- A slow consumer delays nothing but itself, up to the room of the queue.
- A failed delivery can be seen, counted and retried with the calls and the telemetry that exist for jobs.
- An event is delivered milliseconds after its commit on the node that published it (measured: 3 to 6 ms in the
  median), where the outbox waits for its next poll (half a second in the median).
- Events are durable on SQLite.
- The outbox does not move into `Elarion.Sql.PostgreSql`, as `docs/consolidation.md` plans. It goes.

Bad:

- One claim runs at a time per database. Measured at ten nodes, that is a ceiling of 2,700 to 3,200 starts per second,
  which the application's jobs and all deliveries share, and which more nodes do not lift. The outbox has no such
  ceiling: with bare consumers that do nothing it delivered 11,000 events per second at ten nodes. A backlog of short
  deliveries, as after an outage, can therefore drain more slowly than today on several nodes.
- The payload is stored once per consumer. From three consumers on, an event costs more log than today, and from
  four on more row versions.
- The consumers of an event are fixed when it is published. Today an event without a role is matched to the consumers
  the delivering node knows, so a consumer that is deployed later still gets the events that wait.
- A consumer that is renamed while deliveries wait leaves them as jobs of an unknown name, with the warning jobs give.
  Today a renamed event type parks the rows that wait.
- The order of the consumers of one integration event is gone.
- A consumer that returns an error where trying again cannot help is no longer tried ten times.
- It breaks hosts: the package `Elarion.Messaging.Outbox`, `OutboxOptions` and the section `Outbox` go, and an
  instance that should deliver nothing sets `Elarion:Jobs:RunWorker` instead of `Outbox:RunDeliveryWorker`. An
  application that uses events and no jobs gets the two tables of the job store instead of the two of the outbox and
  the inbox.

## Open questions

Each with what would answer it.

1. **Which store delivers more at one node, like for like?** Answered on 2026-12-22: the job store. With the same
   guarantees on both sides, the outbox with the inbox and the consumer's transaction against a transactional job, and
   with the index of version 3, the job store delivers 2,256 to 2,372 per second and the outbox 663 to 744 when the
   consumer does nothing; 1,804 against 241 with 1 ms of work and 905 to 1,016 against 88 with 5 ms (the outbox's rows
   with work, and the job's with 1 ms, are one quiet run each). So there is no duration at which the two are equal, and
   the bar, at one node no fewer deliveries than the outbox, is met. Against the bare consumer the two are equal somewhere
   below 1 ms of work. Not measured: like for like at three and ten nodes, where the outbox gains with every node, and
   several consumers per event.
2. **How does the claim become cheaper?** Answered on 2026-12-22, with the first two of three ways:
   - *Fewer round trips: done.* The claim leaves out what the poll's read did not find, and takes the lock and renews the
     worker in one statement. A claim for one queue waits four times for the database instead of about ten times.
   - *Fewer claims: done, in another form.* A worker does not wait until half of its room is free, which would hold back
     a job for a place that is free. It counts its free places once the claim holds the lock; what ended while it waited
     for the lock is free then, and a claim takes ten jobs instead of five.
   - *A claim of its own for the queue `events`: not done.* It is a second claim path in the job store without the
     store-wide lock. The lock is there because a claim decides keys and limits across nodes and sweeps the jobs of lost
     workers. A delivery has no key, and the room of `events` is per node, so of these only the sweep concerns it, and
     the ordinary claim does that. It is what is left if the ceiling is ever too low.

   The bar, with ten nodes and consumers that do nothing no fewer deliveries than the outbox delivers at one node, is met
   with a small margin: the medians are 3 % and 11 % above the outbox's, and the ranges overlap. Whether the outbox's
   rate at ten nodes has to be matched is a decision, not a measurement: nothing in the tier this framework is built for
   needs 11,000 deliveries per second.
3. **How much room does the queue `events` get by default,** and is it set like any queue under
   `Elarion:Jobs:Queues`? Answered: ten on each node, as many as a node has for its other jobs, and `PerNode` of the queue
   sets another number. With ten, one node delivered 2,667 events a second to a transactional consumer and with twenty
   3,628 to 3,675.
4. **What happens to the outbox rows that wait when a host is upgraded?** Either the host turns them into jobs when it
   starts, which needs the consumers and so cannot be a migration step in SQL, or the old delivery worker stays for one
   release and only drains. Answered: neither. The old build drains its own table before the upgrade, and the changelog
   gives the query that shows it is empty. A worker for one release would be a second way of delivery to maintain and to
   take out again.
5. **Does `[ConsumeEvent]` need a stable name,** as `[Job]` has one, or is the consumer id with the aliases of jobs
   enough? Answered: it can have one, `[ConsumeEvent(Name = …, Aliases = …)]`. Without one the name is made of the
   consumer id, so a renamed class needs its former name in `Aliases`.
6. **Which roles does a process hold on SQLite,** where there is one node and no role lease in the database? Answered: those
   whose lease the host registers (`IRoleLease`), as on PostgreSQL. A host with none holds no role, and a job that names one
   waits.

## Rejected alternatives

- **Jobs as outbox messages.** Rejected in ADR-0221, and nothing here changes that.
- **One message type in the API,** with a job as a command message and an event as a published message. It hides who
  knows whom, and the buses that have it added a second mechanism for long work all the same.
- **Keep both stores and share the copied pieces**: the retry delay, the tenant label, the trace, the purge loop. It
  removes perhaps a hundred lines and keeps two tables, two workers, two leases and the duplicate windows. It is what
  remains if the claim cannot be made cheap enough (open question 2), and the tenant label is shared either way
  (ADR-0224).
- **Repair the outbox**: a status per consumer, a lease that is renewed, several groups at once, retry rules per
  consumer. ADR-0022 said of the first: "Per-consumer status columns on the outbox row would *be* the inbox". All
  four together are a second job store.
- **One job per event that runs all its consumers.** It brings back the fault of one row for several completions: a
  consumer that fails makes its siblings run again.
- **One row for the event and one small row per delivery,** so that the payload is stored once. That is two tables
  again and a join in the claim. At the scale this framework is built for, a payload per consumer costs less.
- **Keep the order by letting each delivery enqueue the next.** One consumer that fails would then hold back the
  others, which is the coupling this record removes.

## Found on the way

- The outbox's claim that sorted its backlog was a fault of its own and did not wait for this record. Version 3 of
  the outbox's migration stream adds the index.
- `docs/capabilities/coordination.mdx` and ADR-0073 said that the outbox claims with the leased work primitive. It has
  claimed with a statement of its own since ADR-0145; both were corrected with the index.
