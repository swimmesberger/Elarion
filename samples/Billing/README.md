# Billing sample

A complete, **current-pattern** Elarion application — the compiled counterpart of the
[tutorial](../../docs/tutorial), which explains every piece of this code. It builds as part of
`Elarion.slnx` and follows the [recommended solution structure](../../docs/concepts/solution-structure.mdx):
a shared-kernel domain namespace, feature modules that own their handlers **and** schema configuration,
infrastructure for platform capabilities, and a thin host — orchestrated by **.NET Aspire** against a
real PostgreSQL database.

## Layout

| Project | Role |
| --- | --- |
| `Billing.Application` | The shared-kernel `Billing.Application.Domain` namespace (the `Client`/`Invoice` entities + enums, under no `[AppModule]`); the shared `Billing.Application.Persistence` layer — the database is application logic, so it holds each entity's `[EntityConfiguration]`, the concrete `BillingDbContext` (the framework stores — outbox, audit trail, actor snapshots — write on the SQL session and their tables come from the migration plan), whose schema is the first script of the application's migration stream, `Billing.Api/Migrations/V…__create_schema.sql`, written from the model with `dotnet run -- migration add create_schema --from-dbcontext BillingDbContext` (later changes are scripts of their own; an application that keeps EF Core migrations runs them as steps instead, as the [tutorial](../../docs/tutorial) shows); the `Core`, `Clients`, and `Invoicing` modules with their handlers, services, jobs, events, and resilience policy — including the Core module's `IAccountStanding` `[ModuleContract]` (a cross-module credit policy `Invoicing` consults before raising an invoice) and the framework **audit trail** (`[Auditable]` handlers, `Elarion.Auditing.PostgreSql`, and change capture for `[Audited]` entities from `Elarion.Auditing.EntityFrameworkCore`); the application's logging decorator; and the `[GenerateDbSets]`-annotated `BillingDbContext` (handlers inject it directly — no context interface). |
| `Billing.Infrastructure` | Intent-only mechanism adapters only: the SMTP email sender behind the module's port. The database is **not** here — it is application logic and lives in `Billing.Application.Persistence`. |
| `Billing.Api` | The ASP.NET Core host: one `builder.AddElarion(…)` that names PostgreSQL and the EF Core context and registers what the modules use (the operation wire + MCP, the scheduler/resilience/cache runtimes, the outbox, the audit trail), `app.UseElarion()` and `app.MapElarion()`, and OpenTelemetry. |
| `Billing.AppHost` | The .NET Aspire app host: provisions PostgreSQL, runs the API and the web frontend, and wires them together. |
| `Billing.Web` | A Vite + React 19 + Tailwind v4 + shadcn/ui + TanStack Query/Router frontend that calls the API through the **generated** client (`rpc-schema.json` → `src/generated/`), structured as **frontend modules** with the ADR-0032 contribution model (see below). |

Entities live in a shared-kernel **namespace** and the whole persistence layer (configuration and the
`BillingDbContext`) in a shared `Persistence` namespace (both under no `[AppModule]`), not
separate projects; the Core module publishes its credit policy as an `IAccountStanding`
`[ModuleContract]` (a genuine cross-module domain call — distinct from the framework audit trail, which
needs no contract), while `Infrastructure` holds only the intent-only SMTP adapter. See
[Solution structure](../../docs/concepts/solution-structure.mdx) for the reasoning and
for when each would graduate to its own assembly.

## What it demonstrates

- **Recommended structure** — shared-kernel entities reachable by every module without tripping
  ELMOD002, with their `[EntityConfiguration]` schema in a shared `Persistence` layer (configuration is
  part of the shared data layer, not feature-owned — the config drives the entity's `DbSet` and schema,
  and there is no separate entity marker).
- **Cross-module contracts** — `Invoicing` consults Core's `IAccountStanding` `[ModuleContract]` (a credit
  policy) before raising an invoice, rather than reaching into Core or duplicating the rule (ADR-0002).
- **Framework audit trail** — `[Auditable]` on `CreateClient`/`CreateInvoice` + `[Audited]` on the entities
  (`Elarion.Auditing.PostgreSql` on the SQL session, change capture from `Elarion.Auditing.EntityFrameworkCore`)
  records a compliance entry per invocation, committed atomically,
  denials included, with automatic field capture — no hand-rolled logging. See the
  [audit-trail concept doc](../../docs/concepts/auditing.mdx).
