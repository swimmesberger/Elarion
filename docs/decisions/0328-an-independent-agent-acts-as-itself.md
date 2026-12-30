---
type: Architecture Decision Record
title: "ADR-0328: An independent agent acts as itself: a service account with a purpose"
description: "Beside the agent that acts for the signed-in user there is a second kind that acts as itself. It is a service account, checked like every other caller, to which an administrator gives instructions. Code announces an occasion without knowing who listens, and each agent whose account holds the permission of the occasion gets a task, unless an administrator muted it. For work that no event starts, an administrator can give an agent a schedule. Each task is a trace of its own, by which an agent's own work is recognised and gives it no task. It asks nobody in this version; asking people is a decision of its own."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T21:30:00Z }
status: stable
---
# ADR-0328: An independent agent acts as itself: a service account with a purpose

- Status: Accepted
- Date: 2026-12-30
- Amends: [ADR-0207](0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md) (an agent acts for the
  signed-in user: that stays true of the kind it describes, and there is a second kind),
  [ADR-0256](0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md) (a service account can hold permissions
  beside roles, can refuse app passwords, can belong to a tenant, and can act without signing in),
  [ADR-0317](0317-a-battery-s-operator-module-is-opt-in.md) (no operation of an operator module is offered to an agent: one
  that lists tasks may be, to an agent of a person)
- Related: [Agents that act on their own](../research/2026-12-30-agents-that-act-on-their-own.md) (how others do it),
  [ADR-0247](0247-ambient-state-needs-a-reason-no-object-can-meet.md),
  [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md),
  [ADR-0307](0307-no-promise-before-1-0-and-one-way-in-for-a-battery.md),
  [ADR-0325](0325-a-workflow-advance-is-fenced-by-its-message.md),
  [ADR-0326](0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md), [spec
  0167](../../specs/0167-independent-agents.md), [spec 0168](../../specs/0168-operating-service-accounts.md) (the page of the
  accounts)

## Context

An agent of Elarion is a conversation partner. It acts for the person who is signed in, with that person's rights, and asks
them before it changes something. When nobody talks to it, it does nothing.

Two needs do not fit that:

- A mail arrives, and when somebody opens it an answer should already be drafted.
- Somebody creates a record, and what is missing or odd about it should be prepared for the person who handles it next.

Nobody is signed in then. The work is the organisation's, not one person's, and several people see its result. The people who
run the application decide how much such an agent may do, for example write drafts and never send. They also decide what it
is for: they want an agent for complaints and another for appointment requests, and to correct what one of them writes,
without waiting for a new version. Some of that work has no event at all, such as looking each night for customers who still
wait for an answer.

The [research note](../research/2026-12-30-agents-that-act-on-their-own.md) compares products. Those that keep an agent apart
from people give it an identity of its own, limit it by missing rights and not by its prompt, and show its work where people
work. Few say how they stop agents that wake each other: two ignore what any bot did, and one counts and warns.

Elarion has the identity: a service account. It lacks a turn that needs no reader, a way for code to say that something
happened to agents it does not know, a record of what an agent was woken for and what came of it, and a way to see that an
event comes from an agent's own work.

## Decision

### 1. Two kinds, and neither becomes the other

An **independent agent** acts as itself. The agent of ADR-0207 acts for the signed-in user. They are set up in two places and
not with a switch on one, because whose rights apply, who is asked, who sees the conversation and what starts it all differ.
They share the tool selection, the invoker, the runtime seam, the model endpoint and the session store.

It is a part of the battery `Elarion.Agents` and no battery of its own (ADR-0305).

### 2. It is a service account, and its rights are nothing special

An independent agent is a **service account** with a purpose. The account's id is the user id on the records it writes and in
the audit trail, and its name is the agent's name.

**Its calls are authorized as those of every caller.** There is no kind of principal for agents, no rule for them in the
authorizer, and no list of what an agent may never do. It holds its roles, its permissions, and what the host grants to
everybody who is signed in. When a permission is too coarse for a purpose, such as one that covers drafting and sending, the
permission is split, for every caller.

