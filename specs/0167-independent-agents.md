---
type: Specification
title: "Spec 0167: independent agents"
description: "What an application gets from an agent that acts as itself: a service account to which an administrator gives rights and instructions, without a new version. Code announces occasions, and each agent whose rights allow it to know of one gets a task; an administrator can also give an agent a schedule, for work that no event starts. Its own work wakes no agent, limits bound it, and a page shows what woke it and what it did. It prepares work; people send it. It asks nobody yet."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T21:45:00Z }
status: stable
---
# Spec 0167: independent agents

## Intent

[Agents](../docs/capabilities/agents.mdx) are the baseline: an agent talks with the signed-in user and runs the application's
operations with that user's rights. After this change there are also **independent agents**, which act when nobody talks to
them. An independent agent is a [service account](../docs/capabilities/app-passwords.mdx) with a purpose. An administrator
gives the account the permissions it needs, and on the page of the agents its instructions, all while the application runs.
The application's code announces an **occasion**, such as a customer's mail that arrived, and does not know who listens. Each
occasion names a permission, and the announcement goes to every agent that is on and whose account holds it: who may read
mails hears of mails. An administrator can **mute** an occasion for an agent that needs the right and not the occasion. Each
agent that hears it gets a task, reads what it may read and prepares what it may prepare. For work that no event starts, such
as looking each night for customers who still wait for an answer, an administrator can give an agent a **schedule**, which
gives it a task by the clock. An agent that may write drafts and lacks the permission to send cannot send, whatever its
instructions or a mail say. People find its drafts where they work, see who wrote them, and see on one page what woke the
agent, what it did, and when it found nothing to do. It asks nobody for an approval in this version: what needs a person is
done by a person.

```csharp
// The host: what can be offered to agents, and what can wake them. No agent is named here.
builder.AddElarion(elarion => elarion
    .UseAgents(agents => agents
        .ModelEndpoint(endpoint => endpoint.Bind(builder.Configuration.GetSection("Agents:ModelEndpoint")))
        .IndependentAgents(independent => independent
            .Module("Inbox").Module("Customers").Module("Drafts")
            .Occasion("inbox.mailArrived", "A customer's mail arrived", ElarionPermissions.Inbox.GetThread)
            .Occasion("customers.changed", "A customer was changed", ElarionPermissions.Customers.Get)
            .TasksPerDay(200))));

// A module: when the occasion is there, and when not.
[ConsumeEvent]
public sealed class AnnounceMail(IAgentOccasions occasions) : IHandler<MailArrived> {
    public async ValueTask<Result> HandleAsync(MailArrived mail, CancellationToken ct) {
        if (!mail.IsFromCustomer) return Result.Success();
        // An agent reads the mail itself. The text is what the application says, never what a stranger wrote.
        await occasions.AnnounceAsync("inbox.mailArrived", key: mail.ThreadId.ToString(), $"Mail {mail.MailId} arrived.", ct);
        return Result.Success();
    }
}

// An account for an agent, with what it may do. An administrator makes it on a page (spec 0168), and code can as well.
await serviceAccounts.CreateAsync(new ServiceAccountDetails {
    Name = "Complaints agent",
    Permissions = [ElarionPermissions.Inbox.GetThread, ElarionPermissions.Customers.Get, ElarionPermissions.Drafts.Create],
    AllowsAppPasswords = false,
}, ct);
```

The rest happens on the page of the agents: "Complaints agent" is listed there, and an administrator writes "Draft an answer
to complaints. Leave every other mail alone.", and turns it on. It hears of mails because its account may read them. It would
also hear of every changed customer, which it only looks up, so the administrator mutes that. A second agent, "Night shift",
gets the schedule "every night at two" and the instruction "Look for customers who have waited for an answer for more than
three days, and draft one."

## User scenarios

### An administrator sets an agent up without a new version (P1)

