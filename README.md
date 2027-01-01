<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="https://raw.githubusercontent.com/swimmesberger/Elarion/main/docs/public/brand/elarion-banner-transparent-dark.svg">
  <source media="(prefers-color-scheme: light)" srcset="https://raw.githubusercontent.com/swimmesberger/Elarion/main/docs/public/brand/elarion-banner-transparent-light.svg">
  <img src="https://raw.githubusercontent.com/swimmesberger/Elarion/main/docs/public/brand/elarion-banner-transparent-light.svg" width="640" alt="Elarion — Application framework for .NET">
</picture>

**Module-based handler pipelines, compile-time registration, one URL per operation, MCP tools for AI agents, and durable
jobs.**

Declare intent next to your code; let source generators do the wiring. No runtime reflection scanning.

**AI-native by design:** the same operations that power your API are exposed to AI agents
as [MCP](https://modelcontextprotocol.io) tools — generated from your code at compile time, with no separate tool
definitions or duplicated schemas.

[![CI](https://github.com/swimmesberger/Elarion/actions/workflows/ci.yml/badge.svg)](https://github.com/swimmesberger/Elarion/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Elarion.svg?logo=nuget&label=NuGet)](https://www.nuget.org/packages/Elarion)
[![npm](https://img.shields.io/npm/v/%40swimmesberger%2Felarion-client-generator.svg?logo=npm&label=npm)](https://www.npmjs.com/package/@swimmesberger/elarion-client-generator)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](https://github.com/swimmesberger/Elarion/blob/main/LICENSE)

</div>

---

Elarion's central idea is simple: **your application assemblies define modules and handlers; your
host assembly only wires infrastructure, transport, and deployment.** Everything that can be
discovered from your code — handlers, services, jobs and schedules, RPC methods, validation metadata, row
mappers — is emitted by source generators at compile time instead of scanned by reflection at
startup.

```csharp
[Operation("clients.get")]
public sealed class GetClient(ISqlSession db)
    : IHandler<GetClient.Query, Result<GetClient.Response>> {
    public sealed record Query(Guid Id);
    public sealed record Response(Guid Id, string Name);

    public async ValueTask<Result<Response>> HandleAsync(Query query, CancellationToken ct) {
        var client = await db.FindAsync(Client.ByKey(query.Id), ct);

        return client is null
            ? AppError.NotFound($"Client {query.Id} was not found.")
            : new Response(client.Id, client.Name);
    }
}
```

That one class is a use case, a registered service, an operation at its own URL (`POST /rpc/clients.get`), an **MCP tool for AI agents**,
and (optionally) a schema-exported TypeScript contract — with **no entry added to any `Program.cs`
registration list.** The operation name is optional: `[Operation]` alone infers `{module}.{operation}` by
convention (here `clients.getClient`), while an explicit name is recommended for stable public/wire contracts.

## Why Elarion

- **Compile-time, not reflection** — handlers, services, modules, RPC maps, validation metadata, jobs and
  schedules become ordinary DI code. Startup is deterministic and AOT-friendly; missing wiring
  is a build error, not a runtime surprise.
- **Modules own their surface** — a module is a namespace plus an `[AppModule]` marker. Add a handler
  under it and the module publishes it automatically.
- **Transport-neutral results** — handlers return `Result<T>` with a transport-agnostic `AppError`;
  the host maps failures to HTTP problem details, MCP, or anything else. An unexpected exception gets one configurable answer
  on every transport, with a support reference in its own field.
- **One bus, many surfaces** — every operation maps onto a single transport-neutral `OperationDispatcher`
  (`Elarion.Abstractions.Dispatch`); the operation wire and MCP are thin **adapters** over that one bus, each serving
  only the operations flagged for it. Define an operation once and choose its surfaces with the `Transports`
  flag. A handler without `[Operation]` is no way in: only the application sends it, from a job, an event delivery
  or another handler.
- **End-to-end operations** — mark a handler with `[Operation]`, serve it at its own URL, export a schema at build
  time, and generate a typed TypeScript + Zod client. The schema carries each method's requirements, so the UI gates an
  action with `canCall(rpcMethodInfo[method], capabilities)` instead of repeating its permissions.
- **Validation that reaches the contract** — DataAnnotations on the request DTO are enforced by a
  generated pipeline decorator under every transport **and** exported to the operation schema, OpenAPI,
  MCP tool schemas, and the Zod client (which pre-validates requests). One declaration, four surfaces;
  business rules stay in the handler, inside the transaction (ADR-0027).
- **AI-native, no extra code** — expose the same `[Operation]` handlers to AI agents as an
  [MCP](https://modelcontextprotocol.io) server. MCP is an adapter over the shared `OperationDispatcher`, so a
  tool is just an operation whose transports include `OperationTransports.Mcp`. Tool names, descriptions, and input
  schemas are generated from your handlers and `[Description]` attributes at compile time — no separate tool layer,
  no duplicated schemas, no runtime reflection. Choose an operation's transports with
  `[Operation(Transports = …)]` (the operation wire, MCP, or both) and rename a tool with `[McpTool]`.
- **Agents inside the application** — an [agent](https://elarion.wimmesberger.dev/docs/capabilities/agents) calls the application's
  operations with the rights of the signed-in user and asks before a command runs. An
  [independent agent](https://elarion.wimmesberger.dev/docs/capabilities/independent-agents) is a service account with instructions:
  an administrator sets it up while the application runs, and it acts when something happens or its time comes.
- **Feature flags & variants** — every flag is declared once with exactly one owner (a resolver class or
  the host's backend) and checked at compile time; gate any handler with `[FeatureGate]`; a generated decorator
  evaluates the flag before the handler runs and a closed gate returns **404 Not Found**, so a
  disabled feature is indistinguishable from one that doesn't exist (the name is never leaked).
  `[FeatureVariant]` swaps a `[Service]` implementation per user behind a flag. Both work identically
  on the operation wire, MCP, and HTTP, against any [OpenFeature](https://openfeature.dev) provider.
- **Exactly-once command handlers** — mark a handler `[Idempotent]` and the idempotency key commits
  atomically with the business writes, a retried request replays the stored result, a concurrent
  duplicate returns **409**, and there is no distributed lock.
- **Durable jobs and schedules** — a command handler that runs later, stored in the application's own database,
  retried and taken over after a crash; a schedule starts it by the clock once across all nodes, and a node timer
  repeats a method in every process.
- **Observable by default** — handlers, scheduling, caching, and resilience emit
  OpenTelemetry-compatible traces and metrics through `System.Diagnostics`, with no SDK dependency
  forced on you, and every handler span and log scope is enriched with the calling user across all
  transports (extensible via `IHandlerContextEnricher`).

## Install

```xml
<!-- Application library — the source generator ships inside the Elarion package -->
<ItemGroup>
  <PackageReference Include="Elarion" Version="0.6.0" />
</ItemGroup>
```

Referencing the package turns the generators on; there is no attribute to add. The host composes everything in one
call:

```csharp
builder.AddElarion(elarion => elarion.UsePostgreSql(builder.Configuration.GetConnectionString("app")));

var app = builder.Build();
app.UseElarion();     // the current user, after authentication
app.MapElarion();     // every Elarion route
```

The [Quickstart](https://elarion.wimmesberger.dev/docs/getting-started/quickstart/) builds a module, a handler, and a
working operation end to end.

## Package families

The README shows the shape of the framework; the
[canonical package reference](https://elarion.wimmesberger.dev/docs/reference/packages/) lists every
public package, grouped by capability, with the reason to add each one.

| Family                      | Start with                                         | Add when needed                                                                                                     |
|-----------------------------|----------------------------------------------------|---------------------------------------------------------------------------------------------------------------------|
| Application model           | `Elarion`                                          | `Validation`, `Resilience`, and feature-flag providers                                                              |
| Hosting and transports      | `Elarion.AspNetCore`                               | OpenAPI, MCP, schema generation, Identity, `Elarion.Grpc` for unary/server-streaming mapping, or a custom transport |
| Tenants                     | `Elarion.Tenancy`                                  | A database or a file per tenant, for the rare application that serves several tenants from one instance              |
| Data access                 | `Elarion.Sql`                                      | PostgreSQL or SQLite access with generated row mappers, and the migration plan (SQL + code steps)                  |
| An application on EF Core   | `Elarion.EntityFrameworkCore`                      | An adapter with a closed list of features: its context joins the SQL session while it [moves off EF Core](https://elarion.wimmesberger.dev/docs/capabilities/moving-from-ef-core/) |
| Events and live clients     | `Elarion.Queues`, `Elarion.Journals`, `Elarion.Jobs`, `Elarion.Messaging.Journals`, `Elarion.ClientEvents`, `Elarion.ClientCommands` | SSE transport; `Elarion.WebPush` to notify users whose app is closed; `Elarion.Mail`; `Elarion.Webhooks` and `Elarion.WebhookReceivers.AspNetCore` |
| Live state and device links | `Elarion.Actors`, `Elarion.Connections`            | WebSocket/TCP adapters, simulation, and device identity                                                             |
| Blob storage                | `Elarion.Blobs`                                    | PostgreSQL or Azure storage plus direct HTTP or tus upload transports                                               |
| PDF documents               | `Elarion.Typst`                                    | Typst templates rendered by a pinned CLI the build bundles into each executable                                    |
| Spreadsheets                | `Elarion.Spreadsheets`                             | `.xlsx` exports and templates, and imports with every row and located problem, from generated record mappings      |
| Calendars                   | `Elarion.Calendars`                                | `.ics` imports with every item and located problem, recurrence expansion, time zones, and deterministic feeds      |
| Contacts                    | `Elarion.Contacts`                                 | `.vcf` imports of any vCard version with every contact and located error, and vCard 3.0 or 4.0 exports             |
| Web UI in the executable    | `Elarion.AspNetCore.WebUi`                         | The built web application inside the host's Native AOT executable: compressed at build time, one file to deploy     |
| Runtime settings            | `Elarion.Settings`                                 | Database persistence on PostgreSQL or SQLite, configuration reload, and PostgreSQL cross-node notifications         |
| Testing                     | `Elarion.Testing`, `.PostgreSql`                   | A migrated database per test worker, the host started on it, a clean state per test, and a command sent many times at once |
| Frontend tooling            | `@swimmesberger/elarion-client-generator`  | Typed frontend contributions and framework bindings; `@swimmesberger/elarion-pwa` to install as an app, `@swimmesberger/elarion-webpush` for browser push |

Package names follow capability boundaries: neutral contracts and runtimes do not pull provider or host
dependencies; `.PostgreSql`, `.EntityFrameworkCore`, `.AspNetCore`, and other suffixes make those choices
explicit. Reference `Elarion` directly in every assembly that declares modules or handlers: its bundled
generator also runs where the package arrives through another reference, and the direct reference states the
dependency where it is used.

<details>
<summary>Where did the old package table go?</summary>

It was a second, shorter copy of the package reference and regularly lagged behind new features. The
grouped documentation page is now the one maintained inventory; this overview stays intentionally small.

</details>

## Documentation

Full guides live at [elarion.wimmesberger.dev](https://elarion.wimmesberger.dev/docs/) and in
[`docs/`](https://github.com/swimmesberger/Elarion/tree/main/docs):

- **[Introduction](https://elarion.wimmesberger.dev/docs/)** ·
  **[Why Elarion](https://elarion.wimmesberger.dev/docs/why-elarion/)** ·
  **[Installation](https://elarion.wimmesberger.dev/docs/getting-started/installation/)** ·
  **[Quickstart](https://elarion.wimmesberger.dev/docs/getting-started/quickstart/)**
- **Concepts** — [source generation](https://elarion.wimmesberger.dev/docs/concepts/source-generation/), [handlers](https://elarion.wimmesberger.dev/docs/concepts/handlers/), [results & errors](https://elarion.wimmesberger.dev/docs/concepts/results-and-errors/), [modules](https://elarion.wimmesberger.dev/docs/concepts/modules/), [services](https://elarion.wimmesberger.dev/docs/concepts/services/), [validation](https://elarion.wimmesberger.dev/docs/concepts/validation/), [pipelines](https://elarion.wimmesberger.dev/docs/concepts/decorator-pipelines/), [cross-module communication](https://elarion.wimmesberger.dev/docs/concepts/cross-module-communication/)
- **Capabilities** — [hosting](https://elarion.wimmesberger.dev/docs/capabilities/hosting/), [HTTP endpoints](https://elarion.wimmesberger.dev/docs/capabilities/transports/http-endpoints/), [operation wire](https://elarion.wimmesberger.dev/docs/capabilities/transports/operations/), [gRPC](https://elarion.wimmesberger.dev/docs/capabilities/transports/grpc/), [MCP server](https://elarion.wimmesberger.dev/docs/capabilities/transports/mcp/), [authorization](https://elarion.wimmesberger.dev/docs/concepts/authorization/), [feature flags](https://elarion.wimmesberger.dev/docs/capabilities/feature-flags/), [identity](https://elarion.wimmesberger.dev/docs/capabilities/identity/), [schedules and node timers](https://elarion.wimmesberger.dev/docs/capabilities/schedules-and-timers/), [resilience](https://elarion.wimmesberger.dev/docs/capabilities/resilience/), [events & messaging](https://elarion.wimmesberger.dev/docs/capabilities/events/), [EF Core](https://elarion.wimmesberger.dev/docs/capabilities/entity-framework/), [bulk operations](https://elarion.wimmesberger.dev/docs/capabilities/bulk-operations/), [caching](https://elarion.wimmesberger.dev/docs/capabilities/caching/), [current user](https://elarion.wimmesberger.dev/docs/capabilities/current-user/), [blob storage](https://elarion.wimmesberger.dev/docs/capabilities/blob-storage/), [telemetry](https://elarion.wimmesberger.dev/docs/capabilities/telemetry/)
- **Reference** — [packages](https://elarion.wimmesberger.dev/docs/reference/packages/), [configuration](https://elarion.wimmesberger.dev/docs/reference/configuration/), [troubleshooting](https://elarion.wimmesberger.dev/docs/reference/troubleshooting/)

## Requirements

- .NET 11 SDK or later; packages target `net11.0`
- ASP.NET Core for the HTTP transports (the operation wire, `[HttpEndpoint]`, MCP)
- Node.js 20.11+ for the TypeScript client generator and frontend contributions packages

## Contributing

Issues and pull requests are welcome.
See [CONTRIBUTING.md](https://github.com/swimmesberger/Elarion/blob/main/CONTRIBUTING.md) for the development
workflow, validation commands, architecture boundaries, and the publishing process. By participating
you agree to the [Code of Conduct](https://github.com/swimmesberger/Elarion/blob/main/CODE_OF_CONDUCT.md).

## Security

Please report vulnerabilities privately — see
the [security policy](https://github.com/swimmesberger/Elarion/blob/main/SECURITY.md).

## License

Elarion is licensed under the [Apache License 2.0](https://github.com/swimmesberger/Elarion/blob/main/LICENSE).
