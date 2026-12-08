---
type: Architecture Decision Record
title: "ADR-0170: Declared errors are the cases of the result"
description: "A handler declares its own errors in its return type: Result<T, TError1, …> (up to six) is a C# 15 union of the value, each declared error and AppError, and each declared error is a type marked [DeclaredError(code, kind)]. The pipeline stays on Result<T>: generated per-handler conversions turn a case into an AppError carrying it, and back for a caller in process. The schema's error contract is derived from the cases; the generated TypeScript client gets an open union with an undeclared case. [ProducesError] stays for errors a handler forwards by code and for decorators; on a module or the assembly it is gone."
status: stable
---
# ADR-0170: Declared errors are the cases of the result

- Status: Accepted (implemented 2026-12-08)
- Date: 2026-12-08
- Related: [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) (the declared contract this changes
  the source of), [ADR-0146](0146-pipeline-stages-and-slots.md) (the decorators that still declare with
  `[ProducesError]`), [ADR-0101](0101-a-decision-required-answer.md) (decisions, which keep `[RequiresDecision]`),
  [ADR-0006](0006-incremental-source-generator-conventions.md) (generator conventions),
  [Next generation](../next-gen.md), the open question *Declared errors as a type*

## Context

Since [ADR-0080](0080-errors-are-a-declared-contract-with-a-stable-code.md) a handler lists the failures it can produce
with `[ProducesError(code, kind, typeof(Payload))]`, and the list becomes the operation's error contract in the schema
and the generated client. The list sits beside the code that returns the errors and nothing checks that the two
agree; the Development-only `IErrorContractMonitor` reports a drift after the fact. To keep handlers short, ADR-0080
also allowed the list on the `[AppModule]` class and on the assembly, which declares kind-default codes such as
`not_found` for operations that never return them. The applications reviewed for [the next generation](../next-gen.md)
show the result: two keep the list in full, the other seven keep one declaration between them, so most schemas
carry no error contract at all.

C# 15 adds unions: a type whose value is one of a closed set of case types, with implicit conversions from each case
and an exhaustive `switch`. A handler's return type can then carry its errors, the compiler checks every caller in
process, and the contract is derived from the type instead of a parallel list. The open question in next-gen.md set
the limits: the union covers the handler's own errors, not the pipeline's, and the generated client's union stays
open, because exhaustiveness across a published boundary makes every new error a breaking change for every caller.

## Decision

1. **The result names the handler's own errors.** `Elarion.Abstractions` holds `Result<T, TError1>` up to
   `Result<T, TError1, …, TError6>`, each a `readonly struct` marked `[Union]` whose cases are `T`, each `TError` and
   `AppError`. A handler returns any case directly and a caller's `switch` over `T`, the errors and `AppError` is
   exhaustive. `AppError` is always a case: it is the open case for what the handler does not own (validation,
   authorization, concurrency answers, an error forwarded from a service). The struct keeps `IsSuccess` and `Value`
   (the success value) like `Result<T>`, so the union's own members (`Create`, `Value` as the case object,
   `TryGetValue`) live on the nested `IUnionMembers` interface, C# 15's member provider. A `default` result holds an
   `Internal` `AppError`, so a switch never meets `null`. Six errors is a ceiling, not a target: a handler with more
   is doing several things.
2. **A declared error is a type marked `[DeclaredError(code, kind)]`.** The attribute names the code and the kind;
   the type is the payload, so the contract publishes the case itself as `data`. The error's message is the type's
   public `string Message` property, else the attribute's `Message`, else a sentence for the kind. A case may live in
   a contract assembly without the generator: the generator reads the attribute from metadata.
3. **The pipeline stays on `Result<T>`.** Decorators, transports, idempotency and preview are written against
   `Result<T>` and `IResultFailureFactory<T>`; making each of them generic over seven arities would touch every stage
   for no gain, since none of them branches on a handler's own error. The generator wraps such a handler in
   `ErrorUnionHandler`, which converts its result to `Result<T>`: a case becomes an `AppError` with the case's code
   and kind and the case as `Data`. It also registers the handler's own result type,
   `IHandler<TRequest, Result<T, TError…>>`, as an `ErrorUnionCaller` over the same pipeline, which turns an `AppError`
   whose `Data` is a case, under that case's code, back into the case. Both conversions are generated per handler
   from the cases' attributes: no reflection, no lookup at run time, nothing a trimmer can remove.
4. **The generated code does not use the union syntax.** It reads and creates the result through `IUnionMembers`,
   so it compiles with the generators' Roslyn floor (5.6), which predates the union conversions.
5. **The contract is derived from the cases.** The operation's declared errors are the cases (code, kind, the case
   type as the payload), the handler's `[ProducesError]`, the implied errors of the framework, and the decorators'
   `[ProducesError]`, in that precedence. The JSON metadata generator describes each case as a root, so the error's
   payload serializes under AOT without a context.
