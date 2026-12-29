---
type: Specification
title: "Spec 0161: Contracts that outlive a build"
description: "A build compares the operations, events, HTTP APIs and stored payloads with those of the last release and warns of each change an old client, an old node or an old row does not survive; one table holds the rules, one command accepts a break, and a payload a node cannot read waits for one that can."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# Spec 0161: Contracts that outlive a build

## Intent

The baseline is [the exported schema](../docs/capabilities/transports/schema-generation.mdx), which nothing compares
with what was released, and the stored names of [jobs](../docs/capabilities/jobs.mdx),
[journals](../docs/capabilities/journals.mdx) and [workflows](../docs/capabilities/workflows.mdx), whose rules a
developer has to know. After this change a developer who breaks a **released contract**, one that a client or a row
still holds, hears it from the next build: which contract, which member, who is hurt, and what to do instead. A break
that is meant is accepted with one command and shows in the pull request. While a deployment rolls, a node of the old
build that meets a payload of the new one leaves it to a node that can read it.

```text
Billing.csproj : warning ELCON001: Operation 'invoices.list' no longer sends 'items[].dueDate'. A page of the last release reads it.
Keep the member, or accept the break: dotnet build -t:AcceptElarionContracts -p:Contracts="invoices.list"
```

## User scenarios

### A break is reported where it is made (P1)

- Given an application whose released contracts are in the repository, when a developer makes a parameter of an
  operation required and builds, then the build warns, and the warning names the operation, the parameter, who is hurt
  and how to accept it.
- Given the same, when the developer adds a member to a result and builds, then the build says nothing.
- Given the same, when the developer adds an enum value to a result and builds, then the build succeeds without a
  warning and lists the change as a note.
- Given a pipeline that turns the warning into an error, when a pull request holds a break that nobody accepted, then
  its build fails.
- Given an application without released contracts in the repository, when it is built, then nothing is compared and
  nothing is said.
- Given a changed description, two members in another order, or another description of a tool for a model, when the
  application is built, then nothing is said.
- Given a change of a sort the table does not name, such as a named preset, when the application is built, then it is
  listed as a note.
- Given a permission that is added to a client-event topic, when the application is built, then the build warns that an old
  page loses its whole event stream.
- Given an updated package whose module changed three operations, when the application is built, then the build gives one
  warning, which names the package.

### A break is accepted on purpose (P1)

- Given a reported break of one operation, when the developer accepts that operation and builds, then the build no
  longer reports it, still reports the breaks of other contracts, and the change of the promise is a diff of files in
  the repository.
- Given a release without open breaks, when the developer accepts without a name, then the next build compares with
  exactly what was released, and accepting once more changes no file.
- Given an open break, when somebody accepts without a name, on their machine or in the pipeline, then the command lists
  the break, fails and changes nothing.
- Given a name that no contract has, when somebody accepts it, then the command fails and says which names are close.
- Given an application that never had released contracts, when the developer accepts everything, then the check is on
  from then on.

### A row of the old build is still read (P1)

- Given a released job, when a developer renames it without its former name, or makes a member of its command required,
  and builds, then the build warns.
- Given the same for a message, a journal entry, an integration event, the input or a signal of a workflow, the state of
  a durable object or a setting value, then the build warns too.
- Given a consumer of an integration event or a journal without a declared name, or an idempotent command, when its class
  moves to another namespace, then the build warns and names the declaration that keeps the stored name.
- Given an event sent as a webhook or a client command, when a member of it is removed, then the build warns that an
  outsider reads it.
- Given a changed command of a job, when the web client is generated, then it is the same as before.
- Given an integration event without a declared name, when its class moves to another namespace, then the build warns
  and names the declaration that keeps the stored name.

### Two builds run side by side (P1)

- Given a job whose command a node of the old build cannot read, when that node takes it, then the job waits, no attempt
  is used up, and a node of the new build runs it.
- Given the same for a message, an integration event, a journal entry and the alarm of a durable object whose state the
  node cannot read, then they wait and are handled in the same way.
- Given a batch of messages of which one cannot be read, when a node takes it, then the others are handled at once, and of
  those that keep an order only the later ones of the same key wait.
- Given a workflow run whose input a node of the old build cannot read, when that node takes it, then the run stalls and does
  not fail, and it is due again for a node of the new build within two minutes.
- Given a payload no node can read, when an hour has passed, then it is dead, with a code of its own, and an operator
  can send it again after a fix.
- Given an idempotent command that the old build carried out, when its retry reaches a new build that cannot read the
  stored answer, then the caller is told that the command was carried out and its answer is lost, the command does not
  run again, and the client does not retry.

### An operation is renamed (P2)