"May draft, never send" is therefore a permission that the account does not have. No instruction and no text in a mail can
add it. Whoever may change the account's rights can.

Service accounts get three things for this, which are useful without an agent:

- **Permissions beside roles.** Today an account holds roles only, and code decides what a role may do. An administrator who
  sets up an account for one purpose needs to name the permissions. They reach the authorizer as the permission claims it
  reads already.
- **No app passwords, when the account says so.** An agent needs none, and with one somebody else could act under its name.
  An independent agent can only be an account that refuses them. That is also how the person who manages the accounts says
  which of them are there for agents.
- **A tenant, in an application that has tenants.** Point 12 says why.

The rights in force are read for each operation. A right that is taken away, or an account that is disabled, counts from the
next call on.

Elarion brings the page on which an administrator makes an account and gives it permissions: the opt-in module
`AppPasswords`, which [ADR-0317](0317-a-battery-s-operator-module-is-opt-in.md) announced. **Nobody gives an account a right
there that they do not hold themselves.** Otherwise whoever may edit accounts could make one that may do everything, write
its instructions, and so do everything. Taking a right away needs no such right. The rule binds the page; the application's
own code gives what it wants, as today.

### 3. An administrator gives it its purpose, while the application runs

| Who | Decides | Where |
| --- | --- | --- |
| The developer | the occasions there are, the permission each asks for and when they are there, the operations that can be offered to agents, the limits, the model | code |
| Who manages the service accounts | which accounts there are for agents, and what each may do | the page of the accounts |
| Who operates the agents | the instructions, the occasions it is not to hear, its schedule, and whether it is on | the page of the agents |

All of the second and third row changes without a new version, and a change of the purpose leaves a record with the text
before and after.

The page of the agents lists the accounts that can be one. One without a purpose is not set up yet; there is no second list
to create an agent in. An account is one agent, so a record's author always says which.

An agent is off until somebody turns it on. Whoever does is recorded as **responsible** for it, which lends the agent no
right of theirs.

Whoever writes the instructions uses the rights of the account. They can have the agent report what the account may read, and
a stranger's mail can bring it to repeat a record in its report as well. Reading reports is therefore a permission of its
own. The permission set `Operate` holds both and says so; `Read` shows what an agent did, without its reports.

### 4. Its tools follow from its rights

The model is offered the operations that the host offers to independent agents and whose permissions the account holds. There
is no list of tools to keep beside the permissions. Each call is authorized whatever was offered. What an agent is offered
and which occasions it hears is asked of the same authorization that decides about its calls, an application's own included.

### 5. Code announces an occasion, and each agent that may know of it gets a task

Code that names an agent works as long as code defines the agents. Here it does not, so code says what happened and not whom
it concerns.

An **occasion** is something that can wake independent agents: a name, a title and a permission that the application
declares, such as "a customer's mail arrived" with the permission to read mails. Any handler announces one with
`IAgentOccasions.AnnounceAsync(occasion, key, text)`: a consumer of an event, a scheduled job, an operation. The filter is
the `if` before the call. Nobody maps the members of an event on a page, and the code does not learn who listens.

**An announcement goes to every agent that is on and whose account holds the permission of the occasion.** Who may read mails
hears of mails. Nobody subscribes an agent to anything: a right that is given or taken away changes what it hears from the
next announcement on. Each occasion names a permission. One without it would wake every agent there is.

**An administrator can mute an occasion for an agent.** An agent often reads more than it should react to: one that answers
mails looks customers up, and should not run whenever a customer is changed. Muting only takes away, and gives no agent an
occasion that its rights do not.

An **agent task** is what an agent gets from it: one piece of work, with the text and the key of what it is about. Each agent
that hears the occasion gets its own.

