---
type: Architecture Decision Record
title: "ADR-0315: Stored work a build cannot read waits for one that can"
description: "A message, a job, an event, a journal entry or a workflow run whose stored payload a build cannot read has not failed: it waits up to an hour for a build that reads it, uses up no attempt, and neither the log nor the stored error has anything of the payload."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T12:00:00Z }
status: stable
---
# ADR-0315: Stored work a build cannot read waits for one that can

- Status: Accepted
- Date: 2026-12-29
- Amends: [ADR-0252](0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md) (a second reason to wait without
  using up an attempt)
- Related: [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (queues and
  journals), [ADR-0241](0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md) (a run that stalls),
  [ADR-0316](0316-a-generated-client-passes-what-it-does-not-know.md) (the same question for a page),
  [spec 0161](../../specs/0161-stored-work-a-build-cannot-read.md)

## Context

The rows of a queue, a journal and a workflow outlive the build that wrote them. A deployment that changes a type, one that
is taken back, and the moments in which the old and the new process both run let a build meet a payload it cannot read.
Reading the code showed what happened then:

| What cannot be read | What happened |
| --- | --- |
| The command of a job | It ended as failed at once, although the build before or the next one could have run it. |
| A message or a journal entry | It used up its ten attempts, in about a quarter of an hour. |
| The input of a workflow run | The run ended as failed at once. |
| The alarm of a durable object whose state cannot be read | It used up its ten attempts, as a message does. |
| A message or a job of an unknown name | It was left alone, with a warning. This is the right answer. |
| A workflow run whose recorded answers do not fit | It stalled, and a node of another build tried it again. Also right. |

The reason in the log and in the stored error was the message of the serializer. A converter or a constructor may quote the
value there, so content of a message or a job could reach the log and whoever reads it.

## Decision

1. **A payload a build cannot read is no failure of the payload.** It is put back without using up an attempt, as a name the
   build does not know is left alone. This holds for messages, jobs, integration events, journal entries, the alarm of a
   durable object and what a consumer outside the application takes. The other messages go on, except those that keep an order
   with it.
2. **It waits an hour.** It is due again after five seconds, and then after as long as it has waited, up to a minute. After an
   hour it is dead with `queue.unreadable`, on a job `job.unreadable`, and an operator can send it again. An hour is enough
   to notice a deployment that went wrong and to take it back or repair it.
3. **A workflow run stalls instead.** It has a state for this already: a run whose input cannot be read stalls as one whose
   recorded answer cannot be read, and goes on when a node of a build that has not tried it yet starts. Such a node looks
   again every hour, for a run that the old process stalled while both ran.
4. **What is said of it has nothing of it.** `UnreadablePayloadException` names the type and the member, and where the read
   failed. It does not carry the exception of the serializer, whose message and path may quote the content.
5. **It costs nothing while everything can be read.** The wait is a column that is written only for such a message. There is no
   timer, no lock and no statement for it, so an application on one node pays nothing.

## Consequences

- A bad deployment loses no stored work for an hour. Without this, a developer had to ship a new enum value in two releases.
- A payload that really is broken is dead after an hour instead of at once (a job) or after a quarter of one (a message). The
  first try logs a warning.
- A build still drops a **member** it does not know from a payload it can read. The serializer cannot tell a member of a newer
  build from one that was removed.
- The state of a durable object and a setting value cannot wait when a caller waits for the answer: that call fails.
- `OpenAsync` of a layer over the queue or the journal only reads. What it throws says that the message cannot be read.

## Set aside

The first design covered everything an application releases, and was built in full on the branch
`feat/contracts-between-releases` ([pull request 419](https://github.com/swimmesberger/Elarion/pull/419)):

- a comparison of the operations, HTTP APIs, events and stored payloads with a committed copy of the last release, with a
  warning `ELCON001` for each break and a command that accepts one;
- `contracts check`, which asks the database what a build cannot read, in place of `workflows check`;
- former names of an operation (`Aliases`);
- a conflict of its own for an idempotent command whose stored answer cannot be read;
- a look for stalled runs every minute instead of every hour.

It was about five times the code of what is here. Most of it protects clients an application does not deploy itself, and
several nodes, and Elarion's applications have neither today. It has a price even where it is not used: each new store has to
describe its contracts, and a change of the framework that alters a description has to be accepted, at a time when Elarion
promises no compatibility. Look at it again when an application has clients it does not deploy together with the server,
such as a public HTTP API, or shortly before 1.0.

## Rejected alternatives

- **Fail as before, and let an operator send the dead ones again.** A job cannot be told apart from one that failed for a
  reason of its own, and nobody looks at dead messages in the first minutes after a deployment.
- **Wait for ever.** A payload no build will read again would stay in the queue and hold its key without anybody noticing.
- **Put the payload back on unknown members too.** Then a build could not read a row with a member it has dropped.
- **A version number on each payload.** Every message would carry one, and every reader would need the older shapes. The names
  are the versions: a new shape that does not fit gets a new name.
- **The closest existing block** is the postponement of ADR-0252. A handler asks for it after it has read the message, and names
  the time itself. Here no handler runs, and the time comes from how long the message has waited.
