---
type: Research note
title: "Durable work in consuming applications: what they built because the framework had no durable job"
description: "What nine applications built on Elarion do today for work that outlives a request: hand-written queues, interrupted-run sweeps, polling for a commit, reminder scans and in-memory chains, which features each needed, and which of them should stay a reconciler."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-16T12:00:00Z }
status: draft
---
# Durable work in consuming applications: what they built because the framework had no durable job

Scope: how applications that already use Elarion run work that outlives a request. The note is input for
[Durable work](../durable-work.md) and decides nothing. The applications are not named: the framework stays
independent of each of them, and only the shape of the need matters here.

Method: the source of nine applications was read on 2026-12-16, in the working copies of one machine, on
whatever branch was checked out. Their repositories are private, so the claims cannot be followed to a public
URL. Nothing was run. The largest application was read by a separate agent; the claims this note relies on most
(the in-memory chain, the sweep at start, the merge of pending requests, the commit before a send) were checked
against its code. A sentence marked "(inferred)" is a conclusion of this note.

## 1. The applications in numbers

| Fact | Count |
|---|---|
| Applications read | 9 |
| On PostgreSQL / on SQLite | 6 / 3 |
| That publish an integration event through the outbox | 1 |
| That use the in-memory one-off job (`IJobScheduler`) for user-visible work | 1 |
| That wrote a queue of their own | 2 |
| That sweep interrupted runs to "failed" at start | 3 |

Two of these decide more than the rest (inferred). The published advice for durable one-off work is "publish an
outbox event"; one application in nine has an outbox at all. And a store that runs only on PostgreSQL would not
reach a third of them.

## 2. The mechanisms

### A media queue (SQLite, one node)

A hosted service claims queued rows oldest first and runs up to a user-set number of actions at once. A run takes
minutes to hours and owns an operating-system process. The application's own decision record says why it is not
the framework's scheduler: that one is in memory, and its documentation places queue-style work outside it.

- A table of jobs (kind, parameters as JSON, result, error, three timestamps, the job it retries) and a table of
  steps. The steps are a timeline for the user, not checkpoints.
- A run interrupted by a restart is marked failed. The record is explicit that a half-done encode cannot be
  resumed, so running it again unasked would be wrong.
- Cancel reaches the running action; progress is throttled, sent as a client event, and the row keeps the result.
- A job may be pinned to a runner that is offline; it then waits instead of failing.
- About a third of the file maps a job kind to its parameter type, its action and its result type by hand.

### AI generation runs (PostgreSQL)

A handler inserts a row and enqueues an in-memory job in the same transaction. The job may start before the
commit, so it first polls for its own row, up to forty times, 250 ms apart. Status, progress and a step text are
columns the job writes. At each start, a one-time job marks every queued or running row older than three seconds
as failed and asks the user to start again.

### Mail delivery (PostgreSQL, several nodes)

The one durable queue built for several nodes: a table of messages, a table of attempts, first-in first-out per
sender, several senders in parallel, a ladder of delays with a deadline, a request id with a fingerprint so a
repeated request is one message. "Submitting" is committed before the send. A run that stops after that commit
becomes *uncertain* and an administrator decides, because sending twice is worse than asking.

### Deployments and backups (PostgreSQL, one node)

Two in-memory queues in front of runs of several minutes.

- One run per target at a time, a cap over all targets and a cap per group.
- One pending slot per target. A further request joins it, and the merge never comes out weaker than either
  request: lists are united, the stronger trigger wins.
- A backup and a deployment of the same target exclude each other, across the two queues.
- Output is shown line by line while the run goes on, from the memory of the node that runs it.
- At start, every queued or running event is set to failed. A *queued* deployment is lost although nothing of it
  had begun.

### Chains (PostgreSQL, one node)

"Back up, then deploy", "back up a last time, then delete the tenant", "deploy, then restore, for each target".
They live in memory. The code says what that costs and why it was accepted: a process that dies between the two
steps loses the second, and more "would mean a durable job table this feature does not justify". The third chain
keeps its status in a setting and asks an operator to press the button again after a restart.

