---
type: Architecture Decision Record
title: "ADR-0316: A generated client passes what it does not know and hears of a new server"
description: "The generated client lets a new enum value and a new kind in an answer pass instead of failing the whole answer, its TypeScript types stay closed, and each answer names the build of the server, so a page asks for its own update as soon as the server changed."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: draft
---
# ADR-0316: A generated client passes what it does not know and hears of a new server

- Status: Proposed
- Date: 2026-12-28
- Amends: [ADR-0083](0083-installable-app-shell.md) (the update watcher has a second trigger)
- Related: [ADR-0315](0315-a-released-contract-is-kept-until-somebody-takes-it-back.md) (the rules and the check),
  [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) and
  [ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) (an error code the client does not know is already an
  open case), [ADR-0161](0161-the-operation-wire.md),
  [ADR-0283](0283-a-permission-requirement-carries-its-alternatives.md) (a schema member an older generator does not
  know), [spec 0162](../../specs/0162-an-old-client-and-a-new-server.md)

## Context

The generated client checks each answer with Zod. The page about installed apps describes the result: a deployment adds
an enum value, and an app that stayed in memory shows an empty list for days. The generated code is uneven about what it
does not know:

| In an answer | Today |
| --- | --- |
| A new member of an object | Dropped, the answer is fine |
| A new member of a **case of a union** | The whole answer fails, because the cases of a union are strict |
| A new enum value | The whole answer fails |
| A new kind of a discriminated union | The whole answer fails |
| A text longer than the limit the page knows, or in another format | The whole answer fails |
| A new error code | An open case the application can tell apart (`declared: false`) |
| A client-event topic that is gone | The whole event stream is refused with 404, also for the topics that are left |

The page learns that it is old in one way: when it comes back to the foreground, it asks for the version file of the web
build. A page that stays in view, such as a dashboard, never asks.

## Decision

1. **An answer is checked for what the client uses, and passes what it does not know.** This holds for results, events
   and the payloads of errors:
   - An unknown enum value passes as the string or number it is.
   - An unknown kind of a union with a discriminator passes as it is. A known kind with a broken member still fails.
   - A case of a union without a discriminator is matched exactly first, then by its required members, with every member
     kept. An answer that fits no case fails, since nothing tells a new case from a broken one.
   - Limits are not checked: length, range, pattern, format. They are rules for what somebody may enter. A page has no use
     for them in an answer, and a stored value may be older than its limit.
   - A known member that is missing or has another type fails, as today.
2. **Params stay strict.** A client never sends a value it does not know, so a form that would write back a status it
   cannot show is refused in the page. An unknown member is sent as today; TypeScript refuses it where it is written.
3. **The TypeScript types stay closed.** `status` is `'Draft' | 'Paid'`, although `'Overdue'` can arrive between a
   deployment and the reload. Code that wants to be exact writes a `default` branch or `labels[status] ?? status`.
4. **Each answer names the server's build.** The operation wire and the event stream send `Elarion-Build`, an opaque
   value that is the same on every node of one build. The client sends nothing. It hands the value to the application,
   `createRpcApi({ onServerBuild: updates.serverBuild })`.
5. **A new build is a reason to ask, not to reload.** On a value it does not know, `updates.serverBuild` asks for the version
   of the web build, and the existing rules decide the rest: the reload waits for the next change of the page, never under a
   dialog or a focused field. It asks once for the first value too, because a page loaded before a deployment may make its
   first call after it. An API that was deployed alone reloads nothing, because the web build is the same. The watcher asks
   about one value five times, over a quarter of an hour, and then knows it.
6. **An error that comes from two builds meeting has a name, and the name accuses nobody.** `operation.not_found` and an
   answer that fails its check are `isContractMismatch(error)`. An old page on a new server gets them, and so does a new page
   on an old node while a deployment rolls or after it was taken back, and a server that breaks its own schema. Only the
   version of the web build tells these apart, so the application asks the watcher then. The UI packages say that page and
   server do not fit together and offer to reload; where the call changed nothing, they offer to try again. Nothing is
   repeated by itself: for an old page that would only delay the message.