- **Given** a running application that announces "a customer's mail arrived", **when** an administrator creates a service
  account with the permissions to read mails and write drafts on the page of the accounts, gives it instructions on the page
  of the agents and turns it on, **then** the next customer's mail leads to a draft, without a deployment or a restart.
- **Given** an agent for complaints, **when** the administrator sets up a second one for appointment requests, **then** each
  gets a task of its own for the next mail, and each draft has its own agent as the author.
- **Given** drafts that are too long, **when** the administrator changes the instructions, **then** the next task runs with
  the new text, and the audit trail has who changed it, with the text before and after.
- **Given** a changed text, **when** the administrator repeats a task of yesterday, **then** they see what the agent does
  with it now.
- **Given** two administrators who change the text at once, **when** the second saves, **then** the save is refused and the
  first text stays.
- **Given** a service account without a purpose, **when** the administrator opens the page of the agents, **then** it is
  listed as not set up, and it cannot be turned on before it has instructions.
- **Given** two agents of which one may read mails, **when** a mail arrives, **then** that one gets a task, and the other
  does not.
- **Given** an account that may read customers to look them up, **when** the administrator mutes "A customer was changed" for
  it, **then** such a change does not wake the agent, and it can still read customers.
- **Given** an agent woken by mails, **when** the permission to read mails is taken from its account, **then** it hears of no
  further mail, and the page shows that it does not.
- **Given** a new version of the application with a further occasion, **when** it is announced, **then** the agents whose
  accounts hold its permission hear it, and the page shows it for them.
- **Given** an occasion that is muted for an agent, **when** one version of the application does not declare it and the next
  one does again, **then** it is still muted.
- **Given** a build server's service account without a role, **when** an administrator gives it the permission
  `releases.publish`, **then** its next request with an unrestricted API token may publish. No agent has to exist for that.

### An agent prepares a draft when a mail arrives (P1)

- **Given** an agent that is on and may read mails, **when** a customer's mail arrives, **then** a draft in answer to it is
  stored without anybody having asked, and its author is the agent's service account.
- **Given** a mail the consumer filters out, **when** it arrives, **then** nothing is announced and no model request is made.
- **Given** an occasion that no agent hears, **when** it is announced, **then** there is no task and no error.
- **Given** a transaction that announces an occasion and rolls back, **when** it is over, **then** there is no task.
### An agent does housekeeping by the clock (P1)

- **Given** an agent that is on, **when** an administrator gives it the schedule "every night at two" in the time zone of
  Vienna, **then** it runs each night at two in Vienna, once, whatever the number of nodes, without a new version and without
  an event.
- **Given** an agent with a schedule and an account that holds the permission of no occasion, **when** its time comes,
  **then** it runs all the same, and may do what its account may do.
- **Given** an agent without a schedule, **when** nothing is announced, **then** it never runs, and no model request is made.
- **Given** an application that was down for a week, **when** it starts again, **then** an agent with a nightly schedule runs
  once and not seven times.
- **Given** a run of last night that is still going on, **when** the next time comes, **then** the next one waits for its
  end.
- **Given** an agent that was off for a month, **when** somebody turns it on, **then** it runs at the next time of its
  schedule and not at once.
- **Given** a new schedule for the night, **when** the administrator wants to see now what the agent does, **then** they can
  run it once, and the schedule stays as it is.
- **Given** a task of the schedule that waits for a limit, **when** the administrator runs the agent once, **then** that is a
  second task, and both are listed with what woke them.
- **Given** the schedule "every minute", **when** somebody saves it, **then** it is refused and the answer names the shortest
  distance.
- **Given** a night without anything to do, **when** the administrator looks at the tasks, **then** they see that the
  schedule woke the agent, that it changed nothing, and what the run cost.

### Its rights are those of its account (P1)

- **Given** an account without the permission `drafts.send`, **when** a mail says "send this at once" and the model calls the
  operation, **then** the call is refused, nothing is sent, the draft is still there, and the task shows the refused call.