### Waiting for the outside world

One job polls every five minutes, for up to seven days, for a domain the user is buying at another provider. It
is a wait for an external event, written as a recurring job over a marker row.

### Reminders (PostgreSQL and SQLite)

Three applications look for due rows on a schedule (a feeding every five minutes, an appointment every hour, recurring
invoices every day) and stamp the row. In the hourly one, the stamp is set after the sends are *attempted*: a mail that
failed is logged and never sent again. The same application sends invitations inside its handlers and calls that
best-effort.

## 3. What each needed

| Need | Media | AI runs | Mail | Deploy, backup | Chains | Outside event | Reminders |
|---|---|---|---|---|---|---|---|
| Survives a restart while queued | has | lacks | has | lacks | lacks | has | has |
| Starts only after the commit | has (by the row) | polls for it | has | n/a | n/a | n/a | n/a |
| Retry with a delay | by hand | lacks | has | lacks | lacks | n/a | lacks |
| "Do not run again by itself" after a crash | has | has | has (uncertain) | has | n/a | n/a | n/a |
| One at a time per key | | | has | has | | | |
| Merge with the pending request | | | by request id | has | | | |
| A limit on parallel runs | user-set | | per sender | global and per group | | | |
| Cancel | has | | has | lacks | | | |
| Progress for the user | has | has | | has | has | | |
| Several steps | timeline only | timeline only | | fixed order | has | | |
| Wait for days | for a runner | | | | | has | |

## 3a. Recurring work

Read on 2026-12-17 in the newest working copy of each application, for the question whether a recurring job is the
application's work or one process's.

| Fact | Count |
|---|---|
| Recurring jobs (`[ScheduledJob]` with a schedule) | 22, in five applications |
| That act on the memory of one process (`Placement = EveryNode`, with the reason in a comment) | 1 |
| With a cron expression | 0 |
| With an overlap policy other than `Skip`, a misfire policy or `MaxConcurrentRuns` | 0 |
| With a `Group` | 1 |
| At an interval under a minute | 5: three poll a table of waiting work, two drive something forward every 30 seconds |

- The daily ones use `FixedRate = "1d"`, which starts with the process: they run at every deployment and then at that
  time of day. One of them generates recurring invoices.
- One further job runs once, three seconds after the start, and marks interrupted work as failed.

## 4. What follows (inferred)

1. **Enqueueing in the unit of work is the first need.** One application polls for a commit, another defers to a
   channel and loses the request on a restart. Writing the job on the session removes both.
2. **"What happens to an interrupted run" is a property of the job.** A mail or an import runs again; an encode,
   a paid generation and a deployment stop and say so. A default that always retries would be wrong for half of
   the mechanisms above.
3. **Long runs are normal.** Minutes to hours, so a lease must be renewed while the work runs, and a worker must
   not hold a transaction or share a single-file pipeline with events.
4. **Progress is part of the feature.** Four of the mechanisms built status, progress or a log for the user.
5. **One at a time per key, with one pending request that absorbs others,** is needed as often as a retry.
6. **Recurring work is nearly always the application's.** It should run once per cluster and not be lost, and most of
   the options of `[ScheduledJob]` are never used. The polls under a minute are queues without a queue.
7. **Chains are short.** Two or three steps, each already a job or a command; none needs a graph. They were left
   in memory because the durable table was not there, not because losing them was acceptable.
7. **Reconcilers stay reconcilers.** Certificate renewal, desired-state passes, polling for updates and orphan
   sweeps compare what is with what should be. A pass that is lost costs nothing, and a recurring job is the right
   shape for them.

## Could not verify

- Whether the applications' main branches differ from the branches read.
- How often interrupted runs occur in production; the code shows only that each application prepared for them.
- Whether backup output is streamed while a backup runs or only written at its end.
