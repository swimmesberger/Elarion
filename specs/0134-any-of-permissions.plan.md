---
type: Plan
title: "Plan 0134: A permission with alternatives"
description: "Which parts of the authorization pipeline, the generators, the schema and the client carry AnyOf, and where each requirement of spec 0134 is tested."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T15:00:00Z }
status: draft
---
# Plan 0134: A permission with alternatives

## What changes

- `Elarion.Abstractions`: `RequirePermissionAttribute.AnyOf`, the record `PermissionRequirement`, the element type of
  `AuthorizationRequirements.Permissions`, `OperationClientMetadata.AnyOfPermissions`.
- `Elarion`: `HandlerAuthorizationRequirements` reads the attribute, `ClaimsAuthorizer` decides the declared and the
  member-scoped permissions with one method.
- `Elarion.Generators`: `MemberPermissionDiscovery.ReadArguments` reads both attributes. An argument that names
  `ElarionPermissions` does not bind while the generators run, and Roslyn then drops the constructor's arguments as well, so
  every reader of `[RequirePermission]` goes through it: the catalog, the manifest, the client metadata and the client events.
  The client metadata has an eighth, optional field in the manifest.
- `Elarion.ClientEvents`: `RequirePermission(resource, verb, params anyOf)` on the topic options.
- `Elarion.Schema`, `elarion-client-generator`, `elarion-contributions`, `elarion-ui-headless`: `anyOfPermissions`.

## Where it is tested

| Requirement | Test |
|---|---|
| FR-001, FR-003, FR-004 | `ClaimsAuthorizerTests.APermissionWithAlternatives_IsSatisfiedByAnyOneOfThem_AtTheGateToo`, `PermissionAlternativesGeneratorTests.TheWayInAdmitsACallerHoldingAnyOneOfThePermissions`, `StreamHandlerRegistrationGeneratorTests`, `PermissionCeilingTests` |
| FR-002 | `ClaimsAuthorizerTests.SeveralPermissionsWithAlternatives_MustEachBeSatisfied` |
| FR-005 | `PermissionAlternativesGeneratorTests.OnlyTheDeclaredPermissionJoinsTheCatalog` |
| FR-006 | `PermissionAlternativesGeneratorTests.AnAlternativeTheGeneratorCannotRead_ReportsElauth010`, `ClientEventGeneratorTests.ATopicWhosePermissionCannotBeRead_IsABuildError` |
| FR-007 | `PermissionAlternativesGeneratorTests.RegistersTheClientMetadata…`, `OperationSchemaExporterTests.Generate_ExportsClientRequirementsReadOnlyAndTagsPerMethod` |
| FR-008 | `generate.test.ts` "carries permissions with alternatives in rpcMethodInfo", `contributions.test.ts` "permissions with alternatives" |
| FR-009 | `ClientEventGeneratorTests.ATopicTakesTheAlternativesOfItsPermission`, `ClientEventRuntimeTests` |
| FR-010 | the compiler: `AuthorizationRequirements.Permissions` holds no strings |
