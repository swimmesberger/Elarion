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
| `Billing.Application` | The shared-kernel `Billing.Application.Domain` namespace (the `Client`/`Invoice` SQL records + enums, under no `[AppModule]`), whose mappers and key statements the SQL generator writes; the application's migration stream in `Billing.Application/Migrations` — the database is application logic, so its schema lives here as scripts (the first, `V…__create_schema.sql`, was written from the EF Core model the sample used before; later changes are scripts of their own), and the build checks the records and statements against the schema snapshot `Billing.Api/elarion-sql-schema.json`; the `Core`, `Clients`, and `Invoicing` modules with their handlers, services, jobs, events, and resilience policy — including the Core module's `IAccountStanding` `[ModuleContract]` (a cross-module credit policy `Invoicing` consults before raising an invoice) and the framework **audit trail** (`[Auditable]` handlers, `Elarion.Auditing`); and the application's logging decorator. Handlers inject the SQL session (`ISqlSession`) directly — no repository. |
| `Billing.Infrastructure` | Intent-only mechanism adapters only: the collections agency and the OCR engine behind the module's ports. The database is **not** here — it is application logic and lives in `Billing.Application`. |
| `Billing.Api` | The ASP.NET Core host: one `builder.AddElarion(…)` that names PostgreSQL and registers what the modules use (the operation wire + MCP, the mailer, the webhooks, the resilience runtime, the durable job store, the audit trail), the migration plan over the application's scripts, `app.UseElarion()` and `app.MapElarion()`, and OpenTelemetry. |
| `Billing.AppHost` | The .NET Aspire app host: provisions PostgreSQL, runs the API and the web frontend, and wires them together. |
| `Billing.Tests` | Tests against a real PostgreSQL (Testcontainers): the host itself, composed through `WebApplicationFactory<Program>`, including the adoption of the packaged module (`TimeTrackingAdoptionTests`). |
| `suite/time-tracking` | The packaged module **TimeTracking**, standing in for a module suite's repository: the contract and implementation projects, their install tests, the module-only `rpc-schema.json`, and the UI package `@acme/time-tracking`. It names no application. See [its README](suite/time-tracking/README.md). |
| `Billing.Web` | A Vite + React 19 + Tailwind v4 + shadcn/ui + TanStack Query/Router frontend that calls the API through the **generated** client (`rpc-schema.json` → `src/generated/`), composing each module's **UI package** with the ADR-0032 contribution model (see below). |

The SQL records live in a shared-kernel **namespace** (under no `[AppModule]`) and the schema scripts beside them, not
in separate projects; the Core module publishes its credit policy as an `IAccountStanding`
`[ModuleContract]` (a genuine cross-module domain call — distinct from the framework audit trail, which
needs no contract), while `Infrastructure` holds only the intent-only adapters. See
[Solution structure](../../docs/concepts/solution-structure.mdx) for the reasoning and
for when each would graduate to its own assembly.

## What it demonstrates

- **Recommended structure** — shared-kernel SQL records reachable by every module without tripping
  ELMOD002, with the schema as migration scripts in the same project (the database is part of the shared data
  layer, not feature-owned).
- **Cross-module contracts** — `Invoicing` consults Core's `IAccountStanding` `[ModuleContract]` (a credit
  policy) before raising an invoice, rather than reaching into Core or duplicating the rule (ADR-0002).
- **Framework audit trail** — `[Auditable]` on `CreateClient`/`CreateInvoice` (`Elarion.Auditing` on
  the SQL session) records a compliance entry per invocation, committed atomically, denials included — no
  hand-rolled logging. See the
  [audit-trail concept doc](../../docs/concepts/auditing.mdx).
- **Vertical-slice modules** — `Core` (always-on foundation, publishes the credit policy), `Clients`, and `Invoicing`,
  each auto-registered and feature-gated; no hand-written `Add{Module}…()` calls.