7. **The generator is strict where the client is not.** It refuses a schema with a member it does not know and names the
   version to install. At build time a refusal costs a minute. A client that silently knows less, as ADR-0283 describes
   it, costs more.
8. **The identity of the build is one block.** Workflows already compute it, to try a stalled run again on another
   build. It moves to core, and the header and the stalled run use the same value.

## Consequences

- An old tab goes on showing its lists. A row with a value it does not know shows that value, or a blank label.
- The type of an enum in an answer is not the whole truth for the time between a deployment and the reload. A lookup
  such as `styles[status].color` can throw then. Today the whole list is missing in that case, so this is never worse.
- The generated schemas get smaller for enums and larger for unions without a discriminator, whose cases appear twice.
- A contract with kinds should have a discriminator. The check of ADR-0315 calls a new case without one a break.
- The client no longer notices a server that breaks its own limits. The tests of the server do.
- A new page still fails on an old node that does not send a required member, or does not know a new value. It lasts as long as
  the deployment rolls. The table of ADR-0315 marks these changes, and names the two ways to avoid it.
- Each page load costs one more request for the small version file.
- A tab learns of a deployment with its next call, or when its event stream connects again, also while it stays in view.
  A dashboard that nobody navigates reloads only when the application calls `reloadNow()`, or a person presses the
  button.
- A page on another origin reads the header only when the host's CORS policy exposes it. Without it the page learns as
  it does today.
- The header tells everybody that a deployment happened. The names of the web build's files say so already.
- An application that caught `ZodError` for a failed answer catches `RpcResultValidationError`.

## Rejected alternatives

- **Open TypeScript types**, `'Draft' | 'Paid' | (string & {})`, or a catch-all entry as Relay adds to its enums. Every
  `switch` and every table of labels in every application would have to handle a value that exists for the minutes
  between a deployment and a reload. Relay's clients are often apps that stay installed for years, against a server
  others change; Elarion's page and server are released together.
- **Fail the answer, as today, and reload.** The user loses the page's content first, and the reload waits for a
  navigation.
- **Report each unknown value to the application.** The parse would have to collect them on the side. The header says
  the same earlier, and also when no unknown value was in the answer.
- **No check of answers at all.** Then a member that is missing shows up as `undefined` somewhere in a component, far
  from the call.
- **The client sends the identity of its schema** and the server refuses an old one (426). Most deployments change
  nothing for most operations, so this turns every deployment into a forced reload, and a form in progress into a lost
  one.
- **A hash of the schema instead of the build.** The schema is exported from the built application, so the application
  cannot contain its hash, and computing it at run time needs reflection that Native AOT does not have. A change of the
  build that is none of the schema costs one request for a small file.
- **Reload when the header changes.** A deployment of the API alone, or a rolling one that answers from both builds in
  turn, would reload pages for nothing.
- **Ask for the version on a timer.** Every open page would ask for ever, to learn what its next call tells it.
- **Remember the first build and ask as long as it differs.** It misses a deployment before the first call, and after a
  deployment of the API alone it asks every minute for the rest of the page's life.
- **Say "This page is out of date".** It would be wrong for a new page on an old node and for a fault of the server, and the
  user would reload and read it again.
- **The closest existing block** is `check({ force: true })` of the watcher, which an application calls today when an answer
  fails its check. It stays, and `isContractMismatch` replaces the look for a `ZodError`. It works only after something has
  failed, and point 1 makes such failures rare.

## Evidence

A spike ran the proposed schemas on Zod 3.25.76 and 4.6.7 with the same source and result. A new enum value, a new kind,
and a member added to a case pass; a known kind with a missing member, an enum of another type and a missing one fail. An
independent review ran the same schemas and found that a longer text, a wider range and a changed format were still refused,
which point 1 now rules out.
The inferred types stay closed under `strict`, `exactOptionalPropertyTypes` and `noUncheckedIndexedAccess`.
