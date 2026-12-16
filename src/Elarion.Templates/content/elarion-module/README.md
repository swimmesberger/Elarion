# Acme.Module

The TemplateModule module, a packaged Elarion module: it owns its data, and a host composes it by referencing its
package.

| Project | Holds | References |
|---|---|---|
| `src/Acme.Module.Contract` | every type that crosses the module's boundary: requests and responses, the required port `IOwnerDirectory`, the extension point `IItemRule` | `Elarion.Abstractions` |
| `src/Acme.Module` | the module: `[AppModule("TemplateModule")]`, its handlers, its table in the `template_module` schema and the migration stream of that schema (`Migrations/`), written for PostgreSQL | its contract, `Elarion`, `Elarion.Sql` |
| `tests/Acme.Module.Tests` | the module's reference host and its tests | the module, `Elarion.Testing.PostgreSql`, `Elarion.Testing.AspNetCore` |
<!--#if (Ui) -->
| `web` | the UI module: the marker `"elarion": { "module": "TemplateModule" }` in its `package.json`, by which an application's Vite plugin finds it, its manifest on the contribution kit bound to its generated vocabulary, its route factory `routes(parent, path?)`, and its client, generated from `rpc-schema.json` | `@swimmesberger/elarion-contributions`, `@tanstack/react-router`, `react`, `zod` |
<!--#endif -->

## What a host gives it

A host that composes the module provides what this list names, or it does not start, and says which module needs what.
The requirements test writes the list from the reference host's composition (`tests/Acme.Module.Tests/RequirementsTests.cs`):
a required port, a capability one of the module's handlers uses, such as `[Auditable]`, which needs an audit trail, or
the database the module is written for.
When the module's code changes what it needs, the test rewrites the list and fails once; commit the README.

<!-- elarion:host-requirements -->
- **IOwnerDirectory** (required port): register exactly one implementation.
- **ElarionDatabase** (written for PostgreSQL): compose it into a host on PostgreSQL.
<!-- /elarion:host-requirements -->

It also offers:

- **Extension point** `IItemRule`: any number of contributions, none included.
- **Permissions** `templateModule.addItem` and `templateModule.listItems`, named like the operations.
- **Schema** `template_module`, with its own migration history; the host's migration plan runs it. Its scripts are
  PostgreSQL's. To run on SQLite as well, move the module's SQL behind an `internal` `[RequiredPort]` in
  `src/Acme.Module`, add a module part per database (`[assembly: ModulePart("TemplateModule")]`) that implements it and
  carries that database's scripts, and declare each on the module class,
  `[ModuleDatabasePart(ElarionDatabaseKind.Sqlite, "Acme.Module.Sqlite")]`, in place of `Database`; the generators
  grant the declared parts the module's internals.
- **Routes** `POST /template-module/items` and `GET /template-module/items/{owner}`, which a web host maps with
  `app.MapElarion()`.
- **Settings**, once the module declares any (`[SettingDefinitions]`, kept `internal`): they come with the module,
  and the host calls `AddElarionSettings()`, plus `AddElarionSqlSettings()` to keep them. A host without it does not
  start, and says which module declares settings.

## The install test

`dotnet test` composes the module alone into its reference host (`tests/Acme.Module.Tests/ReferenceHost.cs`) with a
stub of every required port, migrates a fresh PostgreSQL in a container, starts the host, served in memory as a web
host, and runs the module's tests (`InstallTests`): through its handlers in a test scope that is rolled back, and over
HTTP with a client that calls as a given user (`host.CreateClient(ReferenceHost.Admin)`). `MissingPortTests` takes the
required port away and expects the host to refuse to start. `RequirementsTests` keeps the list above current. The tests
that need the database skip when no container runtime runs.

Another module's contract may be referenced; another module's implementation may not (`ELMOD018`).
<!--#if (Ui) -->

## The UI package's client

The UI package calls the module through a client generated from `web/rpc-schema.json`, the module's schema: its
operations, `"module": "TemplateModule"` and its permissions. `SchemaTests` exports it from the reference host, without a
database, and compares: a new module's first `dotnet test` writes the file; after an operation changes, the test
rewrites it and fails once. `npm run build` (or `npm run typecheck`) in `web/` then generates the client into
`web/src/generated` with `npm run gen:rpc` first: `rpc-client.ts`, `rpc-schemas.ts`, `rpc-types.ts` and
`vocabulary.ts`, whose `ModuleVocabulary` the manifest's contribution kit is bound to, so a `when` clause naming a
permission the module does not have fails to compile.

```bash
dotnet test
cd web && npm install && npm run build
```

## Packing

The UI package travels in the module's NuGet package, as static web assets: `dotnet pack` takes `web/package.json`
(with the package's version, without its scripts and development dependencies), `web/rpc-schema.json` and the built
`web/dist/`. Build `web/` first; a pack without `dist/` fails. An application references the package from its host,
and the host's build copies the UI package into the web application, which depends on the copy by path.

```bash
cd web && npm run build && cd ..
dotnet pack src/Acme.Module --configuration Release
```
<!--#endif -->
