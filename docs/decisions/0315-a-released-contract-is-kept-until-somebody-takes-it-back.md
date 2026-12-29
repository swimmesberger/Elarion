---
type: Architecture Decision Record
title: "ADR-0315: A released contract is kept until somebody takes it back"
description: "The contracts something outside the running build still holds, a client or a row, are one notion with one table of rules; the build compares them with a committed copy of the last release and warns of each break; a break is accepted by changing that copy; a payload a node cannot read waits for a node that can."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# ADR-0315: A released contract is kept until somebody takes it back

- Status: Accepted
- Date: 2026-12-28
- Amends: [ADR-0236](0236-one-build-time-export-writes-the-schema-and-the-openapi-documents.md) (the export writes one
  more document and compares; the comparison reads the JSON of an OpenAPI document, still without a reference to an OpenAPI
  package), [ADR-0252](0252-a-postponed-job-uses-up-no-attempt-and-may-hold-its-queue.md) (a second
  reason to wait without using up an attempt), [ADR-0026](0026-openapi-http-transport.md) (the document of an HTTP API says
  that a required idempotency key is required)
- Related: [ADR-0316](0316-a-generated-client-passes-what-it-does-not-know-and-hears-of-a-new-server.md) (the client's
  side), [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md) (requiredness),
  [ADR-0129](0129-an-update-command-may-refuse-an-omitted-member.md) (`[PresenceRequired]`),
  [ADR-0215](0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md) (the export already checks one
  schema against another), [ADR-0233](0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md) (an HTTP API for
  outsiders), [ADR-0275](0275-a-queue-and-a-journal-are-the-primitives-everything-durable-is-composed-of.md) (queues and
  journals), [spec 0161](../../specs/0161-contracts-that-outlive-a-build.md)

## Context

After a deployment three things of the old build are still there: browser tabs and installed apps with the old generated
client, nodes of the old build while the deployment rolls, and rows the old build wrote. Elarion generates or stores
every one of these shapes, and compares none of them with what was released:

- `rpc-schema.json` is exported and committed. A reviewer sees a diff of it, and nobody says which of its lines breaks a
  client.
- A job, a queue, a journal entry and a workflow keep former names (`Aliases`). Nothing notices that one is missing.
- The rules are spread over five pages (jobs, journals, durable objects, workflows, the installed app), and most are not
  written down.

Reading the code for this decision showed what happens today when a shape does not fit:

| Who reads | What it does today |
| --- | --- |
| A job whose command cannot be read | It ends as failed at once. An old node that takes a job written by a new one ends it for good, although the next node could have run it. |
| A message or a journal entry that cannot be read | It uses up its ten attempts, in about a quarter of an hour, on whatever nodes take it. |
| A message or a job of an unknown name | It is left alone, with a warning. This is the right answer. |
| A workflow run whose steps or recorded answers do not fit | It is stalled, and a node of another build tries it again. Also right, but up to an hour later. |
| A workflow run whose input cannot be read | It ends as failed at once, as a job does. |
| The alarm of a durable object whose state cannot be read | It uses up its ten attempts, as a message does. |
| A cached result that cannot be read | Every call of the query fails until the entry expires. |
| A stored answer of an idempotent command that cannot be read | The retry fails as an internal error, which the client retries. |
| A retry of an idempotent command whose class was renamed or moved | It runs a second time, because its keys are kept under the full name of the class. |

Others solved the comparison. Buf compares Protocol Buffers with a branch, a tag or a published module and fails the
build. oasdiff does the same for OpenAPI, with the levels ERR, WARN and INFO. graphql-js tells *breaking* changes from
*dangerous* ones. All three judge a change by its direction: a request may accept more and a response may not say more.
They differ on the hard case, a new enum value in an answer: oasdiff calls it an error, graphql-js dangerous, and the
Protocol Buffers guide safe, because its readers keep a value they do not know. So the rule depends on what the reader
does, and here Elarion writes both sides.

## Decision