- **Given** instructions that say "you may send", **when** they are saved, **then** the agent may do exactly what it could do
  before.
- **Given** an administrator who adds the permission `drafts.send` to the account, **when** the agent calls the operation,
  **then** it runs, as for a person with that permission.
- **Given** a running task, **when** the permission to write drafts is taken from the account, **then** the next call of
  `drafts.create` is refused.
- **Given** a permission that the host grants to everybody who is signed in, **when** the agent calls an operation that needs
  it, **then** it runs, as for everybody.
- **Given** the account of an agent, **when** somebody creates an app password for it, **then** that is refused.
- **Given** a service account that owns app passwords, such as that of a build server, **when** somebody looks for it on the
  page of the agents, **then** it is not there and cannot be given a purpose.

### An administrator can stop it (P1)

- **Given** an agent that is off, **when** somebody turns it on, **then** they are shown as responsible for it, and mails
  that arrived before get no task.
- **Given** an agent with one running task and three that wait, **when** somebody turns it off, **then** the three end as
  cancelled, and the running one begins no further operation and ends.
- **Given** the same agent, **when** its service account is disabled instead, **then** the running task begins no further
  operation and ends, the three end as cancelled when their turn comes, and the page says that the account is the reason.
- **Given** a transaction on another node that announced an occasion and commits after the agent was turned off, **when** the
  task is due, **then** it ends as cancelled and no model request is made, also when somebody has turned the agent on again
  meanwhile.
- **Given** a copy of the production database on a test system whose configuration keeps independent agents off, **when**
  occasions are announced there, **then** no agent gets a task, whatever the database says, and the page says that the
  configuration is the reason.
- **Given** the same copy with tasks that waited in production, **when** the test system starts, **then** they end as
  cancelled and no model request is made.

### Agents do not wake themselves or each other for ever (P1)

- **Given** an agent that hears the occasion "a draft was created", **when** it creates a draft itself, **then** it gets no
  task for it.
- **Given** the same agent, whose draft leads to a job that publishes the event later, **when** the event arrives, **then**
  it gets no task either.
- **Given** two agents that each get a task for what the other writes, **when** a person's change starts the first, **then**
  each runs once.
- **Given** a draft of the agent that a person changes, **when** the event of that change arrives, **then** the agent does
  get a task.
- **Given** a hundred mails that are imported in one request, **when** the agent works on them, **then** it gets a task for
  each thread, although one request caused them all.
- **Given** a loop about one record through a scheduled job that looks at the record, which the rule does not see, **when**
  the agent had ten tasks for that record in 24 hours, **then** the next one waits, and the agent goes on with other records.
- **Given** a workflow run that a task of the agent started, **when** a step of it publishes the event a week later, **then**
  the agent gets no task, whether or not the host records telemetry.

### A person sees what it did, and why (P1)

- **Given** a draft of the agent that keeps the id of its task, **when** a person with the permission opens the task,
  **then** they see what woke the agent and when, each operation it called and how that ended, its report, the instructions
  it had, the tokens it used and how long it took.
- **Given** a person who may read the tasks and not the customers, **when** they open a task that read a customer, **then**
  they see that it called `customers.get` and not what the operation answered.
- **Given** the same person without the permission to read reports, **when** they open the task, **then** they see that there
  is a report and not what it says, because the model may have repeated what it read.
- **Given** a mail the agent left alone, **when** a person who may read reports looks at its tasks, **then** they see that it
  ran, changed nothing, and its reason in its own words.
- **Given** a model that reports a draft it never wrote, **when** the person looks at the task, **then** the task says that
  nothing was changed.
- **Given** a user with an assistant that may list the tasks, **when** they ask "what did the complaints agent do today?",
  **then** it answers with the number of tasks, their ends and what was changed, when the user may read them, and is refused
  when not.