- **Vertical-slice modules** — `Core` (always-on foundation, publishes the credit policy), `Clients`, and `Invoicing`,
  each auto-registered and feature-gated; no hand-written `Add{Module}…()` calls.
- **The full cross-cutting machinery** — a logging decorator in the pipeline's `Outer` slot and the framework's
  transaction stage around every command (ADR-0146), with declarative request validation auto-attached from the DataAnnotations
  on request DTOs (ADR-0027 — the same constraints flow into `rpc-schema.json`, OpenAPI, and the Zod
  client), per-user caching with tag invalidation, a durable integration-event outbox, deferred-retry
  background jobs with a resilience policy, and a nightly cron.
- **Defaults from the operation's name** (ADR-0141) — `invoices.create` requires the permission
  `invoices.create`, invalidates the cache of `invoices` and names `invoices` in its audit record without an
  attribute saying so; a query's `[Cacheable]` caches under its resource. The host grants every permission
  to the `admin` role in one line inside `AddElarion`, `UseAuthorization(grants => grants.GrantAll("admin"))`.
- **Every transport from one definition** — `[Handler]` handlers map onto one shared `HandlerDispatcher`,
  with the operation wire **and** MCP as thin adapters over it (each surface chosen via the handler's `Transports` flag).
- **Real persistence** — PostgreSQL via EF Core (snake_case tables), all provisioned by Aspire. The schema is a migration script written from the EF Core model (`migration add --from-dbcontext`, the way off `EnsureCreated`), applied with the framework stores' streams by the migration plan before the host reports ready; `dotnet run -- db status` and the other database commands run against the configured database.
- **The full chain** — a C# handler becomes an operation at its own URL, an exported `rpc-schema.json`, a generated
  TypeScript client, and a typed React call, all driven by the same contract.
- **Frontend modules with the contribution model (ADR-0032)** — the review-isolation property extended to
  the web app; see the next section.

## Frontend modules

`Billing.Web/src` mirrors the backend's modular-monolith rule — *a module only touches its own code* — using the
contribution model of
[ADR-0032](../../docs/decisions/0032-frontend-contribution-model.md):

```
src/
  platform/                  # the frontend shared kernel (everything outside modules/ is shareable)
    contributions.ts         # the @swimmesberger/elarion-contributions kernel bound to the generated
                             #   capability vocabulary (typed `when` clauses)
    points.ts                # the shell's own extension points (sidebarItems)
    router.tsx, AppShell.tsx # root route + shell; the sidebar renders contributions, it hard-codes nothing
    session.ts               # fetches the ADR-0030 capability snapshot once at boot
  modules/
    clients/                 # manifest + route subtree + components/hooks; publishes the
                             #   clientRowActions extension point from its index.ts (the frontend [ModuleContract])
    invoicing/               # contributes its sidebar item AND a "new invoice" action into
                             #   clients' row-action point — a cross-module contribution via the token import
  app.tsx                    # the composition root: discovers modules/*/index.ts via import.meta.glob,
                             #   so adding a module is creating its folder — no central edits
```

The contribution machinery itself (`defineExtensionPoint`, `defineModule`, `contribute`, the `when`
evaluator, the registry, and the React `<ExtensionSlot>` bindings) is imported from
[`@swimmesberger/elarion-contributions`](../../src/elarion-contributions) — consumed here as a local
`file:` dependency, so build it once (`npm ci` in `src/elarion-contributions`, which builds via its
`prepare` script) before the web app's first build. What stays app-owned — and is meant to be copied
when starting a new app — is the vocabulary binding, the points, the shell, and the route composition.

- **Adding a module is creating its folder** — `app.tsx` discovers `modules/*/index.ts` with
  `import.meta.glob` (expanded at build time into static imports), so no central file changes. The
  tradeoff, noted in `app.tsx`: the glob-composed route tree types as `AnyRoute[]`, so `Link to` loses
  literal-union checking; a statically listed tuple is the fully-typed alternative.
- **Adding a sidebar item** touches only the owning module's `module.tsx` — the shell never changes.
- **Contributions are declarative manifests** (`defineModule` + `contribute`), filtered by `when` clauses
  (`{ module?, permission?, flag?, role? }`) against the `GET /session` snapshot and deterministically
  ordered. The `when` vocabulary is the generated literal unions, so a typo'd permission fails to compile.
- **Cross-module extension** works by importing the owning module's token from its public entry
  (`index.ts`) — Invoicing contributes a lazily-loaded dialog to the Clients table without either module
  seeing the other's internals. Module boundaries are held by convention here (imports only via
  `modules/{name}/index.ts`); workspace packages with `exports` maps enforce the same rule at scale.
