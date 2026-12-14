---
type: Specification
title: "Spec 0038: Declared errors as a union"
description: "What a developer gets when a handler declares its own errors in its return type: Result<T, TError1, …> as a C# union of the value, each declared error and AppError, [DeclaredError(code, kind)] on each partial error type, the operation's error contract derived from the cases, a pipeline that carries the handler's own result, a switch that does not build when it misses a case, an open union in the generated TypeScript client, [ProducesError] kept for forwarded and decorator errors only, and the diagnostics ELRPC017 to ELRPC022, ELRPC031 and ELRPC032."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Spec 0038: Declared errors as a union

This spec answers the open question *Declared errors as a type* of [the next generation](../docs/next-gen.md). The
baselines are the published [Results & errors](../docs/concepts/results-and-errors.mdx) and
[Result & error model](../docs/reference/result-and-errors.mdx) pages, under which a handler lists its errors with
`[ProducesError]` on itself, its module or its assembly. Why, and what was rejected, is in
[ADR-0170](../docs/decisions/0170-declared-errors-are-the-cases-of-the-result.md). How the result travels through the
pipeline, why a declared error is a partial type, and why a missed case fails the build is in
[ADR-0210](../docs/decisions/0210-the-pipeline-carries-the-handler-s-own-result.md), which changed FR-003, FR-005 to
FR-007 and FR-014 and added FR-015 to FR-019.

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

1. **Given** a partial type `ClientNotFound` marked `[DeclaredError("clients.not_found", ErrorKind.NotFound)]` and a handler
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

### Switch over a result in process (P1)

A caller in the same process resolves the handler's own result type and branches on it.

1. **Given** a handler returning `Result<string, ThingNotFound, ThingArchived>`, **when** a caller resolves
   `IHandler<GetThing, Result<string, ThingNotFound, ThingArchived>>` and the handler returns `ThingArchived`, **then**
   the caller receives the `ThingArchived` instance the handler returned, after the whole pipeline ran.
2. **Given** a `switch` over that result that names `string`, `ThingNotFound`, `ThingArchived` and `AppError` and no
   discard, **when** it is compiled, **then** the compiler reports no missing case.
3. **Given** a `default` result, **when** a caller switches over it, **then** it reads an `AppError` of kind
   `Internal`, never `null`.
4. **Given** an assembly that references the `Elarion` package and a `switch` expression over that result without an
   arm for `ThingArchived`, **when** it is built, **then** the build fails with `CS8509`; **given** the assembly adds
   `CS8509` to `WarningsNotAsErrors`, **then** it builds with the warning.
5. **Given** a `switch` statement over that result without a section for `ThingArchived`, **when** it is built,
   **then** `ELRPC032` names `ThingArchived`; **given** the statement has a `default` section that does more than
   throw, **then** nothing is reported; **given** its `default` section only throws, **then** `ELRPC032` is reported.
6. **Given** a section that takes a case apart with patterns that always match (`case ThingNotFound(var id):`,
   `case ThingNotFound { Id: var id }:`), **when** it is built, **then** the case counts as handled; **given** a
   pattern that tests a member (`case ThingNotFound { Id: 1 }:`), **then** it does not.
7. **Given** a `switch` whose catch-all can only throw (`default: throw …;`, `case var _: throw …;`, or the arm
   `_ => throw …` of an expression) and that leaves `ThingArchived` to it, **when** it is built, **then** `ELRPC032`
   names `ThingArchived`.
8. **Given** `GetThing` gains the declared error `ThingLocked` and a caller that still injects
   `IHandler<GetThing, Result<string, ThingNotFound, ThingArchived>>`, **when** the caller is built, **then**
   `ELRPC034` is reported where the type is named, with the two types the handler is registered under.

### Carry the handler's result through the pipeline (P1)

Every stage works on the result the handler returned, so a caller in process gets the case and no stage converts it.

1. **Given** a handler with declared errors and any of the framework's stages (authorization, validation, idempotency,
   caching, auditing, resilience, feature gate, exclusive, visibility, preview), **when** the application is built,
   **then** the generated pipeline compiles over the handler's result.
2. **Given** an application decorator written over `TResponse : IResultError`, **when** it wraps such a handler,
   **then** it is closed over the handler's result.
3. **Given** a query whose value has a member hidden from the caller, **when** the handler returns a declared error,
   **then** the caller in process gets that case; **when** it returns the value, **then** the member is hidden.
4. **Given** an idempotent command that stores its failures and returned a declared error, **when** the command is
   replayed, **then** the caller in process gets an equal case, and a transport the same code, kind and data.
5. **Given** a stage that passes a declared error through, **when** it runs, **then** it allocates nothing.

### Publish the cases as the operation's error contract (P1)

The developer gets the contract in the schema and the client without writing it again.

1. **Given** a handler returning `Result<Response, SeatTaken, SeatUnknown>`, **when** the schema is exported, **then**
   the operation lists `seats.taken` and `seats.unknown` with their kinds and each case's own shape as its `data`.
2. **Given** that handler also carries `[ProducesError("seats.sort_unknown", ErrorKind.Validation)]` for an error it
   forwards, **when** the schema is exported, **then** the operation lists the forwarded code beside the cases.