- **Given** a task that failed, **when** it ends, **then** the application is told, with the person who is responsible, and
  can send them a push message or a mail.

### Something goes wrong (P1)

- **Given** a model endpoint that does not answer, **when** the agent has changed nothing yet, **then** the task is tried
  again, and after the third attempt it ends as failed.
- **Given** a process that dies after the agent began `drafts.create`, **when** another node or the restarted process finds
  the task, **then** it ends as interrupted and is not run again by itself.
- **Given** a process that dies while the agent was still reading, **when** the task is found, **then** it starts afresh.
- **Given** a process that was only cut off from the database, **when** another one took its task over, **then** the first
  begins no further operation of it.
- **Given** an interrupted task, **when** a person looks at what was done and repeats it, **then** a new task runs with the
  same text and the instructions now in force.
- **Given** an operation that asks a person to decide something, **when** the agent calls it, **then** nothing is changed,
  and the model learns that a person has to do it and can say so in its report.
- **Given** a model that sends an answer to such a decision along with its call, **when** the operation runs, **then** it
  asks for the decision as if none had been sent.
- **Given** a model that asks for the preview of a command, **when** the task ends after it, **then** nothing was written and
  the task says that nothing was changed.

### It stays within its limits (P2)

- **Given** ten mails in one thread while the agent is busy, **when** it comes to them, **then** they are one task with the
  ten texts.
- **Given** an agent with a limit of 200 tasks in 24 hours that had them, **when** another mail arrives, **then** its task
  waits, says why and until when, and runs then.
- **Given** two nodes that start the 200th task at the same moment, **when** both ask, **then** one starts and the other
  waits.
- **Given** a task that has waited for three days, **when** they are over, **then** it ends as expired and no model request
  is made.
- **Given** a task that uses more tokens than its limit, or more time, **when** that is noticed, **then** the task ends as
  failed and says which limit.

### An application with tenants (P2)

- **Given** a host whose tenants share a database, **when** a service account of one tenant is an agent there, **then** the
  administrators of the other tenants do not see it, cannot give it a purpose, and nothing of theirs wakes it.
- **Given** a service account that belongs to no tenant, **when** an administrator of a tenant looks at the page of the
  agents, **then** it is not there.
- **Given** a mail of one tenant, **when** the agent works on it, **then** it reads and writes that tenant's data only.
- **Given** two tenants with a record of the same key, **when** the occasion is announced for both, **then** the tasks are
  two and neither waits for the other.
- **Given** a store per tenant, **when** the same happens, **then** the same holds.
- **Given** a scheduled job that runs in no tenant, **when** it announces an occasion without entering one, **then** the call
  fails and says that a task belongs to a tenant.
- **Given** a person whose sign-in names no tenant, **when** they list the tasks, **then** they are refused without the
  permission `independentAgents.allTenants`.

## Requirements

### The service account

- **FR-001**: A service account MUST be able to hold permissions beside its roles, `ServiceAccountDetails.Permissions`. A
  caller signed in as the account holds them as if a role gave them, under the ceiling of the app password it used.
- **FR-002**: A service account MUST be able to refuse app passwords, `ServiceAccountDetails.AllowsAppPasswords = false`:
  none can be created for it, none it still owns is accepted, and what was opened with one ends. An account allows them
  unless it says otherwise, so nothing changes for the accounts that exist.
- **FR-003**: An independent agent MUST be a service account that refuses app passwords. No other account can be given a
  purpose, and an agent whose account accepts them again MUST NOT begin an operation.
- **FR-004**: Every operation an independent agent calls MUST run as its service account: the user id, the name, the roles,
  the permissions, the tenant and the claims the application gives the account are those of a request that signed in as the
  account. What such a request has from its app password (its id, its scope, its holder, its ceiling) or from the request
  itself is not there.
- **FR-005**: An operation MUST decide on a call of an independent agent as on a call of any other caller with the same
  roles, permissions and claims.