- Given an operation renamed with its former name declared, when a page of the last release calls the former name, then
  it is answered as under the new one, with the same checks.
- Given the same, when the application is built, then the build does not report the former name as gone, and the client
  generated from it calls the new name.
- Given a release in which the former name was still declared, when the next one drops it, then the build lists that as a
  note.
- Given calls under the former name, when an operator looks at the telemetry, then they see how many there are.
- Given a renamed operation whose permission was named after it, when a caller with a grant of the old permission calls the
  former name, then the call is refused as under the present name.
- Given a former name that another operation has, when the application is built, then the build fails and names both.

### The database is asked what is left (P2)

- Given a database with jobs, messages, entries, object states and runs of an older build, when an operator asks the new
  build to check them, then it lists each it cannot read and each whose name it does not know, by contract and number,
  changes nothing, and ends with 1.
- Given that nothing is stored under a former name any more, when the check runs, then it says that this former name may
  go.
- Given a payload that cannot be read, when the check reports it, as text or as JSON, then the content is not in the report.
- Given an application with a store of its own that takes part, when the check runs, then it reports that store as well.

## Requirements

### The rules

- **FR-001**: The check MUST judge each change by this table. *Fine* is not mentioned, a **note** is listed and fails
  nothing, and a **break** is a warning until it is accepted.

| You change … | in what your client sends (params) | in what a row holds (job, message, entry, event, input, signal, state, setting) | in what you send your client (result, event, error data, session) | in an HTTP API, a webhook or a client command, for outsiders |
| --- | --- | --- | --- | --- |
| Add a member that may be missing (nullable, or with a default) | fine; **break** where every member must be present; note for a default other than null in an idempotent command: a retry over the deployment is refused | fine; note inside an object of a durable object's state: an old node that writes the state loses it | fine | fine |
| Add a member that must be there (`required`, or a parameter without a default) | **break** | **break** | fine † | **break** in a request, fine in an answer |
| Add a member that is not nullable and that the reader fills in (`int Count { get; init; }`) | note: the server reads 0 from an old page | note: an old row reads as 0 | fine † | note in a request, fine in an answer |
| Remove a member | **break**: what the old page sends is dropped | **break**: what the row holds is dropped | **break**; note for one that could be missing before | **break** |
| Rename a member | **break**. Keep the old name on the wire with `[JsonPropertyName]` | the same | the same | the same |
| Make an optional member required | **break** | **break** | fine † | **break** in a request, fine in an answer |
| Make a required member optional | fine; **break** in a case of a union without a discriminator | the same | **break** | as on the left in a request, **break** in an answer |
| Change the type of a member | **break**; whole number to number is fine | the same | **break**; between whole number and number is fine | by direction, as on the left; number to whole number is fine in an answer |
| Make a whole number smaller (`long` to `int`) | note: the old page shows the message | **break** | fine | **break** in a request, fine in an answer |
| Add an enum value, or a kind to a union with a discriminator | fine † | fine: an old node leaves it to a new one; note for the state of a durable object and a setting, which cannot wait | note: an old page passes it through | fine in a request, **break** in an answer |
| Add a case to a union without a discriminator, or give a case a member another case has | **break**: an old payload may fit two cases now, and is refused | the same | **break** | **break** |
| Remove an enum value, a kind or a sort key | **break** | **break** | fine | **break** in a request, fine in an answer |
| Validate more strictly (length, range, pattern, format, size) | note: the old page shows the message | **break** where the payload is validated when it is handled, also when that is turned on | fine | **break** in a request, fine in an answer |
| Validate less strictly | fine † | fine | fine; note for another format of a text | fine in a request, **break** in an answer |
| Change the default of a member | note: an old page that leaves it out gets the new one | the same | – | note |
| Remove or rename the contract | **break**, unless its former name is kept with `Aliases` | **break**, unless its former name is kept: with `Aliases`, for an idempotent command with `[Idempotent(Operation = …)]`, for a durable object and a setting by a migration that renames the rows | **break** (a topic, a session section) | **break**. A new version is a new API name |
| Drop a former name, or give it to another contract | note: a page older than the last release may still call it | **break**. Ask `contracts check` whether a row still has it | – | – |
| Ask for a sign-in, a role, or another or one more permission | note: the old page shows the refusal. Grants of a renamed permission must be moved | – | **break** for a topic: the whole event stream of an old page is refused | **break** |
| Declare a new error code | – | – | note: an undeclared error to an old page | fine |
| Stop answering with an error code | – | – | fine | fine |
| Make an operation idempotent with a required key, or no longer idempotent | **break** | – | – | **break** |
| Make a query a command | **break**. The reverse is fine | – | – | the method of the route: **break** |
| Change the prefix of the operations, or the route or method of an endpoint | **break** | – | – | **break** |
| Anything else the released files hold and this table does not name | note | note | note | note |

