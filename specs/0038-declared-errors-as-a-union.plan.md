---
type: Plan
title: "Plan 0038: Declared errors as a union"
description: "How spec 0038 is built: the arity-based Result<T, TError…> unions and [DeclaredError] in Elarion.Abstractions, ErrorUnionHandler and ErrorUnionCaller in core, the per-handler conversions, contract and diagnostics in Elarion.Generators, the open union in the client generator, the samples, the template and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Plan 0038: Declared errors as a union

How [spec 0038](0038-declared-errors-as-a-union.md) is built. The decision and its rejected alternatives are in
[ADR-0170](../docs/decisions/0170-declared-errors-are-the-cases-of-the-result.md). Approved and built on 2026-12-08.

## What changes where

| Place | Change |
|---|---|
| `src/Elarion.Abstractions/ResultWithErrors.cs` (new) | `Result<T, TError1>` to `Result<T, TError1, …, TError6>`: `[Union]` structs with the member provider `IUnionMembers` (`Create` per case, `Value`, `HasValue`, `TryGetValue` per case), `IsSuccess`, `Value`, `ToString`; a case index byte and one `object?` slot for the error; `default` answers an internal `AppError` sentinel (FR-001, FR-002). Written once by a script, not by a generator, since the shapes never change. |
| `src/Elarion.Abstractions/Errors/DeclaredErrorAttribute.cs` (new) | `[DeclaredError(code, kind)]` with `Message` (FR-003) |
| `src/Elarion.Abstractions/Errors/ProducesErrorAttribute.cs` | `AttributeTargets.Class` only; docs name forwarded errors and decorators (FR-009, FR-011) |
| `src/Elarion/Pipeline/ErrorUnionHandler.cs` (new) | `ErrorUnionHandler<TRequest, T, TResult>` (the handler seen as `Result<T>`, FR-004, FR-005, FR-007) and `ErrorUnionCaller<TRequest, T, TResult>` (the pipeline seen as the union, FR-006); each takes a generated `Func` |
| `src/Elarion.Generators/ErrorUnionShape.cs` (new) | recognises the unions by namespace, name and arity; reads a case's `[DeclaredError]` from source or metadata (FR-008); the pipeline's `Result<T>`; the kind sentences |
| `src/Elarion.Generators/HandlerRegistrationGenerator.ErrorUnion.cs` (new) | `ParseErrorUnion` (ELRPC017 to ELRPC021, FR-010); the innermost handler expression; the caller registration; `__ToResult` and `__FromResult` per handler, written against `IUnionMembers` so the Roslyn floor compiles them (FR-014) |
| `HandlerRegistrationGenerator.Discovery.cs`, `.Emit.cs`, `.Models.cs` | the pipeline response is `Result<T>` for a union; `HandlerInfo.ErrorUnion`; `ResponseSupportsFailure` reads the pipeline response, so the default permission, idempotency and cache invalidation treat a union like `Result<T>` (FR-013) |
| `HandlerShape.cs`, `RequestMarkerAnalyzer.cs` | a union result is a handler result |
| `ErrorContractDiscovery.cs` | the cases join the contract after the handler's `[ProducesError]` (FR-008, FR-009) |
| `ErrorContractScopes.cs` | module and assembly scopes removed; `ELRPC022` for a module (FR-010, FR-011) |
| `JsonMetadataPlanner.cs` | the success type and each case are JSON roots, so the payload serializes under AOT |
| `src/elarion-client-generator/src/rpc-client-source.ts` | `declared` on `RpcError` and its details, `RpcMethodError<M>` marked `declared: true`, `RpcUndeclaredError`, `RpcCallError<M>`, `rpcCallError` (FR-012) |
| `samples/` and the module template | Billing (`ClientNotFound`, `ClientEmailTaken`, `InvoiceClientNotFound`, `CreditLimitExceeded` through the `IAccountStanding` contract, `SendJobNotTracked`), TimeTracking (`WorkerUnknown`, `EntryRefused` in the contract assembly), EdgeTelemetry (`DeviceNotFound`, `CursorMalformed`), the template's `OwnerUnknown`; Billing's assembly declarations removed; the Billing schema and web client regenerated (SC-001, SC-002) |

## How a call runs

The handler is registered as itself. The pipeline's innermost stage is `ErrorUnionHandler` around it, and every
decorator and transport is resolved as `IHandler<TRequest, Result<T>>`, unchanged. `__ToResult` answers success with
`Result<T>.Success(value)`, a case with `AppError.Create(kind, message, code, case)`, and an `AppError` as itself.
`IHandler<TRequest, Result<T, TError…>>` is registered with the handler's lifetime as `ErrorUnionCaller` over the
pipeline; `__FromResult` tests `error.Data is Case && error.Code == "code"` per case, so an `AppError` that only happens
to carry a case's type under another code stays an `AppError`. Event consumers get no caller registration.

## Why the generated code avoids the union syntax

The generators build against Roslyn 5.6, the floor of the oldest SDK band consumers may use; the generator tests
compile with it too. Roslyn 5.6 and 5.9 do not implement C# 15's union conversions or the member provider, so the
generated conversions call `IUnionMembers.Create` and read `IUnionMembers.Value`. The test sources do the same.

## Tests

| Test | Covers |
|---|---|
| `tests/Elarion.Tests/Abstractions/ResultWithErrorsTests.cs` | conversions and an exhaustive switch (P1 declare 1, switch 2), `default` (switch 3), six errors (declare 4), null refused |
| `tests/Elarion.Tests/Pipeline/ErrorUnionEndToEndTests.cs` | generated pipeline: code, kind, message rules and data (declare 1, 3; FR-004), value and forwarded `AppError` (declare 2; FR-005), the caller gets the case back (switch 1; FR-006) |
| `tests/Elarion.Tests/Generators/ErrorContractGeneratorTests.cs` | contract from the cases (contract 1), with `[ProducesError]` (contract 2), from a referenced assembly (contract 3), the emitted conversions, `ELRPC017` to `ELRPC022` (report 1 to 6), decorator scopes |
| `tests/Elarion.Tests/Generators/PermissionCatalogGeneratorTests.cs` | the default permission of a union handler (FR-013) |
| `tests/Elarion.Tests/Generators/ModuleBootstrapperTransportTests.cs` | the registered contract with the case as `DataType` |
| `src/elarion-client-generator/tests/generate.test.ts` | `declared` and `rpcCallError` (TS 1, 2), an exhaustive switch type-checked under NodeNext (TS 3) |

## ADRs

Relies on ADR-0080, ADR-0101, ADR-0141 and ADR-0146; creates ADR-0170.