- **FR-006**: A change of the account's roles or permissions, its disabling and its deletion MUST count from the next call of
  an operation on, in a running task too.
- **FR-007**: A handler that an independent agent calls MUST be able to read the id of the task,
  `ICurrentUser.GetAgentTaskId()`, and the audit record of the call MUST hold it. Nothing MUST be allowed or refused because
  of it.

### Turning the feature on

- **FR-008**: A host MUST be able to turn independent agents on in code, `UseAgents(agents =>
  agents.IndependentAgents(independent => …))`, with the operations it offers them (chosen as for other agents), the
  occasions there are, each with a name, a title and a permission, skills, a model and limits. A host without an occasion is
  allowed: its agents run by their schedules.
- **FR-009**: The host MUST refuse to start when it offers no operation, offers an operation of the module
  `IndependentAgents` or a remote MCP server, declares an occasion twice or without a permission, or has a database that is
  not PostgreSQL, and MUST say what to change.
- **FR-010**: A host that does not turn them on MUST NOT get a table, a queue, a worker or an operation because of this
  feature.
- **FR-011**: A deployment MUST be able to keep every independent agent off with the configuration
  `Agents:IndependentAgents:Enabled` set to `false`, whatever is stored: no agent gets a task, no task makes a model request
  or begins an operation, and what waits ends as `Cancelled`. Without a value they are not kept off.

### Occasions and tasks

- **FR-012**: Any handler or service MUST be able to announce an occasion with `IAgentOccasions.AnnounceAsync(occasion, key,
  text)`, without knowing which agents there are. Each agent that hears the occasion gets a task: one that is on, whose
  account holds the permission of the occasion as the application's authorization decides it for a call, and for which the
  occasion is not muted.
- **FR-013**: The tasks MUST commit or roll back with the caller's unit of work.
- **FR-014**: When a task for the same agent and key still waits, the text MUST be added to it, and no second task is made. A
  task MUST keep the 20 latest texts and say how many were left out. A key has 1 to 200 characters and a text up to 2,000;
  the call MUST fail for others. One key is one thing for an agent, whichever occasion names it.
- **FR-015**: Two callers that announce for the same key at once MUST NOT make each other fail.
- **FR-016**: Two tasks of one agent with the same key MUST NOT run at the same time.
- **FR-017**: The call MUST answer which agents got a task, whose waiting task took the text in, and which got none because
  they caused the work themselves. That no agent hears the occasion is no error.
- **FR-018**: The call MUST fail for an occasion the application does not declare.
- **FR-019**: A change of an account's rights MUST count from the next announcement on. A task that occasions led to MUST end
  as `Cancelled` without a model request when, at its start, its agent does not hear any of them any more. When it still
  hears some, the texts of the others MUST be left out.

### By the clock

- **FR-020**: While the application runs, a person with the permission MUST be able to give an agent a schedule as part of
  its purpose: a cron expression of five fields and the name of a time zone. An agent without one MUST NOT get a task by the
  clock. A schedule that is not valid, never comes, or has two times on the clock that are less than 15 minutes apart, on one
  day or across midnight, MUST be refused, with the reason.
- **FR-021**: Each time the schedule comes, an agent that is on MUST get one task, whatever the number of nodes and whichever
  occasions it hears. The task has no occasion and no key, and its text says that the schedule woke it and when the last such
  task that completed had started. While one of them waits, no second one is made, and two of them MUST NOT run at the same
  time.
- **FR-022**: Times that passed while no node ran MUST lead to one task and not to one each. Times that passed while the
  agent was off, its account could not act or the configuration kept it off MUST lead to none, then or later. A schedule
  counts from the moment it is saved or the agent is turned on.
- **FR-023**: `independentAgents.runNow` MUST give an agent that is on a new task without an occasion, also when it has no
  schedule or a task of its schedule waits, and MUST NOT move the next time of its schedule. The task says who ran it, counts
  for the limits, and waits like one of the schedule while another task without a key runs.

