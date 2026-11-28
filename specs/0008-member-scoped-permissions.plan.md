---
type: Plan
title: "Plan 0008: member-scoped permissions and member limits"
description: "How spec 0008 is built: the contracts, the generator's binding and diagnostics, the authorizer, the schema export, canCall and the generated limits accessor, with the test seams."
generated: { by: claude-code/claude-opus-5-5, at: 2026-11-28T19:40:00Z }
status: draft
---
# Plan 0008: member-scoped permissions and member limits

How [spec 0008](0008-member-scoped-permissions.md) is built. The design and its rejected alternatives are in
[ADR-0121](../docs/decisions/0121-member-scoped-permissions.md).

## Contracts (`Elarion.Abstractions`)

| Type | Holds |
| --- | --- |
| `Authorization/RequirePermissionForAttribute` | `(string member, string verb)`, `AnyOf`; class target, `AllowMultiple`, `Inherited` like the other `[Require*]` (FR-001) |
| `Authorization/PermissionResourceAttribute` | `(string resource)` on an enum field (FR-001) |
| `Authorization/MemberPermissionBinding<TRequest>` | The generated binding: the member path (for logs), a `Func<TRequest, string?>` that reads the member and maps its value to the composed permission (a generated `switch`, null for null or an undeclared value), and the `AnyOf` permissions; `Resolve(request)` returns the requirement for one call |
| `Authorization/MemberPermissionRequirement` | One call's requirement: `Member`, `Permission` (null when the value maps to none), `AnyOf`; `Permissions` lists the permissions any one of which satisfies it |
| `AuthorizationRequirements.MemberPermissions` | New `init` property (not a positional parameter, so existing constructions compile); counted by `HasAny` |
| `Dispatch/HandlerClientMetadata.MemberPermissions` | `IReadOnlyList<ClientMemberPermission>`: the CLR member path, the boxed enum value → permission pairs and `AnyOf`; the schema exporter turns them into wire names |

The binding resolves through a generated `switch` rather than a dictionary of boxed enum values, so a call allocates
only the requirement record. The client metadata carries the boxed enum values because the exporter needs them to
compute each value's wire form with the application's serializer options.

## Runtime (`Elarion`)

- `AuthorizationDecorator` and `StreamAuthorizationDecorator` take `memberPermissionBindings` next to
  `resourceBindings` and merge the resolved requirements into `AuthorizationRequirements.MemberPermissions` (FR-004).
- `HandlerAuthorizationRequirements` also counts the handler's `[RequirePermissionFor]` (once per type, cached with the
  parsed requirements); the decorator denies with Forbidden when the count differs from its bindings (FR-008).
- `ClaimsAuthorizer.AuthorizeAsync` evaluates each requirement after the declared permissions, roles and claims and
  before named policies, through `IPermissionChecker.HoldsAny(requirement.Permissions)`; an empty list denies (FR-003,
  FR-005, FR-006). `AuthorizeGateAsync` ignores them, which keeps its contract (a request it denies,
  `AuthorizeAsync` denies too).

## Generator (`Elarion.Generators`)

- `MemberPermissionDiscovery` (new, shared): reads each `[RequirePermissionFor]` on the handler and its base types,
  resolves the path (`FindPublicInstanceProperty`, as `ResourcePathResolves`), unwraps `Nullable<T>`, requires an enum,
  reads `[PermissionResource]` of every enum field, and reads `AnyOf` as C# expressions: a string constant as a
  literal, `ElarionPermissions.Resource.Verb` of the current compilation (unbound, because another generator emits it)
  as a reference to the generated constant, the same recognition `[VisibleWith]` uses. It returns a
  `MemberPermissionModel(MemberPath, AccessExpression, EnumTypeFqn, Values, AnyOf)` and diagnostics
  `ELAUTH007`–`ELAUTH010` (FR-009–FR-012). The access expression uses `?.` after every reference-typed or nullable
  intermediate, so a null intermediate reads as null (FR-006).
- `HandlerRegistrationGenerator`: `ParseAuthorization` treats `[RequirePermissionFor]` as an explicit requirement, keeps
  the models on `HandlerInfo.MemberPermissions`, reports the diagnostics, and emits `__memberPermissionBindings` next to
  `__resourceBindings`.
- `StreamHandlerRegistrationGenerator`: the same models, passed to `StreamAuthorizationDecorator`.
- `RpcMethodEmission.ReadClientMetadata`: reads the same models (without diagnostics; an invalid declaration is
  already a build error) into `ClientMetadata.MemberPermissions`, sets `RequiresAuthentication`, and emits
  `HandlerClientMetadata.MemberPermissions`.
- `ElarionManifestCodec`: a seventh field in the client metadata blob, written only when the operation has member
  permissions, so manifests without them stay byte-identical and older manifests (six fields) still decode.
- `AnalyzerReleases.Unshipped.md`: `ELAUTH007`–`ELAUTH010`.

## Schema export (`Elarion.JsonRpc`)

`JsonRpcSchemaExporter.BuildRequiresNode` takes the request type and the options: for each `ClientMemberPermission` it
walks the CLR path through `JsonTypeInfo` (`WireName` per segment), serializes each boxed enum value with the options
to get its wire form, and writes `memberPermissions` (FR-013). A segment without a wire name sets `serverChecks`
(FR-014).

## TypeScript

- `elarion-jsonrpc-client-generator`: `RpcMethodRequirementsSchema.memberPermissions`, normalized into
  `RpcMethodInfoLiteral.requires.memberPermissions` only when non-empty; `RpcMethodRequirements` gains the optional
  member and `RpcMemberPermission` (FR-015).
- `elarion-contributions`: `CallRequirements.memberPermissions`, `CanCallOptions.params`, and the decision rules of
  FR-016/FR-017; `CallDecision` gains `{ allowed: false, reason: 'params', member }`.
- Limits (`client-exports-source.ts`): `pattern` joins the collected keywords; the exporter's not-blank form
  `^(?=[\s\S]*\S)(?:X)$` is split into `notBlank: true` and `^(?:X)$` (omitted for the bare not-blank pattern)
  (FR-018). `rpcLimitsOf(method, path)`, `RpcMemberLimits` and `RpcLimitPath<M>` are emitted after `rpcLimits`
  (FR-019, FR-020); the path type offers the declared paths and accepts any string.

## Test seams

| Seam | Tests | Covers |
| --- | --- | --- |
| Generator output | `RequirePermissionForGeneratorTests`: emitted binding, nested path, nullable enum, inherited attribute, `AnyOf` as catalog reference, client metadata on `Map`, manifest round trip, `ELAUTH007`–`ELAUTH010`, cache test | FR-001, FR-002, FR-009–FR-012, FR-015 |
| Pipeline | `MemberPermissionAuthorizationTests` over `AuthorizationDecorator` + `ClaimsAuthorizer`: each P1 scenario, the missing-binding guard, stream decorator | FR-003–FR-008 |
| Schema | `JsonRpcSchemaExporter` tests: wire names, renamed member and value, unexported member | FR-013, FR-014 |
| Client generator | `generate.test.ts`: `rpcMethodInfo` with and without `memberPermissions`; limits with `pattern`/`notBlank`; `rpcLimitsOf` | FR-015, FR-018–FR-020 |
| `canCall` | `contributions.test.ts`: with params, without params, unmapped value | FR-016, FR-017 |
