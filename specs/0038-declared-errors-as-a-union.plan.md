---
type: Plan
title: "Plan 0038: Declared errors as a union"
description: "How spec 0038 is built: the arity-based Result<T, TError…> unions, [DeclaredError] and IDeclaredError in Elarion.Abstractions, the generator the package bundles, a pipeline built over the handler's result with ErrorUnionHandler for the transports, contract and diagnostics in Elarion.Generators, the switch rule (CS8509 as an error, ELRPC032), the open union in the client generator, the samples, the template and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-08T12:00:00Z }
status: stable
---
# Plan 0038: Declared errors as a union

How [spec 0038](0038-declared-errors-as-a-union.md) is built. The decision and its rejected alternatives are in
[ADR-0170](../docs/decisions/0170-declared-errors-are-the-cases-of-the-result.md). Approved and built on 2026-12-08.
[ADR-0210](../docs/decisions/0210-the-pipeline-carries-the-handler-s-own-result.md) changed how a call runs on
2026-12-14: the conversion at the pipeline's innermost stage and `ErrorUnionCaller` are gone, and this plan describes
what replaced them.

## What changes where

| Place | Change |
|---|---|
| `src/Elarion.Abstractions/ResultWithErrors.cs` (new) | `Result<T, TError1>` to `Result<T, TError1, …, TError6>`: `[Union]` structs with the member provider `IUnionMembers` (`Create` per case, `Value`, `HasValue`, `TryGetValue` per case), `IsSuccess`, `Value`, `ToString`; a case index byte and one `object?` slot for the error; `default` answers an internal `AppError` sentinel (FR-001, FR-002). Each `TError` is constrained to `IDeclaredError<TError>`, and each arity implements `IValueResult<TSelf, T>` and `IResultFailureSource<TSelf>`: `Error` describes the case it holds as an `AppError` (FR-004), `Success`, and `Failure` and `Create(AppError)`, which make an `AppError` that is exactly what a case describes the case (FR-005). `Error` and that test are one shared method each in `ErrorUnionDefaults`, which the six arities call: a getter that small is inlined into generic code, so reading the error through `ResultInspection` does not box the result (FR-016). The six arities are written out by hand, not by a generator, since the shapes never change; a change to one is made to all six. |
| `src/Elarion.Abstractions/Errors/IDeclaredError.cs`, `IValueResult.cs` (new) | `IDeclaredError<TSelf>` (static abstract `Code` and `Kind`, `Message`) and `IValueResult<TSelf, TValue>` (`Value`, `Success(value)` on top of `IResultError` and `IResultFailureFactory<TSelf>`), what a stage that rebuilds a response is written against (FR-007, FR-014) |
| `src/Elarion.Abstractions.Generators/` (new project) | `DeclaredErrorGenerator`: for each `[DeclaredError]` type a second part that implements `IDeclaredError<TSelf>` explicitly; `ELRPC020` at the attribute, `ELRPC031` for a type that is not partial, `ELRPC033` for a class that is not sealed. Packed into `Elarion.Abstractions` under `analyzers/dotnet/cs` (FR-015). It shares the value models and `ErrorCodeFormat` with `Elarion.Generators` as linked files. |
| `src/Elarion.Abstractions/Idempotency/StoredErrors.cs` (new) | `ForStorage` writes an error's data with the metadata of its own type before the framework's context writes the envelope; `ReadDeclared<TError>` reads it back for a case (FR-019) |
| `src/Elarion.Abstractions/Errors/DeclaredErrorAttribute.cs` (new) | `[DeclaredError(code, kind)]` with `Message` (FR-003) |
| `src/Elarion.Abstractions/Errors/ProducesErrorAttribute.cs` | `AttributeTargets.Class` only; docs name forwarded errors and decorators (FR-009, FR-011) |
| `src/Elarion/Pipeline/ErrorUnionHandler.cs` (new) | `ErrorUnionHandler<TRequest, T, TResult>`: the pipeline seen as `Result<T>` by the transports, over `TResult : IValueResult<TResult, T>`, with nothing generated (FR-004, FR-007) |
| `src/Elarion/Pipeline/VisibilityDecorator.cs`, `PreviewDecorator.cs` | a third type argument: the response, constrained to `IValueResult<TResponse, TValue>`, so both run over a result with declared errors (FR-007) |
| `src/Elarion/buildTransitive/Elarion.targets`, `src/Elarion/Elarion.csproj` | `CS8509` joins `WarningsAsErrors` (FR-017); the dependency on `Elarion.Abstractions` keeps `PrivateAssets="contentfiles;build"` so the nuspec does not claim to hide the analyzer |
| `src/Elarion.Generators/ResultSwitchAnalyzer.cs` (new) | `ELRPC032` (FR-018): the cases a statement's labels match with every value, a catch-all that can only throw decided by the section's control flow, and an expression read only behind a catch-all arm that throws |
| `src/Elarion.Generators/HandlerResultAnalyzer.cs` (new) | `ELRPC034` (FR-020): the handler of a request is the class it is nested in, or the one handler of this compilation found by a walk that runs once, on the first `IHandler<,>` name that needs it |
| `src/Elarion.Generators/ErrorUnionShape.cs` (new) | recognises the unions by namespace, name and arity; reads a case's `[DeclaredError]` from source or metadata (FR-008); the transports' `Result<T>` |
| `src/Elarion.Generators/HandlerRegistrationGenerator.ErrorUnion.cs` (new) | `ParseErrorUnion` (ELRPC017 to ELRPC019 and ELRPC021, FR-010; a case whose declaration is invalid is skipped, since `ELRPC020` is reported where it is declared) |
| `HandlerRegistrationGenerator.Discovery.cs`, `.Emit.cs`, `.Models.cs` | the pipeline response is the handler's own result, the transport response `Result<T>`; `HandlerInfo.ErrorUnion`; the default permission, idempotency and cache invalidation treat a union like `Result<T>` (FR-013); application decorators are closed over the pipeline response (FR-007); the idempotency payload policy stores an error through `StoredErrors` and reads each case back (FR-019) |
| `HandlerShape.cs`, `RequestMarkerAnalyzer.cs` | a union result is a handler result |
| `ErrorContractDiscovery.cs` | the cases join the contract after the handler's `[ProducesError]` (FR-008, FR-009) |
| `ErrorContractScopes.cs` | module and assembly scopes removed; `ELRPC022` for a module (FR-010, FR-011) |
| `JsonMetadataPlanner.cs` | the success type and each case are JSON roots, so the payload serializes under AOT |
| `src/elarion-client-generator/src/rpc-client-source.ts` | `declared` on `RpcError` and its details, `RpcMethodError<M>` marked `declared: true`, `RpcUndeclaredError`, `RpcCallError<M>`, `rpcCallError` (FR-012) |
| `samples/` and the module template | Billing (`ClientNotFound`, `ClientEmailTaken`, `InvoiceClientNotFound`, `CreditLimitExceeded` through the `IAccountStanding` contract, `SendJobNotTracked`), TimeTracking (`WorkerUnknown`, `EntryRefused` in the contract assembly), EdgeTelemetry (`DeviceNotFound`, `CursorMalformed`), the template's `OwnerUnknown`; Billing's assembly declarations removed; the Billing schema and web client regenerated (SC-001, SC-002) |

