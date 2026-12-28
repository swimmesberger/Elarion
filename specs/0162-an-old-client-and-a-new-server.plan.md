---
type: Plan
title: "Plan 0162: An old client and a new server"
description: "Another emission of enums and unions for answers in the generator, one header from the operation wire and the event stream, one method on the update watcher, and one error kind in the UI packages; three pull requests."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:00:00Z }
status: draft
---
# Plan 0162: An old client and a new server

Builds [spec 0162](0162-an-old-client-and-a-new-server.md) on
[ADR-0316](../docs/decisions/0316-a-generated-client-passes-what-it-does-not-know-and-hears-of-a-new-server.md).

## What was tried first

The emission below ran on Zod 3.25.76 and 4.6.7 with the same source and the same results, and its types compiled under
`strict`, `exactOptionalPropertyTypes` and `noUncheckedIndexedAccess`.

| Answer | Today | Proposed |
| --- | --- | --- |
| A new enum value | The whole answer fails | Passes |
| An enum that is a number, or missing | Fails | Fails |
| A new kind, with a discriminator | Fails | Passes unchanged |
| A known kind without a member | Fails | Fails |
| A member added to a case of a union | Fails | Passes, and is kept |
| A new case, without a discriminator | Fails | Fails |
| A text longer than the limit the page knows, a number out of its range, another format | Fails | Passes: no limit is checked |

The last row was added after a review ran the first proposal and found that it still refused such a list. The exporter puts the
limits of `DataAnnotations` into answers too, and a stored value may be older than its limit.

```ts
// An enum. The type parameter keeps the inferred type closed.
status: z.custom<'Draft' | 'Paid'>((v) => typeof v === 'string'),

// A union with a discriminator: the known cases, then any other kind.
z.union([
  z.object({ kind: z.literal('paid'), at: z.string() }),
  z.object({ kind: z.literal('sent') }),
  z.custom<PaymentEvent>((v) => isRecord(v) && typeof v.kind === 'string' && !['paid', 'sent'].includes(v.kind)),
])

// A union without one: the exact cases first, with closed enums, so the right one is found, then the same ones open. A member of
// another case is refused there: it would hide that a member of that case is missing or has another type.
z.union([z.strictObject({ … }), z.strictObject({ … }),
  z.object({ … }).passthrough().refine(hasNoneOf(['reason'])), z.object({ … }).passthrough().refine(hasNoneOf(['stock']))])
```

## Modules

- `src/elarion-client-generator`
  - `json-schema-to-zod.ts`: a direction, `params` or `answer`. Params keep today's output. Answers use the forms above,
    in results, events, error data, session sections and HTTP endpoints, and leave out the checks of length, range, whole
    numbers, pattern and format. `json-schema-to-ts.ts` does not change.
  - `rpc-client-source.ts` and `module-client-source.ts`: `RpcResultValidationError`, with the operation and whether it is a
    query; `isContractMismatch`; `onServerBuild` in the options, called in `send()` once the headers are there, before the
    body is read. `isRetryable` does not change.
  - `events-client-source.ts`: `onServerBuild` in `read()`, after `fetchStream`.
  - `schema.ts`: the list of known members and keywords, and the refusal of FR-018. It runs before anything is written.
- `src/Elarion`: `BuildIdentity`, from slice 1 of [plan 0161](0161-contracts-that-outlive-a-build.plan.md). It covers the
  assemblies the application's reference as well: an enum in a library of its own is part of a contract, and nothing registered
  names that library.
- `src/Shared/BuildHeader`: writes the header, compiled into the two packages whose answers carry it. An answer the host's
  exception handler writes has it too: that handler clears the headers, so the header is written again when the answer starts.
- `src/Elarion.AspNetCore`: `OperationEndpoint` sets the header before it admits the call, so that refusals carry it.
  The value is computed once at the start and is metadata of the endpoint, so `UseElarion()` can write it before the host's own
  authorization and rate limiting refuse a call that never gets to the endpoint. There is no option: a host that wants no header removes it in a middleware of
  its own.
- `src/Elarion.ClientEvents.AspNetCore`: the same on the response of the stream.
- `src/elarion-pwa`: `UpdateWatcher.serverBuild(build)`, an arrow function so it can be passed on as it is. A small table
  holds for each value how often it was asked about and when next; the first value starts with one question left, any other
  with five. It asks through the existing throttle of `check()`, and only when an answer arrives, so there is no timer. An
  application calls the existing `check()` for a contract mismatch, without `force`: a query that fails every few seconds would ask
  as often.
- `src/elarion-ui-headless`: `ErrorKind` gains `contract_mismatch`, before the kind of the status in `classifyError`; its
  `retryable` is what FR-017 says; labels, with a text of its own for a command that was carried out. `src/elarion-ui`: the
  button in the error view.

## Where the tests sit

- The generator's snapshot tests, and a table of answers run through the generated schemas on both versions of Zod, as
  the spike did.
- `type-check.ts`: a complete `switch`, a `Record<Status, string>`, and `?? value`.
- `update.test.ts`: the first value asks once, another one at once and after 1, 2, 4 and 8 minutes more, a known one never,
  alternating ones once a minute.
- `form.test.ts` and `react.test.tsx` of the headless UI package, `alert.test.tsx` of the other one: the kind, and `retryable` for an unknown operation, a query and a command.
- The operation wire's tests: the header on a success, on a refusal and on 404; the same value for two hosts of one
  build. The event stream's.
- `generate.test.ts`: a schema with an unknown member and one with an unknown keyword.

## Slices

| # | Slice | Covers | Needs |
| --- | --- | --- | --- |
| 1, built | Open answers, `RpcResultValidationError`, the strict generator | FR-001 to FR-007, FR-018, FR-019 | – |
| 2, built | The header, `onServerBuild`, `serverBuild` | FR-008 to FR-014, FR-020 | `BuildIdentity` |
| 3, built | `isContractMismatch`, the UI packages | FR-015 to FR-017 | 1 |

## Published pages and other files to change with the code

- `capabilities/transports/typescript-client.mdx` (what passes, labels and `switch`, `RpcResultValidationError`),
  `operations.mdx` (the header, CORS), `capabilities/events/client-events.mdx`, `capabilities/pwa.mdx` (the second
  trigger; the paragraph on the empty list goes), `concepts/frontend-modules/ui-packages.mdx`, where errors are classified, and
  `concepts/changing-contracts.mdx` of spec 0161.
- The samples' `rpc-schemas.ts` and clients are generated again, and their start files get `onServerBuild`.
- `CHANGELOG.md` and the `elarion` skill.

## What breaks for applications

- A failed answer is a `RpcResultValidationError`; its `cause` is the `ZodError`.
- `ErrorKind` has one more value, so a complete table over it needs one more line.
- An answer is no longer checked for limits. An application that relied on that checks the value itself.
- A generated schema of an answer is no `z.enum` any more, so code that read its `.options` takes the values from the
  params' schema or from a constant.
