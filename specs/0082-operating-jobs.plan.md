---
type: Plan
title: "Plan 0082: operating jobs"
description: "How spec 0082 is built: a module of operations inside Elarion.Jobs over the store's existing indexes, a pause row per queue that the claim reads, two columns for progress and state, a client event after the commit, a host command, and the module's UI package; with the choices the spec makes and the order of the pull requests."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-18T12:00:00Z }
status: stable
---
# Plan 0082: operating jobs

The plan names the choices the spec rests on and the order of the work. The data layout and the statements are added
with each pull request.

## Decided, and open to change

Each of these has a reasonable alternative. The spec is written for the first one named.

1. **The module is part of `Elarion.Jobs`, not a package of its own.** A package exists for a dependency or a
   different referencer ([Consolidation](../docs/consolidation.md), section 3), and the operations have neither. The
   Agents module does the same. *Instead:* `Elarion.Jobs.Operations`, which a host adds to get the operations. It
   would keep the operations out of the schema and the client of a host that does not want them; the switch of
   FR-004 does that too.
2. **The module is composed by default and gated by permissions.** Nobody holds a permission until the host grants
   it (FR-002). A host that calls `GrantAll(role)` grants these too, as it grants every permission. *Instead:* off
   until the host opts in. That is safer for a host that grants everything to one role, and costs a call for every
   other host.
3. **The operations may be MCP tools; the host chooses.** They declare the MCP transport, so one API serves a page, a
   script and an agent. Since [ADR-0234](../docs/decisions/0234-mcp-serves-the-operations-the-host-chooses.md) MCP
   serves only what the host's tool selection names, so a host that references `Elarion.Jobs` gets no new tool until
   it names the module `Jobs`. The earlier worry, tools nobody chose, is gone with that.
4. **`jobs.get` answers the stored command, `jobs.list` does not.** An operator who decides whether to retry a job
   needs to see what it would do. A command can hold personal data, so it is behind the permission of `jobs.get` and
   never in a list or a client event (FR-007, FR-029). *Instead:* a permission of its own for the command.
5. **Changes to many jobs take the list's filter, never a list of ids, and stop at a limit.** After an outage the
   operator names a kind and a time, not a thousand ids. The proposal for the limit is 1,000 jobs a call; the answer
   says whether more match, and the caller calls again (FR-011).
6. **A queue's pause is stored, and the claim reads it.** It holds across restarts and for every node (FR-014). The
   limits of a queue stay configuration; an operation that changes a limit is not part of this spec.
7. **A job has one state value, and a retry by an operator keeps it.** The job then goes on where it stopped
   (FR-023). A caller that wants a fresh start enqueues a new job. *Instead:* a retry clears it. That would make
   "run it again" start an hour of work from the beginning.
8. **Progress is written at most once in two seconds.** A loop that reports every row must not write every row
   (FR-022). The last report before the job ends is always written.
9. **The limit for a state value is 64 KB.** It is a cursor, not a result (FR-026).
10. **The page ships as the module's UI package inside the NuGet package**, as a packaged module's does
    ([ADR-0215](../docs/decisions/0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md)), built from
    `@swimmesberger/elarion-ui`. *Instead:* components inside `@swimmesberger/elarion-ui`. That would put a client of
    one module's operations into the package every application loads.
11. **`jobs status` fails only for stored names the build does not know that still wait or run.** Ended jobs of a
    removed handler are history and no reason to stop a rollout (FR-018).

## Decided while building pull request 1

- **Audit without a required trail** ([ADR-0239](../docs/decisions/0239-a-handler-can-be-audited-without-requiring-a-trail.md)).
  Plain `[Auditable]` would refuse every host with jobs and no trail. The changing operations declare
  `[Auditable(RequiresTrail = false)]`; the record names the job or schedule, the outcome, and for a change by filter
  the filter and the counts.
- **Newest first is by id.** A job's id is a version 7 UUID, so its order is the order of enqueueing, to the
  millisecond, and the primary key serves a list without a state.
- **One new index, `(state, id)`**, on `elarion_jobs` (stream version 4) and `elarion_catalog_jobs` (catalog version
  2). It serves "the failed jobs, newest first", which would otherwise walk past every succeeded job of the retention
  period. It is not partial, so a statement that binds the state can use it on both databases. It costs one more index
  entry per row version on the claim path; **not measured on PostgreSQL yet**, the load mode has to show it. No index
  serves a name, a queue, a key or a time range alone: they narrow what the state or the primary key gives.