† Fine for what is old, and it fails the other way round: a page of the new build whose call reaches an old node while the
deployment rolls, and every such page after a rollback. The old node does not send the member, or refuses the value. It passes with
the last old node, and [spec 0162](0162-an-old-client-and-a-new-server.md) says what the page does until then.

- **FR-002**: Where a change is a break, the message MUST name the contract, the member by its path, who is hurt (an old
  page, a stored row, an outsider), and the way out: what keeps the contract, and the command that accepts the break.
- **FR-003**: Descriptions, titles, the order of members, tags, and the names a schema gives its shared types MUST NOT
  be reported. The order of the members of an idempotent command MUST be a note, because a retry over the deployment is
  refused.
- **FR-004**: The operations offered to a model as tools MUST NOT be compared as tools; as operations they are.

The ways out, for the page of FR-030. The check cannot know that no page and no row uses a member any more, so the last
step of a prepared change is still reported, and is accepted then:

- **A member has to be required**: give it a default, or make it nullable and handle its absence. Make it required one
  release later in params, and in a stored payload once `contracts check` finds no old row.
- **A member needs another name**: rename the property and keep its name on the wire.
- **A member has to go from an answer**: stop using it in the page, and remove it one release later.
- **An enum value or a kind has to go**: stop writing it, and remove it one release later, or once no row holds it.
- **The shape has to be another one**: add a second operation, job, entry type or API version beside the first, and
  remove the first one release later, or once no row holds it.
- **An old node must not lose a new member of a payload, or must read a new value of a state or a setting**: release the
  build that reads it first, and the one that writes it next.
- **A new page must not fail on an old node** (†): the same in two releases, with the member nullable in the first one. Or
  live with it: it lasts as long as the deployment rolls.
- **It has to break now**: accept it, and say in the commit what the old page or row will do.

### The check

- **FR-005**: The released contracts MUST be files in the repository, in the format in which the build writes the
  current ones: the operation schema, the stored contracts and one document for each HTTP API. By default they lie in
  the folder `contracts` beside the host's project.
- **FR-006**: The build MUST write a description of every stored contract: its kind, its name, its former names and the
  shape of its payload, if it has one. It MUST cover:
  - jobs, messages, journal entries, integration events, the inputs and signals of workflows, the states of durable
    objects, and setting definitions;
  - the names under which the consumers of integration events and journals keep their position, and the names under which
    the keys of idempotent commands are kept;
  - what an application stores for outsiders: the events it sends as webhooks, and client commands with their results. What
    it sends is judged as an answer of an HTTP API, what it gets back as a request.
- **FR-007**: The description of the stored contracts MUST NOT be part of the schema the web client is generated from.
- **FR-008**: A build that writes the contracts MUST compare them when released contracts exist, and MUST report each
  contract with a break as one warning with the code `ELCON001`. Notes MUST be messages of the build and no warnings.
- **FR-009**: The comparison MUST need no database, no network and no history of the repository.
- **FR-010**: A break that was neither repaired nor accepted MUST be reported by every build, also when nothing else
  changed.
- **FR-011**: The standard switch of the build that turns a warning into an error MUST work for `ELCON001`. A break MUST
  NOT keep the build from writing the current contracts.
- **FR-012**: `AcceptElarionContracts` MUST make the current contracts the released ones. When there are breaks, it MUST
  list them, fail and change nothing, unless `Contracts` names each of them. With `Contracts` it MUST accept those named
  and leave the promise of every other one as it was; `*` names all.
- **FR-013**: A name in `Contracts` that is neither a current nor a released contract MUST fail the command, with the
  names that are close. A name more than one broken contract has MUST fail it too, and the kind before the name
  (`job:orders.send`) MUST name one of them.
- **FR-014**: Accepting twice in a row MUST change nothing the second time, so a pipeline can check that a repository is
  up to date.
- **FR-015**: The contracts of a module that comes in a package MUST be reported in one warning for the module, which names
  the package, the number of breaks and its changelog as the place to look, and MUST be accepted together under the name of
  the module.

### Payloads that cannot be read

- **FR-016**: A node that cannot read the payload of a message, a job, an integration event or a journal entry, or the
  state of the durable object whose alarm it runs, MUST put it back without using up an attempt, and MUST log a warning
  that names the contract and not the content.
- **FR-017**: A payload no node could read for one hour MUST be dead, with the code `queue.unreadable` (`job.unreadable`
  on the record of a job), visible to an operator like any dead message.
