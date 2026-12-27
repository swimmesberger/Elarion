---
type: Architecture Decision Record
title: "ADR-0132: A request brings a leased work row's next run forward in one guarded statement"
description: "BringForwardAsync makes recurring leased work rows due at the earliest time a minimum spacing after their last attempt allows, never later than they were due and never while they back off."
status: deprecated
superseded_by: 0275
---
# ADR-0132: A request brings a leased work row's next run forward in one guarded statement

- Status: Superseded by [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), point 14:
  a waiting message is brought forward by its key (was Accepted, implemented 2026-12-02)
- Date: 2026-12-02
- Related: [ADR-0073](0073-leased-work-rows.md) (leased work rows)

## Context

ADR-0073 packaged the claim and the lease-guarded finalize for queue-shaped tables. Its rows are done once: the
lease columns say who holds a row, and `LockedUntilUtc` doubles as the retry visibility.

A second kind of leased work row recurs: a mailbox fetched every ten minutes, a feed polled hourly. Such a row has a
consumer column that says when it is due next, used in `Eligible` (`row.NextRunAt <= now`), and the finalize writes
the next due time. Sooner or later something outside the worker wants the row to run before its interval: a person
changed something the worker has to carry out. The application then writes "make this row due sooner" by hand, and
the statement has four conditions that are easy to get wrong one at a time:

- requests must not start a run per request, so the next run is no sooner than a minimum spacing after the last one
  began;
- a request never makes a row due later than it already was;
- a row that waits out a retry backoff after failures is not pulled out of it;
- it is one statement over a set of rows, inside the requesting command's transaction.

The hand-written form is a nested SQL `CASE` in an `ExecuteUpdate` setter. The rule is the same for every recurring
row and belongs next to the claim.

## Decision

1. **`rows.BringForwardAsync(new LeasedWorkBringForward<TRow> { … }, ct)`** in
   `Elarion.EntityFrameworkCore.LeasedWork` is one `ExecuteUpdate` over the queryable it is called on. The request
   names the due column (`DueAt`, a `DateTimeOffset` property, nullable or not), the time (`NowUtc`), and optionally
   the column the claim stamps when an attempt begins (`LastAttemptAt`), the spacing (`MinSpacing`) and the rows
   that back off (`BackingOff`).
2. **The rule.** The target is `NowUtc`, or `LastAttemptAt + MinSpacing` when that is later. Only a row that is
   unscheduled (`DueAt` is null) or due later than the target is written; the statement returns how many were. A row
   matching `BackingOff` is never written.
3. **Backoff has two homes, and the helper respects both.** A backoff written as the finalize's visibility deadline
   (`VisibleAfterUtc`, ADR-0073) needs nothing: bring-forward does not touch the lease columns, and the claim does
   not take the row before the deadline however soon it is due. A backoff the due column itself carries (the failed
   finalize writes the retry time into it) is named by `BackingOff`.
4. **A row that is claimed while the request arrives is the finalize's business.** Its due time lies in the past and
   the worker's finalize overwrites it. The finalize therefore computes the next due time from the work still
   waiting, as an expression setter evaluated in its own statement, and not from the interval alone. The helper does
   not record requests.
5. Values are captured locals, so the provider sends them as parameters and every request shares one query plan. The
   spacing is added in SQL with `DateTimeOffset.AddSeconds`, which the relational providers translate.

## Consequences

- An application's request is a filter plus a request record; the spacing arithmetic and the "never later" guard are
  the framework's and are tested against PostgreSQL.
- The package stays pure EF Core and references no other Elarion package.
- The helper needs a column for the start of the last attempt when a spacing is wanted. Stamping it is one setter in
  `OnClaim`, which recurring rows usually have already.
- A request during a run is still the application's to detect (decision 4). It is the one part of the rule that
  depends on what the work is.

## Rejected alternatives

- **A requested-at column owned by the primitive**, which the finalize would compare with the claim time. It would
  give decision 4 to the framework, but adds a column to `ILeasedWorkRow` for every queue, including the ones that
  never recur. The work-based check in the finalize is also the more accurate one: it asks whether work remains, not
  whether somebody asked.
- **Marking a request on a claimed row by writing a due time after the claim time**, for a finalize helper to read.
  It gives the due column a second meaning during a run and depends on every finalize using the helper.
- **Using `LockedUntilUtc` as the due time of a recurring row.** It works for "not before", but the column is
  written only by the primitive under a lease guard, and a request from outside the worker would have to write it
  without one.
- **A static helper that returns the setter expression** for the application's own `ExecuteUpdate`. It leaves the
  "only rows that become due sooner" filter and the backoff exclusion to each caller, which is where the hand-written
  forms differ.