3. **Given** a declared error defined in a contract assembly, which references `Elarion.Abstractions` alone, **when**
   a handler in another assembly names it in its result, **then** both assemblies build and the operation lists it
   like a local one.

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
4. **Given** a `[DeclaredError]` with an invalid code or the kind `DecisionRequired`, **when** its assembly is built,
   **then** `ELRPC020` is reported at the attribute, also in a contract assembly and for an error no handler names.
5. **Given** a handler that declares a case's code also with `[ProducesError]`, **when** it is built, **then**
   `ELRPC021` is reported.
6. **Given** `[ProducesError]` on an `[AppModule]` class, **when** it is built, **then** `ELRPC022` is reported and the
   module's operations do not list the code.
7. **Given** a type marked `[DeclaredError]` that is not `partial`, or is nested in a type that is not, **when** it is
   built, **then** `ELRPC031` names the type that needs the modifier.
8. **Given** a class marked `[DeclaredError]` that is not `sealed`, **when** it is built, **then** `ELRPC033` is
   reported at its declaration; a struct is not reported.

## Requirements

- FR-001: `Elarion.Abstractions` MUST provide `Result<T, TError1>` up to `Result<T, TError1, …, TError6>` as C# unions
  whose cases are `T`, each `TError` and `AppError`, with `IsSuccess` and `Value` like `Result<T>`.
- FR-002: A `default` result with declared errors MUST hold an `AppError` of kind `Internal`.
- FR-003: `[DeclaredError(code, kind)]` MUST make a partial class or struct a declared error, with an optional
  `Message`.
- FR-004: An operation whose handler returns a declared error MUST fail, on every transport, with an `AppError` whose
  code and kind are the case's, whose data is the case, and whose message is the case's `Message` property, else the
  attribute's `Message`, else a sentence for the kind.
- FR-005: An `AppError` a handler with declared errors returns MUST reach the caller unchanged, except one that is
  exactly what a case is described as (the case as its data, with the case's code, kind and message), which MUST be
  that case. An error whose kind or message a decorator changed MUST keep the change.
- FR-006: `IHandler<TRequest, Result<T, TError…>>` MUST be resolvable for each such handler that is not an event
  consumer, be the handler's pipeline, and return the case the handler returned.
- FR-007: The pipeline and the decorators of such a handler, an application's included, MUST be built over the
  handler's own result. The transports MUST resolve `IHandler<TRequest, Result<T>>`, which MUST run the same pipeline.
- FR-008: The operation's error contract MUST list each case with its code, its kind and the case type as its payload,
  also when the case is defined in a referenced assembly.
- FR-009: `[ProducesError]` MUST apply to classes only, and its declarations on a handler or a decorator MUST join the
  contract beside the cases.
- FR-010: The framework MUST report `ELRPC017` to `ELRPC021` for the case problems of the scenarios, and `ELRPC022` for
  `[ProducesError]` on an `[AppModule]` class, as errors. `ELRPC020` MUST be reported where the error is declared.
- FR-011: A module's or an assembly's `[ProducesError]` MUST NOT declare an error for any operation.
- FR-012: The generated TypeScript client MUST mark every `RpcError` with `declared`, and MUST export `RpcCallError<M>`
  and `rpcCallError(method, error)` giving the union of the method's declared errors and an undeclared case.
- FR-013: A handler with declared errors MUST take the same default permission (ADR-0141) as one returning
  `Result<T>`.
- FR-014: Reading a case's code, kind and message MUST NOT use reflection or a lookup at run time.
- FR-015: The `Elarion.Abstractions` package MUST bring the generator that writes a declared error's code, kind and
  message as members of its type, into every assembly that has the package in its graph, once; a declared error that
  cannot be extended MUST be reported as `ELRPC031`, and one that is a class and not `sealed` as `ELRPC033`.
- FR-016: A stage that passes a result with a declared error through MUST NOT allocate, and a stage that reads the
  failure MUST allocate the `AppError` and nothing else.
- FR-017: The `Elarion` package MUST make a `switch` expression that misses a case (`CS8509`) an error in every
  assembly that has the package in its graph, and an assembly MUST be able to take the warning back.
- FR-018: The framework MUST report a `switch` statement over a result with declared errors that leaves a case
  unhandled as `ELRPC032`, an error. A case that is taken apart by patterns that always match MUST count as handled.
  A catch-all (`default`, or a pattern that names no case) MUST count for the remaining cases unless it can only
  throw, in a statement and in an expression.
- FR-019: A stored failure of an idempotent command MUST be written with its data, whatever module declares the data's
  type, and MUST be read back as its case. A stored failure that the error's type no longer describes MUST be
  replayed as the error that was stored.
- FR-020: The framework MUST report code that names `IHandler<TRequest, X>` for a request whose handler answers
  another result as `ELRPC034`, an error, when either result declares errors and the handler is the class the request
  is nested in or the one handler of the request in the same assembly. The handler's own result and `Result<T>` MUST
  NOT be reported.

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
- [ADR-0210](../docs/decisions/0210-the-pipeline-carries-the-handler-s-own-result.md): the pipeline carries the
  handler's own result.
- [ADR-0080](../docs/decisions/0080-errors-are-a-declared-contract-with-a-stable-code.md): errors are a declared
  contract with a stable code.
