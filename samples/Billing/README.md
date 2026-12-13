# Billing sample

A complete, **current-pattern** Elarion application — the compiled counterpart of the
[tutorial](../../docs/tutorial), which explains every piece of this code. It builds as part of
`Elarion.slnx` and follows the [recommended solution structure](../../docs/concepts/solution-structure.mdx):
a shared-kernel domain namespace, feature modules that own their handlers **and** schema configuration,
infrastructure for platform capabilities, and a thin host — orchestrated by **.NET Aspire** against a
real PostgreSQL database.

It is also the **template a new application starts from**: backend and frontend together, on the full module system. It
composes a packaged module the way a module suite supplies one, a backend package and a UI package
(`suite/time-tracking`), and its web app is built on Elarion's UI packages with its own shell, theme, labels and locale.
[Start a new application from this sample](#start-a-new-application-from-this-sample) says what to copy, what to rename
and how to regenerate.

## Layout

| Project | Role |
| --- | --- |
| `Billing.Application` | The shared-kernel `Billing.Application.Domain` namespace (the `Client`/`Invoice` SQL records + enums, under no `[AppModule]`), whose mappers and key statements the SQL generator writes; the application's migration stream in `Billing.Application/Migrations` — the database is application logic, so its schema lives here as scripts (the first, `V…__create_schema.sql`, was written from the EF Core model the sample used before; later changes are scripts of their own), and the build checks the records and statements against the schema snapshot `Billing.Api/elarion-sql-schema.json`; the `Core`, `Clients`, and `Invoicing` modules with their handlers, services, jobs, events, and resilience policy — including the Core module's `IAccountStanding` `[ModuleContract]` (a cross-module credit policy `Invoicing` consults before raising an invoice) and the framework **audit trail** (`[Auditable]` handlers, `Elarion.Auditing.PostgreSql`); and the application's logging decorator. Handlers inject the SQL session (`ISqlSession`) directly — no repository. |
| `Billing.Infrastructure` | Intent-only mechanism adapters only: the SMTP email sender behind the module's port. The database is **not** here — it is application logic and lives in `Billing.Application`. |
| `Billing.Api` | The ASP.NET Core host: one `builder.AddElarion(…)` that names PostgreSQL and registers what the modules use (the operation wire + MCP, the scheduler/resilience/cache runtimes, the outbox, the audit trail), the migration plan over the application's scripts, `app.UseElarion()` and `app.MapElarion()`, and OpenTelemetry. |
| `Billing.AppHost` | The .NET Aspire app host: provisions PostgreSQL, runs the API and the web frontend, and wires them together. |
| `Billing.Tests` | Tests against a real PostgreSQL (Testcontainers): the host itself, composed through `WebApplicationFactory<Program>`, including the adoption of the packaged module (`TimeTrackingAdoptionTests`). |
| `suite/time-tracking` | The packaged module **TimeTracking**, standing in for a module suite's repository: the contract and implementation projects, their install tests, the module-only `rpc-schema.json`, and the UI package `@acme/time-tracking`. It names no application. See [its README](suite/time-tracking/README.md). |
| `Billing.Web` | A Vite + React 19 + Tailwind v4 + shadcn/ui + TanStack Query/Router frontend that calls the API through the **generated** client (`rpc-schema.json` → `src/generated/`), structured as **frontend modules** with the ADR-0032 contribution model (see below). |

The SQL records live in a shared-kernel **namespace** (under no `[AppModule]`) and the schema scripts beside them, not
in separate projects; the Core module publishes its credit policy as an `IAccountStanding`
`[ModuleContract]` (a genuine cross-module domain call — distinct from the framework audit trail, which
needs no contract), while `Infrastructure` holds only the intent-only SMTP adapter. See
[Solution structure](../../docs/concepts/solution-structure.mdx) for the reasoning and
for when each would graduate to its own assembly.

## What it demonstrates

- **Recommended structure** — shared-kernel SQL records reachable by every module without tripping
  ELMOD002, with the schema as migration scripts in the same project (the database is part of the shared data
  layer, not feature-owned).
- **Cross-module contracts** — `Invoicing` consults Core's `IAccountStanding` `[ModuleContract]` (a credit
  policy) before raising an invoice, rather than reaching into Core or duplicating the rule (ADR-0002).
