---
type: Plan
title: "Plan 0034: the operation wire"
description: "How spec 0034 is built: the operation endpoint and its mapping in Elarion.AspNetCore, the rename to Rpc, the removed JSON-RPC endpoint, the export tool that runs the host until it starts, the schema prefix and module, the module export, ELMOD019, the OpenAPI transformer, the client generator, the samples and the tests."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-07T12:00:00Z }
status: draft
---
# Plan 0034: the operation wire

How [spec 0034](0034-operation-wire.md) is built. The decisions and their rejected alternatives are in
[ADR-0161](../docs/decisions/0161-the-operation-wire.md) and
[ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md). Built on 2026-12-07.

## What changes where

| Project | Change |
|---|---|
| `src/Elarion.Abstractions` | `HandlerTransports.Rpc` and `ElarionCapability.Rpc` (renamed from `JsonRpc`); `HandlerClientMetadata.Module`; `UnexpectedErrorTransports.Rpc` |
| `src/Elarion.AspNetCore` | `Operations/`: `OperationEndpoint` (one per operation, and the fallback that answers `404`, `405`, `415`), `ElarionOperationsEndpointRouteBuilderExtensions.MapElarionOperations`, `AddElarionOperations`, `ElarionOperationEndpointMetadata`; `MapElarion` maps them at `/rpc`; the cross-origin protection already checks `QUERY`, since only `GET`, `HEAD`, `OPTIONS` and `TRACE` pass unchecked, and a test now pins it; the JSON-RPC endpoint, `MapElarionJsonRpc` and the batch removed |
| `src/Elarion.JsonRpc` | `AddElarionJsonRpc`, `JsonRpcOptions`, `MaxBatchSize` and `IBatchExecutionStrategy` removed; `JsonRpcDispatcher` stays; the schema exporter writes `prefix`, each method's `module`, and filters by `JsonRpcSchemaExportOptions.Module` |
| `src/Elarion.Generators` | the bootstrapper records the module of each operation in its client metadata; `ELMOD019` for two modules with one operation name; the composition description names each module's operations on the wire |
| `src/Elarion` | `ElarionComposedModule.Operations`, written by the composition document as `operations` |
| `src/Elarion.AspNetCore.SchemaGeneration.Tool` | runs the host until it starts (a no-op server and lifetime, every hosted service but the web host's removed), reads the prefix from the operations' endpoints, `--module` |
| `src/Elarion.AspNetCore.OpenApi` | `ElarionOperationIdDocumentTransformer` names the wire's operations, keeps their ids, and drops the `query` alternative below 3.2 |
| `src/elarion-jsonrpc-client-generator` | the client calls `{url ?? prefix}/{operation}`, `QUERY` or `POST`, reads `204` and problem details into `RpcError` (`status`, `kind`), the `Idempotency-Key` header, `rpcPrefix` and `rpcModule`; `$batch` removed |
| `src/elarion-ui`, `src/elarion-ui-headless` | errors read by `status` and `kind` instead of the JSON-RPC code |
| `samples/*` | Billing on the new routes with HTTPS in development, its `EnsureCreated` in a hosted service, its schema and client regenerated; comments of the other hosts |

## The endpoint

- `OperationEndpoint.InvokeAsync` refuses a request without a JSON media type before reading, runs the gate, reads
  the body into the request type with the host's JSON options (an empty body is `{}`), dispatches in the request scope
  and writes `200`, `204` or the problem details of `ElarionHttpResults.ToProblem`.
- Each literal route carries `AcceptsMetadata` for the JSON media types, so a non-JSON request falls through to the fallback
  `{prefix}/{operation}`, which answers `415` for a known operation, `405` for a command under `QUERY` and `404`
  otherwise.

## Tests

| Scenario | Test |
|---|---|
| A call at its own URL, `200`, `204`, case, no body | `AspNetCore/OperationWireTests.cs`: `ACommand_AnswersItsResponseWith200`, `AnOperationWithoutAValue_Answers204`, `TheOperationName_MatchesWithoutRegardToCase`, `NoBody_CountsAsAnEmptyObject` |
| `QUERY` through Kestrel, `POST` for a query, `405` for a command and for `GET` | `Kestrel_RoutesQuery_ToTheQueryOperation`, `AQuery_IsServedUnderPost_Too`, `ACommandUnderQuery_Answers405_AllowingPost`, `AnOperationUnderGet_Answers405` |
| Cross-site `QUERY` | `AspNetCore/CrossOriginProtectionTests.cs` |
| `404`, `415`, `+json`, `400` | `AnUnknownOperation_Answers404WithAProblem`, `AnOperationOffTheWire_IsUnknownThere`, `ANonJsonBody_Answers415_WithoutCallingTheHandler`, `AJsonMediaType_IsAccepted`, `ABodyThatIsNotJson_Answers400`, `ABodyOfTheWrongShape_Answers400_NamingTheField`, `ANullBody_Answers400` |
| The gate first | `ACallerTheGateRefuses_GetsTheDenial_BeforeTheBodyIsJudged` |
| Problem details, `500` | `AFailure_IsAProblem_WithTheStatusOfItsKind`, `AFailuresData_IsTheProblemsDataMember`, `AnUnexpectedException_Answers500_WithAReference` |
| `Idempotency-Key` | `TheIdempotencyKeyHeader_KeysAnIdempotentOperation`, `WithoutTheHeader_AnIdempotentOperationHasNoKey` |
| Mapping | `MapElarionOperations_MapsOneNamedEndpointPerOperation_UnderThePrefix`, `TheGroup_CarriesTheHostsConventions_ToEveryOperation`, `MapElarionOperations_Twice_Throws`, `MapElarionOperations_WithoutTheRegistration_SaysWhatToCall`; `Hosting/CompositionEntryTests.cs`: `MapElarion_MapsTheOperationsAtRpc`, `MapElarion_LeavesTheOperations_ToAnEarlierMapElarionOperations` |
| The current user in the request scope | `AspNetCore/CurrentUserTransportTests.cs`: `Operation_HandlerReadsAuthenticatedCurrentUser` |
| MCP without the wire | the MCP tests named `…WithoutTheOperationWire` |
| The prefix in the schema, the tool | `JsonRpc/ModuleSchemaExportTests.cs`: `ThePrefix_IsWritten_WhereTheHostMappedTheOperations`, `WithoutAPrefix_TheSchemaHasNone`; `JsonRpcSchemaGenerationToolTests` (a hosted service that throws, `MapElarionOperations("/api")`) |
| OpenAPI | `AspNetCore/OpenApi/OperationWireOpenApiTests.cs`: `EachOperation_IsAPathItem_NamedByItsOperationId`, `AnOperationWithoutAValue_Documents204`, `OpenApi32_DescribesAQuery_UnderQuery_AndPost`, `OpenApi31_DescribesAQuery_UnderPostOnly` |
| The client | `src/elarion-jsonrpc-client-generator/tests/generate.test.ts`: the URL, method, `204`, problem details, kind, idempotency-header and module-client tests |
| `ELMOD019`, the module per operation | `Generators/ModuleBootstrapperTransportTests.cs`: `Bootstrapper_RefusesTwoModulesDeclaringOneOperation`, `Bootstrapper_RecordsTheModuleOfEachOperation` |
| The module export | `JsonRpc/ModuleSchemaExportTests.cs`: `EachOperation_NamesItsModule`, `OneModulesExport_HoldsItsOperationsOnly_AndNamesTheModule`, `OneModulesExport_HoldsItsVocabularyOnly`, `TheWholeExport_HoldsEveryModulesVocabulary`, `AModuleWithoutOperations_IsRefused`; `JsonRpcSchemaGenerationToolTests.Tool_ExportsOneModule` |
| The operations in the composition document | `Generators/ModuleBootstrapperTransportTests.cs`: `Bootstrapper_DescribesEachModulesOperationsOnTheWire`; `Hosting/CompositionDocumentTests.cs` |

SC-001 is the Billing web app's `tsc -b` and `vite build` over the regenerated client; SC-002 is the generator's
NodeNext type-check test.
