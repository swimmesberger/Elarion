---
type: Plan
title: "Plan 0167: independent agents"
description: "How spec 0167 is built: service accounts that hold permissions and can refuse app passwords, one way to make their principal, occasions that code announces, a schedule per agent, three tables in Elarion.Agents, a task that a message of the queue makes go on, a trace per task by which its own work is recognised, one locked statement in front of every operation call, the opt-in module with its page; with the choices made, the locks, the slices, the test seams and what still has to be checked."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T22:00:00Z }
status: stable
---
# Plan 0167: independent agents

Builds [spec 0167](0167-independent-agents.md) as [ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md)
decides it. All seven slices are built; nothing is measured. How a task runs, waits, stops and is recognised was reviewed twice
against the code, and the service account, the occasions and the schedule once. What that last review changed was not
reviewed again. What is still open is under [To check first](#to-check-first).

## Decided, and open to change

1. **An agent has no id of its own.** It is addressed by the id of its service account, in the store that has its purpose.
   A row is made when somebody first saves a purpose.
2. **Permissions of an account become permission claims** (`IPermissionGrants.PermissionClaimType`), which
   `PermissionGrantsExtensions.Holds` reads already. The authorizer does not change. A claim names one permission, so the
   account stores permissions and no sets; a page may offer a set as a shortcut. *Instead:* a role per account that the
   database defines, a second place for grants.
3. **`AllowsAppPasswords` is a property of the account**, not of the agent: `Elarion.AppPasswords` does not know agents. It
   is checked when an app password is created and when one is verified, which reads the account anyway. *Instead:* the
   agent's page looks whether the account owns one, which says nothing about tomorrow.
4. **One place makes the principal of a service account.** Today the scheme does. An agent signs in with no scheme and has to
   get the same claims (FR-004), so it moves into `Elarion.AppPasswords`: id, name, roles, permissions, kind, and
   what a hook of the application adds, which gets the account and no request. The scheme's event
   `OnCreateServiceAccountPrincipal` stays as a second step, because it reads the request and the app password, and an agent
   has neither. *Instead:* one hook for both, which every host that reads the request there could not move.
5. **A task is a row, and a message of the queue makes it go on**, as a run of a workflow does (`WorkflowRunStore`): one
   waiting message per task, `OneWaiting.Keep`. Every end of a message that the runner did not make itself reaches the task
   through `EndedAsync`, in the same transaction, and ends it: the handler threw on each attempt, the worker was lost too
   often, no build could read it. [Who sends the next message](#who-sends-the-next-message) has the rest. *Instead:* a job.
   ADR-0328 says why not.
6. **A trace per task.** The row gets a trace id when it is made. The runner starts each attempt's activity in that trace,
   with a link to the announcement's, and passes it to the tool invoker as a value, because a runtime calls back on threads
   of its own. The queue and the journals store and restore it already, without a listener too. The in-memory bus and the
   advance of a workflow do so only with one, and are changed.
7. **The limit counts any 24 hours**, not a calendar day, so no time zone has to be named. A task over a limit ends its
   message and sends the next, in one transaction, for the time its place in the line comes free or for its expiry, whichever
   is first. *Instead:* `AppError.RetryAfter`, which has a bound of its own.
8. **A task expires by its row, not by its message.** The queue refuses a message that expires before it is due
   (`SqlQueueStore`), which a task that waits for a limit would run into. A start after the time ends the task as `Expired`.
9. **Who hears an occasion is decided when it is announced**, by `IPermissionChecker` in a scope with the principal of each
   agent that is on, and again when the task starts. The tools of a task are chosen the same way. An application can replace
   that checker, and the authorizer asks it, so `PermissionGrantsExtensions.Holds` alone could answer differently. It costs
   one statement for the agents and, when there is one, one for their accounts, which are few, and the hook of point 4 for
   each, inside the caller's transaction. *Instead:* a list of listeners that is kept up to date with roles, permissions and
   grants in code, or a task for every agent that then ends at its start.
10. **An agent's schedule is a row that is worked again and again**, the pattern of the page on queues: one waiting message
    per agent, due at the next time, whose handler makes the task and sends the message for the time after. The row holds the
    next time and decides; a message that comes too early sends itself again. `CronExpression` in `Elarion.Abstractions`
    reads the expression and the time zone, so nothing of `Elarion.Jobs` is needed. *Instead:* `[Schedule]`, which is
    declared in code, or one sweep over all agents, which looks also when nothing is due.
11. **The shortest distance is 15 minutes**, as at OpenBot. Every five-field expression has the same times on each day it
    comes, so the times of one such day and the first of the next day show the shortest distance on the clock. The check
    takes the next day whether the expression comes on it or not, and leaves out the nights on which the clock changes. A
    sixth field, which `CronExpression` would read as seconds first, is refused before. *Instead:* only the limit per day.
    "Every minute" would then use it up by twenty to two in the morning. The shortest schedule still takes 96 of the 100
    tasks a day, so the form shows that number.
12. **What a person starts is always a new task.** Running an agent once and repeating a task do not go through the unique
    key of waiting tasks, so neither is lost in a task that waits. *Instead:* merging them, which loses who ran it and why.
13. **The store of an operation is the one its task is in.** A task's message is handled in a scope of the store that has the task, and the
    scope of each call is one of that store as well (`StoreScope.ScopesOf`), whatever a resolver of the application would find for the
    account. *Instead:* a claim that names the store, which a host with a resolver of its own does not read.
14. **No preview is put before a command.** The runtime makes one for a person to look at. One that the model asks for itself
    runs as a preview: taking `preview` out of its arguments would turn a dry run into a write. `previewFingerprint` stays as
    well, because it can only make the operation refuse.

## What changes

### `Elarion.AppPasswords`

- `ServiceAccountDetails.Permissions` and `AllowsAppPasswords`, with two columns on `elarion_service_accounts`
  whose defaults keep what exists: no permissions, app passwords allowed. `UpdateAsync` replaces all details, so a
  page written before this would take permissions away and allow app passwords again when somebody renames an account.
  `CHANGELOG.md` says so, and the page of the agents names the reason when one cannot run. A permission the application does not
  declare is kept and gives nothing: an account outlives the version that declared it, and the page of [spec
  0168](0168-operating-service-accounts.md) refuses to add one.
- `IServiceAccountPrincipals`: the principal of an account the caller has read, with the claim types the host reads, the kind
  `service-account` and what each `IServiceAccountClaims` of the application adds. The scheme uses it. The default of
  `OnCreateServiceAccountPrincipal` calls it, and an application that sets the event calls that default first.
- An open connection ends when its account loses a permission, as it does for a role, or refuses app passwords
  (`AppPasswordSignInCheck`).

### `Elarion.Abstractions`

- `Agents/IAgentOccasions` with `AnnounceAsync` and its answer, `AgentTaskEnded : IIntegrationEvent`,
  `ICurrentUser.GetAgentTaskId()` over the claim `elarion:agent_task`.

### `Elarion`

- The in-memory bus restores the publisher's trace for its consumers without a listener too, as the queue does. Today it does
  so only with one (`EventDispatchPump`).

### `Elarion.Workflows`

- `WorkflowTelemetry.StartAdvance` answers a bare activity in the trace of the run's start when nobody records the source or
  the sampler drops the span, as `QueueTelemetry.StartCall` does. Today it answers nothing, and the advance runs in the trace
  of the message that woke it. The spans stay as FR-048 of [spec 0083](0083-workflows.md) has them.

### `Elarion.Agents`

- References `Elarion.Queues` and `Elarion.AppPasswords`.
- `AgentsBuilder.IndependentAgents` with the selection of operations agents have, `Occasion` with its permission, the limits,
  skills and a model; the checks of FR-009 beside those `UseAgents` has.
- What `AgentSessions.PrepareAsync` does moves into a factory both kinds use. An independent agent never gets the question
  tool. Its tools are the selected operations whose permissions the account's principal holds.
- `AgentTurnHost.CallToolAsync` gets the policy of the turn. Without a person: `decisions` is taken out of the model's
  arguments, the step is written, the account's principal is made anew, the command runs, and a declared decision becomes
  `agents.needs_person`. The step is a preview only when the operation is previewable, the arguments have its preview member
  once, under the name the serializer reads it by, and it is true. Everything else counts as a command. The scope of the call
  is one of the store the task is in.
- `AgentScheduleHandler`, the handler of the messages of the schedules, in the same queue.
- `AgentTaskRunner`, the handler of the messages in the queue `agents`, which has places of its own (two per node unless the
  queue is configured), so tasks do not take those of other messages.
- `Operations/IndependentAgentsModule`: `[AppModule("IndependentAgents", OptIn = true)]` with the operations of FR-047 and
  the sets of FR-048. The report is a member of the answer with `[VisibleWith]`.
- `web/`: the UI package `@swimmesberger/elarion-independent-agents`, a workspace member. `AGENTS.md` lists the packages that
  carry one.
- An upkeep like the one of workflows (`WorkflowUpkeep`) deletes tasks and steps after their time, sessions a dead process
  left behind and the purpose of an account that is gone, and sends a message for each open task and each schedule that has
  none.

### Data

A migration stream `Elarion.Agents.Tasks`, apart from the sessions' stream, so a host with only the existing kind gets no
table (FR-010):

| Table | Holds | Keys |
| --- | --- | --- |
| `elarion_independent_agents` | service account, on, responsible, since when, instructions, muted occasions, schedule, time zone, the next time it comes, how often it was turned off, version | service account |
| `elarion_agent_tasks` | id, service account, what woke it (occasions, schedule, person), key (none for a schedule), who ran it, texts with the occasion of each, how often the agent had been turned off, how many were left out, trace id, the task it follows from, the accounts in its chain, state, why it waits, attempt, stop asked for, given, started and ended, session, report, error, model, tokens, the instructions it ran with | One waiting task per service account, what woke it and key, those a person started left out: partial unique, `NULLS NOT DISTINCT`. Trace id: unique |
| `elarion_agent_task_steps` | task, attempt, number, operation, whether it is a query, a preview or a command, started, ended, error code, whether it was refused | task, attempt, number |

No row in the first table means that the account has no purpose. With a store per tenant all three are in the tenant's store (ADR-0329),
so a task commits with the event that led to it. The service accounts and the sessions stay in the catalog, where they are
today.

## The statements that decide

Each is one transaction. The order of the locks is always: agent, then task.

| When | What | Holds |
| --- | --- | --- |
| **Announce** | The configuration keeps agents off: nothing. Read the agents of the store that are on and for which the occasion is not muted, their accounts, and the task whose trace this call is in. For each agent whose account holds the permission and that is not in that task's chain, in the order of their ids: `INSERT … ON CONFLICT … WHERE state = 'waiting' DO UPDATE` adds the text. A task that several announcements fed keeps in its chain only the agents that every one of them had. Send its message, with `Keep`, also when a text was added | FR-011 to FR-018, FR-024, FR-025 |
| **The schedule comes** | `FOR UPDATE` on the agent's row. Off or without a schedule: nothing, and no next message. The next time is still ahead: send the message for it. Otherwise make the task without a key, `ON CONFLICT DO NOTHING` when one waits, unless the account cannot act or the configuration keeps agents off. Write the next time counted from now, and send its message | FR-020 to FR-022 |
| **Start an attempt** | `FOR UPDATE` on the agent's row. The configuration keeps agents off, the agent is off or was turned off since the task was given, its account cannot act, or occasions led to the task and the agent does not hear any of them any more: end as `Cancelled`. Leave out the texts of occasions it does not hear any more. Past its time: end as `Expired`. Lock the open task of the same key, or without one as this one, that has started, if there is one, and read it again: still open means wait. A limit is reached: wait. Then lock the task with `SKIP LOCKED` (one that is locked is being announced to: give up this transaction and send the message again for a second later), raise its attempt, and only then read the steps of the one before: a command begun means `Interrupted` | FR-011, FR-016, FR-019, FR-032 to FR-036, FR-038, FR-044 |
| **Before each operation** | Insert the step from a `SELECT … FOR SHARE` on the task: running, this attempt, no stop asked for. No row inserted: the operation does not run. Then read the account and make its principal. The account cannot act, accepts app passwords, or the configuration keeps agents off: the operation does not run and the task ends | FR-003, FR-004, FR-006, FR-011, FR-034, FR-043, FR-044 |
| **Turn on, change the schedule** | `FOR UPDATE` on the agent's row, write the next time counted from now, send its message | FR-022, FR-041, FR-042 |
| **Turn off, cancel** | `FOR UPDATE` on the agent's row, clear the next time, count that it was turned off, end what waits, ask what runs to stop | FR-043, FR-044 |
| **End** | Under the queue's hold on the message (`MessageHold`, ADR-0325): state, report, tokens, `AgentTaskEnded`. Only after the task's row is written, look for the one that waits for its key and send its message | FR-033, FR-056 |

- `FOR SHARE` and not `FOR KEY SHARE`: a stop is an ordinary update, which the second does not wait for.
- The attempt is raised before the steps are read. An attempt that lost its message and does not know it yet either wrote its
  step before, which is then seen, or cannot write it any more.
- A start waits for another start of the same agent. At a few hundred tasks a day that costs nothing.
- A start does not wait for an announcement whose transaction is still open on the same task. It would hold the agent's row
  and one of two places of its node for as long as that takes.
- The task, the next time and its message are one transaction, so a time leads to one task on any number of nodes, and a
  process that dies leaves the message to another.
- A schedule that is moved to a later time leaves its earlier message in place: `Keep` keeps the earlier one. It finds the
  next time still ahead and sends itself again.
- An announcement locks a task of each agent it reaches, in the order of the agents' ids, so two of them for one key cannot
  wait for each other. A caller that announces for several keys in one transaction keeps to one order of the keys, as with
  any rows. When two do not, PostgreSQL ends one of them, and the queue or the caller tries it again.
- The accounts are read outside these transactions, because they may be in another store. A right that is taken away while an
  operation begins may still count for that one, and for none after it.

### Who sends the next message

| The task | Its next message |
| --- | --- |
| was given, or got another text | the announcement sends it, due now. With `Keep` that does nothing while one waits, or brings it forward: a start too many, which finds the same limit |
| waits for a limit | the start that found the limit |
| waits for its key | nobody, until the task before it ends. Every end sends it, the one through `EndedAsync` included |
| failed and may be tried again | the end of the attempt, with a delay. The task stays started, so it keeps its key, and a new text for the key makes a new task |
| lost its process | the queue hands the same message to another node |
| is open and has no message, for whatever reason | the upkeep, once an hour |

- The start locks the task before it and reads it again, and an end writes its row before it looks for who waits. One of the
  two therefore sees the other, and no key is left without a message.
- The task's own count of three decides (FR-032). A start raises it, so one that a deployment cut off counts. The attempts of
  the queue are used up only by a start that does not reach its database.

## Slices

Each is a pull request that is green by itself.

| Slice | Holds | Requirements |
| --- | --- | --- |
| 1 | Service accounts: permissions, the refusal of app passwords, one place for the principal | FR-001, FR-002 |
| 2 | Turning on in code, occasions, tables, announcing, runner, steps, the purpose and its switch as services | FR-003 to FR-019, FR-026 to FR-034, FR-039 to FR-046, FR-056 |
| 3 | The trace per task and the rule on its own work, the limits, expiry, clean-up | FR-024, FR-025, FR-035 to FR-038, FR-058 |
| 4 | The schedule, and running an agent once | FR-020 to FR-023 |
| 5 | Tenants, several nodes | FR-059, FR-061 to FR-064 |
| 6 | The module and the list as a tool | FR-047 to FR-055 |
| 7 | The page, the published page, the skill `elarion`, a sample | FR-057, FR-065, FR-066 |

Slice 1 is useful without agents and can be released alone. [Plan 0168](0168-operating-service-accounts.plan.md), the page of
the accounts, starts after it and is finished before slice 7: without it nobody but a developer can set an agent up. Nothing
is released between slices 2 and 3: without slice 3 an agent can wake itself.

[ADR-0329](../docs/decisions/0329-an-agent-belongs-to-the-store-that-has-its-purpose.md) says what an agent is in a host with several
stores. Slices 2 to 4 are built on the scope's store from the start, so slice 5 adds the rule on the first purpose, the refusals and
the tests with two stores and two nodes.

## Tests

- **The runtime is a script.** A test runtime behind `IAgentRuntime` calls the tools a test names, reports the tokens it
  names, waits or throws. No test needs a model or the Copilot runtime.
- **Rights** (FR-004, FR-005, SC-003): a runtime that calls every operation of the test application, beside a script with an
  API token of a second account with the same rights. The operations ask for a permission, a role, a claim, a policy, a
  resource, a member permission, a sign-in only, and nothing. The token has no ceiling. The two lists of answers have to be
  equal, once with the default checker and once with one of the application that narrows it.
- **Rights that change** (FR-006): a permission taken away, the account disabled and the account deleted between two calls of
  one task.
- **App passwords** (FR-001 to FR-003): permissions of an account under the ceiling of a token; one created before the
  account refuses them does not sign in any more, and its open connection ends; an account that accepts them cannot be given
  a purpose, and an agent whose account accepts them again stops.
- **Kept off by the configuration** (FR-011): a database with waiting tasks, a running one, a schedule that is due and an
  announcement.
- **Start of the host** (FR-009, FR-010): each refusal, by its text.
- **One task from end to end** (FR-007, FR-008, FR-026, FR-027, FR-030, FR-031, FR-035, FR-037, FR-039 to FR-042, FR-047,
  FR-056): the operations the model is offered, a call of one that it was not offered, the texts apart from the instructions,
  a second task that knows nothing of the first, the task id in the audit record, more tokens and more time than allowed, a
  purpose saved on an old version, turning on without instructions, who is responsible, and the event at the end.
- **Occasions** (FR-012 to FR-019, FR-045): two agents that hear one occasion, none, one that is off, one for which it is
  muted, one that lacks the permission, and one that loses it before the task starts. The permission comes from the account,
  from a role, from the default roles and from what everybody signed in holds. A caller that rolls back, 25 texts for one
  key, an empty and a long key, an unknown occasion, a task with the texts of two occasions of which the agent still hears
  one, and a muted occasion that a version leaves out.
- **The clock** (FR-020 to FR-023), with a time provider the test moves: two nodes at one time, a week without a node, a time
  while the agent is off, its account disabled or the configuration off, a time while the last task waits and while it runs,
  a schedule moved to earlier and to later, a process that dies between the task and the next message, both nights on which
  the clock changes, 30 February, and the expressions that come within 15 minutes, also across midnight. A task by the clock
  is not cancelled when the agent hears no occasion. An agent run once while a task of its schedule waits and while it runs,
  and a sixth field.
- **Loops** (FR-024, FR-025, SC-004): two agents with an event, a job and a workflow between them, until nothing waits any
  more, with and without a trace listener. A run with a timer that a task started gives no task. A scheduled job that looks
  at the records shows the case the rule does not see, and that the limit per key ends it. A merged job with a person's and
  the agent's change pins what FR-025 says of it.
- **A process that dies** (FR-032 to FR-034, SC-005): the seams the tests of the queue use to lose a lease, before a step,
  between a step and its command, and after it, with the old attempt going on beside the new one.
- **Turning off at every point** (FR-043, FR-044): the runtime stops between calls, a second node turns the agent off, and
  the next call must not run. An announcement that commits after the turn-off must not run either, also when the agent is on
  again. An account that is disabled, and one that is enabled again before the next turn of a waiting task.
- **Two at once** (FR-015, FR-036): two announcements for one key and several agents in open transactions, and two starts for
  the last free place.
- **No key falls silent** (FR-016, FR-038): a task that ends while the next one of its key starts, in both orders; a message
  that dies on every attempt; a place that comes free after the expiry; an open task whose message was deleted.
- **Decisions** (FR-028, FR-029): a call that carries an answer to a decision it was never asked, and a call that asks for a
  preview, alone and with the member written twice.
- **What people see** (FR-046, FR-048 to FR-055, FR-058): the list as a tool holds no text and no report; a task without the
  permission for its report; the audit record of a changed text; what the clean-up leaves.
- **Stores** (FR-059 to FR-063): one store, and two with an account that is an agent in both. A person of a store and the first purpose,
  each operation in no store and in the application's own, and a host that finds the store of a request by its host name.
- **What one node pays** (FR-010, SC-007): the statements of a host without independent agents, counted before and after, and
  those of an announcement while no agent is on: one.

## To check first

Whether the Copilot runtime counts tokens read from the endpoint's cache in `InputTokens`. The code hands the numbers of
the SDK on, so it has to be measured. The limit has to mean the same for each runtime, and 500,000 is a guess until then.

## Answered while building

- `Elarion.Agents` references `Elarion.AppPasswords`, and so an application with only the existing kind of agent carries Npgsql.
  ADR-0305 has another package of Elarion as no reason to split, and `Elarion.WebDav` does the same. The host without independent
  agents registers nothing of it.
- A start locks its task with `SKIP LOCKED` instead of `NOWAIT`: a row that is not there is an answer, and an error would end the
  transaction that has to send the message again.
- Whether a call was refused comes from the kind of its error, which `RpcToolResult.ErrorKind` carries now. A code is the
  application's own and does not say it.
- The conversation is deleted at the end of each attempt, not of the task: the next attempt starts without it (FR-031). The
  clean-up of slice 3 finds what a dead process left.
- A failed attempt that is tried again waits 30 seconds, then two minutes.
- **The id of a task is its trace id.** A version 7 UUID is a valid one, so point 6 needs no column and no index of its own, and the
  announcement finds the task it follows from by the primary key. The trace is recorded when the one that gave the task is. A
  sampler that asks no parent and looks at the first half of an id takes nearly every task, as that half is the time. Who
  sends a request with the trace id of a task from outside keeps its agents from hearing what the request does; that holds for any
  trace id, and it only takes a task away.
- A handler of a queue or a journal that takes a batch of several messages has the trace of none of them, only links. What it
  announces follows from no task. The limit per key ends such a loop.
- The tokens and the time of a task count all its attempts, so the row keeps what the ended ones used. An attempt whose process
  died is not in it: nobody was left to write it down.
- A limit that a turn reaches decides over how the turn ended, also when its last answer completed it.
- A time zone the server does not know is refused by its name, and never read as UTC. So an image without time zone data says so when
  somebody saves the schedule.
- A purpose that is saved with the same schedule keeps the next time, which may have come already while no node ran.
- Running an agent once is refused with `independent_agents.caused_by_itself` in what follows from its own work: the operation of the
  module is no tool of an agent, but the application's own code can call the service from one.
- **Who chose the tenant with the request looks like one of its people**, because `Elarion.Tenancy.AspNetCore` gives their principal the
  tenant's claim. The host now marks that principal with a random value of the process, which no token and no account can bring, and
  `IScopeStore.CallerWorksForAllStores` answers from it. So this package asks the store and never the tenant. *Instead:* reading
  `TenancyPermissions.WholeApplication` here, which a caller whose principal names a tenant never holds.
- A signed-in caller whose sign-in names no store is refused too, unless they work for the whole application: a host that finds the store
  by its host name alone could not tell the people of one store from others.
- The version of a first purpose is looked at after the caller, and turning on an account without a purpose finds nothing. Otherwise either
  would tell the people of a store that an account exists.
- The upkeep reaches each store as the other workers do, with the loop over the stores a node serves.
- The upkeep sends a message for each task that has been open for an hour, without looking whether one waits: the queue keeps one.
- **A repeated task leaves out what its agent does not hear any more**, as one of an occasion does, and ends as cancelled when nothing is
  left. Its texts were the agent's to read when they came, and the right may have been taken away since.
- Running an agent and repeating a task are refused with `independent_agents.off` while the configuration keeps all agents off, instead of
  answering with a task that ends as cancelled.
- Whether a task changed something, and whether it has a report, is asked for the tasks of a page, so the table keeps no second truth.
- `independentAgents.update` is a previewable command, and its outcome has the next times of the schedule. So the form shows them from the
  same check that saves them, and the module has no operation for it.
- A host that names the module and does not turn independent agents on is refused at start.
- **The package brings the JSON contract of `AgentTaskEnded`.** A durable bus writes the event in the transaction that ends a task, and a
  module's generated metadata has only the module's own events. The tests recorded the event without writing it, so only the sample showed
  that no task of a host with such a bus ended.
- The sample is an application of its own, `samples/Inbox`. In Billing each row belongs to the user who made it, and an agent is a user of
  its own, so it would see nothing.
- The form for a new account is that of plan 0168, opened with app passwords off. The page of the agents links it only where it is mounted.

## Answered by the reviews

- Every consumer of an event gets the event's own trace, so one consumer cannot lose it for another.
- An advance of a workflow keeps the trace of the run's start only with a listener. It is changed, see above.
- The statements have no deadlock among them, no second run after a command began, and no stop that does not hold. This was
  said of one task per call; an announcement for several agents is new.
- A schedule leads to no doubled and no lost task against turning off, turning on and a change of the schedule, in either
  order, nor when two nodes hold its message for a moment.
- `Keep` does what the schedule needs: a message that runs is no waiting one, and of two times the earlier one stays.

## Decisions

Relies on [ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md),
[ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md),
[ADR-0275](../docs/decisions/0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md),
[ADR-0306](../docs/decisions/0306-a-reference-makes-a-default-available-and-a-use-registers-it.md),
[ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md) and
[ADR-0325](../docs/decisions/0325-a-workflow-advance-is-fenced-by-its-message.md).
