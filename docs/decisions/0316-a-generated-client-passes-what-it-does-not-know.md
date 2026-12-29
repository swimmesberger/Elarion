---
type: Architecture Decision Record
title: "ADR-0316: A generated client passes what it does not know"
description: "The generated client lets a new enum value, a new kind and a value outside a declared limit pass in an answer instead of failing the whole answer; params stay strict and the TypeScript types stay closed."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T12:00:00Z }
status: stable
---
# ADR-0316: A generated client passes what it does not know

- Status: Accepted
- Date: 2026-12-29
- Related: [ADR-0083](0083-installable-app-shell.md) (the page asks for its update when it returns to the foreground),
  [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) and
  [ADR-0170](0170-declared-errors-are-the-cases-of-the-result.md) (an error code the client does not know is already an
  open case), [ADR-0161](0161-the-operation-wire.md),
  [ADR-0315](0315-stored-work-a-build-cannot-read-waits.md) (the same question for a stored payload),
  [spec 0162](../../specs/0162-answers-of-a-newer-server.md)

## Context

The generated client checks each answer with Zod. A page stays open while the server is deployed, so it gets answers of a
server that is newer than its client. The page about installed apps described the result: a deployment adds an enum value,
and an app that stayed in memory shows an empty list for days. The generated code was uneven about what it does not know:

| In an answer | What happened |
| --- | --- |
| A new member of an object | Dropped, the answer was fine |
| A new member of a **case of a union** | The whole answer failed, because the cases of a union are strict |
| A new enum value | The whole answer failed |
| A new kind of a discriminated union | The whole answer failed |
| A text longer than the limit the page knows, or in another format | The whole answer failed |
| A new error code | An open case the application can tell apart (`declared: false`) |

## Decision

1. **An answer is checked for what the client uses, and passes what it does not know.** This holds for results, events
   and the payloads of errors:
   - An unknown enum value passes as the string or number it is.
   - An unknown kind of a union with a discriminator passes as it is. A known kind with a broken member still fails.
   - A case of a union without a discriminator is matched exactly first, then by its required members, with every member
     kept. An answer that fits no case fails, since nothing tells a new case from a broken one.
   - Limits are not checked: length, range, pattern, format. They are rules for what somebody may enter. A page has no use
     for them in an answer, and a stored value may be older than its limit.
   - A known member that is missing or has another type fails, as before.
2. **Params stay strict.** A client never sends a value it does not know, so a form that would write back a status it
   cannot show is refused in the page. An unknown member is sent as before; TypeScript refuses it where it is written.
3. **The TypeScript types stay closed.** `status` is `'Draft' | 'Paid'`, although `'Overdue'` can arrive between a
   deployment and the reload. Code that wants to be exact writes a `default` branch or `labels[status] ?? status`.
4. **A refused answer has an error of its own**, `RpcResultValidationError`, with the operation, the member and whether the call
   was a query. A command whose answer is refused was carried out, and a bare `ZodError` said none of this.

## Consequences

- An old page goes on showing its lists. A row with a value it does not know shows that value, or a blank label.
- The type of an enum in an answer is not the whole truth for the time between a deployment and the reload. A lookup
  such as `styles[status].color` can throw then. Before, the whole list was missing in that case, so this is never worse.
- The generated schemas get smaller for enums and larger for unions without a discriminator, whose cases appear twice.
- A contract with kinds should have a discriminator, because a new case without one still fails.
- The client no longer notices a server that breaks its own limits. The tests of the server do.
- An application that caught `ZodError` for a failed answer catches `RpcResultValidationError`.

## Set aside

These parts were built with the rest on the branch `feat/contracts-between-releases`
([pull request 419](https://github.com/swimmesberger/Elarion/pull/419)):

- **Each answer names the build of the server** (`Elarion-Build`), so that an open page asks for its update with its next call.
  A page asks when it returns to the foreground already, so this helps only a page that never leaves the screen, and it costs
  every request about 190 bytes.
- **`isContractMismatch` and a kind of error in the UI packages** for a page and a server that do not fit together. Point 1 makes such
  failures rare.
- **A generator that refuses a schema with a member it does not know.** The generator and the server's packages are updated
  together today.

Look at them again together with what [ADR-0315](0315-stored-work-a-build-cannot-read-waits.md) sets aside.

## Rejected alternatives

- **Open TypeScript types**, `'Draft' | 'Paid' | (string & {})`, or a catch-all entry as Relay adds to its enums. Every
  `switch` and every table of labels in every application would have to handle a value that exists for the minutes
  between a deployment and a reload. Relay's clients are often apps that stay installed for years, against a server
  others change; Elarion's page and server are released together.
- **Fail the answer, as before, and reload.** The user loses the page's content first, and the reload waits for a
  navigation.
- **Report each unknown value to the application.** The parse would have to collect them on the side, for a value that is
  shown as it is.
- **No check of answers at all.** Then a member that is missing shows up as `undefined` somewhere in a component, far
  from the call.

## Evidence

A spike ran the proposed schemas on Zod 3.25.76 and 4.6.7 with the same source and result. A new enum value, a new kind,
and a member added to a case pass; a known kind with a missing member, an enum of another type and a missing one fail.
The inferred types stay closed under `strict`, `exactOptionalPropertyTypes` and `noUncheckedIndexedAccess`.