## How a call runs

The handler is registered as itself, and its pipeline is built over its own result: `IHandler<TRequest, Result<T,
TError…>>` is the pipeline, registered with the handler's lifetime, and every decorator is closed over that result. A
stage that only asks whether the call failed reads `IsSuccess` through a constrained call, which neither boxes nor
allocates; one that needs the failure reads `Error`, which builds the `AppError` for a case with
`AppError.Create(TError.Kind, case.Message, TError.Code, case)`; one that answers a failure of its own calls
`Failure(error)`. `Failure` and the conversion from `AppError` test `error.Data is TError && error.Code == TError.Code`
per case, so an `AppError` that only happens to carry a case's type under another code stays an `AppError`.
`IHandler<TRequest, Result<T>>`, which the transports resolve, is `ErrorUnionHandler` over the pipeline. Event
consumers get the pipeline as `Result<T>` only.

A stored failure is an `AppError` in the framework's envelope. `StoredErrors.ForStorage` first writes its data to a
JSON element with the metadata of the data's own type, because the framework's context knows no module's types; on
replay `StoredErrors.ReadDeclared<TError>` reads the element back for the case whose code the error has, and
`Failure` makes it the case.

## What a missed case does

`buildTransitive/Elarion.targets` adds `CS8509` to `WarningsAsErrors`; a project takes it back with
`WarningsNotAsErrors`. `ResultSwitchAnalyzer` walks the sections of a `switch` statement whose governing type is one of
the unions: a label without `when` whose pattern every value of a case matches (the type, a type it converts to,
`var`, a discard, an empty property pattern, one side of `or`, `not` a type the case has no conversion to or from)
handles the case; a `default` section handles the rest
unless its only statement is a `throw`.