- **The full cross-cutting machinery** — a logging decorator in the pipeline's `Outer` slot and the framework's
  transaction stage around every command (ADR-0146), with declarative request validation auto-attached from the DataAnnotations
  on request DTOs (ADR-0027 — the same constraints flow into `rpc-schema.json`, OpenAPI, and the Zod
  client), per-user caching with tag invalidation, durable integration events, mails (`IMailer`, stored in the
  transaction that stores the invoice), signed webhooks (`IWebhookPublisher`), durable jobs that call another system (retried by a resilience policy), and a job on a schedule that flags overdue invoices every morning, once across all nodes; see
  [Durable work, one example per layer](#durable-work-one-example-per-layer).
- **Defaults from the operation's name** (ADR-0141) — `invoices.create` requires the permission
  `invoices.create`, invalidates the cache of `invoices` and names `invoices` in its audit record without an
  attribute saying so; a query's `[Cacheable]` caches under its resource. The host grants every permission
  to the `admin` role in one line inside `AddElarion`, `UseAuthorization(grants => grants.GrantAll("admin"))`.
- **Every transport from one definition** — `[Operation]` handlers map onto one shared `OperationDispatcher`,
  with the operation wire **and** MCP as thin adapters over it (each surface chosen via the operation's `Transports` flag). The handlers only the application sends, the
  jobs' handlers, the export's page step and the event consumers, carry no `[Operation]` and are no way in.
- **Real persistence on the SQL tier** — PostgreSQL, provisioned by Aspire, through `[SqlRecord]` SQL records and the
  SQL session: key statements (`FindAsync`, `UpdateAsync` of single columns, `UpdateManyAsync`), SQL with
  interpolated parameters, and a unique index answered as the declared error `ClientEmailTaken` (`[SqlUnique]`)
  instead of a check before the insert. The overdue job runs in the transaction of its command, so the status change, its
  `InvoiceOverdue` events, each client's dunning count and each invoice's dunning run commit together. The schema is migration scripts, applied with the framework stores'
  streams by the migration plan before the host reports ready; `dotnet run -- db status`, `db snapshot` and the other
  database commands run against the configured database. An application that has an EF Core context registers it
  with `UseDbContext<TContext>(…)` on the same session and moves its tables one by one; see
  [Moving from EF Core](../../docs/capabilities/moving-from-ef-core.mdx).
- **A search field over records** ([ADR-0319](../../docs/decisions/0319-search-over-records-is-one-call-over-a-folded-text-column.md)) —
  `clients.search` finds clients by parts of their number, name and email address (`mueller` for Müller, `00017`), and answers the
  ones that resemble a mistyped name, marked as similar. It is one generated column, one index and one call,
  `SearchPageAsync`, whose statement holds the account's rule. The clients page marks what was found, and the invoice form's client field
  searches with the same operation. See [Search](../../docs/capabilities/search.mdx).
- **One search field for several modules**: Clients and Invoicing each contribute a provider (`web/src/search.ts`) that calls the
  module's own search, `clients.search` and `invoices.search`. `Billing.Web/src/platform/ShellSearch.tsx` shows the hits in a group per
  module; a module whose permission the person lacks is not asked, and one that fails leaves the others.
- **The full chain** — a C# handler becomes an operation at its own URL, an exported `rpc-schema.json`, a generated
  TypeScript client, and a typed React call, all driven by the same contract.
- **A packaged module, adopted** — see [The packaged module](#the-packaged-module).
- **Frontend modules with the contribution model (ADR-0032)** — the review-isolation property extended to
  the web app; see [Frontend modules](#frontend-modules).
- **One design system, the app's own look** — every page uses Elarion's UI packages (`DataTable`, `CommandForm`,
  `ComboboxField`, `DateField`, `DurationField`, `Sheet`), and `src/index.css` gives the design tokens this app's values,
  light and dark, by shadcn/ui's names; see [The web app's shell, theme and labels](#the-web-apps-shell-theme-and-labels).

## Durable work, one example per layer

Each kind of work that outlives a request has one example here, chosen so that the next layer would be the wrong tool.
The guide [Work that runs later](../../docs/concepts/background-work.mdx) says how to choose; these are the choices made.

| Layer | Example | Where | Why this one and not the next |
| --- | --- | --- | --- |
| Mail | Send the invoice to the client | `Billing.Application/Modules/Invoicing/Handlers/CreateInvoice.cs`, `InvoiceMails.cs` | One call of `IMailer` in the command: the mail commits with the invoice, is sent once and tried again while the mail service is away. A job would be a second copy of that. `invoices.sendStatus` answers what became of it. |
| Webhook | Tell the servers of other companies that an invoice was paid | `Billing.Application/Modules/Invoicing/Events/InvoicePaidWebhook.cs`, `Handlers/RecordPayment.cs` | One call of `IWebhookPublisher` in the command: the event commits with the payment, and each endpoint gets it on its own, signed, tried again for three days. An integration event stays inside the application. An admin says where events go, with the operations `webhooks.endpoints.*`. |
| Job | Hand an unpaid invoice over to the collections agency; tell it about a client with too many | `Billing.Application/Modules/Invoicing/Jobs/HandOverInvoice.cs`, `EscalateClient.cs` | One instruction that must not get lost, retried by its own policy. `[NoTransaction]`, because the call leaves the database: it runs at least once, and the job's id lets the agency recognise a repeat. |
| Schedule | Flag overdue invoices every morning at eight, Vienna time | `Billing.Application/Modules/Invoicing/Jobs/OverdueReminderJob.cs` | Work of the application, once whatever the number of nodes; a node timer would run on every node. |
| Queues and priority | Read a receipt with OCR; premium clients' receipts go first | `Billing.Application/Modules/Invoicing/Receipts/UploadReceipt.cs`, `ScanReceipt.cs`, `Billing.Api/appsettings.json` | The same job for everybody; only who goes first and how many run per node differ, which is configuration. The queue is chosen at enqueue by the client's tier: `ocr-premium` (priority 10, 3 per node) or `ocr` (2 per node). A tier change moves no waiting scan. A node that should scan nothing sets `PerNode` to `0` for both queues. |
| Long job with progress | Export a client's invoices of a year | `Billing.Application/Modules/Invoicing/Exports/ExportInvoices.cs`, `WriteExportPage.cs` | One long unit that an operator follows and that must not start over: each page's rows and the cursor commit together, so a failed, retried or taken-over export goes on where it stopped. Nothing waits for a person, so it is no workflow. |
| Workflow | Remind about an overdue invoice, wait 14 days for the payment, remind again, wait 7 days, hand it over to collections | `Billing.Application/Modules/Invoicing/Workflows/InvoiceDunning.cs`, `Handlers/RecordPayment.cs` | A process over weeks that waits for a person and for deadlines. As chained jobs it would be a status column and deadline jobs that every payment has to find and cancel. A payment signals the run by the invoice's key and ends it at any wait. |
| Durable object | Escalate a client to collections once, when three of their invoices (a setting) are overdue | `Billing.Application/Modules/Invoicing/Objects/ClientDunning.cs` | A rule over one client that many invoices change, and that must commit with the invoices' status. It was an actor with a snapshot, whose separate commit could disagree with the invoices; the actor's place is live memory, as in the LiveQuotes sample. |
| Following live | The operator page of the Jobs module updates without a refresh | `Billing.Api/Program.cs` (`MapElarionClientEvents("/events")`) | Client events per tenant. With `Elarion:SeveralNodes` they reach every node through PostgreSQL. |
| Audit trail | Who created which client or invoice, and what was refused | `[Auditable]` on `CreateClient` and `CreateInvoice`, `[assembly: OptInModules("AuditTrail")]` in `Billing.Api/ElarionAssembly.cs`, the `auditor` role in `Program.cs` | The page of the AuditTrail module, reached from the navigation, from a client's page and from the search field with a trace id. |
| Settings | How many overdue invoices send a client to collections, and who sends a payment reminder | `Billing.Application/Modules/Invoicing/DunningSettings.cs`, `[assembly: OptInModules("Settings")]` in `Billing.Api/ElarionAssembly.cs`, the labels in `Billing.Web/src/platform/labels.ts` | What an operator decides while the application runs. The declaration has the limits; the page of the Settings module has the form, the check and the audit entry. |
| Operating the workflow | Why the dunning of an invoice does not go on, and letting it go on | `[assembly: OptInModules("Workflows")]` in `Billing.Api/ElarionAssembly.cs`, the labels in `Billing.Web/src/platform/labels.ts` | The page of the Workflows module: the runs by the invoice's key, each with its steps, and a preview of what a repair repeats. |

The object and the workflow work together without overlapping: the workflow is the process of one invoice, the object
the rule of one client. The tests run each example against PostgreSQL on a test clock:
`InvoiceMailTests`, `InvoiceWebhookTests`, `DunningObjectTests`, `DunningWorkflowTests`, `ReceiptScanTests`, `InvoiceExportTests` and `JobsChangedEventTests`.

No mail leaves a development machine: the host keeps them, and its log has their text. A host outside Development names its
mail service, `Elarion:Mail:Service` with `ApiKey` and `From`, or it does not start
([Mail](../../docs/capabilities/mail.mdx#setting-it-up)). It names the master key of its key ring as well,
`Elarion:KeyRing:MasterKey` ([Key ring](../../docs/capabilities/key-ring.mdx#set-it-up)): the secrets of the webhook endpoints are
encrypted with it.

The new operations are `clients.setTier`, `receipts.upload`, `receipts.get`, `invoices.recordPayment`, `invoices.export`
and `invoices.getExport`.

## The packaged module

`suite/time-tracking` is a reusable time-tracking module: a person books a day, a duration and a note against a
**booking target**, optionally on a task. The module does not know what a target is; the application says so through
the module's `[RequiredPort]` `IBookingTargets`. Billing adopts it like any suite module:

- **Backend, by reference alone** — `Billing.Api` references `Acme.TimeTracking`; the generated composition registers
  its handlers, its migration stream (schema `time_tracking`) and its operations. `TimeTracking` joins the switchable
  modules in `ElarionAssembly.cs`.
- **The port, in the module that owns the targets** — Clients implements `IBookingTargets`
  (`Modules/Clients/Services/ClientBookingTargets.cs`): a target is one of the caller's clients, searched with the
  statement of `clients.search`. Without it the host refuses to start.
- **Its event, consumed by the module that cares** — every booking publishes `TimeBooked`, and the durable bus delivers it after the commit.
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
- **Its place in the sidebar, by the application** — the module ranks its "Time" item last (`order: 30`); `main.tsx`
  places it between Clients and Invoices with `place(shellNavigation, { "time-tracking.time": { order: 15 } })` in the
  registry's options, without editing the module
  ([ADR-0216](../../docs/decisions/0216-the-application-places-modules-contributions.md)). A placement can also move an
  item to a section, relabel it or hide it.
- **One package, both halves** — `Acme.TimeTracking` names its UI package (`ElarionUiPackage`) and declares the static
  web assets SDK, so a packed `Acme.TimeTracking` carries the built `web/` as well
  ([ADR-0215](../../docs/decisions/0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md)). An
  application outside this repository references that one package from its host, sets `ElarionUiPackagesDirectory`, and
  depends on the copy its host's build makes (`"@acme/time-tracking": "file:.elarion/ui-packages/Acme.TimeTracking"`).
  Billing itself references the project, so here the UI package stays a member of the npm workspace.

## Frontend modules

Each module keeps its user interface in its own folder, next to its backend, as a **UI package**
([ADR-0214](../../docs/decisions/0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md)):
the shape a packaged module already has, so a module that leaves the application for a suite takes its frontend with
it unchanged.

```
Billing.Application/Modules/
  Clients/
    Handlers/ …              # the backend
    web/                     # the UI package @billing/clients (Billing.Application.csproj excludes web/)
      package.json           #   "elarion": { "module": "Clients" }, exports only ./src/index.ts
      rpc-schema.json        #   the module's operations alone, committed; its client and the hook that binds
                             #     it are generated, not committed
      src/index.ts           #   the public entry: manifest, route factory, labels, the clientRowActions extension
                             #     point, the vocabulary, and the UI entries ClientField and ClientLink
      src/kit.ts             #   the contribution kit and route guards on the module's vocabulary
  Invoicing/web/             # @billing/invoicing: depends on @billing/clients and uses only its public entry
Billing.Web/src/
  platform/                  # the shell: router, AppShell, the capability snapshot, the merged labels
  app.tsx                    # the composition root: one typed line per module registers its route factory
```

- **A module's UI calls only its own module's operations.** The Invoicing form picks a client with the Clients
  package's `ClientField`, which calls `clients.search` through the Clients client; the invoice table links each
  invoice's client with `ClientLink`, which resolves the Clients page wherever the application mounted it. Neither
  imports the other's client, and Invoicing never spells a Clients URL. The web app keeps a client of the whole host
  only for the shell's capability snapshot.
- **Manifests are discovered, routes registered.** The Vite plugin `elarionUiModules()` finds every package with the
  `elarion` marker among the web app's dependencies, serves their manifests through `virtual:elarion-ui-modules` and
  adds them to Tailwind's sources. `app.tsx` registers each module's pages with one typed line,
  `...clients(rootRoute)`, the module's route factory; the module's navigation (`to: "~/"`) follows the path chosen.
- **The boundaries are checked.** Each package is a referenced TypeScript project (`composite`, `bundler`
  resolution) that the web app's `tsc -b` type-checks, so a relative import out of the package fails; `exports` exposes
  only the public entry; and the Vite plugin fails the build on an import from one package's files into another's, or
  of a package the importer does not declare.
- **Cross-module extension** works through the owner's extension point: Invoicing contributes its "new invoice"
  dialog to the Clients table's `clientRowActions`, and Clients contributes "book time" gated on the TimeTracking
  module, with its kit bound to `MergeVocabularies<[its vocabulary, TimeTracking's]>`.
- **Routes are module-owned TanStack Router subtrees** with lazy pages. Each factory's top route guards with
  `redirectUnless` of `createRouteFactoryGuards`, the same `when` clause shape as its sidebar item, so a deep link into
  a hidden module bounces home; hiding is UX only, every operation still enforces its permission and `[FeatureGate]`.
  A page with params gets them as typed props from its route (`ClientDetailPage clientId`).
- **A packaged UI module beside them** ([ADR-0165](../../docs/decisions/0165-ui-module-discovery-and-route-factories.md)):
  `Billing.Web/module-packages/help` (`@billing-sample/help`) is built like a published package, and the suite's
  `@acme/time-tracking` stands in for one from a module suite.

## The web app's shell, theme and labels

- **The shell** — `src/platform/ShellRoot.tsx` implements the shell contract with `ShellProvider`: navigation through
  this app's router, notifications and confirmations through the UI package's toaster and dialog, the
  labels, and the transport (`rpcUrl`). Module pages, the packaged module's included, ask the shell; none imports the
  router, the toaster or the API's URL.
- **The theme** — `src/index.css` imports `@swimmesberger/elarion-ui/theme.css` and sets this app's values for the
  tokens, in `:root` and `.dark`; `main.tsx` follows the system's preference. A new application changes its look there
  and nowhere else, never by overriding a component's classes.
- **The labels and the locale** — `src/platform/labels.ts` creates the labels with this app's locale (`en-GB`) and time
  zone (`Europe/Vienna`), merges the packaged module's `labels`, and overrides two of them: here time is booked on a
  "Client". Dates, numbers and durations in every component follow the locale.

## Run it

Requires a container runtime (Docker or Podman) for PostgreSQL, the
[Aspire CLI](https://aspire.dev/get-started/install-cli/) 17 or later for the app host and Node.js for the frontend. Install and build the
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

The web app's `dev` and `build` scripts build the UI module packages first (`npm run build:modules`). The .NET tests need a
container runtime as well:

```bash
dotnet test --project samples/Billing/Billing.Tests
npm test --workspace samples/Billing/Billing.Web
dotnet test --project samples/Billing/suite/time-tracking/tests/Acme.TimeTracking.Tests
```

The API's launch profile serves `https://localhost:7100`, where Kestrel speaks HTTP/2, and `http://localhost:5000`.
The dashboard lists the **api** and **web** resources with their URLs. In Development the host stamps a
`dev-user` principal so the endpoints are callable without an external identity provider. It is in the `admin` role
unless the request names others in the `X-Elarion-Dev-Roles` header (comma-separated), so you can try what an
`operator`, a `support` or an `auditor` user sees. Open the web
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

`rpc-schema.json` and the TypeScript client under `Billing.Web/src/generated/` are committed, and so is each UI
package's `rpc-schema.json` (the Clients, Invoicing and TimeTracking modules' operations alone); the packages' clients
are generated by the build. Regenerate the schemas when a handler's request/response shape changes. One run of the
host writes all of them: `--ui-package` names a UI package, whose marker names its module.

```bash
# 1. Re-export the schemas from the built host: the whole application's, and each UI package's module
dotnet build samples/Billing/Billing.Api
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Billing/Billing.Api/bin/Debug/net11.0/Billing.Api.dll \
  --output samples/Billing/rpc-schema.json \
  --ui-package samples/Billing/Billing.Application/Modules/Clients/web \
  --ui-package samples/Billing/Billing.Application/Modules/Invoicing/web \
  --ui-package samples/Billing/suite/time-tracking/web

# 2. Regenerate the web app's client (the UI packages' clients are generated by npm run build)
npm --prefix samples/Billing/Billing.Web run gen:rpc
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
   | `Billing.*` projects, folders and namespaces, and the project paths | every project, `Billing.AppHost/AppHost.cs` | your application's name |
   | the connection string and database `billing` | `Billing.AppHost/AppHost.cs`, `Billing.Api/Program.cs`, `Billing.Tests/BillingHost.cs` | your database's name |
   | the label namespaces `billing.*`, `clients.*`, `invoicing.*` | `Billing.Web/src/platform/labels.ts`, each UI package's `labels.ts` | your application's and your modules' |
   | `billing-web`, `@billing/clients`, `@billing/invoicing`, `@billing-sample/help` | `Billing.Web/package.json`, `Billing.Application/Modules/*/web`, `module-packages/help`, the root `package.json` workspaces | your package names |
   | the title "Billing" | `Billing.Web/src/platform/AppShell.tsx`, `index.html` | your application's |

3. **Replace the domain**: the Clients and Invoicing modules, their records in `Billing.Application/Domain`, their
   UI packages under `Billing.Application/Modules/*/web`, and the scripts in `Billing.Application/Migrations` are the example's. Keep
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
