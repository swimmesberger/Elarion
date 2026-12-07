# Acme.Module

The TemplateModule module, a packaged Elarion module: it owns its data, and a host composes it by referencing its
package.

| Project | Holds | References |
|---|---|---|
| `src/Acme.Module.Contract` | every type that crosses the module's boundary: requests and responses, the required port `IOwnerDirectory`, the extension point `IItemRule` | `Elarion.Abstractions` |
| `src/Acme.Module` | the module: `[AppModule("TemplateModule")]`, its handlers, its table in the `template_module` schema and the migration stream of that schema (`Migrations/`) | its contract, `Elarion`, `Elarion.Sql` |
| `tests/Acme.Module.Tests` | the module's reference host and its tests | the module, `Elarion.Testing.PostgreSql` |
<!--#if (Ui) -->
| `web` | the UI module: the marker `"elarion": { "module": "TemplateModule" }` in its `package.json`, by which an application's Vite plugin finds it, its manifest on the contribution kit, and its route factory `routes(parent, path?)` | `@swimmesberger/elarion-contributions`, `@tanstack/react-router`, `react` |
<!--#endif -->

## What a host gives it

- **Required port** `IOwnerDirectory`: exactly one implementation. A host without it does not start, and says which
  module requires which port.
- **Extension point** `IItemRule`: any number of contributions, none included.
- **Permissions** `templateModule.addItem` and `templateModule.listItems`, named like the operations.
- **Schema** `template_module`, with its own migration history; the host's migration plan runs it.

## The install test

`dotnet test` composes the module alone into its reference host (`tests/Acme.Module.Tests/ReferenceHost.cs`) with a
stub of every required port, migrates a fresh PostgreSQL in a container, starts the host and runs the module's tests
(`InstallTests`). `MissingPortTests` takes the required port away and expects the host to refuse to start. The tests
that need the database skip when no container runtime runs.

Another module's contract may be referenced; another module's implementation may not (`ELMOD018`).