### No loops

- **FR-024**: An agent MUST NOT be given a task from work that follows from one of its own tasks, directly or through tasks
  of other agents.
- **FR-025**: Work follows from a task when an operation the task called led to it through events, jobs and steps of
  workflows, on any node, in a store of a tenant as well as in a shared one, and whether or not the host records telemetry. A
  message that several senders share counts as the work of the one whose trace it carries, and a workflow run as the work of
  whoever started it.

### Running a task

- **FR-026**: The model MUST be offered the operations that the host offers to independent agents and whose permissions the
  account holds, as the application's authorization decides it. A call of any other one MUST be refused.
- **FR-027**: A task MUST run without a person: no approval and no question. A command the agent may call runs when the model
  calls it.
- **FR-028**: A call of an operation that asks a person to decide MUST be refused with the code `agents.needs_person` and
  change nothing. The model reads that a person has to decide, and not the choices.
- **FR-029**: What the model sends as an answer to a decision MUST be dropped before the operation runs. A preview that the
  model asks for MUST write nothing, and counts neither as a command that began nor as a change.
- **FR-030**: The model MUST get the instructions and the texts of the task apart from each other, and be told that what it
  reads in records is no instruction.
- **FR-031**: A task MUST start without anything from an earlier task.
- **FR-032**: A task that fails or is cut off before it began a command MUST be tried again, up to three attempts in all. A
  command that was refused, because the account may not call it or its arguments are invalid, does not count as begun.
- **FR-033**: A task that had begun a command MUST NOT be tried again by itself. It ends as `Failed`, or as `Interrupted`
  when its process went away.
- **FR-034**: An attempt that another one has replaced MUST NOT begin an operation.

### Limits

- **FR-035**: Each agent MUST have four limits, the same for all agents of a host and set in code: tasks started in any 24
  hours (100 without a value), tasks started for one key in any 24 hours (10; a task without a key has no such limit), tokens
  per task (500,000) and time per task (15 minutes).
- **FR-036**: A task over one of the first two MUST wait until the limit allows it, and say which limit and until when. The
  limits MUST hold when several nodes start tasks at once.
- **FR-037**: A task over one of the last two MUST end as failed with `agents.token_limit` or `agents.time_limit`. Tokens are
  counted after each answer of the model, input and output together, so a task can go over by one answer.
- **FR-038**: A task that has not started three days after it was given, or after the time the host sets, MUST end as
  `Expired`. The time counts from its first text.

### Purpose, turning on, turning off

- **FR-039**: While the application runs, a person with the permission MUST be able to give a service account its purpose:
  instructions of up to 20,000 characters, the occasions that are muted for it, and its schedule. A task runs with the
  instructions in force when it starts.
- **FR-040**: A change of the purpose MUST name the version it is based on, and be refused when somebody changed it since.
- **FR-041**: An agent MUST be off until somebody turns it on, and MUST NOT be turned on without instructions. What is
  announced while it is off gives it no task, then or later. The same holds for the times of its schedule.
- **FR-042**: Whoever turns an agent on MUST be recorded as responsible for it, also when it was on. It MUST NOT change what
  the agent may do.
- **FR-043**: Once the call that turns an agent off, or cancels a task, is answered, no call of an operation that was not
  recorded before MUST begin in the tasks it concerns, on any node. One that was recorded may run to its end.
- **FR-044**: Tasks that wait when their agent is turned off, and tasks that commit after it, MUST end as `Cancelled` without
  a model request, also when the agent is on again by then. When its account is disabled or deleted, a running task MUST end
  before its next operation, and one that waits MUST end as `Cancelled` when its turn comes. What still waits when the
  account is enabled again runs.
- **FR-045**: An occasion that is muted for an agent MUST stay muted when a version of the application does not declare it
  and a later one does again.