6. **`[ProducesError]` stays where a case cannot stand.** A handler forwards some errors by code from a service:
   `SortKeySet.Validate`'s `paging.sort_key_unknown`, a setting write refused with `settings.pinned` or a concurrency
   conflict, an app password or web push refusal. Their payload type is shared by several codes
   (`SettingWriteFailure` by two, `ValidationErrorData` by every validation error) or absent, so no type names the
   code and the handler cannot return the error as a case. A decorator adds errors to the operations it wraps and
   has no result of its own. Both keep `[ProducesError]`. The attribute applies to classes only now: on the assembly
   it does not compile, and on an `[AppModule]` class it is reported (`ELRPC022`) instead of read. A default for a
   module or an assembly promises an error every operation in scope may never return, which is the drift this
   change removes.
7. **Decisions keep `[RequiresDecision]`.** A decision's answers shape the request (ADR-0101), which a case cannot
   express, so `[DeclaredError]` refuses the kind `DecisionRequired` (`ELRPC020`).
8. **The client's union is open.** Every generated `RpcError` carries `declared`, whether the called method declares
   its code. `RpcCallError<M>` is the union of the method's declared errors (`declared: true`, discriminated by
   `code`) and `RpcUndeclaredError` (`declared: false`, any code), and `rpcCallError(method, error)` gives a caught
   error that type. Narrowed by `declared`, a switch over the declared codes is exhaustive at compile time, so a newly
   declared error breaks the build of the pages that do not handle it, while a code a newer server sends at run time
   lands in the undeclared case.
9. **Diagnostics.** `ELRPC017` (a case without `[DeclaredError]`), `ELRPC018` (a case that repeats another, the
   success type, or `AppError`), `ELRPC019` (two cases with one code), `ELRPC020` (an invalid code or the kind
   `DecisionRequired`), `ELRPC021` (a code declared as a case and with `[ProducesError]`), `ELRPC022`
   (`[ProducesError]` on a module), all errors in the category `Elarion.Operations`.

These choices are revisable before 1.0; the first candidate is the ceiling of six errors.

## Rejected alternatives

- **The union as the pipeline currency.** Every decorator would be generic over the union, `IResultFailureFactory`
  would need a union counterpart, and each transport would read seven shapes. The pipeline never branches on a
  handler's own error, so converting once at the handler is the cheaper boundary.
- **A user-declared union per handler** (`[Union] record CreateInvoiceResult(Response, ClientNotFound, …)`). Closer
  to the language, but every handler would declare a type, the success type would not be recognisable by name, and
  the generator would have to find which case is success. The arity-based `Result<T, …>` keeps `Result<T>`'s shape and
  costs no declaration.
- **Chaining a union conversion through `Result<T>`.** A union conversion does not chain, so a handler could not
  return a case through a `Result<T>` conversion; the arity types are needed.
- **A runtime registry of cases** (a module initializer or reflection that maps a payload type to its code). It would
  work for the conversion back, but a reflection lookup is not trimming-safe, and a module initializer runs for
  types the application may never use. The generated conversions cost nothing at run time.
- **Removing `[ProducesError]` entirely.** Forwarded errors would then have to be wrapped in a case per handler
  (`SortKeyRefused(ValidationErrorData)`), which changes their payload on the wire and duplicates a framework code
  in every application. Kept for what a case cannot name.
- **Keeping module and assembly defaults.** They are what made most schemas carry `not_found` for operations that
  never return it, or no contract at all; with the cases in the type there is nothing left for them to default.
- **A closed union in the client.** A new error would then break every published client at run time, or be forced
  into another code's branch. The undeclared case keeps the boundary open (Swift's `@unknown default`, Smithy's
  unknown variant).

## Consequences

- A handler that declared `[ProducesError(ErrorKind.NotFound)]` and returned `AppError.NotFound(…)` returns a case
  instead: `[DeclaredError("clients.not_found", ErrorKind.NotFound)] record ClientNotFound(Guid ClientId)` and
  `Result<Response, ClientNotFound>`. The code on the wire becomes the specific one (`clients.not_found`) and the
  payload the case; a client that matched `not_found` must match the new code, or the kind.
- `[assembly: ProducesError]` and `[ProducesError]` on a module must be removed (breaking).
- `IHandler<TRequest, Result<T>>` stays the registration every transport and decorator sees; an in-process caller
  can resolve either.
- A module contract (`[ModuleContract]`) may return a union too; the calling handler forwards its case as one of
  its own (`case CreditLimitExceeded refused: return refused;`).
- The `elarion` skill no longer forbids a union as a handler's return type; it is the way to declare an error.
- The generators' Roslyn floor (5.6) cannot compile the union syntax, so generator tests write their handlers through
  `IUnionMembers`; applications built with the .NET 11 SDK use the syntax.
