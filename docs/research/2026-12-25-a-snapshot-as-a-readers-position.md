---
type: Research note
title: "A snapshot as a reader's position: where it breaks, and a sequencer as the rival"
description: "An attempt to break the journal of ADR-0275 on PostgreSQL 18: windows between two snapshots with a lock per key, tried with savepoints, prepared transactions, crashes, a standby, a restored dump, an upgrade and logical replication; its cost against a sequencer that numbers entries after the commit; partitions, the lock table's limit, and the rule for handing a failing key to a queue."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-25T17:00:00Z }
status: draft
---

# A snapshot as a reader's position: where it breaks, and a sequencer as the rival

Question: does the journal of
[ADR-0275](../decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md), points 9 to
14, keep its promises? Its reader stores a PostgreSQL snapshot as its position, and an append holds a lock on its key
until the commit. This note is input for that decision. The
[note on streams inside PostgreSQL](2026-12-25-streams-inside-postgresql.md) explains the commit order problem.

Method: experiments on PostgreSQL 18.7 in one container with two CPUs, and PostgreSQL's documentation and source. A
sentence marked "[test]" was tried here, "(inferred)" is a conclusion, and other claims carry the key of a source.
[What was run](#what-was-run) describes the setup and its limits.

## Answer

- **The core idea is right.** With a lock per key taken before the number, windows between two snapshots lost, repeated
  and reordered nothing in nine runs with 625,430 entries [test].
- **It is right only under six rules that ADR-0275 does not state.** Each broken rule loses, repeats or reorders entries
  without an error. Two of them were broken by accident while writing this test.
- **A dump restored into a new server breaks it.** New entries were lost for good, others came late or twice [test]. A
  repair exists and lost nothing [test], but it must run before the first append.
- **A sequencer has the same guarantees with a plain number as the position.** It needs no repair after a restore. It
  costs about 50 to 60 percent more log per entry, and slows down behind a long write transaction.
- **Recommendation: the sequencer,** run by whichever reader polls, not by a process of its own. See
  [Snapshot or sequencer](#snapshot-or-sequencer).

## Where the snapshot position loses, repeats or reorders

All cases are [test] unless marked.

| Case | Effect | Rule that prevents it |
| --- | --- | --- |
| The statement that takes the new snapshot waits for the position's row while another node moves it. It goes on with its old snapshot, so the upper end lies before the lower one | 189 of 68,137 entries twice, 170 out of order, in one run | 1 |
| Only the last snapshot and a number are stored, and the process dies between two pages. The next one takes a new upper snapshot and continues behind the number | An entry with a lower number that committed in between is lost | 2 |
| The reader's transaction already has a transaction id when it takes the snapshot, and later appends to the same journal. A snapshot leaves out the id of its own transaction [src-procarray], so the entry counts as seen | The reader's own entry is lost | 3 |
| The page is read under `REPEATABLE READ` with an upper snapshot from another session | Entries between the two snapshots are lost | 4 |
| The snapshot is taken on a standby. There the list of running transactions is always empty, because PostgreSQL keeps those ids in another field [src-procarray] that `pg_current_snapshot` does not read [src-xid8] | An entry whose transaction was open is lost | 5 |
| A dump is restored into a new server | Lost, late and twice, see [below](#restore-and-other-moves) | 6 |

The rules:

1. **Lock the position first, take the snapshot in a later statement.** Or let the update name the complete old position.
   A waiting update then finds no row [test]. `pg_snapshot` has no `=` operator [test], so compare it as text or add a
   version number.
2. **The position is three values:** the lower snapshot, the upper snapshot and the number inside the window. The upper
   one is committed before, or together with, the first page.
3. **Open a window in a transaction that appends nothing,** or before the transaction has an id.
4. **Read pages under `READ COMMITTED`,** in a statement that starts after the upper snapshot was taken.
5. **Never take a position on a standby.**
6. **Compare the server with the stored one** before the first append and the first read.

### Traps on the append side

These break the order of a key, not the delivery. A sequencer has them too, because it also relies on the lock and the
number.

| Case [test] | Effect |
| --- | --- |
| The key's lock is taken inside a savepoint that is rolled back, and the code believes it still has it. PostgreSQL releases it there [pg-locks] | Order of the key turned |
| The lock is taken in a `BEFORE INSERT` trigger; the identity column already has its number | Order turned |
| The sequence has `CACHE 10`, so each session takes numbers in advance | Order turned |
| A `REPEATABLE READ` or `SERIALIZABLE` writer took its snapshot before the lock and only reads the state | Order of the numbers is right, but the content is stale: version 0 after version 1. If it also updates the row, PostgreSQL ends it with a serialization error |

So the append must be one function of the library that takes the lock in a statement before the insert, on a sequence
without a cache, and that does not remember locks across a rolled back savepoint.

### What held

- **Savepoints.** The stored id is that of the top transaction, also inside a savepoint, and that is the only kind
  `pg_visible_in_snapshot` answers for [pg-info]. The row's own `xmin` is a different number and must not be used [test].
- **Prepared transactions.** The entry stays out of every window and the key stays locked until `COMMIT PREPARED`, also
  after a crash of the server [test].
- **Commit and lock.** A commit first leaves the list of running transactions and then releases its locks [src-xact],
  also for prepared transactions [src-2pc]. So the next writer of a key commits after the first one is visible.
- **Synchronous replication.** While the commit waits for a standby, the entry is invisible and the key stays locked. If
  the wait is cancelled, it becomes visible although no standby has it [test].
- **Parallel query.** Leader and workers had the same snapshot [test].

## Restore and other moves

One journal of 73 entries with two readers, one between windows and one inside a window [test]:

| Move | System identifier | Stored ids | Result |
| --- | --- | --- | --- |
| Dump into a new server | New | In the future | **Broken** |
| Dump into the same server, another database | Same; the database's oid changes | Valid | Nothing lost or repeated |
| Standby promoted | Same, timeline 2 | Valid | Nothing lost or repeated |
| Point in time | Same, timeline 2 | Valid | Nothing lost or repeated |
| `pg_upgrade`, 18 to 18 | **New** | Valid; it carries the counter over [src-upgrade] | Nothing lost or repeated |
| Logical replication to a new server | New | In the future | **Broken**; also the identity sequence stood at 1, so an append failed with a duplicate key |

**What happens after the dump.** The old server's largest id was 5825, the new one was at 780. Eight entries were
appended before the first read:

- The reader between windows never got those 8, not even later.
- 25 old unread entries stayed invisible until the counter of the new server had passed their ids.
- At that moment 48 entries that had been read long ago came a second time, and the order in the keys broke.

**How to notice it.** Store the system identifier from `pg_control_system()` with the database's oid. A role without
rights can read it [test]. The timeline is not needed: the moves that change only the timeline are harmless. The
identifier also changes with `pg_upgrade`, where nothing is wrong, so the repair must be harmless there. A second,
cheap guard for each window: a stored snapshot whose upper end is above the current one stops the reader.

**A repair that loses nothing** [test], without rewriting entries. It works because `pg_visible_in_snapshot` only
compares its two arguments [src-xid8], so old ids and old snapshots stay comparable with each other on any server:

1. Before the first append, lock the journal and take its largest number *n* and the largest stored id *m*.
2. Close the current *epoch*: it holds the numbers up to *n*, and its last upper snapshot is `m+1:m+1:`.
3. Begin a new epoch with the new identifier, numbers above *n* and the lower snapshot `1:1:`. Set the sequence to *n*
   or higher.
4. A reader finishes its open window, reads one last window up to the end of the closed epoch, and goes on in the next.
   Every read is bounded by the numbers of its epoch.

Both readers got all 81 entries once and in order, and all 89 after the counter had passed the old ids. The same repair
worked after logical replication. **It fails when an application appends before it ran,** because those entries cannot be
told from the old ones (inferred). So it belongs into the start of the application, not into a runbook.

A position kept outside the database, in a file or another system, is wrong after a promotion or a point in time restore
in both designs (inferred).

## Cost of the snapshot position

**Open transactions are cheap** [test]. With slices as the first index column:

| Transactions open in the position | Size of a position | Empty read | First page of a window with 1,250 entries |
| --- | --- | --- | --- |
| 0 | 24 bytes | 0.01 to 0.07 ms, 3 pages | 0.5 to 0.8 ms |
| 100 | 824 bytes | 0.02 ms, 6 pages | 0.5 ms |
| 500 | 4,024 bytes, 1,649 stored | 0.06 ms, 6 pages | 1.5 ms |

An idle reader should not store a new position, or 16 slices write their snapshots for nothing (inferred).

**The first read over a long history needs a statement of its own** [test]. Two million entries, 125,000 in the slice:

| Statement, page of 100 | Custom plan | Generic plan |
| --- | --- | --- |
| The window condition of the prototype | 0.08 ms, 39 pages | **852 ms, 70,754 pages** |
| Slice, number above *p*, visible in the upper snapshot | 0.16 ms, 39 pages | 0.03 ms, 39 pages |

The generic plan reads and sorts the whole slice for every page. A prepared statement can switch to it after a few
executions. With the second statement one slice was read at 0.12 to 0.89 million entries a second, like reading by
position (0.37 to 0.86 million). It needs a second index, `(slice, seq)`, beside `(slice, xid, seq)`.

**Idle polling is no problem for ten readers of 16 slices** [test], three runs each, two CPUs, load 5 to 9:

| Statements a second | Snapshot | Number |
| --- | --- | --- |
| One slice, position and page | 16,300 / 25,300 / 25,400 | 24,700 / 25,300 / 25,100 |
| Which of the 16 slices have something | 36,100 / 36,300 / 36,600 | 42,900 / 43,600 / 43,400 |

Ten readers that ask ten times a second in one statement for all slices use about 0.3 percent of that. So the number of
slices is not limited by idle readers. One trap: joining the position to the journal in one statement gave a plan with
2 to 10 reads a second, in both designs. Read the position first and pass it as a parameter.

**The key's lock costs little** [test]. Appends a second, 16 connections, 200 byte body, empty tables:

| | Commit waits for the disk | It does not wait | Log per entry |
| --- | --- | --- | --- |
| No id, no lock, one index | 20,604 / 19,957 / 20,396 | 81,577 / 81,364 / 82,478 | 430 bytes |
| Id and two indexes, no lock | 16,752 / 10,783 / 10,869 | 34,475 / 34,283 / 34,443 | 550 bytes |
| The same with the key's lock | 16,504 / 13,944 / 12,840 | 26,153 / 26,273 / 26,434 | 550 bytes |

The first row sends one statement, the others send `BEGIN` and `COMMIT` as well, so it is not a clean comparison. With
random keys the lock costs one more round trip and no visible waiting.

## Snapshot or sequencer

The rival: an append writes its entry without a position. A *step* gives numbers to the entries it can see, in the order
of their insertion. The reader's position is that number. Two forms were built:

- **Update:** the step fills a column of the entry.
- **Move:** the append writes to an inbox table, and the step moves the entries into the journal under their number.

```sql
SELECT last FROM counter WHERE journal = $1 FOR UPDATE SKIP LOCKED;       -- no row: another node is doing it
WITH d AS (DELETE FROM inbox WHERE seq = ANY(ARRAY(SELECT seq FROM inbox ORDER BY seq LIMIT 1000)) RETURNING *)
INSERT INTO entries SELECT slice, $last + row_number() OVER (ORDER BY seq), at, key, body FROM d;
UPDATE counter SET last = last + $count WHERE journal = $1;               -- same transaction
```

The row lock alone makes it right, so no lease is needed, and any reader can run the step before it reads. The numbers
have no holes, and a later number is never visible before an earlier one, because the steps commit one after the other
(inferred). The key's lock at the append stays necessary. An open transaction stops nobody, as with the snapshot.

Ten runs of the update form with the same mix lost, repeated and reordered nothing among 693,567 entries [test].

| | Snapshot | Sequencer |
| --- | --- | --- |
| Position | Two snapshots and a number, up to kilobytes | One number |
| Rules a reader must follow | Six, broken silently | Read above the number |
| Distance of a reader | Needs a count over the window | A subtraction |
| Dump into a new server | Lost and repeated; needs epochs | Correct without a repair: 60 numbered and 40 open entries went on as 1 to 120 [test] |
| Logical replication | Needs epochs and the sequence | The counter is a row and is copied; number what is left before the first append (inferred) |
| Reading on a standby | Loses entries | Right for reading (inferred) |
| Log per entry | 550 bytes | 835 to 842 (update), 874 to 877 (move) |
| Appends a second, commit waits | 16,504 / 13,944 / 12,840 | Update 9,320 / 16,377 / 9,894; move 10,081 / 14,898 / 13,466 |
| Speed of numbering alone | None needed | 324,000 to 421,000 a second |
| Delay beside a 35 second write transaction, median | 17 / 15 / 10 ms | Update 37 / 31 / 19 ms; move 52 / 46 / 35 ms |
| The same, 99th percentile | 148 / 125 / 105 ms | Update 590 / 269 / 235 ms; move 326 / 248 / 273 ms |

The delay rows had 430, 536 and 948 appends a second to each table, on a loaded machine, so compare only columns.

**Where the sequencer is worse:**

- **A long write transaction makes its step slower.** The rows it has numbered cannot be cleaned up while that
  transaction runs, and each step walks over them. After about 35 seconds a step took 10 to 16 ms, and 0.35 ms after the
  end in the quietest run [test]. This grows with the entries written meanwhile, so an hour at 1,000 a second means
  steps of about a second (inferred). The snapshot reader stayed flat.
- **More writes.** Each entry is written twice.
- **A bad plan can stall it.** In one of three runs at full speed, the update form fell behind by 188,070 entries: one
  step took 8 seconds, right after the table had been emptied. The cause was probably outdated statistics (inferred).
  The move form kept up in all three. At 5,000 appends a second both kept up in every run, with steps of 0.1 to 0.5 ms
  at the median.

**Recommendation: the sequencer in the move form.** The snapshot is faster and more elegant, but its speed is not needed
at one to ten nodes: both designs were above 9,000 appends a second on two CPUs. What it costs instead is hard to see:
six rules that fail silently, and a restore that loses entries when one step is forgotten. A position an operator can
read, a backup that simply works and partitions by number (below) are worth the extra log. If ADR-0275 keeps the
snapshot, it should state the six rules, build the epochs from the first version and refuse a standby.

## Partitions

The window has no time in its filter, so PostgreSQL cannot leave out partitions [test]. 91 daily partitions, one slice,
an empty read:

| | Run | Plan | Partitions read |
| --- | --- | --- | --- |
| By time, no time in the filter | 7.3 to 12.9 ms | 4.8 ms custom, 0.07 ms generic | 91 |
| By time, with a lower time | 0.04 to 0.12 ms | 0.3 ms custom, 7.5 ms generic | 1 |
| By number, with a lower number | 0.05 to 0.07 ms | 0.07 to 0.18 ms | 1 |

The first form also took 185 locks for one read, 150 of them in the shared lock table.

**A safe lower bound is not obvious.** An unread entry can be old, because its transaction may have been open for long.
The bound tried here is a number: read the sequence, then take a transaction id *t*, and use that number once every
transaction up to *t* has ended in the lower snapshot. The append must take its id before its number. Two shorter forms
lost entries [test]:

- **With the snapshot's upper end instead of a new id:** 5 to 7 entries lost in each of three runs. Transactions above
  the upper end can already be running.
- **With `SELECT last_value` from the sequence:** 1 entry lost in two of three runs. PostgreSQL writes a value 32 ahead
  into the row for a moment while it logs [src-sequence]. With `pg_sequence_last_value`, which locks the page, three
  runs lost nothing.

With the sequencer in the move form the journal can be partitioned by its number, and `position > p` is the bound
(inferred).

**Removing a partition** [test]:

| Command | Lock on the journal | Beside readers and writers |
| --- | --- | --- |
| `DROP TABLE` | `ACCESS EXCLUSIVE` | Waits for every open transaction that read the journal, and all writers wait behind it |
| `DETACH ... CONCURRENTLY`, then `DROP` | `SHARE UPDATE EXCLUSIVE` [pg-alter] | Waits for the reader; writers go on |
| `CREATE TABLE ... PARTITION OF` | `ACCESS EXCLUSIVE` | Writers wait |
| `ATTACH PARTITION` | `SHARE UPDATE EXCLUSIVE` | Writers go on (inferred from the lock) |

So: create a table and attach it, detach concurrently and drop. The concurrent form has limits, all [test]:

- It does not run in a transaction block, and not when a default partition exists.
- If it is cancelled while it waits, the partition stays half detached, and no other can be detached until `FINALIZE`.
- Without a default partition, an append with no matching partition fails, and with it the business transaction. So
  partitions must exist well ahead.

## Locks

- **The lock table is a limit for all sessions.** With default settings, one transaction could hold 14,912 key locks.
  The next one failed with "out of shared memory", and so did an append and a `CREATE TABLE` of another session [test].
  The documented size is `max_locks_per_transaction` for each allowed connection [pg-lockconf], 6,400 by default;
  anything above is luck.
- **Collisions only cost waiting.** Two keys with one hash wait for each other and can deadlock, but nothing is
  reordered (inferred). Among 5 million keys, 64 bit hashes had no collision and 32 bit hashes had 2,854 [test]. Use the
  64 bit form, with the journal's name in the hash. The one bigint and the two integer forms do not share locks [test].
- **A row per key as the lock** has no limit: 100,000 rows were locked in 0.04 s with 5 entries in the lock table [test].
  It costs a row per key for ever and a write per append (inferred).
- **For a bulk append, lock the journal.** Every append takes a shared lock on the journal, and `AppendManyAsync` with
  many keys takes it exclusively instead of a lock per key. A single append waited for the bulk one [test]. The extra
  lock cost about a fifth of the appends when commits did not wait for the disk (21,102 to 21,332 against 26,153 to
  26,434 a second), and nothing clear when they did.

## Handing a failing key to a queue

Point 12 of ADR-0275 moves the failing entry and the later ones of its key to a queue. A later entry can overtake as
soon as a second page or node is involved. Two reader nodes, two slices and three queue workers, with crashes, three
runs of 4,000 to 9,320 entries per rule [test]:

| The reader sends an entry to the queue when its key | Out of order |
| --- | --- |
| failed in the same page | 644 / 586 / 600 |
| has a message, asked before the position was locked | 6 / 9 / 0 |
| has a message that is not dead | 117 / 271 / 351 |
| **has any message, asked after the position was locked** | **0 / 0 / 0** |

No rule lost or repeated an entry. The exact rule:

1. The queue belongs to one reader. Its key is the journal's key, it is in order, and only this reader's page
   transaction sends to it.
2. In one `READ COMMITTED` transaction, the reader locks its slice's position and checks its lease. **In a later
   statement** it asks which keys of the page have a message left, waiting, running, delayed **or dead**.
3. It goes through the page in order. An entry whose key has a message, or failed earlier in this page, is sent. Any
   other is handled inside a savepoint. If that fails, the savepoint is rolled back, the key is marked and the entry is
   sent.
4. Effects, messages and the new position commit together.
5. A receiver removes its message in the transaction of its effect. So "no message left" means that all earlier effects
   are visible.
6. A dead message keeps its key until an operator finishes or skips it. Sending it again keeps its place.
7. Resetting a reader deletes its messages in the same transaction (inferred).

This holds for effects in the same database. A call to another system that outlives its lease can still arrive late
(inferred). A busy key can stay in the queue for long, because each new entry finds the previous one there: 45 to 69
percent of all entries went through the queue in this test, where every 23rd failed.

## What was run

PostgreSQL 18.7 from `docker.io/library/postgres:18`, one container with two CPUs; further servers for the restore and
the replicas ran inside it. The stress runs had 20 connections for 25 seconds: plain transactions, savepoints, prepared
transactions, `REPEATABLE READ` and `SERIALIZABLE` writers, a rollback in one of twenty, a transaction open for 8
seconds, readers that append themselves, and two nodes per reader with a crash in one of ten steps. The three ways ran
beside each other on the same entries.

The machine had 14 cores and other work. Its load was 10 to 20 in the stress runs, 100 to 300 in the hand-over runs, 28
to 36 in the delay runs, and 4 to 17 for the appends. Results about correctness do not depend on that. Times compare
designs within one round and are no capacity.

## Could not verify

- `pg_upgrade` between two major versions. Only 18 to 18 was run; the source copies the counter in every case.
- A standby that lags and is promoted, and a failover with synchronous replication. Position and entries should fall back
  together, since both are in the same log.
- The sequencer after a promotion, a point in time restore, an upgrade or logical replication, and reading on a standby.
- The move form in the stress runs. Only the update form ran there; the move form was compared by speed and delay.
- The step behind a transaction that stays open for longer than 35 seconds.
- Partitions by number under a running sequencer, and removing partitions under load instead of step by step.
- The `last_value` race was seen directly once in 27,061 reads. That it caused the two lost entries is a conclusion from
  the source and from the runs after the fix.
- How Npgsql handles `pg_snapshot` and `xid8`, and when its prepared statements get the generic plan.
- Managed PostgreSQL services, where `pg_control_system()` may be restricted.

## Sources

PostgreSQL source at commit `e2b196df447528a9a0a640c551d5d5dcc41110d1` of `REL_18_STABLE`, documentation of version 18,
both read on 2026-12-25.

- [src-xid8] `pg_current_snapshot` and `is_visible_fxid` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/utils/adt/xid8funcs.c>
- [src-procarray] `GetSnapshotData` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/storage/ipc/procarray.c>
- [src-xact] `CommitTransaction` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/access/transam/xact.c>
- [src-2pc] `FinishPreparedTransaction` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/access/transam/twophase.c>
- [src-sequence] `nextval_internal` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/backend/commands/sequence.c>
- [src-upgrade] `copy_xact_xlog_xid` in <https://github.com/postgres/postgres/blob/e2b196df447528a9a0a640c551d5d5dcc41110d1/src/bin/pg_upgrade/pg_upgrade.c>
- [pg-info] <https://www.postgresql.org/docs/18/functions-info.html>
- [pg-locks] <https://www.postgresql.org/docs/18/explicit-locking.html>
- [pg-lockconf] <https://www.postgresql.org/docs/18/runtime-config-locks.html>
- [pg-alter] <https://www.postgresql.org/docs/18/sql-altertable.html>