- **Framework audit trail** — `[Auditable]` on `CreateClient`/`CreateInvoice` (`Elarion.Auditing.PostgreSql` on
  the SQL session) records a compliance entry per invocation, committed atomically, denials included — no
  hand-rolled logging. See the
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
- **Real persistence on the SQL tier** — PostgreSQL, provisioned by Aspire, through `[SqlRecord]` SQL records and the
  SQL session: key statements (`FindAsync`, `UpdateAsync` of single columns, `UpdateManyAsync`), SQL with
  interpolated parameters, and a unique index answered as the declared error `ClientEmailTaken` (`[SqlUnique]`)
  instead of a check before the insert. The overdue job opens a unit of work of its own, so the status change and
  its `InvoiceOverdue` events commit together. The schema is migration scripts, applied with the framework stores'
  streams by the migration plan before the host reports ready; `dotnet run -- db status`, `db snapshot` and the other
  database commands run against the configured database. An application that keeps EF Core instead registers its
  context with `UseDbContext<TContext>(…)` on the same session; see the
  [Entity Framework Core](../../docs/capabilities/entity-framework.mdx) page.
- **The full chain** — a C# handler becomes an operation at its own URL, an exported `rpc-schema.json`, a generated
  TypeScript client, and a typed React call, all driven by the same contract.
