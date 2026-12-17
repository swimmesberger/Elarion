---
type: Architecture Decision Record
title: "ADR-0235: The OpenAPI document carries each operation's declared errors"
description: "Every route that serves a handler carries the handler's error contract as endpoint metadata, its error responses follow from the contract instead of a fixed list, and the OpenAPI package describes each status as the codes declared for it, with each code's payload, so a generated client gets the same typed errors as the first-party one."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T22:30:00Z }
status: stable
---
# ADR-0235: The OpenAPI document carries each operation's declared errors

- Status: Accepted
- Date: 2026-12-17
- Amends: [ADR-0026](0026-openapi-http-transport.md) (the OpenAPI package adds what Microsoft's generator cannot know)
- Related: [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) (errors are a declared contract),
  [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) (declarations are projected, not copied),
  [ADR-0161](0161-the-operation-wire.md) (each operation its own path item),
  [ADR-0219](0219-the-first-party-client-covers-http-only-endpoints.md) (the contract of HTTP-only endpoints),
  [spec 0079](../../specs/0079-declared-errors-in-openapi.md)

## Context

An operation's error contract (ADR-0080) is the set of codes it can fail with: the cases of its result type, its
`[ProducesError]` declarations, and the errors the pipeline adds (validation, authorization, feature gates,
idempotency, request limits). The generator computes it, the schema export writes it into `rpc-schema.json`, and the
generated TypeScript client types `error.code` and `error.data` from it, for operations and, since ADR-0219, for
HTTP-only endpoints.

The OpenAPI document does not have it. Its ProblemDetails schema declares `code` as a free string and `data` as an
untyped member, so a client generated from the document cannot branch on a code without a cast and must validate each
payload with a schema of its own. The published page says so and sends third parties to the first-party client. Every
route also advertises the same seven problem responses (`400`, `401`, `403`, `404`, `409`, `422`, `500`) whatever its
handler can answer, because the generated mapping and the operation wire attach a fixed list.

The contract is available at run time already: `HandlerRoute.Errors` on every operation, and
`HttpEndpointContract.Errors` on an `[HttpEndpoint]` route whose handler is not an operation. An `[HttpEndpoint]` route
whose handler is also an operation carries neither, though the generator has computed the operation's contract.

The page on the next generation said that `rpc-schema.json` stays the client's source because it carries what OpenAPI
has no place for, the declared errors among them. For errors that is not so: a response per status, a schema per code
and a constant `code` express them in OpenAPI 3.1 and 3.2.

## Decision

1. **Every route that serves a handler carries the handler's error contract as endpoint metadata.** The operation wire
   attaches its route's `Errors`; the generated `[HttpEndpoint]` mapping attaches the contract the generator computed
   for the handler, whether or not the handler is also an operation, with the host pipeline's errors included as for
   the operation. The metadata is inert: nothing at run time reads it but the OpenAPI package and readers of the
   endpoint list.
2. **The error responses follow from the contract.** A route advertises the status of each declared kind
   (`HttpAppErrorMapper.MapToStatusCode`), plus the answers every route can give whatever its handler declares:
   `400` with the code `validation` when it binds a request, and `500` with `internal`. `ProducesElarionErrors()`
   stays for a hand-mapped route that has no contract, where the fixed list is still the honest answer.
3. **The OpenAPI package describes each error response by its codes.** For each status the response schema is the
   ProblemDetails schema narrowed to the codes declared for that status: a single code is a constant, several are a
   union whose members each fix `code` to one constant and type `data` with that code's payload, and a code without a
   payload has no `data`. A payload's schema comes from the same source-generated JSON metadata as every other schema
   in the document. The shared ProblemDetails component keeps `code` and `data` loose, since a hand-written route may
   use it.
4. **A decision error keeps its shape.** `DecisionRequired` (`409`) carries its options as the schema export does, so a
   client can render the choice.
5. **OpenAPI 3.1 is the floor for the narrowing.** It needs JSON Schema's `const` and `oneOf`; a host that sets an
   earlier version gets an `enum` of the codes on `code` and an untyped `data`.

## Consequences

- A client generated from the OpenAPI document types the errors of each call as the first-party client does, and a
  third party no longer needs `rpc-schema.json` to branch on a code.
- The document stops promising `404` on a route that never answers it, and lists `413` only where a limit is declared.
  A client generated from it sees fewer responses; one that matched a status the route cannot answer loses dead code.
- The generated `[HttpEndpoint]` mapping changes for every handler: the generator suites' expected output changes, and
  a manifest written before this decision has no contract for an endpoint that is also an operation, so its route
  keeps the fixed list until the assembly is rebuilt.
- A code whose payload type is missing from every source-generated context throws while the document is generated,
  as any other missing type does; the handler that declares it already needs the type in a context to answer it.
- `rpc-schema.json` stays the client's contract for what OpenAPI has no place for: requirements, client tags,
  `readOnly`. The page on the next generation is corrected on errors.

## Rejected alternatives

- **An `x-elarion-errors` extension per operation.** It would carry the codes, but no off-the-shelf client generator
  reads it, which is the whole point of the document.
- **A shared component per code** (`ProblemSeatTaken`) referenced by every operation that declares it, with a
  `discriminator` mapping. It deduplicates the schema, but nothing guarantees one payload type per code across
  operations, and a discriminator mapping requires components. The union of inline members with a constant `code` is
  what JSON Schema 2020-12 offers for exactly this and needs no global uniqueness.
- **Keep the fixed list of statuses and only type `code`.** The responses would keep promising answers the route never
  gives.
- **Leave errors to `rpc-schema.json`.** It keeps third parties on a format only Elarion's generator reads, which is
  what the OpenAPI package exists to avoid.