1. **One notion, the released contract.** A released contract is a shape that something outside the running build still
   holds. There are two kinds:
   - A **wire contract** is held by a client: the operations, the HTTP endpoints of the generated client, the
     client-event topics and the session sections, and by an outsider: each `[HttpApi]`, each event sent as a webhook and
     each client command.
   - A **stored contract** is held by a row the framework wrote under a name: jobs, messages, journal entries and
     integration events, the input and the signals of workflows, the state of durable objects, and setting values. The
     name alone is one where nothing else is stored under it: a consumer's position and the keys of an idempotent command.
     Without a declared name it is the full name of the class, so moving the class is a break.

   Not among them:
   - **MCP tools.** The caller is a model that reads the list of tools in each session, so no reader holds an old one.
   - **The application's own columns, `[SqlJson]` included.** They change with a migration, which can rewrite them.
   - **The device protocol**, which has a version of its own.
   - **Cached results.** ADR-0301 keeps them in the memory of each node, which ends with its build.
   - **What a job saves for its next attempt, and what a step of a workflow answered.** No declaration names these types,
     only the code that reads them. A run whose recorded answer does not fit stalls and loses nothing, and point 8 finds it.
2. **One table of rules**, in [spec 0161](../../specs/0161-contracts-that-outlive-a-build.md). A change is judged by who
   reads: what the new build reads may only become wider, what it writes may only become narrower. It has three answers:
   - **fine**: nothing is said;
   - **note**: an old reader copes and the developer should know. A narrower validation and a new permission are notes,
     because an old client already shows such a refusal, and because a check must never stand in the way of a security
     fix;
   - **break**: an old reader fails, or drops something without a word.

   For an HTTP API those two, and a new enum value in an answer, are breaks: its clients are not ours, and nobody is
   there to read a message. What the table does not know is a note, never silence. A released document has to say what the
   server does for this: the one of an HTTP API calls an idempotency key required when the server refuses a call without it.
   ADR-0026 left it optional everywhere, so that a caller whose middleware adds the key need not write one. An outsider has no
   such middleware from us, and the application's own document stays as it was.

   The table judges what is old: the last page, the rows, the outsiders. A deployment that rolls, or is taken back, also
   lets a new page meet an old node. The cells where that fails carry a mark, and no warning: it passes with the last old
   node, and a warning on each required member of a result would teach people to accept without reading.
3. **The build compares, with a copy in the repository.** The folder `contracts/` beside the host's project holds the
   documents as they were released, in the format the export already writes. A build that exports also compares and
   prints one warning, `ELCON001`, for each contract with a break, with its first three. It needs no database, no network and no git history, so a developer
   and an agent see a break where they make it, not in a pipeline. A pipeline fails on it with `-warnaserror:ELCON001`.
4. **The export writes one document more**, `stored-schema.json`: each stored contract by name, with its former names
   and its JSON Schema. The same run of the host writes it (ADR-0236). It is not a block of `rpc-schema.json`: that file
   belongs to the web application, which has no use for the payload of a job.
5. **Accepting is changing the copy.** The files in `contracts/` say what is still promised. One target writes them:
   - `dotnet build -t:AcceptElarionContracts` copies everything, unless something breaks: then it lists the breaks and
     changes nothing. This is a step of a release.
   - With `-p:Contracts="invoices.list"` it copies that contract alone. This accepts a break, and so a break is never
     accepted without its name. The pull request then shows it as a changed promise, where a reviewer looks, and there is no
     list of exceptions that outlives its reason.
6. **A payload a node cannot read is not a failure of the payload.** The node puts it back without using up an attempt,
   as it leaves a name it does not know. Another node may read it. Only when nobody could for an hour is it dead, with
   `queue.unreadable`. This holds for messages, jobs, integration events, journal entries and the alarm of a durable object,
   and it is what makes a new enum value and a new entry type safe while a deployment rolls. Without it a developer would
   have to ship every such change in two releases. A workflow has its own state for this: a run whose input cannot be read
   stalls, and a stalled run is tried by another build within a minute instead of an hour.
