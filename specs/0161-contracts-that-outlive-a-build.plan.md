---
type: Plan
title: "Plan 0161: Contracts that outlive a build"
description: "A comparer in Elarion.Schema, a compare step and an accept target in the build package, one seam through which each store names its contracts and checks its rows, a wait for payloads a node cannot read, and Aliases on [Operation]; six pull requests."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: draft
---
# Plan 0161: Contracts that outlive a build

Builds [spec 0161](0161-contracts-that-outlive-a-build.md) on
[ADR-0315](../docs/decisions/0315-a-released-contract-is-kept-until-somebody-takes-it-back.md).

## What was tried first

A project file with the three targets, on SDK 11.0.101:

- A line `file : warning ELCON001: …` printed by an `Exec` is a warning of the build, which goes on. With
  `-warnaserror:ELCON001` it is an error, with `dotnet build` and `dotnet msbuild`.
- The export is skipped when nothing changed. A compare target of its own, without `Inputs` and `Outputs`, still runs at
  every build, which FR-010 needs.
- `-p:Contracts="a b"` arrives as one value. With commas MSBuild refuses the command line (MSB1006), so the names are
  separated by spaces.
- The accept target builds with `_ElarionAccepting=true`, so accepting works also when the warning is an error.

## The files

| File below `contracts/` | Written today as | Holds |
| --- | --- | --- |
| `rpc-schema.json` | `$(ElarionSchemaOutputPath)` | Operations, endpoints of the generated client, events, session sections, permissions, prefix. New: `keyRequired` of an idempotent operation, `httpApi` of an endpoint, `module` and `requires` of a topic, `packages` |
| `stored-schema.json` | new, `$(ElarionDocumentsOutputDirectory)stored-schema.json` | Every stored contract |
| `openapi/{name}.json` | `$(ElarionDocumentsOutputDirectory)openapi/{name}.json` | Each `[HttpApi]`; other OpenAPI documents are not copied |

