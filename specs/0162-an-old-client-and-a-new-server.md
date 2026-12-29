---
type: Specification
title: "Spec 0162: An old client and a new server"
description: "A page that stayed open over a deployment goes on working: a value it does not know passes instead of failing the whole answer, it learns of the new server with its next call and updates itself at the next safe moment, and an error that comes from page and server not fitting together says so."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: stable
---
# Spec 0162: An old client and a new server

## Intent

The baseline is [the generated TypeScript client](../docs/capabilities/transports/typescript-client.mdx), which refuses
a whole answer over one enum value it does not know, and [the installed app](../docs/capabilities/pwa.mdx), which asks
for an update only when it returns to the foreground. After this change a page of the last release goes on showing its
data after a deployment, learns with its next call that the server is new, and reloads itself at the next safe moment.
When something fails because page and server are of different builds, the user is told what to do, with a button that helps.

```ts
const updates = createUpdateWatcher({ … })
const api = createRpcApi({ baseUrl: '/rpc', onServerBuild: updates.serverBuild })

// The types stay closed. A value of a newer server can still arrive until the page has reloaded.
const label = statusLabels[invoice.status] ?? invoice.status
```

## User scenarios

### An old page keeps showing its data (P1)

- Given a page whose client knows the statuses *Draft* and *Paid*, when an answer holds an invoice with the status
  *Overdue*, then the page gets the whole list, and that invoice has the status *Overdue*.
- Given a union with a discriminator, when an answer holds a kind the client does not know, then the page gets it
  unchanged, and the other items as before.
- Given a client-event topic, when an event holds a value the client does not know, then the handler gets the event.
- Given a name that could have 50 characters and can have 100 now, when an answer holds one with 60, then the page gets the
  whole list. The same goes for a wider range, another pattern and another format of a text.
- Given an answer that lacks a member the client knows, or has it with another type, then the call fails with an error
  that names the operation and the member.
- Given a page with a complete `switch` over the statuses and a table with a label for each, when the client is generated
  again from the same schema, then the page compiles as before.
- Given the client of a module and either supported version of the validation library, then the same answers pass and the
  same ones fail.
- Given a form that sends a value the client does not know, then the call fails in the page and nothing is sent.

### An old page learns that it is old (P1)

- Given an open page that nobody leaves or returns to, when the server was replaced and the page makes its next call,
  then the page asks for its update.
- Given a page that was loaded before a deployment and makes its first call after it, then the page asks for its update.
- Given a call the server refuses, because of a missing permission for example, then its answer names the build as well.
- Given a page on another origin whose host does not expose the header, when it makes a call, then it works as before and
  learns of an update when it returns to the foreground.
- Given a page that makes no calls and listens to events, when its stream connects to the new server, then it asks for
  its update.
- Given an update that is ready, when the user goes to another page of the application, then the application reloads;
  while the user stays in a form or a dialog, it does not.
- Given a deployment that replaced the server and not the web application, when the page goes on making calls, then nothing
  reloads, and the page stops asking within half an hour.
- Given a deployment that rolls, when answers of the old and the new server alternate, then the page asks for its update
  at most once a minute, and five times for one server.

### Page and server do not fit together (P2)

- Given a page that calls an operation the server does not have, when the call fails, then the application can tell this
  error from others, and the ready-made error view says that page and server do not fit together and offers to reload.
- Given a new page whose call reaches an old server while the deployment rolls, when the server does not know the operation or
  its answer to a query lacks a member, then the same view offers to try again, and it does not say that the page is old.
- Given the same with a command whose answer is refused, then the view does not offer to try again, because the command was
  carried out.
- Given an application that repeats failed queries by itself, when such an error comes, then it is not repeated and the view
  shows at once.

### A generator that is too old says so (P2)

- Given a schema written by a newer server package, when a client generator that does not know part of it reads it, then
  it fails, names the part, and says which package to update.

## Requirements

### Answers

- **FR-001**: In a result, an event, the data of a declared error and a session section, the generated client MUST let
  pass: an enum value it does not know, if it has the JSON type of the known ones; an object of an unknown kind, if the
  union has a discriminator; a member it does not know; and a text, a number or a list outside the limits declared for it:
  its length, range, number of decimals, pattern and format.