- **A change by filter visits only the states it can act on** (retry: failed, interrupted, cancelled; cancel: waiting,
  running), answers `next` and takes `after`, so jobs it could not change do not make a script loop, and runs without
  a surrounding transaction, so each job commits on its own.
- **The list reuses `JobInfo`** and the keyset page request; its answer is a type of its own with the shape of a
  page, because the module's JSON metadata cannot describe a generic type. A page holds 20 jobs by default and 100 at
  most.
- **Lengths are checked in the handlers**, not by DataAnnotations: the validation decorator would be a second
  capability the module requires of every host.
- **The module's tenant rule is the one of `IJobs`:** the list and the changes by filter open the store and add the
  caller's label through the same two helpers `SqlJobs` uses.

## Decided while building pull request 2

- **A pause is a row of a table per store** (`elarion_job_queue_pauses`, in the catalog
  `elarion_catalog_job_queue_pauses`; job stream version 5, catalog stream version 3). A resume deletes the row.
- **A pause commits between two claims.** On PostgreSQL it takes the claim's lock before it writes, so once the call
  answers no node starts a job of the queue; a claim under way starts what it had found. On SQLite the write lock
  orders the two alike. *Rejected:* writing without the lock, which would let a claim that read before the commit start
  jobs after the call answered.
- **A resume wakes the nodes.** The calling node's worker is signalled, and with `WakeOtherNodes` a hint goes to the
  others; a node without the hint starts the jobs at its next poll.
- **A name no job of the build names is accepted,** so an operator can pause a queue before the deployment whose jobs
  name it. *Rejected:* NotFound, which would make that impossible and would need the union of all nodes' builds.
- **Pausing what is paused replaces the note and keeps the time of the first pause,** for queues and for schedules:
  the time says since when the work has stood still. Schedules reset the time before this pull request.
- **Tenants** (FR-036, FR-037). A pause is the store's. In a store that tenants share, a caller in a tenant is refused
  for a queue's pause and resume and for a schedule's pause, resume and run-now, because both are the application's
  there. Under a store per tenant each store has its own pauses, and there is no pause in every tenant at once. The
  refusal has one code, `jobs.application_wide`, which names no tenant: an application without tenants must not meet
  one in the public surface of the job store (spec 0070, FR-015), and the code is part of every host's schema.
  *Rejected:* a pause per tenant and queue in a shared store, which the claim would have to join per row.
- **What a pause does not do.** A job that fails meanwhile waits for its retry in the queue and uses up no attempt. A
  schedule still enqueues into a paused queue, and its later times are covered by the run that waits. A waiting job of
  a paused queue does not hold its key. The list's limits are the answering node's configuration.
- **The test support's drain** skips paused queues, as a worker does.

## Decided while building pull request 3

- **`jobs status` is an `IElarionCommand` of `Elarion.Jobs`,** with the options, the headings per store and the exit
  codes of the database commands. The parser of options moved to `src/Shared/Commands` and is compiled into both
  packages. *Rejected:* a second parser, and `InternalsVisibleTo` between the two packages.
- **Exit codes:** 0 when nothing of an unknown name waits or runs; 1 when it does, when a store cannot be read, or when
  the command failed; 2 for a usage error, a tenant option on a host with one database among them.
- **Known is what the worker of that store knows** (its names and their aliases). Under a store per tenant a job kept
  in the other kind of store shows as unknown there, because no claim of that store ever takes it. *Rejected:* the
  names of the whole build, which would hide such jobs.
- **An unknown stored schedule is listed and does not fail the command.** The schedule step reads only the schedules
  of the build's jobs, so such a row enqueues nothing.
- **Missing or behind tables are found by the error of the read,** not by "the stream has pending steps" (FR-038). A
  pipeline that runs `jobs status` before `db migrate` therefore still gets an answer after a later step of the
  stream, as long as what the command reads exists.
- **`--json` leaves standard output to the document.** Usage errors, failures and a store's problem go to standard
  error, for which `ElarionCommandContext` got `Error`. *Rejected:* problems only inside the document, since a usage
  error has no document.
- **The command reports the whole store,** not a tenant's jobs: it is the pipeline's view, not a caller's.
- **Four reads per store:** the counts per queue over the jobs that have not succeeded or been cancelled (the index
  by state serves it), the pauses, the counts by name and state of the names the store does not know (one scan of the
  table, no row loaded), and the schedule rows. With a million ended jobs on SQLite the command took about 0.13 s;
  PostgreSQL is not measured.

## Decided while building pull request 4

