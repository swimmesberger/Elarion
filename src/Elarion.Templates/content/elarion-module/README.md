# Acme.Module

The TemplateModule module, a packaged Elarion module: it owns its data, and a host composes it by referencing its
package.

| Project | Holds | References |
|---|---|---|
| `src/Acme.Module.Contract` | every type that crosses the module's boundary: requests and responses, the required port `IOwnerDirectory`, the extension point `IItemRule` | `Elarion.Abstractions` |
| `src/Acme.Module` | the module: `[AppModule("TemplateModule")]`, its handlers, its table in the `template_module` schema and the migration stream of that schema (`Migrations/`) | its contract, `Elarion`, `Elarion.Sql` |
| `tests/Acme.Module.Tests` | the module's reference host and its tests | the module, `Elarion.Testing.PostgreSql` |
<!--#if (Ui) -->
| `web` | the UI module: the marker `"elarion": { "module": "TemplateModule" }` in its `package.json`, by which an application's Vite plugin finds it, its manifest on the contribution kit bound to its generated vocabulary, its route factory `routes(parent, path?)`, and its client, generated from `rpc-schema.json` | `@swimmesberger/elarion-contributions`, `@tanstack/react-router`, `react`, `zod` |
<!--#endif -->

## What a host gives it

- **Required port** `IOwnerDirectory`: exactly one implementation. A host without it does not start, and says which
  module requires which port.
- **Extension point** `IItemRule`: any number of contributions, none included.
- **Permissions** `templateModule.addItem` and `templateModule.listItems`, named like the operations.
- **Schema** `template_module`, with its own migration history; the host's migration plan runs it.
- **Settings**, once the module declares any (`[SettingDefinitions]`, kept `internal`): they come with the module,
  and the host calls `AddElarionSettings()`, plus `AddElarionSqlSettings()` to keep them. A host without it does not
  start, and says which module declares settings.

## The install test

`dotnet test` composes the module alone into its reference host (`tests/Acme.Module.Tests/ReferenceHost.cs`) with a
stub of every required port, migrates a fresh PostgreSQL in a container, starts the host and runs the module's tests
(`InstallTests`). `MissingPortTests` takes the required port away and expects the host to refuse to start. The tests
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
<!--#endif -->