- **FR-002**: It MUST refuse an answer in which a known member is missing or has another type, also inside a known kind
  of a union.
- **FR-003**: An answer that fits no case of a union without a discriminator MUST be refused. A member that only another
  case has does not fit a case: it is no member the client does not know.
- **FR-004**: The client MUST go on refusing params that hold a value it does not know or that break a declared limit, before
  anything is sent.
- **FR-005**: The TypeScript types MUST name the known values only. A complete `switch` and a complete table of labels
  MUST compile without a branch for others.
- **FR-006**: A refused answer MUST be an error of its own, `RpcResultValidationError`, with the operation, what was
  wrong, and the original error as its cause.
- **FR-007**: This MUST hold for the two versions of the validation library the client supports, and for the clients of
  a module.

### The build of the server

- **FR-008**: Every answer of the operation wire, a refusal included, and of the event stream MUST carry the header
  `Elarion-Build`.
- **FR-009**: Its value MUST be the same on all nodes of one build, and another for a build in which an assembly with a handler
  or a contract has changed. It MUST NOT contain a version, a time or a name.
- **FR-010**: The generated client MUST take an `onServerBuild` function and call it with the value of each answer that
  carries one, and with that of each connected event stream. It MUST send nothing about itself.
- **FR-011**: For a page on another origin, the documentation MUST say which header the host has to expose. Without it,
  the client MUST work as if the header were not there.

### The update

- **FR-012**: The update watcher MUST offer `serverBuild`, which fits `onServerBuild`. It MUST ask for the version of the web
  application once when the first value arrives, and whenever a value arrives that it does not know.
- **FR-013**: It MUST ask at most once a minute for all reasons together. While the web application is not new yet, it MUST ask
  again when the value still arrives after 1, 2, 4 and 8 minutes more. A value it asked about five times MUST count as known.
- **FR-014**: When a page reloads MUST NOT change by this spec.

### Errors

- **FR-015**: The client MUST offer `isContractMismatch(error)`, true for `operation.not_found` and for
  `RpcResultValidationError`. Its name and documentation MUST NOT say which side is old, because the error does not tell.
- **FR-016**: Neither MUST count as an error an application repeats by itself (`isRetryable`).
- **FR-017**: The UI packages MUST classify such an error as a kind of its own and show a text that fits every cause, with a
  button that reloads the page. They MUST offer to try again after `operation.not_found` and after a refused answer to a
  query, and MUST NOT after a refused answer to a command. The texts MUST be replaceable like the others.

### The generator

- **FR-018**: The generator MUST fail on a member of the schema or an `x-elarion-` keyword it does not know, with its
  path and the package to update.

### Documentation

- **FR-019**: The page of the generated client MUST say that a value outside the type can arrive, and show how to write
  a label and a `switch` for it.
- **FR-020**: The page of the installed app MUST show the line that connects client and watcher, and the one that asks for the
  update when page and server do not fit together, for an installed app and for an application in a browser tab.

## Success criteria

- **SC-001**: After a deployment that adds an enum value to a list or widens a limit, no page of the last release shows an
  empty list or an error because of it.
- **SC-002**: An open page asks for its update within the time of its next call after a deployment, also when it never
  left the foreground.
- **SC-003**: A deployment of the server alone reloads no page and costs an open page at most five small requests.
- **SC-004**: Nobody loses text they were typing because of an update.
- **SC-005**: The header costs less than 100 bytes for each answer and no measurable time.

## Out of scope

- Refusing an old client, or forcing a reload.
- A page that keeps itself current while nobody uses it. An application that wants it calls `reloadNow()`.
- Clients that are not generated by Elarion: [spec 0161](0161-contracts-that-outlive-a-build.md) judges an HTTP API
  without counting on this.
- A former topic name. The check of spec 0161 reports a topic that was removed or renamed.
- Keeping a page with nodes of its own build while a deployment rolls. A sticky session of the proxy does that, and the page
  of spec 0161 names it.

## Decisions

- [ADR-0316](../docs/decisions/0316-a-generated-client-passes-what-it-does-not-know-and-hears-of-a-new-server.md): why
  answers are open, types closed, and why the server names its build.
- [ADR-0315](../docs/decisions/0315-a-released-contract-is-kept-until-somebody-takes-it-back.md): the rules that count
  on it.