- **FR-018**: While such a payload waits, the other messages of its queue MUST go on, except those that have to keep
  their order with it.
- **FR-020**: When the stored answer of an idempotent command cannot be read, the command MUST NOT run again, and the
  caller MUST get a final conflict with the code `idempotency.answer_unreadable`.

### Renaming an operation

- **FR-021**: `[Operation]` MUST take former names, `Aliases`. A call under one MUST be served as a call under the
  present name, on every transport that routes by name, and MUST be recorded under the present name.
- **FR-022**: Lists of operations (tools of a model, documents, the generated client) MUST show the present name only.
  The schema MUST name the former ones.
- **FR-023**: A former name that is an operation's present name, or a former name of two, MUST be a compile error of the
  application, within a module and across modules, and MUST fail the start where a dispatcher is filled by hand.
- **FR-024**: The number of calls under a former name MUST be visible in the telemetry, so a developer sees when nobody
  uses it any more.
- **FR-025**: A former name MUST NOT carry a permission of its own: the present name's permission counts, and the
  documentation says how to move the grants or keep the old permission.

### Asking the database

- **FR-026**: `contracts check` MUST read what the stores hold and a build still has to read, write nothing, and report
  by contract what it cannot read, what has an unknown name, and which former names nothing uses. It MUST end with 0
  when all is well, with 1 when something cannot be read, has an unknown name or could not be asked, and with 2 when it
  was called wrongly. An event that no consumer of the build takes MUST be named and stops nothing, since a module may publish one
  for nobody. Where each tenant has a store, a tenant that is not active is not asked: the report MUST name it, and MUST NOT say then
  which former names may go.
- **FR-027**: It MUST cover the open runs of workflows as `workflows check` does today, which it replaces.
- **FR-028**: It MUST NOT print the content of a payload. It MUST be able to answer as JSON.
- **FR-029**: A package or an application with a store of its own MUST be able to add it to the check.

### Documentation

- **FR-030**: One published page MUST hold the table of FR-001, with an example of each break and its way out, and the
  pages of jobs, queues, journals, workflows, durable objects and operations MUST link to it instead of stating rules of
  their own.
- **FR-031**: That page MUST say what the check does not see: a member that keeps its shape and changes its meaning, a
  member an old node drops from a payload it can read, a rule checked only in a handler, a member that is removed in one
  release and comes back with another type in a later one, the state a job saves for its next attempt, and the answer a step
  of a workflow recorded, which `contracts check` finds. It MUST say that the state of a durable object and a
  setting value cannot wait as a message does: while a deployment rolls, a call on an old node that cannot read one fails, so
  such a value is written one release after the build that reads it. It MUST name the hour of FR-017.

### Runs of workflows

- **FR-032**: A workflow run whose input a node cannot read MUST stall, as one does whose recorded answer cannot be read,
  and MUST NOT end. While nodes of two builds run, a run that one of them stalled MUST be due again for the other within two
  minutes.

## Success criteria

- **SC-001**: For every row and column of the table, a change of that sort is reported as the table says, without a
  developer having configured anything but the released contracts.
- **SC-002**: A developer who sees a break for the first time accepts or repairs it from the message alone.
- **SC-003**: During a deployment in which a new build writes payloads the old one cannot read, no payload is lost, none
  ends as failed, and all are handled within two minutes after the last old node is gone.
- **SC-004**: The comparison adds less than one second to a build that writes contracts, for an application with 300
  operations.
- **SC-005**: A developer decides whether a change is safe from one table, without reading a decision record.

## Out of scope

- Turning an old payload into a new shape with code (upcasting).
- Notices, dates or periods for retiring an operation or an HTTP API.
- The protocol of devices, which has a version of its own, and the application's own tables, which change by migration.
- Rules or levels an application defines.
- Cached results. ADR-0301 keeps them in the memory of each node, so no build reads those of another.
- What Elarion's packages promise to the applications that use them. Before 1.0 that is nothing: an application adapts from
  the changelog, and FR-015 only tells it that its own old pages are affected.
- A comparison for the author of a packaged module.
- What the generated client does with an answer it does not know: [spec 0162](0162-an-old-client-and-a-new-server.md).
- An old node that keeps members it does not know. The state of a durable object has this today for its top-level members,
  and nothing else gets it.

## Decisions

- [ADR-0315](../docs/decisions/0315-a-released-contract-is-kept-until-somebody-takes-it-back.md): the notion, the rules,
  the check and what a node does with a payload it cannot read.
- [ADR-0316](../docs/decisions/0316-a-generated-client-passes-what-it-does-not-know-and-hears-of-a-new-server.md): why a
  new enum value in a result is a note and not a break.