- **Routes are module-owned TanStack Router subtrees** with lazy page components, so each module (and the
  contributed dialog) is its own chunk; the Invoicing route's `beforeLoad` uses the package's
  `redirectUnless` guard with the same `when` clause shape as its sidebar item, so a deep link into a
  hidden module bounces home. Hiding is UX only — every handler still enforces its
  permission (its operation's name, ADR-0141) and `[FeatureGate]` server-side.
- **A packaged UI module beside the app's own** ([ADR-0165](../../docs/decisions/0165-ui-module-discovery-and-route-factories.md)):
  `Billing.Web/module-packages/help` is the package `@billing-sample/help`, a `file:` dependency built like a published
  one (`npm run build:modules`, ESM with types). Its `package.json` carries the marker `"elarion": { "module":
  "Help" }`; the Vite plugin `elarionUiModules()` (`@swimmesberger/elarion-contributions/vite`) finds it among the
  dependencies, serves its manifest through `virtual:elarion-ui-modules`, and adds it to Tailwind's sources.
  `app.tsx` registers its pages with one typed line, `...help(rootRoute)`, the module's route factory; inside, the
  module links relative to its own routes and leaves through `ShellLink`.

The kernel's unit tests live with the package: `npm --prefix src/elarion-contributions test`.

## Run it

Requires a container runtime (Docker or Podman) for PostgreSQL and Node.js for the frontend. Install the
web dependencies once, then run the Aspire app host — it provisions the database, creates the schema,
starts the API and the Vite dev server (injecting the API's https URL as `VITE_API_URL`), and opens the Aspire
dashboard with traces and metrics:

```bash
dotnet dev-certs https --trust                   # once per machine: the API serves https://localhost
npm ci --prefix src/elarion-contributions        # builds the contribution package the web app links
npm install --prefix samples/Billing/Billing.Web
dotnet run --project samples/Billing/Billing.AppHost
```

The API's launch profile serves `https://localhost:7100`, where Kestrel speaks HTTP/2, and `http://localhost:5000`.
The dashboard lists the **api** and **web** resources with their URLs. In Development the host stamps a
`dev-user` principal so the endpoints are callable without an external identity provider. Open the web
URL to use the UI, or call an operation directly at its own URL (substitute the API URL the dashboard shows):

```bash
curl -s https://localhost:7100/rpc/clients.create \
  -H 'content-type: application/json' \
  -d '{"name":"Acme Inc.","email":"billing@acme.test"}'

# A query is served under QUERY as well as POST
curl -s -X QUERY https://localhost:7100/rpc/clients.list \
  -H 'content-type: application/json' -d '{}'
```

A success returns `200` with `{ "id": "…", "number": "C-000001" }`; a duplicate email returns `409` with a problem
details body whose `code` is the conflict's code. The MCP server is live at `/mcp`, exposing `clients.create`,
`invoices.create`, and the rest as tools.

## Regenerating the contract

`rpc-schema.json` and the TypeScript client under `Billing.Web/src/generated/` are committed. Regenerate them
when a handler's request/response shape changes:

```bash
# 1. Re-export the schema from the built host
dotnet build samples/Billing/Billing.Api
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Billing/Billing.Api/bin/Debug/net11.0/Billing.Api.dll \
  --output samples/Billing/rpc-schema.json

# 2. Regenerate the typed client
npm --prefix samples/Billing/Billing.Web run gen:rpc
```

> The tutorial wires this as a build-time step (`Elarion.AspNetCore.SchemaGeneration` on the host); the
> sample commits the generated artifacts and regenerates on demand to keep the solution build fast and
> Docker-free. See [Build the frontend](../../docs/tutorial/frontend.mdx).