7. **A stored answer that cannot be read does not run the command again.** The retry of an idempotent command gets a final
   conflict, `idempotency.answer_unreadable`: the command was carried out, so it must be neither repeated nor retried.
8. **A command asks the database**, because rules about shapes do not know which rows are left. `contracts check` reads
   what waits in the stores with the build at hand, writes nothing and ends with 1 when something cannot be read or has
   an unknown name. It says when a former name may go. It takes in `workflows check`, which asks the same question about
   runs and is removed.
9. **An operation may be renamed, and nothing else is offered for its retirement.**
   `[Operation("invoices.issue", Aliases = ["invoices.create"])]` answers under the former name too, with the word and
   the meaning `Aliases` has on a job. Any other change that breaks is a second operation beside the first, which goes
   one release later, as an accepted break. There is no `Deprecated` mark and no period. Dropping the former name is a note:
   the check knows one release, not since when the name is there, and a page may be older than that.
10. **Only the application's releases are meant.** Elarion promises nothing before 1.0, and this check holds it to nothing.
   Its own modules carry no `Aliases` for their sake, their contracts are not compared in this repository, and no comparer is
   offered to the author of a package. But an application that updates a package has old pages and rows of that package's
   modules. It hears of that in one warning for the module, which points to the changelog and is accepted as a whole, because
   the developer cannot keep a member they did not write.

### Why an application keeps a former name when the framework does not

`AGENTS.md` says "Remove, do not deprecate", and it stays true for Elarion's own API. The two cases differ in who meets
the change. An application that updates a package compiles against it: the compiler finds every use, at a time the
developer chose, with the changelog at hand. A browser tab compiles nothing, did not choose the time and reads no
changelog. A row does so even less. So the former name is kept, but only as long as such a reader exists: one release for a
tab, until the last row is gone for a row. A stub in the framework would have no such end.

## Consequences

- A developer who breaks a contract hears it from the next build, with the name of the contract, the member and the
  command that accepts it.
- A release gets a step. A team that forgets it compares with an older release: it still hears of every break of that
  one, and not of a contract that was added and changed since. A team that deploys each merge has the same check in its
  pipeline, against the copy of the branch it merges into: `git show` writes that copy to a folder,
  `ElarionContractsDirectory` names it, and the build lists what the pull request breaks. The pull request accepts what it changes, and `AcceptElarionContracts` followed by
  `git diff --exit-code contracts/` says when that was forgotten.
- The repository holds a second copy of the schema. In the Billing sample that is 127 KB of JSON.
- Comparing with the last release is enough, although rows may be older: what is fine from the first release to the
  second and from the second to the third is fine from the first to the third, because removing a member or a stored
  former name is itself a break. Whoever accepted such a break asks `contracts check`. The former name of an operation is the
  exception, so dropping it is a note.
- An old node still drops a **member** it does not know from a payload it can read. The serializer cannot tell a member
  of a newer build from one that was removed. The table says so, and what to do when it matters. The state of a durable
  object is better off, because an old node writes it back: it keeps the top-level members it does not know, and loses only
  those inside an object.
- The state of a durable object and a setting value cannot wait as a message does, because a caller waits for the answer. A
  call on an old node that cannot read one, with a new enum value or a new kind, fails until the deployment is over. A value
  that matters is written one release after the build that reads it.
- A payload that really is broken is dead after an hour instead of at once (a job) or after a quarter of one (a
  message). The first try logs a warning.
- An idempotent command that gets a member with a default other than null hashes to another request, so a retry over that
  deployment is refused as `idempotency.key_reused`. It does not run twice. A nullable member has no such effect; another
  order of the members has. The table calls both a note.
- A run that two builds stall in turn is replayed every minute while both run.
- Until ADR-0301 is built, a result in a cache that nodes share fails as the table above says when another build cannot read
  it. This decision changes nothing about it.
- The rules live in the framework, so an application cannot set its own levels. It can accept a break, or not turn the
  check on.

## Rejected alternatives

