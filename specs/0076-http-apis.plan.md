---
type: Plan
title: "Plan 0076: HTTP APIs, named sets of endpoints the host maps"
description: "How spec 0076 is built: [HttpApi] in Elarion.Abstractions, carried in the manifest by endpoint and module, a mapping method per HTTP API in the generated bootstrapper, MapElarionHttpApi and its start check in Elarion.AspNetCore, and one OpenAPI document per HTTP API."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-18T03:00:00Z }
status: draft
---
# Plan 0076: HTTP APIs, named sets of endpoints the host maps

How [spec 0076](0076-http-apis.md) is built. The decision is
[ADR-0233](../docs/decisions/0233-an-http-api-is-a-named-set-of-endpoints-the-host-maps.md).

## Contract (`Elarion.Abstractions`)

`HttpApiAttribute(string name)`, on a class, not inherited, at most one (FR-003 is the compiler's `CS0579`).

## Generator

- `HttpEndpointEmission.Model.HttpApi`: the handler's own `[HttpApi]`; `ElarionManifest.Module.HttpApi` and
  `ModuleEntry.HttpApi`: the module class's. Both are appended manifest fields, so a manifest written before decodes
  with no HTTP API.
- The composition resolves each endpoint's HTTP API as the handler's, else its module's (FR-001, FR-002), before it
  reports duplicate routes, which are now duplicates within one HTTP API: two versions may share a route template.
- `Map{Module}Http(app)` maps the module's routes of no HTTP API; `MapElarionEndpoints` calls it only for those
  (FR-006). `Map{Module}HttpApi(app, api)` maps the module's routes of the named HTTP API.
- `MapElarionHttpApi(endpoints, configuration, api)` maps, for each module with routes in that HTTP API, inside the
  module's switch, its routes onto the group its `ConfigureEndpointGroup` hooks return for the API's group (FR-007);
  a module's own `MapEndpoints` stays with `MapElarion`.
- The composition registers `ElarionHttpApiMap` with the declared names and that method, before the packages'
  defaults, when an HTTP API is declared.
- `ElarionHttpApiAnalyzer` (FR-004): ELHTTP009 for a name with another character than a letter, a digit, `-`, `_` or
  `.`; ELHTTP010 for `[HttpApi]` on a class that is neither an `[AppModule]` nor an `[HttpEndpoint]` handler.

## Runtime (`Elarion.AspNetCore`)

- `ElarionHttpApiMap`: the declared names, the generated mapping, and the names the host mapped.
- `app.MapElarionHttpApi(name, prefix)`: refuses an undeclared name (FR-009) and a second call for one name, maps the
  routes into `MapGroup(prefix)` with the API's name as the ApiExplorer group name, and returns the group (FR-005).
  The group name is the ASP.NET metadata `WithGroupName` writes, which the base package already writes like tags and
  names; it is not the OpenAPI package.
- The start check of the package's defaults refuses a host that serves HTTP and left a declared HTTP API unmapped,
  naming it and `MapElarionHttpApi` (FR-009). A module switched off by configuration still has its HTTP API mapped:
  the call maps nothing of it, as `MapElarion` maps nothing of it.
- Authorization (FR-008) is unchanged: the generated route invokes the handler pipeline as before.

## OpenAPI (`Elarion.AspNetCore.OpenApi`)

`OpenApiPackageDefaults` reads the registered `ElarionHttpApiMap` and adds one document per declared HTTP API, named
after it, whose `ShouldInclude` keeps the routes of that group name only (FR-010), with the host's `UseOpenApi`
configuration applied after (it can tell the documents apart by `OpenApiOptions.DocumentName`). The default document
keeps Microsoft's `ShouldInclude`, which leaves out a route of another group name (FR-011). A name equal to the default
document's name, compared as Microsoft compares document names, fails the registration (FR-012).

## Tests

- `Generators/HttpApiGeneratorTests`: the emitted mapping for a module's and a handler's HTTP API, a handler's
  overriding its module's, a referenced assembly's (manifest), and duplicate routes across HTTP APIs; the analyzer.
- `AspNetCore/HttpApiTests`, through `CompiledWebApplication`: each acceptance scenario of the spec against a running
  host, the documents and the exported schema (FR-013).