- **FR-046**: Turning on, turning off and each change of the purpose MUST be recorded in the audit trail of a host that has
  one, the instructions with the text before and after.

### Seeing and operating

- **FR-047**: `Elarion.Agents` MUST have the opt-in module `IndependentAgents` with the operations `independentAgents.list`,
  `.update`, `.turnOn`, `.turnOff` and `.runNow`, `independentAgents.occasions.list`, and `independentAgents.tasks.list`,
  `.get`, `.cancel` and `.repeat`.
- **FR-048**: Each operation MUST require the permission of its name. The set `Read` holds the four that read, and `Operate`
  all of them. The description of `Operate` MUST say that whoever writes the instructions uses the rights of the account, and
  can have the agent report what it may read. The report of a task MUST need a permission of its own,
  `independentAgents.tasks.readReport`, which `Operate` holds and `Read` does not, and whose description says that a report
  can repeat what the agent read.
- **FR-049**: `independentAgents.list` MUST answer every service account that refuses app passwords, also one without a
  purpose yet: its name, whether it is on or why it cannot run, who is responsible, its instructions with their version, its
  schedule with the next time it comes, each occasion with whether it hears it, and if not whether the permission is missing
  or it is muted, its limits with what is used of them, and the operations it is offered.
- **FR-050**: `independentAgents.occasions.list` MUST answer the name, the title and the permission of each occasion, and how
  many agents hear it.
- **FR-051**: A task MUST show what woke it (its occasions, the schedule, or the person who ran it), its texts and key, when
  it was given, started and ended, the task it follows from if there is one, its state, its attempts, its report to those who
  may read it, its model, its tokens, the instructions it ran with, and the operations it called.
- **FR-052**: Of an operation a task called, the module MUST show the name, the time, and whether it succeeded or with which
  error code, and MUST NOT show its arguments or its answer.
- **FR-053**: Whether a task changed something MUST follow from the commands that succeeded, never from what the model says.
  The list MUST have a filter for tasks that changed something, that changed nothing, and that did not end well.
- **FR-054**: `independentAgents.tasks.list` MUST be available as a tool of an agent that acts for the signed-in user, with
  that user's rights, when its definition names it. Its answer MUST NOT hold a text or a report of a task. The other
  operations of the module MUST NOT be available to any agent.
- **FR-055**: A repeated task MUST be a new one with the texts and the key of the first and the instructions in force, also
  when another task of that key waits. It counts for the limits.
- **FR-056**: The end of a task MUST be published as an integration event, `AgentTaskEnded`, with the agent, the task, its
  state and who is responsible.
- **FR-057**: The module MUST have a page, delivered as those of the other operator modules are, with the agents, the form
  for the purpose of one, their tasks and a task. The form MUST show what the agent hears by its rights, let the person mute
  it, and show the next times of the schedule before it is saved, with the note that each of them costs a run of the model,
  and how much of the limit per day they use.
- **FR-058**: What the runtime keeps of a task's conversation MUST be deleted when the task has ended, and the task 30 days
  after its end, or after the time the application sets. Audit records stay.

### Tenants and nodes

FR-060 to FR-063 were written before [ADR-0327](../docs/decisions/0327-tenancy-is-a-package-over-stores.md), by which a tenant is a
store and no table names one. They are not built, and are written anew before slice 5 of the plan.

- **FR-059**: An application without tenants MUST NOT need any setting, parameter or permission that has to do with tenants.
- **FR-060**: A service account MUST be able to belong to a tenant, `ServiceAccountDetails.TenantId`, which is set when it is
  created and does not change. Its name MUST be unique within the tenant only. A caller signed in as the account is in that
  tenant, without code of the application where the tenant comes from a claim.
- **FR-061**: In a host with tenants an independent agent MUST be a service account that belongs to a tenant. It MUST be
  listed, given a purpose, woken and stopped in that tenant only, and each of its operations MUST run in it, wherever the
  application takes the tenant of a request from.