- **Progress is never in the handler's transaction.** A report is written on a connection of its own, so it is seen
  while the job runs and stays when the attempt fails. It must not wait for the run's transaction, which may wait for
  it: on PostgreSQL the write skips a row that the run's transaction holds (`SKIP LOCKED`), on SQLite it is not tried
  while that transaction is open. A report held back goes with the statement that ends the attempt, at no round trip.
- **The throttle counts tries per attempt,** not successful writes: a write that could not be made is tried again an
  interval later, never at every report. A timer writes the latest report once the interval has passed, so a report
  before a long silent step is seen.
- **The state is written on the scope's session,** in the transaction that is open there. A `[NoTransaction]` job
  that saves inside a step's command commits its cursor with the step's work; saved outside it, the cursor commits at
  once. *Rejected:* holding the state in memory until the attempt ends, which would lose the cursor of a long job
  with the crash it exists for.
- **Cost of a save inside a long transaction:** the job's row stays locked until the commit, so a cancel of that job
  waits. A transactional job is short by rule, and a saved state helps it little: a failed attempt rolls the state
  back.
- **The claim does not read the state.** `saved_state` is not a member of the job row; `LoadAsync` and `jobs.get`
  read it by the primary key when asked. The claim returns three more small columns, the progress.
- **`saved_state` is `text`,** stored like the command. `jsonb` would reorder and re-parse a value nothing queries.
  The four columns are nullable and without default, so PostgreSQL does not rewrite the table.
- **No call clears the state,** and `null` means nothing was saved. *Rejected:* `SaveAsync(null)` as "clear".
- **The last progress stays when a new attempt starts,** until that attempt reports; its time says how old it is.
  *Rejected:* clearing it at each start, which hides where a failed attempt stood.
- **A new command clears state and progress** (FR-039), since both belong to the old command.
- **Limits:** a text of 256 characters, a state of 64 KB as UTF-8, an interval of two seconds, as constants on
  `IJobContext`. None is a setting.
- **A missing state type is found at run time** (FR-041), with an error that names the job and the type. A build
  check would have to find every `SaveAsync<T>` call site; it is not built.

## Decided while building pull request 5

- **One contract, `JobChanged` on the topic `jobs.changed`, with a flag `readAgain`** for the event that names no job.
  One subscription covers both. *Rejected:* a second topic, and a union the client would have to tell apart by shape.
- **After commit through the participant that already sends the wake-up hints.** Inside a transaction a change waits
  for the commit and is dropped by a rollback, or by a rollback to a savepoint taken before it. Worker paths publish
  after their own commit. A takeover is told by the node whose sweep moves the job.
- **The sink is per node:** a lock and a dictionary on the caller's path, a window of 250 ms on `TimeProvider` from the
  first change, the last change per job, 50 jobs per audience before one `readAgain` event, at most 5,000 changes held.
  It does not ask `IClientEventInterest`: interest is per node, and the subscribers may be on another.
- **`Elarion.Jobs` references `Elarion.ClientEvents`,** because the generated topic registration calls it. That package
  depends on Abstractions alone. Composing the module registers the in-process runtime, so FR-045 speaks of a host
  without an endpoint and without a broadcaster across nodes, where an event goes nowhere and costs a dictionary write.
- **Under a store per tenant** a tenant store's job is told to that tenant only: a caller in no tenant reads the tenant
  catalog there, not the tenants' stores (FR-042). One store that the tenants share tells a tenant's job to the tenant
  and to no tenant.
- **A module's schema holds the topics of that module only,** by the owning module that the generator records. The
  Billing sample's schema had no topic before, which also showed a fault in the TypeScript client generator's events
  client under `exactOptionalPropertyTypes`, fixed with it.
- **The page's list reads again 500 ms after the first event of a burst,** not after the last: a busy queue would
  postpone a trailing wait indefinitely. An open job applies a change of progress without a read and reads again on
  any other change of that job.

## Decided while building pull request 6

- **The page is the package `@swimmesberger/elarion-jobs` in `src/Elarion.Jobs/web`,** a member of the npm workspace,
  packed into the NuGet package as static web assets and not published to npm (choice 10, ADR-0215). It follows the
  packaged module of the Billing sample's suite and the module template.
- **Packing `Elarion.Jobs` needs the UI package built first.** A build without `web/dist` works; the pack refuses a
  package without code. CI and the publish workflow build the npm side before the solution.