The tasks commit with the caller's transaction. A task that still waits for the same agent and key takes the new text in, so
ten mails in one thread are one task. A key means the same thing whichever occasion names it, so a mail that arrives and is
assigned is one task too. One that waited for three days ends as expired, because nobody needs last week's draft.

A task is a row that a message of the queue makes go on, as a run of a workflow is. It is not a job: it would then have two
states, and somebody could cancel or repeat one of them on the page of the jobs.

### 6. A schedule wakes it for work that no event starts

An administrator can give an agent a **schedule**, as a part of its purpose: a cron expression and a time zone, such as
"every night at two in Vienna". Each time it comes, the agent gets a task with its instructions and without an occasion. An
agent that only keeps house hears no occasion at all.

The clock asks for no permission, because it tells the agent nothing. What the agent finds when it looks is what its account
may read.

The schedule behaves as that of a job does ([ADR-0221](0221-a-durable-job-is-a-command-that-runs-later.md)): once per
cluster, and once after a downtime however many times passed meanwhile. It differs in who sets it: a job's is in the code.

Each time costs a run of the model, also when there is nothing to do. No agent therefore has a schedule until somebody sets
one, none comes more often than every 15 minutes, and the limit per day counts these tasks too. What has an event is better
learned from an occasion.

**No format is invented for waking an agent**, by an event or by the clock:

- *The schedule* is written as others write it, five cron fields and the name of a time zone. OpenBot stores its routines so.
  It has no protocol for waking a bot either: its server looks for what is due and starts an ordinary run, and AG-UI, over
  which it reaches bots outside, says nothing of schedules.