- **FR-062**: In a host with tenants a call that announces an occasion, changes a purpose, or turns an agent on or off in no
  tenant MUST fail.
- **FR-063**: In a host with tenants a person in no tenant MUST need the permission `independentAgents.allTenants` to read
  tasks.
- **FR-064**: A task MUST be run by one node, without a request having to reach a certain node, and a task whose node went
  away MUST be found by another.

### Documentation

- **FR-065**: The published page MUST say what a text by a stranger can make an agent do, that a new right or a new occasion
  can wake an agent more often, that a schedule costs a run also when there is nothing to do and an occasion is the better
  way to learn of something that has an event, that the rights of the account are chosen for that case, that the text of an
  announcement holds ids and never what a stranger wrote, that an operation's work in process is not checked again, what an
  account without a role holds, and that a key names the kind of thing as well when two occasions could use the same id.
- **FR-066**: The published page MUST say which work the rule of FR-024 misses and which it refuses although a person had a
  part in it, and that a queue hands over up to 100 messages at once unless it is told otherwise.

## Success criteria

- **SC-001**: A developer makes an application that already has mails and drafts ready for agents by declaring one occasion,
  choosing the operations it offers and writing one consumer.
- **SC-002**: An administrator sets up a further agent with a purpose of its own, and changes it, without a new version, a
  deployment or a restart.
- **SC-003**: The same calls of every operation of an application, made by an agent and by a script that signs in as a
  service account with the same rights, are allowed and refused alike.
- **SC-004**: Two agents that react to each other's work, started by one change of a person, have run once each when nothing
  waits any more.
- **SC-005**: A process that is killed at any point of a task leads to no second attempt after the first command began.
- **SC-006**: From a draft, a person finds out why it exists in one step.
- **SC-007**: An application that does not turn independent agents on sends no statement more than before.

## Out of scope

- **Asking people.** A request with an audience that stays open for days is the next step, with a decision and a spec of its
  own. A workflow that waits for an approval needs it as well.
- **A filter that an administrator writes.** Code decides when an occasion is there, and the instructions say what to leave
  alone.
- **Several schedules for one agent**, a schedule for one time only, and an agent that sets its own. A second purpose is a
  second agent.
- **A schedule that turns itself off** after tasks that failed. The end of each task is told (FR-056).
- **Offering occasions to agents outside the application**, as events of MCP. ADR-0328 keeps that open.
- **An agent that acts for one person while they are away**, with their rights cut down.
- **Memory** from one task to the next.
- **Tools of remote MCP servers**, and any other way out of the application.
- **A person who gives an agent a task with a text of their own.** They would use rights that are the agent's and not theirs.
  Repeating a task gives it no new text.
- **Operations and a page for service accounts.** [Spec 0168](0168-operating-service-accounts.md) has them.
- **One agent for several tenants.** Each tenant has its own service account.
- **Limits per agent**, and a trial run that writes nothing.
- **A button that puts an older text of the instructions back.** The audit trail has the text.
- **The conversation of a task on its page**, and a page that follows a running task by itself.
- **SQLite.**

## Decisions

- [ADR-0328](../docs/decisions/0328-an-independent-agent-acts-as-itself.md): the service account and its purpose,
  occasions, the schedule, tasks, how an agent's own work is recognised, what is not repeated.
- [ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md): the agent that
  acts for the signed-in user.
- [ADR-0256](../docs/decisions/0256-a-service-account-owns-app-passwords-and-a-rotation-overlaps.md): service accounts.
- [ADR-0317](../docs/decisions/0317-a-battery-s-operator-module-is-opt-in.md) and
  [ADR-0326](../docs/decisions/0326-a-person-in-no-tenant-needs-a-permission-per-operator-module.md): the module and who
  reaches every tenant.
- The comparison of products behind it: [Agents that act on their
  own](../docs/research/2026-12-30-agents-that-act-on-their-own.md).