- **A packaged module, adopted** — see [The packaged module](#the-packaged-module).
- **Frontend modules with the contribution model (ADR-0032)** — the review-isolation property extended to
  the web app; see [Frontend modules](#frontend-modules).
- **One design system, the app's own look** — every page uses Elarion's UI packages (`DataTable`, `CommandForm`,
  `ComboboxField`, `DateField`, `DurationField`, `Sheet`), and `src/index.css` gives the design tokens this app's values,
  light and dark, by shadcn/ui's names; see [The web app's shell, theme and labels](#the-web-apps-shell-theme-and-labels).

## The packaged module

`suite/time-tracking` is a reusable time-tracking module: a person books a day, a duration and a note against a
**booking target**, optionally on a task. The module does not know what a target is; the application says so through
the module's `[RequiredPort]` `IBookingTargets`. Billing adopts it like any suite module:

- **Backend, by reference alone** — `Billing.Api` references `Acme.TimeTracking`; the generated composition registers
  its handlers, its migration stream (schema `time_tracking`) and its operations. `TimeTracking` joins the switchable
  modules in `ElarionAssembly.cs`.
- **The port, in the module that owns the targets** — Clients implements `IBookingTargets`
  (`Modules/Clients/Services/ClientBookingTargets.cs`): a target is one of the caller's clients, searched with the same
  declared query `clients.list` uses. Without it the host refuses to start.
- **Its event, consumed by the module that cares** — every booking publishes `TimeBooked` through the outbox.
  Invoicing consumes it (`Modules/Invoicing/Events/BookedTimeConsumer.cs`) into its own `booked_time` table, and
  `invoices.unbilledTime` answers a client's unbilled minutes, which the invoice form shows. Creating an invoice bills
  them: it marks the client's unbilled rows with the invoice, in the same unit of work (`BookedTime.BillAsync`). Invoicing
  reads its own table, never the module's.
- **The UI package, by dependency** — `Billing.Web` depends on `@acme/time-tracking`; the Vite plugin finds it by its
  marker and adds its "Time" navigation item; `app.tsx` mounts its pages with one line, `...timeTracking(rootRoute)`,
  and the item follows wherever that line mounts them (`main.tsx` hands `moduleMounts(router)` to the registry,
  [ADR-0201](../../docs/decisions/0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md)).
  The Clients module offers the package's `BookTimeSheet` on a client's row, shown only while TimeTracking is on and
  the caller may book.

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
`file:` dependency within the repository's npm workspace, so build it once (`npm ci` and `npm run build` at the
repository root, see [Run it](#run-it)) before the web app's first build. What stays app-owned — and is meant to be copied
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
  module links relative to its own routes and leaves through `ShellLink`. Its navigation item's target is `~/`, the
  module's own routes, which the registry resolves against where `app.tsx` mounted them.

The kernel's unit tests live with the package: `npm test --workspace src/elarion-contributions`, at the repository root.

## The web app's shell, theme and labels

- **The shell** — `src/platform/ShellRoot.tsx` implements the shell contract with `ShellProvider`: navigation through
  this app's router, notifications through its toaster (`sonner`), confirmations through the UI package's dialog, the
  labels, and the transport (`rpcUrl`). Module pages, the packaged module's included, ask the shell; none imports the
  router, the toaster or the API's URL.
- **The theme** — `src/index.css` imports `@swimmesberger/elarion-ui/theme.css` and sets this app's values for the
  tokens, in `:root` and `.dark`; `main.tsx` follows the system's preference. A new application changes its look there
  and nowhere else, never by overriding a component's classes.
- **The labels and the locale** — `src/platform/labels.ts` creates the labels with this app's locale (`en-GB`) and time
  zone (`Europe/Vienna`), merges the packaged module's `labels`, and overrides two of them: here time is booked on a
  "Client". Dates, numbers and durations in every component follow the locale.

## Run it

Requires a container runtime (Docker or Podman) for PostgreSQL and Node.js for the frontend. Install and build the
web dependencies once, then run the Aspire app host — it provisions the database, creates the schema,
starts the API and the Vite dev server (injecting the API's https URL as `VITE_API_URL`), and opens the Aspire
dashboard with traces and metrics:

```bash
dotnet dev-certs https --trust                   # once per machine: the API serves https://localhost
npm ci                                           # at the repository root: the npm workspace
npm run build                                    # the UI packages the web app links, then the web app
dotnet run --project samples/Billing/Billing.AppHost
```

`Billing.Web`, its help package and the TimeTracking UI package are members of the repository's npm workspace, with
Elarion's npm packages: one install at the root, one `package-lock.json`, and one copy of React, the router, TanStack
Query, Zod and their types for all of them
([ADR-0199](../../docs/decisions/0199-the-repository-s-npm-packages-and-samples-share-one-npm-workspace.md)). An
application outside this repository installs the published packages and gets one copy the same way.

The web app's `dev` and `build` scripts build both UI module packages first (`npm run build:modules`). The tests need a
container runtime as well:

```bash
dotnet test --project samples/Billing/Billing.Tests
dotnet test --project samples/Billing/suite/time-tracking/tests/Acme.TimeTracking.Tests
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

`rpc-schema.json`, the TypeScript client under `Billing.Web/src/generated/`, the packaged module's
`suite/time-tracking/rpc-schema.json` and its client under `suite/time-tracking/web/src/generated/` are committed.
Regenerate them when a handler's request/response shape changes:

```bash
# 1. Re-export the schemas from the built host: the whole application's, and the packaged module's alone
dotnet build samples/Billing/Billing.Api
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Billing/Billing.Api/bin/Debug/net11.0/Billing.Api.dll \
  --output samples/Billing/rpc-schema.json
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Billing/Billing.Api/bin/Debug/net11.0/Billing.Api.dll \
  --output samples/Billing/suite/time-tracking/rpc-schema.json --module TimeTracking

# 2. Regenerate the typed clients
npm --prefix samples/Billing/Billing.Web run gen:rpc
npm --prefix samples/Billing/suite/time-tracking/web run gen:rpc
```

A migration script changes the schema the build checks the SQL records and statements against. Write the new snapshot
from a scratch database on any PostgreSQL server (the command migrates a database of its own and drops it):

```bash
cd samples/Billing/Billing.Api
ConnectionStrings__billing="Host=localhost;Username=postgres;Password=…;Database=billing" \
  dotnet run -p:ElarionSqlSnapshotBuild=true -- db snapshot
```

> The tutorial wires this as a build-time step (`Elarion.AspNetCore.SchemaGeneration` on the host); the
> sample commits the generated artifacts and regenerates on demand to keep the solution build fast and
> Docker-free. See [Build the frontend](../../docs/tutorial/frontend.mdx).

## Start a new application from this sample

The sample is meant to be copied. Its pieces are the ones every Elarion application has: modules with handlers on the
SQL tier, migrations and the schema snapshot, events and contracts between modules, a packaged module, a web app on
Elarion's UI packages, the generated client, the Aspire app host, and authentication with a dev principal.

1. **Copy** `samples/Billing` into a repository of its own, without `bin/`, `obj/`, `node_modules/`, `dist/` and the
   folders under `generated/`. Replace the `../../src/…` project references and `file:` dependencies with the NuGet
   packages `Elarion.*` and the npm packages `@swimmesberger/elarion-*`; [Packages](../../docs/reference/packages.mdx)
   says which each project needs.
2. **Rename**:

   | What | Where | Becomes |
   | --- | --- | --- |
   | `Billing.*` projects, folders and namespaces, and `Projects.Billing_Api` | every project, `Billing.AppHost/AppHost.cs` | your application's name |
   | the connection string and database `billing` | `Billing.AppHost/AppHost.cs`, `Billing.Api/Program.cs`, `Billing.Tests/BillingHost.cs` | your database's name |
   | the label namespace `billing.*` | `Billing.Web/src/platform/labels.ts`, the module manifests | your application's |
   | `billing-web`, `@billing-sample/help` | `Billing.Web/package.json`, `module-packages/help` | your package names |
   | the title "Billing" | `Billing.Web/src/platform/AppShell.tsx`, `index.html` | your application's |

3. **Replace the domain**: the Clients and Invoicing modules, their records in `Billing.Application/Domain`, their
   pages under `Billing.Web/src/modules`, and the scripts in `Billing.Application/Migrations` are the example's. Keep
   the shapes (a module per folder, a handler per operation, a script per schema change) and write your own; start the
   migration stream with one `V…__create_schema.sql`. Keep or drop the Core module's `IAccountStanding` contract as an
   example of a call between modules.
4. **Choose your packaged modules**. To keep TimeTracking, implement `IBookingTargets` on whatever your time is booked
   on and keep the consumer if a module of yours reacts to `TimeBooked`; in a real application, reference the suite's
   published packages instead of `suite/`. To drop it, remove the `Acme.TimeTracking` reference from the API, the
   contract reference from the application, `ClientBookingTargets`, `BookedTimeConsumer`, `GetUnbilledTime`,
   `BookedTime` and its script, the billing line in `CreateInvoice`, `TimeTracking` from `SwitchableModules`, and in the web app the
   `@acme/time-tracking` dependency, its `build:modules` step, its route line, its labels and the book-time row action.
   Adding another packaged module is the same steps the other way round.
5. **Make it yours**: set your token values in `Billing.Web/src/index.css`, your locale and time zone in
   `src/platform/labels.ts`, and your identity provider's `Auth:Authority` and `Auth:Audience`. The dev principal in
   `Program.cs` applies in Development only.
6. **Regenerate** what is generated, in this order: the schema snapshot (`db snapshot`), the `rpc-schema.json` files,
   then the clients (`npm run gen:rpc`), as [Regenerating the contract](#regenerating-the-contract) shows. Then build
   and test: `dotnet build`, `dotnet test`, `npm run build` in the web app.