## Why the generated code avoids the union syntax

The generators build against Roslyn 5.6, the floor of the oldest SDK band consumers may use; the generator tests
compile with it too. Roslyn 5.6 and 5.9 do not implement C# 15's union conversions or the member provider, so the
test sources call `IUnionMembers.Create` and read `IUnionMembers.Value`. Since ADR-0210 the generators emit no
conversion at all. The package test builds with the SDK's compiler and uses the union syntax.

## Tests

| Test | Covers |
|---|---|
| `tests/Elarion.Tests/Abstractions/ResultWithErrorsTests.cs` | conversions and an exhaustive switch (P1 declare 1, switch 2), `default` (switch 3), six errors (declare 4), null refused; `Error`, the message rules, an `AppError` that is what a case describes and one a stage changed (FR-004, FR-005), a stage written over `IValueResult`, no allocation when a declared error passes through (pipeline 5; FR-016) |
| `tests/Elarion.Tests/Pipeline/ErrorUnionEndToEndTests.cs` | generated pipeline: code, kind, message rules and data (declare 1, 3; FR-004), value and forwarded `AppError` (declare 2; FR-005), the caller gets the case the handler returned (switch 1; FR-006), the visibility stage (pipeline 3), a stored failure replayed through the idempotency stage as its case, and a conflict that is not stored (pipeline 4; FR-019) |
| `tests/Elarion.Tests/Pipeline/ErrorUnionPipelineStagesTests.cs` | every stage and an application decorator compile over the handler's result (pipeline 1, 2; FR-007) |
| `tests/Elarion.Tests/Idempotency/StoredErrorsTests.cs` | a stored failure with a module's type as data, and one the error's type no longer describes (FR-019) |
| `tests/Elarion.Tests/Generators/DeclaredErrorGeneratorTests.cs` | the written members for each kind of type, nesting and the message rules (FR-014, FR-015), `ELRPC020` (report 4), `ELRPC031` (report 7), `ELRPC033` (report 8), the incremental cache |
| `tests/Elarion.Tests/Analyzers/ResultSwitchAnalyzerTests.cs` | `ELRPC032` (switch 5 to 7; FR-018) |
| `tests/Elarion.Tests/Analyzers/HandlerResultAnalyzerTests.cs` | `ELRPC034` (switch 8; FR-020), with the handler in this compilation and in a referenced assembly |
| `tests/Elarion.Tests/Packaging/ResultCasesPackageTests.cs` | the packed packages on a fixture outside the repository: a contract assembly on `Elarion.Abstractions` alone, the generator once through the core (contract 3; FR-015), `CS8509` as an error and taken back (switch 4; FR-017), `ELRPC032` from the package, with the SDK's compiler binding the patterns: a case taken apart and a catch-all that throws (switch 6, 7) |
| `tests/Elarion.Tests/Generators/ErrorContractGeneratorTests.cs` | contract from the cases (contract 1), with `[ProducesError]` (contract 2), from a referenced assembly (contract 3), the registration of the pipeline and of the transports' adapter, `ELRPC017` to `ELRPC019`, `ELRPC021`, `ELRPC022` (report 1 to 3, 5, 6), decorator scopes |
| `tests/Elarion.Tests/Generators/PermissionCatalogGeneratorTests.cs` | the default permission of a union handler (FR-013) |
| `tests/Elarion.Tests/Generators/ModuleBootstrapperTransportTests.cs` | the registered contract with the case as `DataType` |
| `src/elarion-client-generator/tests/generate.test.ts` | `declared` and `rpcCallError` (TS 1, 2), an exhaustive switch type-checked under NodeNext (TS 3) |

## ADRs

Relies on ADR-0080, ADR-0101, ADR-0141 and ADR-0146; creates ADR-0170. ADR-0210 changes decision 3 of ADR-0170.