- **Compare with a git tag or branch**, as Buf and oasdiff can. It needs no copy and no release step, and it is what a
  pipeline would do. But a build in a container has no history, a clone in CI has no tags unless asked, and an accepted
  break needs a list of exceptions until the next tag. Above all, the developer would hear of a break after the push.
- **Compare with the artefact of the last release** (an npm or NuGet package, a container). A build would need the
  network and a login.
- **Fail the build.** Trying out a change would mean accepting it first, and `dotnet run` would not start. The switch of
  MSBuild makes the warning an error where one is wanted.
- **A file of accepted breaks**, as `CompatibilitySuppressions.xml` or oasdiff's `--err-ignore`. It is a third file, and
  its lines stay after the release that made them pointless. The reason for a break belongs in the commit, which says
  `!` already.
- **oasdiff for everything.** It knows OpenAPI only. The operation wire, the events and the stored payloads are not in
  that document, and it cannot know that the generated client passes a new enum value.
- **A command of the application that compares the files.** It would not know where the build wrote them, and
  `dotnet run` needs a build that succeeds.
- **A version number on each contract** (`v2`, a schema registry). Every message and call would carry one, and every
  reader would need the older shapes. The names are the versions: a new shape that does not fit gets a new name.
- **Upcasters**, functions that turn an old payload into the new shape, as event stores have. They pay off for entries
  kept for ever. Elarion's journals keep days, and a member with a default covers most changes. Revisable when a journal
  keeps its entries.
- **A mark and a date for retiring an operation** (`[Obsolete]`, OpenAPI's `deprecated` with `x-sunset`). The callers of
  the operation wire are the application's own pages, which are replaced together. An API for outsiders is versioned by
  a new name (ADR-0233).
- **Put the payload back on unknown members too.** Then a new build could not read a row with a member it has dropped.
- **Keep the keys of an idempotent command under the name of its operation.** A command may have no operation, several
  handlers may share a key space already (ADR-0126), and a renamed operation would need the lookup under each former name.
  The full name of the class is what an event and a consumer without a name are stored under too, so one rule covers all
  three: the check reports a move, and a declared name (`[Idempotent(Operation = "…")]`) keeps what is stored.
- **Compare the recorded answers of workflow steps as rows.** The build would have to follow each `StepAsync` to its handler's
  result, and each such result would lose its freedom as an answer. A run that does not fit stalls, and `contracts check` says
  so before the deployment.
- **The build in the key of a cached result**, so that no build reads what another one cached. It was built for this decision
  and taken out again: ADR-0301 deletes the class it belongs to, and with results in each node's memory there is no result of
  another build to read.
- **A public comparer for the author of a packaged module.** It would serve a promise that packages do not make before 1.0.
- **The closest existing blocks.** The schema snapshot (`elarion-sql-schema.json`) describes tables, which a migration
  changes at one moment, and the reader is the build itself. The composition document names what a host runs, without
  shapes, and is not committed. `--check-ui-package` asks for equality, where this asks for compatibility; both use the
  same export. `ISettingNormalizer` names the stored settings it cannot read, for settings only, and rewrites the others as
  it goes; `contracts check` reads a setting the same way and writes nothing.

## References

- [Protocol Buffers: updating a message type](https://protobuf.dev/programming-guides/proto3/#updating) and
  [enum behaviour](https://protobuf.dev/programming-guides/enum/)
- [Buf: breaking change detection](https://buf.build/docs/breaking/)
- [oasdiff: the rules and their levels](https://github.com/oasdiff/oasdiff/blob/main/checker/rules.go), read 2026-12-28:
  `ResponsePropertyEnumValueAdded` ERR, `RequestPropertyRemoved` WARN, `RequestPropertyMaxLengthDecreased` ERR
- [graphql-js:
  `findBreakingChanges`](https://github.com/graphql/graphql-js/blob/16.x.x/src/utilities/findBreakingChanges.ts), read
  2026-12-28: `VALUE_ADDED_TO_ENUM` and `TYPE_ADDED_TO_UNION` are dangerous, `ARG_REMOVED` is breaking
