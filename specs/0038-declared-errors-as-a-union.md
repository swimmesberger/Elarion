---
type: Specification
title: "Spec 0038: Declared errors as a union"
description: "What a developer gets when a handler declares its own errors in its return type: Result<T, TError1, …> as a C# union of the value, each declared error and AppError, [DeclaredError(code, kind)] on each error type, the operation's error contract derived from the cases, an exhaustive switch for a caller in process, an open union in the generated TypeScript client, [ProducesError] kept for forwarded and decorator errors only, and the diagnostics ELRPC017 to ELRPC022."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Spec 0038: Declared errors as a union

This spec answers the open question *Declared errors as a type* of [the next generation](../docs/next-gen.md). The
baselines are the published [Results & errors](../docs/concepts/results-and-errors.mdx) and
[Result & error model](../docs/reference/result-and-errors.mdx) pages, under which a handler lists its errors with
`[ProducesError]` on itself, its module or its assembly. Why, and what was rejected, is in
[ADR-0170](../docs/decisions/0170-declared-errors-are-the-cases-of-the-result.md).

## Intent

A handler's own errors become part of its return type instead of a list of attributes beside it. A developer writes
each error as a small type marked with its code and kind and names the types in the handler's result; the handler
returns an error like it returns its value. A caller in the same process switches over the result and the compiler
tells it when it misses a case. The operation's error contract, and so the exported schema and the generated
TypeScript client, are derived from the same types, so the contract cannot drift from the code. The generated client
keeps the boundary open: a page handles every error the operation declares, and an error it does not know still
reaches it as the undeclared case.

## User scenarios

### Declare a handler's errors in its result (P1)

A developer names the errors a handler can return in its result type and returns them directly.

1. **Given** a type `ClientNotFound` marked `[DeclaredError("clients.not_found", ErrorKind.NotFound)]` and a handler
   returning `Result<Response, ClientNotFound>`, **when** the handler returns `new ClientNotFound(id)`, **then** it
   compiles without a conversion call, and the operation fails with the code `clients.not_found` and the kind
   `NotFound` on every transport.
2. **Given** such a handler, **when** it returns an `AppError` (a forwarded or framework error), **then** the operation
   fails with that error unchanged.
3. **Given** a declared error with a public `string Message` property, **when** the handler returns it, **then** the
   error's message is that property; **given** one without, **then** the message is the attribute's `Message`, else a
   sentence for the kind.
4. **Given** a result with six declared errors, **when** the handler returns the sixth, **then** it compiles and the
   result holds the sixth error.

### Switch exhaustively over a result in process (P1)

A caller in the same process resolves the handler's own result type and branches on it.

1. **Given** a handler returning `Result<string, ThingNotFound, ThingArchived>`, **when** a caller resolves
   `IHandler<GetThing, Result<string, ThingNotFound, ThingArchived>>` and the handler returns `ThingArchived`, **then**
   the caller receives the `ThingArchived` instance the handler returned, after the whole pipeline ran.
2. **Given** a `switch` over that result that names `string`, `ThingNotFound`, `ThingArchived` and `AppError` and no
   discard, **when** it is compiled, **then** the compiler reports no missing case.
3. **Given** a `default` result, **when** a caller switches over it, **then** it reads an `AppError` of kind
   `Internal`, never `null`.

### Publish the cases as the operation's error contract (P1)

The developer gets the contract in the schema and the client without writing it again.

1. **Given** a handler returning `Result<Response, SeatTaken, SeatUnknown>`, **when** the schema is exported, **then**
   the operation lists `seats.taken` and `seats.unknown` with their kinds and each case's own shape as its `data`.
2. **Given** that handler also carries `[ProducesError("seats.sort_unknown", ErrorKind.Validation)]` for an error it
   forwards, **when** the schema is exported, **then** the operation lists the forwarded code beside the cases.
3. **Given** a declared error defined in a contract assembly without the generator, **when** a handler in another
   assembly names it in its result, **then** the operation lists it like a local one.

### Branch on a call's errors in the TypeScript client (P2)

A page handles each declared error of an operation and still meets the ones it does not know.

1. **Given** a generated client and a server answer whose code the method declares, **when** the page reads the caught
   error with `rpcCallError(method, error)`, **then** it gets an error with `declared: true` whose `code` and `data`
   are typed for that code.