- **The count before a change to many is the change's own read** (FR-046): `countOnly` on `jobs.retryMany` and
  `jobs.cancelMany` runs the read the change starts with, bounded by the 1,000 of one call, and changes nothing.
  *Rejected:* a total on `jobs.list` (a count over a large table, and of jobs in states the change skips), an
  operation `jobs.count` with a permission of its own, and counting through the list's pages. A count-only call is
  audited like the change, since it is the same operation.
- **Controls follow the client's knowledge of what the user may call** (FR-031), per operation. The routes are
  guarded by the permission their page reads.
- **A single cancel asks to confirm, a single retry does not.** A retry can be cancelled again; a cancelled run
  cannot be continued.
- **The page reads through the client's query cache and does not poll.** The live update (FR-033) invalidates those
  queries (pull request 5).
- **The build's stamp of the UI package** moved below `obj/<configuration>/`, because a project that imports the
  targets in its own body, as `Elarion.Jobs` does inside the repository, has no intermediate path yet at that point.
- **Not seen in a browser.** The sample's API needs PostgreSQL. The page is covered by its component tests.

## Following: found before building pull request 5

- **Client events know no tenant.** A topic reaches everyone with its permission, one user, or the subscribers of a
  resource key. "Subscribers who may read the job" (FR-028) cannot be said with those, so following waits for
  [spec 0085](0085-client-events-per-tenant.md) and
  [ADR-0240](../docs/decisions/0240-a-client-event-topic-can-be-cut-per-tenant.md): a topic per tenant.
- **The topic** is `jobs.changed`, per tenant, with the permission of `jobs.get`. A tenant's job is published for its
  tenant and for no tenant, a job without a tenant for no tenant, which is the rule of `jobs.get`.
- **The payload** is the job's id, name, queue, state, attempt, progress and end time (FR-029, FR-043).
- **Every publish across nodes is a statement** (`pg_notify`), sent whether or not anyone listens, because no node
  knows the subscribers of another. Publishing each change would add a round trip to every enqueue, start and end.
  The module therefore publishes through a sink that never makes the caller wait, keeps the last change of each job
  for a quarter of a second, and sends one event that names no job when more than fifty jobs of one audience changed
  in that time (FR-044). Under load a node then sends a few events per second and audience; a single job on an idle
  system is seen within a quarter of a second. *Rejected:* one event per change, and a batch of ids in one
  notification, which changes the client-event contract.
- **A host without client events** has no publisher registered, and the sink does nothing (FR-045).

## What it builds on

- The store's indexes of waiting, running and ended jobs (plan 0068). Listing must page by key over them (SC-005);
  whether the filter by name and time needs an index of its own is measured, not assumed.
- `IJobs` and `ISchedules` for the single-job and schedule operations (FR-009, FR-016), so the tenant rules of spec
  0068 hold without a second implementation (FR-012).
- Client events with their PostgreSQL broadcast for following (FR-028). The event is sent after the commit, as the
  wake-up of spec 0073 is, and may be lost; the page reads the job again when it reconnects.
- `IElarionCommand` for `jobs status`, as the migration commands and `composition` use it.
- Module tooling: the module switch, permission sets, the UI package in the NuGet package, the route factory.

## The claim must not get slower

The claim is the store's ceiling (plan 0068, the load measurement). A queue's pause adds a read to it. The pause is
read inside the statement that looks for a queue's due jobs (`NOT EXISTS` on the pause table's primary key), so a
claim sends no further round trip, paused queue or not, and the answer is exact. A copy per node, refreshed by the
poll, was the alternative and was not needed. The idle poll's read has the same condition; without it a paused queue
with due jobs would turn every idle poll into a claim. The load mode has not measured before and after on PostgreSQL
yet.

## Order: stacked pull requests

1. **Operations for jobs and schedules**: the module, the permissions and sets, `jobs.list`, `jobs.get`,
   `jobs.retry`, `jobs.cancel`, the two changes by filter, the four schedule operations, the audit records, the
   published page. FR-001 to FR-012, FR-016, FR-035.
2. **Queues**: list, pause, resume. FR-013 to FR-015.
3. **`jobs status`**. FR-017 to FR-021.
4. **Progress and state**. FR-022 to FR-027.
5. **Following**: the client event. FR-028, FR-029.
6. **The page**. FR-030 to FR-034.

Pull requests 2 to 5 are independent of each other and need only the first. The page needs all of them.

## Not decided yet

- Whether the build should report a state type without generated JSON metadata. Today the first `SaveAsync` or
  `LoadAsync` of that type fails with an error that names the job and the type (FR-041).
- Whether the module's name `Jobs` collides with a module of an application. `ELMOD019` reports two modules with one
  operation name; a second module named `Jobs` needs its own answer.