`ElarionContractsDirectory` names another folder. The check is on when the folder exists.

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "title": "Elarion stored contracts",
  "jobs": { "reminders.send": { "aliases": ["reminders.mail"], "validated": true, "payload": { "type": "object" } } },
  "messages": {}, "entries": {}, "workflows": {}, "signals": {}, "objects": {}, "settings": {},
  "consumers": { "Billing.Reminders.OnInvoicePaid": { "aliases": [] } },
  "idempotencyKeys": { "Billing.Payments.CreatePayment+Command": {} },
  "webhooks": {}, "clientCommands": {}
}
```

Three facts the operation schema does not hold today, found by running the export:

- **The size of a whole number.** `long` and `int` are both `"type": "integer"`, and a row with 5000000000 does not read as
  `int`. Both files get `"format": "int32"` or `"int64"`, which JSON Schema and OpenAPI know and the client generator
  accepts as a note. The exporter writes the smaller and the unsigned ones as well (`uint8` to `uint64`).
- **Whether a member may be missing.** `public int Count { get; init; }` is `required` in the schema, and the reader fills
  in 0. In `stored-schema.json` and for params the exporter names such members beside `required`, as
  `"x-elarion-reader-fills": ["count"]`, from `JsonPropertyInfo.IsRequired`. It is a list on the object and not a mark on the member,
  because a member that is a `$ref` has no place for one. Without it the check would warn of an ordinary way to add a member.
- **The values of an enum that is written as a number.** The schema says `integer`, and the reader refuses a number that is
  no declared value (ADR-0130). The exporter names the values beside the type as `"x-elarion-enum-numbers": [0, 1, 2]`, so
  taking one out is a break as it is for a name. Not as `enum`, which would change the type of the member in a generated client.

An object's state is a payload under the name of the object. An event of `webhooks` is written and never read back, so
its body is judged by the last column of the table. So is a client command, whose result comes back and is judged as a
request. An integration event is an entry, under its declared name or the full name of its class, which is what the store
holds; the same goes for `consumers` and `idempotencyKeys`, which have a name and no payload.
An entry is named `{journal}/{entry}`, an integration event `events/{name}` and a signal `{workflow}/{signal}`, because two
journals or workflows may use one name.

## Modules

- `Elarion.Abstractions`
  - `OperationAttribute.Aliases`, `OperationRoute.Aliases`.
  - `IStoredContracts`, one registration per store: `IReadOnlyList<StoredContract> Contracts` (kind, name, aliases,
    payload type, whether the payload is validated when it is handled) and
    `IAsyncEnumerable<StoredContractRows>? CheckAsync(IServiceProvider, CancellationToken)`, with a default of null that says "not
    looked at". The export reads the first, `contracts check` both. The application registers its own store in the same way (FR-029).
    A `StoredContractRows` has a kind and a name with counts, or the exception of one row. The command turns the exception into text,
    from the type's own metadata, so no store has to know that its message may quote the content (FR-028).
  - `UnreadablePayloadException`: what a log, a stored error and the command say of a payload this build cannot read. It names the type
    and the member and carries the stack, and has neither the message nor the inner exception of the cause, because a converter or a
    constructor may quote the content there and a logger prints both. `Check` tries a payload, for the stores and the application's own.
  - `IQueueHandlerSource.MessageNames`: jobs, events and private queues of consumers wait as messages, so the queue reads them all in
    one pass, through the same `OpenAsync` as a worker, and tells of the job and not of the message.
  - `QueueErrors.Unreadable`, `ErrorCodes.IdempotencyAnswerUnreadable`, `MessageInfo.UnreadableSince`. No layer
    has to throw a certain exception: opening a message and handling it are two calls (`OpenAsync`, `DispatchAsync`), so whatever the
    first one throws means that the message cannot be read. That holds for every layer without a change in it.
- `Elarion.Schema`
  - `StoredContractSchemaExporter`, beside `OperationSchemaExporter` and with its `BuildSchemaNode` in the direction
    *request*.
  - `ContractComparer.Compare(released, current)`, internal, over the JSON of the three documents. It returns
    `ContractChange` (contract, path, level, reader, message). Three adapters turn an operation schema, a stored schema
    and an OpenAPI document into one list of contracts with a payload per direction; one walk over two JSON Schemas
    applies the table, with a set of visited pairs of `$ref` for recursive types. A keyword or a member of the document that
    no rule reads and that differs is a note with its path, so a later exporter never adds something in silence. Two cases of
    a union without a discriminator are compared as a set: a case that is new or that asks for less is a break where it is
    read.
  - The table of FR-001 is data in one file, so the test, the page and the code can be held side by side.
- `Elarion.AspNetCore.SchemaGeneration` and its tool
  - The tool writes `stored-schema.json` in the same run, and gets two verbs that work on files alone and load no
    application: `compare` and `accept --only`. `accept` without names compares first; when it finds a break it lists all,
    writes nothing and ends with 1.
  - A contract of a module that comes in a package is known by its module and the package of the module's assembly, which the
    tool writes into the schema as `packages`, from `{Host}.deps.json`. The comparison groups by it (FR-015), and `accept --only` takes
    the name of the module.
  - What the build wrote is in a list, `obj/{Project}.ElarionContractFiles.cache`, one file per line with its name below
    `contracts/`. The verbs read it and need no other knowledge of the host. An `IBuildTimeDocument` says with
    `IsReleasedContract` whether it belongs there; the document of an `[HttpApi]` does.
  - The prefix is the contract `prefix`, and the roles, permissions, features and constants are together the contract
    `vocabulary`, whose changes are notes.
  - A host whose build writes into the released folder fails (`ELARIONRPCGEN002`): the published example of the OpenAPI export
    used `contracts/` for the current documents.
  - Targets `_ElarionCompareContracts` (after `GenerateElarionSchema`) and `AcceptElarionContracts`. One line of output
    for each contract, with its first three changes; all changes are messages. `ElarionContractsDirectory` may name a folder
    outside the repository, so a pipeline can compare with the copy of another branch.
- `Elarion.Queues`: `QueueRunner` and `SqlQueueStore.Outside`. When `OpenAsync` throws for a batch, it is called again for
  each message alone, which finds the ones that cannot be read; they wait, and the rest of the batch goes on in one call.
  When each of them opens alone, something else is wrong, and the batch fails as before. New column
  `unreadable_since_utc` with a migration. The wait starts at 5 seconds, is then as long as the message has waited, ends at
  one minute and does not count against `MaxPostponed`. After an hour `DieAsync` with `queue.unreadable`. A handler that
  fails, a retry by an operator and a message that replaces it clear the column. A message with an order key holds back only
  those with the same key, as a retry does. A handler of single messages answers an error with the code `queue.unreadable`
  for the same effect.
- `Elarion.DurableObjects`: the alarm reads the state inside its handler and answers that code when it cannot.
- `Elarion.Workflows`: an input that cannot be read is a third cause to stall, `InputUnreadable`, at no step of the record,
  so `workflows.runs.acceptChange` refuses it. On a test's drain the run fails, because a test has one build.
  `WorkflowUpkeep` looks for runs another build stalled every minute, with the index it has, and deletes ended runs once an
  hour as before.
- `Elarion.Jobs`: `JobConsumers.Open` lets the exception through. The record of the job says `job.unreadable`, as it has a
  word of its own for each error of the queue. A job whose newer one of the key waits is merged into it, which needs its
  command: it fails at once, because of two jobs of such a key only one may wait.
- `Elarion.Journals`, `Elarion.Messaging.Journals`: an entry that cannot be read, or whose type is unknown, goes to the
  private queue at once, without halving its batch, and waits there by the same rule. A consumer that names a role by the
  event reads it in `OpenAsync`.
- `Elarion`: `BuildIdentity` in `Elarion.Hosting`, from `WorkflowBuild` (the hash over the module version ids of the
  application's assemblies), and `IdempotencyDecorator`, which answers the conflict of FR-020. A package adds the types it composes as
  `BuildIdentityTypes`; the workflows add theirs and those of the jobs. A Native AOT program on 11.0.1 has a module version
  id, and it changes with the code, so the informational version only stands in where a runtime gives none.
- `Elarion.Generators`: `Aliases` of an operation through discovery, the manifest and the route; a diagnostic of the
  `ELRPC` group for FR-023; the route table finds a route by a former name. The counter
  `elarion.operation.former_name_calls` and the tag `elarion.operation.former_name` on the call's span, both in
  `OperationRoute.AdmitAsync`, which every transport calls first: one number for all of them, not a tag on the metric of each.
- `Elarion.Migrations`: the command `contracts check`, beside the database commands: every host with a database has that package, and
  the command needs what they need, the tenants' stores and the pending steps. It finds the stores through `IStoredContracts` and
  resolves no hosted service. `Elarion.Workflows` contributes its replay through the same seam; `WorkflowCommands` is deleted.
- `Elarion.DurableObjects`, `Elarion.Settings`: a registration of `IStoredContracts` each.
  `ISettingResolver` already reports an unreadable value. A durable object and a setting have no `Aliases`: their way out in the
  message is the migration that renames the rows, which their pages show.
- `Elarion.ClientCommands`: a registration as well. `Elarion.Messaging.Journals` and `Elarion.Journals` name their consumers,
  the idempotency policies their key spaces.

## Where the tests sit

- **The table**: one theory in `tests/Elarion.Tests/Schema/` with a row for each cell, from two small C# types through
  the exporter to the comparer, so a change of the exporter that breaks the comparison fails as well (SC-001). The cells that
  say what an old reader does (fine in a row or in params) also run that reader: the JSON of the first type is read as the
  second. The review found five cells wrong that way.
- **The build**: a test that runs the tool's `compare` and `accept` on files in a temporary folder, and one build of a
  test application, `tests/Elarion.ContractsHost`, with a contract of every kind and a `contracts/` folder of its own. It is part of the
  solution and makes `ELCON001` an error, so each build of the solution checks it, in CI and at the desk. It has no operations of
  Elarion's modules, so a change of the framework never waits for this check.
- **The time** (SC-004): `compare` on a schema of 300 operations (1.2 MB), 100 jobs and 20 breaks takes 0.1 s with the start of the
  process, measured on an Apple M-series laptop.
- **Two builds**: `TwoBuilds` in `tests/Elarion.Tests/Infrastructure/`, two hosts over one database, on PostgreSQL and
  SQLite, whose JSON options differ: the older one cannot read some values. For a message, a batch, a job, an event, an
  entry and a consumer outside; attempts stay at zero, the newer host handles it (SC-003). The test says which node runs, and
  the hour runs on `FakeTimeProvider`. The workflow and the alarm have theirs beside their own tests.
- **Idempotency**: the decorator tests, with a stored answer written by hand.
- **Former names**: generator snapshots, and one call per transport under the former name.
- **`contracts check`**: `ContractCheckTests` in `tests/Elarion.Tests/Schema/`, one host with every store, on PostgreSQL and SQLite;
  `UnreadablePayloadExceptionTests` for what may be printed. The replay of open runs stays beside the stalled runs, and a store per tenant with the
  workflow test host.

## Slices

Each is one pull request and green on its own. Whichever comes second, `[WebhookEvent]` of the webhooks package or slice 4,
adds the block `webhooks`.

| # | Slice | Covers | Needs |
| --- | --- | --- | --- |
| 1, built | Payloads a node cannot read wait; idempotency; `BuildIdentity` | FR-016 to FR-018, FR-020, FR-032 | – |
| 2, built | `ContractComparer` for `rpc-schema.json` and OpenAPI, compare and accept in the build, the published page | FR-001 to FR-005, FR-008 to FR-015, FR-030, FR-031 | slice 1 of plan 0162 |
| 3, built | `Aliases` on `[Operation]` | FR-021 to FR-025 | – ; with 2 the check knows them |
| 4, built | `IStoredContracts` and `stored-schema.json` | FR-006, FR-007 | 2 |
| 5, built | `contracts check`, in place of `workflows check` | FR-026 to FR-029 | 4 |
| 6, built | A test application with `contracts/` and the check in CI; the time of a comparison with 300 operations | SC-002, SC-004 | 4 |

Slice 1 mended what went wrong at every rolling deployment, so it was first. Slice 1 of
[plan 0162](0162-an-old-client-and-a-new-server.plan.md) comes before slice 2: until then a new enum value and a wider limit
in a result are breaks, not a note and fine.

## Published pages and other files to change with the code

- New: `docs/concepts/changing-contracts.mdx`, with the table, one example for each break, the release step, a pipeline
  for teams that release and one for teams that deploy each merge, what a new page meets on an old node (the cells marked †:
  release in two steps, or let a page stay with one node while a deployment rolls), and what the check does not see.
- Changed: `capabilities/transports/schema-generation.mdx` (the third file, the targets), `operations.mdx` (`Aliases`),
  `openapi.mdx`, `capabilities/jobs.mdx`, `queues.mdx`, `journals.mdx`, `workflows.mdx`, `durable-objects.mdx`,
  `concepts/background-work.mdx`, `concepts/idempotency.mdx`, `capabilities/hosting.mdx` (what a rolling
  deployment may do), `reference/commands.mdx`, `reference/diagnostics.mdx`, `reference/attributes.mdx`, and the error
  codes.
- `CHANGELOG.md`, the `elarion` skill, and `.github/instructions/framework.instructions.md`: a store that keeps a
  payload registers `IStoredContracts`.

## What breaks for applications

- `workflows check` is `contracts check`. A job that cannot be read ends as `job.unreadable` after an hour, not at once.
  A workflow run whose input cannot be read is stalled and not failed, so an alert on failed runs does not see it.
- `Elarion.Queues` has a migration.