2. **Given** a server answer with a code the method does not declare, **when** the page reads it the same way,
   **then** it gets an error with `declared: false` and the code as sent.
3. **Given** a page that narrows by `declared` and switches over `code` with a `satisfies never` default, **when** the
   operation declares a further error and the client is regenerated, **then** the page no longer type-checks.

### Report what cannot be a case (P2)

The developer learns at build time why a result or a declaration cannot work.

1. **Given** a result that names a type without `[DeclaredError]`, **when** it is built, **then** `ELRPC017` is
   reported.
2. **Given** a result that names a type twice, its success type, or `AppError`, **when** it is built, **then**
   `ELRPC018` is reported.
3. **Given** two cases with one code, **when** it is built, **then** `ELRPC019` is reported.
4. **Given** a case with an invalid code or the kind `DecisionRequired`, **when** it is built, **then** `ELRPC020` is
   reported.
5. **Given** a handler that declares a case's code also with `[ProducesError]`, **when** it is built, **then**
   `ELRPC021` is reported.
6. **Given** `[ProducesError]` on an `[AppModule]` class, **when** it is built, **then** `ELRPC022` is reported and the
   module's operations do not list the code.

## Requirements

- FR-001: `Elarion.Abstractions` MUST provide `Result<T, TError1>` up to `Result<T, TError1, …, TError6>` as C# unions
  whose cases are `T`, each `TError` and `AppError`, with `IsSuccess` and `Value` like `Result<T>`.
- FR-002: A `default` result with declared errors MUST hold an `AppError` of kind `Internal`.
- FR-003: `[DeclaredError(code, kind)]` MUST make a class or struct a declared error, with an optional `Message`.
- FR-004: An operation whose handler returns a declared error MUST fail, on every transport, with an `AppError` whose
  code and kind are the case's, whose data is the case, and whose message is the case's `Message` property, else the
  attribute's `Message`, else a sentence for the kind.
- FR-005: An `AppError` a handler with declared errors returns MUST reach the pipeline unchanged.
- FR-006: `IHandler<TRequest, Result<T, TError…>>` MUST be resolvable for each such handler that is not an event
  consumer, run the handler's pipeline, and return the case for an error whose data is a case under that case's code.
- FR-007: The pipeline, the decorators and the transports MUST see such a handler as `IHandler<TRequest, Result<T>>`.
- FR-008: The operation's error contract MUST list each case with its code, its kind and the case type as its payload,
  also when the case is defined in a referenced assembly.
- FR-009: `[ProducesError]` MUST apply to classes only, and its declarations on a handler or a decorator MUST join the
  contract beside the cases.
- FR-010: The framework MUST report `ELRPC017` to `ELRPC021` for the case problems of the scenarios, and `ELRPC022` for
  `[ProducesError]` on an `[AppModule]` class, as errors.
- FR-011: A module's or an assembly's `[ProducesError]` MUST NOT declare an error for any operation.
- FR-012: The generated TypeScript client MUST mark every `RpcError` with `declared`, and MUST export `RpcCallError<M>`
  and `rpcCallError(method, error)` giving the union of the method's declared errors and an undeclared case.
- FR-013: A handler with declared errors MUST take the same default permission (ADR-0141) as one returning
  `Result<T>`.
- FR-014: The conversion between a case and its `AppError` MUST NOT use reflection.

## Success criteria

- SC-001: Every handler of the samples that returned a not-found, conflict or business-rule error of its own declares
  it as a case, and no sample declares an error on a module or an assembly.
- SC-002: The exported Billing schema names each such error by its own code with a typed payload.
- SC-003: A page of a generated client can handle every declared error of an operation with a switch the compiler
  checks.

## Out of scope

- Decisions (`[RequiresDecision]`): their answers shape the request, which a case cannot express.
- Errors the pipeline produces (validation, authorization, concurrency, idempotency, preview): they stay implied.
- Stream handlers: their result is not a union.
- An exhaustive switch in the MCP tool surface: MCP clients read the error code and data as before.

## Decisions

- [ADR-0170](../docs/decisions/0170-declared-errors-are-the-cases-of-the-result.md): declared errors are the cases of
  the result.
- [ADR-0080](../docs/decisions/0080-errors-are-a-declared-contract-with-a-stable-code.md): errors are a declared
  contract with a stable code.
