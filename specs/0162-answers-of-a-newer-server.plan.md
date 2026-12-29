---
type: Plan
title: "Plan 0162: Answers of a newer server"
description: "Another emission of enums, unions and limits for answers in the client generator, and an error of its own for an answer that does not fit."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-29T12:00:00Z }
status: draft
---
# Plan 0162: Answers of a newer server

Builds [spec 0162](0162-answers-of-a-newer-server.md) on
[ADR-0316](../docs/decisions/0316-a-generated-client-passes-what-it-does-not-know.md).

## The emission

It runs on Zod 3 and 4 with the same source and the same results, and its types compile under `strict`,
`exactOptionalPropertyTypes` and `noUncheckedIndexedAccess`.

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
  - `json-schema-to-zod.ts`: a direction, `params` or `answer`. Params keep their output. Answers use the forms above, in
    results, events, error data, session sections and HTTP endpoints, and leave out the checks of length, range, whole numbers,
    pattern and format. `json-schema-to-ts.ts` does not change.
  - `rpc-client-source.ts` and `http-client-source.ts`: `RpcResultValidationError`, with the operation and whether it is a query.
    `isRetryable` does not change.

## Where the tests sit

- `generate.test.ts`: a table of answers run through the generated schemas on both versions of Zod, a complete `switch` and a
  complete table of labels, and the error. `http-client.test.ts`: the error of an HTTP endpoint.