- *An occasion* follows the rules for events in [MCP Events](https://modelcontextprotocol.io/seps/3415-events-extension), an
  extension of MCP that is final since November 2026: it has a name and a description, its payload says what happened and
  leaves the content to be read, whoever gets it has to be allowed to, and getting it is no right to act. There a client
  subscribes, here nobody does. That protocol is for a server and a client that are two systems. Inside one application there
  is nothing to send, and an announcement has to commit with the caller. An application can later offer the same occasions to
  agents outside, without a change of what is decided here. The C# SDK does not have the extension yet.

### 7. Each task is a trace of its own, and an agent gets no task from its own trace

A task starts a new trace, linked to the one that gave it. What its operations publish and enqueue carries that trace
already: through events, jobs and steps of workflows, in the columns that exist. `AnnounceAsync` looks up whose trace it is
called in.

**An agent gets no task from work of its own, directly or through tasks of other agents.** A chain that this sees ends at the
latest when each agent had one task in it. There is no depth to set.

It is a filter and no proof, and it is wrong in both directions.

It misses, and gives a task for:

- several messages that are handled in one call, which is what a queue does by default when many wait,
- a scheduled job that finds the agent's rows later, an actor, and what left the application and came back without its trace,
- a workflow run that somebody else started and the agent only made go on,
- work in the store of another tenant, and work of a task that is already cleaned up.

The limits of point 9 end such a chain.

It refuses, although a person had a part in it:

- A message that an agent's operation and a person's request share. It carries one trace: that of the first sender when the
  waiting message is kept, that of the last when it is replaced or merged. When that is the agent's, the person's change
  gives no task.
- What a person approves in a workflow run that the agent started. A run belongs to the trace that started it for its whole
  life.

Nobody is told of such a change except by the answer of `AnnounceAsync`. An application for which it matters announces the
occasion from a schedule that looks at the records.

The trace is read from the execution flow, which ADR-0247 allows only with a reason. A parameter would have to be handed on
by every event, job and consumer between the agent's operation and the call, and whoever forgets it gets the loop. The trace
crosses all of them already, as telemetry. That record also wants a missing value to give the narrower answer, and here it
gives a task. What is at stake is a task too many, within the limits, and never a right: the trace decides nothing about what
a caller may do. The tools of a task get it as a value, because a runtime calls them on threads of its own.

A host that cuts traces inside its own code loses the filter and keeps the limits. The same trace finds everything a task led
to, in the jobs, the audit trail and the telemetry.

### 8. A task that began to change something is not repeated by itself

A second run of a model does not make the same calls, so no idempotency key protects it. Each call of an operation is written
down before it runs. A task that failed or was cut off is tried again while it has begun no command, and otherwise ends as
failed or interrupted. A person decides then.

### 9. Four limits, and one place where it is stopped

Each agent has them, from code: tasks in 24 hours, tasks for one key in 24 hours, tokens per task, and time per task. A task
over the first two waits. One over the others ends as failed. The second is what ends a loop about one record that point 7
does not see, before it uses up the budget of the agent. Turning the agent off ends what waits, and lets a running task begin
no further operation. The configuration that keeps all agents off does the same for all of them.

Writing down a call is the place that checks this. It holds the task's row, so that a stop waits for it or is seen by it. An
operation that was written down before the stop may still run to its end: nothing can promise more without holding a
transaction open around every operation.

### 10. In this version it asks nobody

Its commands run without an approval, because there is nobody to ask and because its rights are the limit. An operation that
asks a person to decide is refused, changes nothing, and tells the model that a person has to do it. What the model sends as
an answer to a decision is dropped. It gets no tools of remote MCP servers: they reach outside the application, where no
permission of the account counts.

What needs a person is done by a person, with the draft in front of them. A request to people that stays open for days, with
an audience and an end, is a building block of its own, which a workflow that waits for an approval needs as well. It gets
its own decision.

### 11. People see it where they work, and on one page

A record says who wrote it, from the account's id, and can keep the id of the task. The opt-in module `IndependentAgents` has
the operations and the page: the agents with their purpose and what they may do, their tasks, what woke each, which
operations it called and how they ended, its cost, and its report to those who may read it. It does not show what those
operations answered. Whether a task changed anything is read from its calls and never from what the model says.

The operation that lists tasks may be a tool of the agent a person talks to, which then answers "what happened today?" with
that person's rights. It answers facts and no text that a stranger or the model wrote, because that agent reads it with an
administrator's rights. Agents do not message people's assistants.

### 12. Tenants, nodes, databases

> **To be decided again.** The point on tenants was decided the day [ADR-0327](0327-tenancy-is-a-package-over-stores.md) was
> accepted, and before it was merged. No table of the framework names a tenant since, and service accounts are in the
> application's own store. So the tenant of an account is not built, and how an agent belongs to a tenant's store gets a
> decision of its own before agents work in an application with tenants.

- **Without tenants** nothing is said about them.
- **With tenants** a service account can belong to one, and only such an account can be an agent, in that tenant alone.
  Whoever manages the accounts thereby decides whose data an agent reaches, and no administrator of a tenant can use the
  rights of an account that was made for another one. Each operation runs in the tenant of the account, whatever way the
  application finds the tenant of a request.
- **On several nodes** a task runs on the node that took its message. Nothing has to be routed.
- **PostgreSQL only.** SQLite is refused at start by name (ADR-0226).
- **A host that does not turn this on** gets no table, no queue and no operation of it.

## Consequences

- An application gets agents that prepare work by declaring occasions and announcing them. A further agent, a further
  purpose, a correction of the text and a change of what one may do need no new version. A further occasion does.
- An agent with a schedule costs a run each time, whether or not it finds something. The page shows the next times and what
  the last tasks cost.
- "Drafts only" is an administrator's choice and no limit fixed in code. Whoever manages the accounts and may send mails
  themselves can let an agent send. The audit trail has each change.
- The account of an agent gets what every signed-in caller gets, the host's default roles included when it has no role of its
  own. It can call an operation that asks for no permission.
- A mail can talk an agent into anything its account may do: a wrong draft, or a draft that quotes a record it may read. The
  rights have to be chosen for the least careful reader of a stranger's text, and the draft has to be read before it leaves.
  The page says so.
- What an operation does in process is not checked again, as for every caller (ADR-0245). An operation that drafts and sends
  is an operation that sends.
- The permission is asked for the kind of record and not for the one record. An agent that may read only some mails is woken
  by another one too, reads nothing and says so.
- Each agent that hears an occasion runs for it, also when its instructions say that it is not concerned. Five agents that
  may read mails are five runs per mail, and two of them may draft an answer to the same one.
- A new right can wake an agent more often, and so can an occasion that a new version of the application adds. The page shows
  what each agent hears, and the limit per day bounds what it costs until somebody looks.
- Agents that may read each other's drafts hear of them. The chain ends by point 7, after runs that nobody needed. Whoever
  does not want that mutes the occasion.
- An agent with few rights can lead one with more to work, by what it writes. The second is as exposed to a stranger's text
  as the first.
- An agent that opens a case gets no task from the reminder that this case leads to a week later. A scheduled job that looks
  for such cases announces them.
- Two agents cannot take turns on one draft: the chain ends before. Many agents that wake each other can still get many tasks
  from one change, each in another order; the limits per key and per day bound that.
- An advance of a workflow run has the trace of the run's start whether or not somebody records telemetry. Today it has it
  only with a listener, so a test and a production system would answer differently.
- The cost for the model is bounded per agent. The bound of an application is that times its agents.
- Two tenants that want the same agent have two accounts and two texts. Nothing keeps them alike.
- `Elarion.Agents` references `Elarion.Queues` and `Elarion.AppPasswords`. A reference brings no table and no worker
  (ADR-0306).
- Nothing changes in the tables of the queue, the journals or the jobs.
- The two needs above come from the request this record answers. Whether a second application has them is not recorded.
  ADR-0307 asks that for a new battery; this extends one, and accepting this record is the maintainer's word for it.

## Rejected alternatives

**For the account**

- **An account of its own kind, cut to what a role was granted.** A third kind of principal under a permission ceiling, to
  which grants for everybody signed in do not apply, and a host that refuses to start when an agent's tools ask for no
  permission. It is a second set of rules for one kind of caller, and what it guards against, a permission that gives too
  much, is as wrong for a machine or a person.
- **A user of the application.** It appears among people, in choices of assignees and in counts, and needs an exception in
  each place.
- **The rights of a person**: whoever turned it on, or whoever caused the event. The agent stops when they leave, does what
  they may do and not what its work needs, and hides who acted. A background wake that kept its owner's rights was a critical
  advisory of one of the products compared.
- **Any service account**, also one with app passwords. A build server and an agent would write under one name, and whoever
  operates the agents could use the rights of an account that was made for something else.

- **One account for all tenants**, with a purpose for each. It saves accounts. It also lets the administrator of one tenant
  use rights that somebody gave the account for the work of another, shows them the names of accounts that are not theirs,
  and leaves nobody to say which tenant the account acts in.

- **The page left to each application**, as today. Every application with agents needs the same one, and each would have to
  think of the rule on given rights by itself.
- **A permission to give rights that one does not hold.** An organisation in which some people manage rights and never use
  them needs it. Until one asks, it is a permission that is every other permission, under a harmless name.

**For who defines an agent**

- **Agents in code**, with a text and a switch for the administrator. Every further purpose needs a new version, and until
  then somebody writes two purposes into one text.
- **Templates in code**, from which an administrator creates agents within the template's role and operations. It keeps
  "drafts only" in code. It also decides rights in a second place beside the account, and every new combination of rights
  needs a new version.
- **A list of tools per agent** beside its permissions. Two lists that have to agree, and only one of them protects anything.
- **Settings** for the texts. A setting is one value that code defines, and agents are a list. Where tenants share a database
  a setting is the application's, and everybody who may read the settings would read the instructions.

**For what wakes it**

- **The account's permissions alone**, with nothing to mute. An agent would run for everything it may read. To stop that,
  somebody would have to take away a right that its work needs, or split a permission in two that means one thing.
- **Occasions that an administrator chooses for each agent**, as the events of a webhook endpoint. It costs less by mistake,
  because nothing runs that nobody asked for. It also says the same thing twice: somebody who gives an agent the right to
  read mails and the instruction to answer them has said that mails concern it.
- **Code that names the agent.** It is the simplest call, and it cannot reach an agent that an administrator made yesterday.
- **Webhook events**, the closest block: named in code with a permission, chosen on a page. Such an event is a contract with
  somebody outside, with a body that is sent as it is. It has no key, by which ten mails become one task, and its body may
  hold what a stranger wrote, which must not become the text of a task.
- **Every integration event of the application**, chosen on a page. They are named for developers and change with the code,
  and somebody would have to say which member is the key.
- **MCP Events inside the application**, with each agent as a client that subscribes. The delivery is at least once and in no
  transaction, a lost process would lose or repeat what a task is made from, and somebody would have to subscribe each agent.
  It has no schedules.
- **A filter that an administrator writes.** It is useful and not needed to begin: the instructions can say what to leave
  alone. It can come later without changing what is decided here.

**For the clock**

- **Times that only code announces**, as an occasion like "every morning: open complaints". An administrator could not set a
  time, and each housekeeping purpose would need a new version, or an occasion for each hour that somebody might want.
- **A heartbeat for every agent.** One of the products compared woke its agent every 30 minutes to look around, and gave it
  up. It costs a run each time nothing happened, and finds the mail late.
- **`[Schedule]` and its operations**, extended by schedules that are made while the application runs. It enqueues a command
  that code defines. Its times can come from the configuration and an operator can pause it, but nobody can make one while
  the application runs, for one agent of one tenant. An agent's schedule is one value of one row, and a row that sends its
  own next message is a pattern the queues have already.
- **An agent that sets its own schedule**, with a tool. A stranger's mail could then talk it into standing work. OpenBot
  allows it, and by its settings asks a person before each change.

**For the task**

- **A job** with the texts as its command, merged while it waits. It has a state, attempts, a cancel and a clean-up. It has
  no place for what the agent did, its report and its cost, and no list can be filtered by them. With a row beside it there
  are two records of one thing. Workflows went the same way.
- **A workflow.** It replays its code against recorded steps
  ([ADR-0241](0241-a-workflow-run-is-a-job-that-replays-its-recorded-steps.md)). A model's next call is not a function of the
  recorded ones.
- **A session of the existing kind, run in the background.** A turn there belongs to a request: it is cancelled when its
  reader leaves, it waits for approvals in one node's memory, and it is private to its owner.
- **The holder of an app password** (ADR-0266) to say which task a call belongs to. It names what uses an app password, and
  an agent has none.

**Against loops**

- **A column of its own for the cause** on every message and every journal entry. It travels exactly where the trace travels
  and misses what the trace misses, and it is a column in two of the busiest tables of applications that have no agent.
- **The trace as it comes**, without a new one per task. A hundred mails imported in one request share a trace, and an agent
  that answered the first would ignore the others.
- **"Ignore events whose author is the agent."** Every consumer has to remember it, the event has to name its author, and it
  misses the chain through a job or a second agent.
- **No trace on a message that two senders share.** Then a person's change would always give a task. It takes the trace from
  the telemetry of every application for the sake of those with an agent.
- **An advance in the trace of whoever made the run go on.** What a person approves would then be theirs. It moves the spans
  of every run out of the trace that the published page promises, and a run would have as many traces as it had messages.
- **Limits alone.** An agent that reacts to drafts and writes drafts has a new key each time, so only the limit per day would
  end it, every day.

**For what people see**

- **Messages to each user's assistant.** Many assistants would tell many people the same thing, and somebody who does not
  talk to one would hear nothing.
- **The conversation of a task on its page.** It holds whatever the agent read. Reading tasks would be reading everything its
  role may read.
- **Approvals now.** The first version is useful without them, and an approval that lives as long as a turn does is the wrong
  one to build on.
