---
type: Architecture Decision Record
title: "ADR-0214: A module is one folder with its backend and its UI package, at every stage"
description: "An application module and a packaged module have one shape: one folder that holds the module's backend and its UI package, the UI package calling only its own module's operations through a client generated from its own schema; a module neither calls another module's operations nor spells its URLs; data ownership is a choice per module; the UI package's files never change, the backend's files move once when the module becomes assemblies of its own, and from there packaging is moving the folder and swapping references."
status: stable
---
# ADR-0214: A module is one folder with its backend and its UI package, at every stage

- Status: Accepted
- Date: 2026-12-14
- Amends: [ADR-0008](0008-bounded-contexts-and-the-graduation-path.md) (the graduation path gains the frontend
  and a packaged stage), [ADR-0032](0032-frontend-contribution-model.md) (an application's frontend module is a
  workspace package, not a folder of the web application),
  [ADR-0165](0165-ui-module-discovery-and-route-factories.md) (decision 3: the application's own modules are found
  by their marker too; decision 6: a page gets its params as typed props from its route),
  [ADR-0201](0201-a-packaged-module-s-navigation-follows-where-the-application-mounts-it.md) (decision 5: the shell
  contract's navigation resolves a link into a module against its mount)
- Amended by: [ADR-0215](0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md) (stage 4: the UI package
  travels in the module's NuGet package)
- Related: [ADR-0002](0002-cross-module-communication.md) (`[ModuleContract]`, `ELMOD002`),
  [ADR-0007](0007-data-is-platform-module-as-plugin.md) (the shared data layer),
  [ADR-0014](0014-cross-assembly-generator-composition.md) and
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (composition across assemblies),
  [ADR-0112](0112-elarion-ships-ui-components.md) (the shell contract),
  [ADR-0140](0140-the-module-model.md) (a module in several assemblies),
  [ADR-0143](0143-module-migration-streams.md), [ADR-0153](0153-required-ports-and-extension-points.md),
  [ADR-0162](0162-an-operation-belongs-to-one-module.md) (a schema of one module),
  [ADR-0163](0163-module-tooling.md) (the module template, `ELMOD018`),
  [ADR-0171](0171-modules-read-each-other-through-read-surfaces.md),
  [ADR-0172](0172-module-boundaries-are-enforced-by-a-role-per-module.md),
  [ADR-0181](0181-the-module-boundary-stops-accidental-coupling.md),
  [ADR-0199](0199-the-repository-s-npm-packages-and-samples-share-one-npm-workspace.md),
  [ADR-0200](0200-a-module-schema-s-client-writes-its-vocabulary.md),
  [ADR-0202](0202-a-module-s-reference-host-exports-its-schema-in-a-test.md),
  [ADR-0209](0209-a-module-targets-one-database-or-one-per-part.md),
  [packaged modules](../packaged-modules.md), [solution structure](../concepts/solution-structure.mdx),
  [frontend modules](../concepts/frontend-modules/index.mdx)

## Context

A module comes in two shapes today, and they share little.

**An application module** (the Billing sample's `Clients` and `Invoicing`) has its backend in the application
project, `Billing.Application/Modules/Invoicing`, over records in the shared kernel (`Domain/`) and the
application's migration scripts ([ADR-0007](0007-data-is-platform-module-as-plugin.md)). Its frontend is somewhere
else, `Billing.Web/src/modules/invoicing`, found by a glob. It imports the application's root route, the
application's contribution kit and one client of every operation the host serves (`billing` in
`Billing.Web/src/lib/rpc.ts`). Because the client holds everything, Invoicing's form calls the Clients module's
`clients.list` for its picker, and its dialog reads the clients through a hook Clients exports.

**A packaged module** (`samples/Billing/suite/time-tracking`, [packaged modules](../packaged-modules.md)) is one
folder: `src/Acme.TimeTracking.Contract`, `src/Acme.TimeTracking`, `tests/` with its reference host, and `web/`,
the UI package. It owns its schema and migration stream, ships a client generated from a schema of its own
operations ([ADR-0162](0162-an-operation-belongs-to-one-module.md),
[ADR-0202](0202-a-module-s-reference-host-exports-its-schema-in-a-test.md)), hangs its pages through a route
factory, and follows section 8.2 of the concept: a module's UI calls only its own module's operations.

The backend already has a path between the two: shared schema, then a schema of the module's own, then a
`X`/`X.Contract` assembly pair ([ADR-0008](0008-bounded-contexts-and-the-graduation-path.md),
[solution structure](../concepts/solution-structure.mdx)). The frontend has none. A module that graduates keeps
its handlers and has its user interface rewritten: another folder, another client, another kit, a route factory,
and every call to another module's operation replaced.

Which of the differences are real?

| Difference | Kind | Why |
|---|---|---|
| A packaged module owns its data, declares required ports and extension points, has a reference host | real | it is built without knowing the application |
| A packaged module's UI package takes its dependencies as peers and is built before it is published | real | an application must hold one copy of React, the router and Elarion's packages |
| The core domain shares one data layer | real, and a choice | joins and foreign keys across the core tables are business logic (ADR-0007) |
| A project per module, a contract assembly, the compiler as the boundary | real, and a choice | packaging is an axis of its own (ADR-0008, decision 1); it costs projects and buys a boundary only a second assembly needs |
| An application module's routes import the application's root route and keep the router's full types | real, small | a route factory's pages read their params loosely and link out of the module untyped (ADR-0165, decision 6). Resolved in decision 3: a page gets its params as typed props, and a link into another module is that module's link component |
| Backend and frontend in different folders | accidental | nothing needs it; it gives a module two owners and two reviews |
| One client for the whole application | accidental | it is what makes a call to another module's operation possible, and nothing else needs it |
| The kit, the labels and the route guard taken from the application's `platform/` folder | accidental | the shell contract and the module's own vocabulary supply all three |
| No test that a module works alone | accidental until the module owns its data | a module over shared data cannot be composed without the application's schema |

## Decision

### 1. One folder per module; a project per module starts with the assembly split

**A module is one folder that holds its backend and its UI package.** The UI package is the folder `web/` inside
it, and it has the same content at every stage. The backend's files are the same at every stage too; what wraps
them changes once, when the module becomes assemblies of its own.

**An application module's folder stays inside the application project.** One application project compiles every
module folder below it with the SDK's default globs, so a file's namespace follows its folder, the IDE creates
files where they belong, and nothing is linked from outside the project. The project leaves the UI packages to
npm: `<DefaultItemExcludes>$(DefaultItemExcludes);Modules/*/web/**</DefaultItemExcludes>`.

The application module `Invoicing` and the packaged module `TimeTracking`, side by side:

```
Billing.Application/                        suite/time-tracking/
  Billing.Application.csproj
  Domain/              shared kernel          src/Acme.TimeTracking.Contract/
  Migrations/          the app's scripts        ContractAssembly.cs   [assembly: ModuleContracts]
  Modules/                                      Targets.cs            [RequiredPort] IBookingTargets
    Invoicing/                                  TimeBooked.cs         integration event
      InvoicingModule.cs  [AppModule]         src/Acme.TimeTracking/
      Handlers/                                 TimeTrackingModule.cs [AppModule(…, Schema = …)]
      Events/  Jobs/  Services/  Actors/        Handlers/
                                                Rows.cs               its records
                                                Migrations/           its migration stream
                                              tests/Acme.TimeTracking.Tests/
                                                ReferenceHost.cs  InstallTests.cs
                                                MissingPortTests.cs  SchemaTests.cs
      web/             @billing/invoicing     web/                  @acme/time-tracking
        package.json     marker, exports "."    package.json          marker, exports "."
        rpc-schema.json  Invoicing's ops        rpc-schema.json       TimeTracking's ops
        tsconfig.json    composite, bundler     tsconfig.json         composite, bundler
                                              tsconfig.build.json   NodeNext, to dist
        src/index.ts     public entry           src/index.ts          public entry
        src/routes.ts    route factory          src/routes.ts         route factory
        src/client.ts    its own client         src/client.ts         its own client
        src/labels.ts    invoicing.*            src/labels.ts         timeTracking.*
        src/generated/   not committed          src/generated/        not committed
        src/components/                         src/BookTimeSheet.tsx its UI entry
                                              README.md             ports, points, settings
```

The two `web/` folders differ in three lines of `package.json` and in the published build's
`tsconfig.build.json` (decision 4). The left backend has no project, no
contract assembly and no test project of its own, because nothing needs them yet: its contract is the
`[ModuleContract]` interfaces in its namespace (`ELMOD002`), its tests are in the application's test project.

**Why not a project per module from the first day.** Weighed on the five points the choice turns on:

- *Generators.* They do not force either answer: every assembly announces its modules in its Elarion manifest
  and the host's one composition entry composes them (ADR-0014, ADR-0152). But each assembly then needs the
  Elarion package references, the schema snapshot property and its own generator run; a decorator the application
  declares for all its handlers must move to the host and become `HostWide`; and the shared kernel must become an
  assembly of its own, which [solution structure](../concepts/solution-structure.mdx) calls usually unnecessary.
- *Boundary.* Between assemblies a module may reference only another module's contract assembly (`ELMOD018`), and
  an implementation assembly exports nothing but its module class (`ELMOD011`). So every module another module
  calls becomes two projects. The compiler then holds what `ELMOD002` holds inside one assembly. The data boundary
  does not depend on assemblies at all: read surfaces and the role per module hold it in one assembly as well
  (ADR-0171, ADR-0172, ADR-0181).
- *Build time.* An application of twenty modules would be thirty to forty projects before it has a second
  assembly's worth of reasons. Each project adds its own restore, compilation and generator load; one project of
  that size builds faster, and the incremental generators keep an edit cheap.
- *IDE.* One project with default globs is the case every IDE handles best. The alternative that keeps one
  project and puts module folders outside it (`<Compile Include="../modules/**">`) shows linked files, and new
  files land in the wrong place.
- *npm workspace.* The frontend half is independent of this choice: `web/` is a workspace member either way
  (ADR-0199), and a workspace member costs a `package.json`, not a build graph.

So the folder is the unit of ownership from the first day, and the project is the unit of packaging, added when
packaging is wanted (ADR-0008, decision 1: design and packaging are independent axes). The price is one move of
the backend's files, at stage 3 below, which ADR-0008 already describes as "mostly moving files into a project
and adding a `Contract` assembly".

**The shared kernels.**

| Kernel | Lives in | Who may import it |
|---|---|---|
| Backend: records, enums, value types under no module | `Domain/` in the application project, a namespace (ADR-0007) | every module in the application project |
| Backend: the application's schema | `Migrations/` in the application project | no one; the host hands it to the migration plan |
| Frontend: the shell (layout, router, session, the registry, the theme, the merged labels) | the web application, `Billing.Web/src/platform/` | no module. It is the host's side; a module reaches it only through the shell contract (`useShell()`, ADR-0112) |
| Frontend: components and types several application modules share | a workspace package of the application (`@billing/shared`), created when a second module needs the same thing | the application's modules, as a peer |

A module that is to be packaged can keep neither kernel: what it needs from `Domain/` becomes a type in its own
contract or a required port, and what it needs from the application's shared UI package moves into the module or
into the suite's foundation.

### 2. Every UI package has its own client, generated from a schema of its module

1. **The schema is `web/rpc-schema.json`, committed.** It is the module's wire contract; a change to it is
   visible in review, and the web build needs no .NET build. It holds the module's operations and vocabulary
   alone, as `--module` exports it (ADR-0162, decision 5).
2. **The client is generated before the UI package is type-checked or built, and not committed**, as the module
   template already does (ADR-0202, decision 4): `gen:rpc` writes `src/generated/`, which the package's
   `.gitignore` lists. The samples' committed clients go. **The web application's build generates the clients of
   its UI packages before its `tsc -b`**, in the step that already builds its other module packages: `tsc -b`
   reaches into every referenced package, and npm does not run the workspace's builds in the order they are
   listed, so a package's own `build` may come too late on a fresh clone (spike, finding 2).
3. **Who writes the schema depends on where a host of the module exists.**
   - While the module is in the application project (stages 1 and 2), the only host is the application's. Its
     schema export writes, in the one run that writes the application's schema, the module schema of every UI
     package it is pointed at. It reads the module's name from the package's UI module marker
     (`"elarion": { "module": "Invoicing" }`, ADR-0165), so the marker is the one place that ties a UI package to
     its module. The MSBuild export takes the packages as items
     (`<ElarionUiPackage Include="../Billing.Application/Modules/*/web/package.json"/>`), the tool as
     `--ui-package <folder>`. A marker that names a module the host does not compose, or one without an operation
     on the wire, fails the export.
   - Once the module has a reference host (stages 3 and 4), its schema test writes the file and fails on drift
     (ADR-0202). The file, its place and the UI package do not change; a reference host maps no endpoints, so the
     schema loses its `prefix`, which the shell's transport sets anyway.
4. **The vocabulary is the module's** (ADR-0200). The generator writes `vocabulary.ts` beside the client, and the
   UI package binds `createContributionKit<ModuleVocabulary>()` and its route guards to it. A `when` clause that
   names a permission of another module does not compile.
5. **A module that gates on a capability of a module it depends on imports that module's vocabulary.** A UI
   package's public entry exports its `Modules`, `Permissions` and `Flags` constants and its `ModuleVocabulary`
   type. A dependent binds its kit to its own vocabulary merged with those of the UI packages it depends on, axis
   by axis (a helper type in `@swimmesberger/elarion-contributions`). Clients' row action that opens the
   time-tracking sheet, gated on `timeTracking.book`, is the case. A module can name only what it declared a
   dependency on, which is the frontend form of "a contribution says when it applies by a capability".
6. **The application's own client stays in the web application, for the shell.** It is generated from the host's
   schema and gives the shell `elarion.session`, the application's vocabulary (the registry evaluates every
   module's `when` clauses against it, and it contains each module's) and the operations under no module. No UI
   package can import it: the web application is not a dependency of any module.
7. **The client takes its transport from the shell contract** (`useShell().transport`), as the packaged module's
   does, so no UI package knows a URL.

### 3. A module's UI package calls only its own module's operations

The rule, in the wording the published pages take when this record is accepted:

> **A module's UI package calls only the operations of its own module, and links only to its own pages by
> path. It neither calls another module's operations nor spells its URLs.** To show another module's data, it
> renders that module's UI entry, or the two meet at an extension point. To link to another module's page, it
> renders a link component of that module's UI entry. To compute with another module's data, it calls an
> operation of its own module, and that operation's handler gets the data on the server. A module's public entry
> exports its manifest, its route factory, its labels, its extension points, its vocabulary and its UI entry.
> The UI entry renders or navigates, with typed props; it never exports the module's client, a hook that returns
> an operation's result, or a path of its pages as a string literal.

It holds for application modules and packaged modules alike. What differs is only where the handler of "an
operation of its own" gets the data (decision 5).

A path of another module's page is the same coupling as a call to its operation: the caller depends on a name
the owner should be free to change, and on where the application mounted the owner.

**How a module meets another module's data, in order of preference:**

1. **Render the owner's UI entry.** A picker, a panel, a sheet, exported from the owner's public entry and
   calling the owner's operation with the owner's client. The caller needs the owner's permission, and the
   component shows a designed state without it. One picker serves every module that needs one, so no module
   grows a `searchClients` of its own.
2. **An extension point.** The owner renders, the contributor supplies (the Clients table's row actions).
3. **An operation of its own module,** when the module computes with the data, needs it in a shape the owner
   does not offer, or must answer under its own permission. This is a real operation of the module, named and
   authorized as one, and it returns no more of the other module's data than its use case needs: whoever holds
   the module's permission sees that data, whatever the owner's permission says. An operation that only hands
   another module's operation through is not written; case 1 covers it.

**How a module links to another module's page:**

- **It renders a link component of the owner's UI entry** (`<ClientLink id={invoice.clientId}/>` from
  `@billing/clients`). Only the owner knows the shape of its paths. The component writes a module-relative path
  (`~/$clientId`) and its params, and the shell contract's navigation resolves it against where the application
  mounted the owner. The caller gets a typed prop and no path. A function that returns the URL is possible where
  a component does not fit, as a hook over the shell; the component is the default.
- **The shell contract's navigation must learn the mounts for this.** Today the registry resolves a
  module-relative path only in a contribution, only against the contributing module's own mount, and without
  params; a module learns no mount through the shell contract (ADR-0201, decision 5 and its consequences). The
  navigation gains a module-relative form (`ShellLink` and `navigate` taking the module, a module-relative path
  and its params), fed from the same `moduleMounts(router)` the registry gets. A link into a module that is not
  mounted fails as a module-relative contribution does.
- **The direction limit.** A module can render the link component only of a module it may depend on. A packaged
  module that links into the application (time tracking to the client a booking is on) cannot depend on the
  application's module. It declares an extension point the application contributes the link to, or asks a
  service of the shell contract, the frontend counterpart of a required port.

**A page gets its own params as typed props.** A route factory creates the route, so a lazily loaded page cannot
import it, and ADR-0165 (decision 6) has the page read its params loosely. Instead the route parses its params
(`params: { parse }`) and its `component`, written inside the factory where the route is in scope, reads them
with `route.useParams()` and hands them to the lazy page as props. The page is a plain component with typed
props and does not touch the router.

**A route factory guards its routes with a guard made for factories.** `redirectUnless` reads the capability
snapshot from the router context and types its argument as a context that carries it; a factory's parent is any
route, so its `beforeLoad` context is unknown and the guard does not type-check there (spike, finding 3).
`@swimmesberger/elarion-contributions/tanstack-router` gains a factory form, bound to the module's vocabulary like
the other guards, that takes any `beforeLoad` context and finds the snapshot at run time. A context without one is
treated as a snapshot that grants nothing, so the route redirects: the guard fails closed, and in development it
also logs that the application's router context does not carry the snapshot. The guard stays UX only; the
handlers enforce their permissions.

**Not allowed:** calling another module's operation from a UI package; a path of another module's page written
in a UI package; a module or a set of operations that exists to serve several modules' pages (a shared
backend-for-frontend); a client shared between modules.

**Which permission** is therefore a choice made per case, not a side effect: a rendered UI entry asks for the
owner's permission, an operation of one's own asks for one's own and discloses deliberately.

**Enforcement is the package boundary, with no lint rule.** The spike under "Before acceptance" ran it. Three
lines make a call to another module's operation a build error:

1. **Each UI package is a TypeScript project of its own, referenced by the web application.** Its
   `tsconfig.json` sets `composite: true`, with which every file of the project must be under its `rootDir` and
   matched by its `include`, so a relative import that leaves the package is an error. The web application lists
   the UI packages in `references`, and its `tsc -b` checks each one under the package's own configuration before
   the application. The check is therefore part of the application's build and not a separate step to remember.
   The application's own program has no such containment, which is why the packages are referenced projects and
   not merely sources it compiles. CI runs it twice over: the workspace's build runs the web application's
   `tsc -b`, and `npm test --workspaces` runs each package's own `typecheck`.

   The package's `tsconfig.json` resolves modules as the application does, `"module": "preserve"` with
   `"moduleResolution": "bundler"`, never `NodeNext`. A referenced project's imports are resolved with its own
   options; under `NodeNext` inside the application's program they found the router's CommonJS types where the
   application had its ESM ones, and the route factory no longer fit the application's routes (spike, finding 1).
   Imports keep their `.js` suffixes, so the same sources also compile under the published build's `NodeNext`
   (decision 4). The output folder holds the declarations and the build info (`tsBuildInfoFile`), so deleting it
   rebuilds the package. `rootDir` alone would also report the escaping import without emitting (TS6059); the
   referenced project is chosen because it puts the check into the application's build.
2. **The application's client lives in the web application,** which no module depends on.
3. **`exports` in `package.json` names only the public entry,** so `@billing/clients/src/generated/rpc-client`
   does not resolve.

The Vite plugin adds a fourth line for what TypeScript does not see (decision 6, "What Elarion must add"): an
import from inside one UI package that resolves into another's folder other than through its entry, and an
import of a UI package the importer does not declare. npm hoists every workspace member, so the second resolves
today.

What no tool holds is the last sentence of the rule: a public entry that exports its client, a data hook or a
path. That stays a review rule, stated in the module template's entry file.

**The Billing sample's cross-module cases:**

| Today | Under the rule |
|---|---|
| `InvoiceForm`'s `ClientField` calls `clients.list` through the application's client | Clients' public entry exports `ClientField`, a form field over its own `clients.list`; Invoicing's form renders it |
| `CreateInvoiceDialog` reads `useClients()` to disable its button when there is no client | the hook leaves Clients' entry; the picker's empty state says there is no client. If the button must know, Invoicing asks an operation of its own |
| Invoicing contributes "New invoice for this client" to `clientRowActions` | unchanged; the token comes from `@billing/clients` instead of `@/modules/clients` |
| Clients offers the packaged module's `BookTimeSheet` on a row | unchanged; its `when` clause takes `timeTracking.book` from the vocabulary `@acme/time-tracking` exports |
| A link from an invoice to its client, were the sample to add one, would be `to="/clients/…"` | `<ClientLink id/>` from `@billing/clients` |
| `BookTimeSheet` calls `timeTracking.searchTargets`, which asks the required port `IBookingTargets` | unchanged, and correct as case 3: TimeTracking cannot depend on Clients, so it cannot render a picker of Clients |

### 4. The graduation path, with the frontend

| Stage | Data | Backend | UI package | What holds it | Getting here costs |
|---|---|---|---|---|---|
| 1. Application module | shared: records in `Domain/`, the application's scripts | a folder in the application project; contracts are `[ModuleContract]` interfaces in its namespace | `web/` in the folder, private, exporting its sources; schema written by the application's export | `ELMOD002`; the package boundary; the application's tests | creating the folder |
| 2. The module owns its data | `[AppModule(…, Schema = …)]`: its records and `Migrations/` in its folder, a migration stream, read surfaces for others | the same folder | unchanged | plus `ELMOD020`–`ELMOD027`, and the role per module where the host enforces boundaries | moving its tables into its schema; replacing every foreign key and join across the new boundary with an id and a contract call, a read surface or an integration event |
| 3. Assemblies of its own | the same | the folder moves beside the application's projects (`modules/invoicing/`): `src/X.Contract`, `src/X`, `tests/X.Tests` as its reference host | the same files at a new path: the workspace entry and the web application's link and project reference change; the schema now written by its schema test; no dependency on the application's shared UI package | plus the compiler, `ELMOD018`, the install test, the missing-port test, the schema test | moving the backend files into `src/X/`, moving the contract types into `src/X.Contract/`, replacing what it took from the application (a kernel type, a service) with a required port, writing the reference host's stubs |
| 4. Packaged | the same | the folder moves into a module suite; the application's project references become package references | `exports` points at `dist`, built before publishing by a `tsconfig.build.json` with `NodeNext`; `private` goes, the version is the suite's; the application's `file:` link becomes a version | the suite's install, composition and removal tests | moving the folder and swapping the references |

- **Where the work is.** The UI package's files never change. The backend's files move once, at stage 3,
  mechanically; what the module took from the application (a shared-kernel type, a service) becomes a required
  port, which is design work no command does. The real work is the data, at stage 2, and no layout avoids it.
  "Packaging is moving the folder" holds from stage 3 to stage 4 only.
- **The UI package is written once.** From stage 1 it has the marker, the public entry, the route factory, the
  client of its own operations, its vocabulary, its labels in its own namespace, and Elarion's packages, React and
  the router as peers. Graduating never touches a component; at stage 3 the folder it is in moves.
- **In the application, a UI package exports its sources** (`"exports": { ".": "./src/index.ts" }`), so the
  application's Vite compiles it, hot reload works across modules, and no module is built before the application
  starts. A published package cannot do that, which is why stage 4 changes `exports`. The three lines that differ
  between the two `web/` folders above are `exports`, `private` and `version`, and the published package adds a
  `tsconfig.build.json` that compiles the same sources to `dist` with `NodeNext`. The referenced configuration
  keeps `bundler` at every stage.
- **Every stage is a resting place** (ADR-0008, decision 8). Most modules of a core domain stay at stage 1 for
  good, and that is the intended state, not a debt.
- **Stage 3 is "packaged in place".** A module there names nothing of the application, so stage 4 is a move. An
  application may also split a stage 1 module into assemblies for the compiler's boundary alone; it then needs
  its shared kernel as an assembly, has no reference host, and is not on this path.
- **The tests follow the data.** A module over shared data has no host of its own, so no install test; the
  application's tests cover it, and switching it off in a test (`Modules:Invoicing:Enabled=false`) is the
  executable part of the delete-the-module test. The install test starts at stage 3.

### 5. Data ownership is a choice per module, and the shape does not depend on it

One application holds both kinds side by side, as the Billing sample does: `Clients` and `Invoicing` over the
shared data layer, `TimeTracking` on a schema of its own. ADR-0007 is unchanged: the core domain's tables belong
to no module, and a handler joins across them because the join is business logic.

The rule of decision 3 is the same for both; the difference is on the server, in where a handler gets another
module's data:

| The module | Its handler gets another module's data from |
|---|---|
| is over the shared data layer | the shared tables, directly, in its own statement (ADR-0007); another module's behaviour through its `[ModuleContract]` |
| owns its data, reads a module that owns its data | that module's `[ModuleContract]`, its read surface (ADR-0171) or its integration events |
| is packaged, reads the application | a required port or an extension point of its own (ADR-0153) |

So an invoice list that shows client names is one operation of Invoicing with a join, and it stays one request.
The frontend rule costs the shared data layer nothing; it only moves the join from the browser to the place
ADR-0007 already puts it.

**What a module over shared data cannot do:**

- **Be packaged, or reach stage 3 of the path.** A package cannot name an application's records, and a reference
  host cannot compose the module without the application's schema. It must own its data first.
- **Take its data with it.** Its tables are the application's; deleting the folder leaves them, and removing
  them is a migration of the application.
- **Publish a read surface or have its tables held by the database.** Both need a schema of the module's own.
- **Be tested alone.**

### 6. Migration

Nothing here is forced on an application: the glob over `./modules/*` is the application's own code and keeps
working, and `elarionUiModules()` already takes marked packages beside it (ADR-0165, decision 3). A module moves
when its turn comes, leaves first, and the application's client goes when the last module has moved.

**What Elarion must add** (each a spec):

1. The schema export's module schemas per UI package (decision 2.3).
2. The helper type that merges vocabularies, and the vocabulary exports in the template's entry (decision 2.5).
3. Navigation in the shell contract that knows the module mounts: a link and `navigate` with a module, a
   module-relative path and params (decision 3). It amends ADR-0201.
4. The route factory convention with params as props (decision 3), in the module template and in ADR-0165's
   published page, and the route guard for route factories (decision 3).
5. Two checks in `elarionUiModules()`: an import from one UI package into another's folder that is not through
   its entry, and an import of a UI package the importer's `package.json` does not declare (decision 3).
6. An item template for a UI package inside an application module (`web/` alone), from the module template's,
   with the `bundler` configuration of decision 3, and the web application's step that generates the packages'
   clients before `tsc -b` (decision 2.2).
7. A command that performs the stage 3 move: create the projects from the module template, move the files,
   rewrite the references, and report what still names the application. A spec of its own; this record fixes
   what the move consists of (decision 4), not the command.
8. The published pages: the stage table of [solution structure](../concepts/solution-structure.mdx) with its
   frontend column, [frontend modules](../concepts/frontend-modules/index.mdx) with the module folder as a
   package, section 8.2 of [packaged modules](../packaged-modules.md) in the wording of decision 3, and the
   framework pattern rule.

**The Billing sample:**

1. `Billing.Web/src/modules/clients` and `…/invoicing` move to `Billing.Application/Modules/Clients/web` and
   `…/Invoicing/web`, as private workspace packages with the marker, `exports`, peers, and a `composite`
   configuration with `bundler` resolution. The root
   `package.json` lists them; `Billing.Application.csproj` excludes `Modules/*/web/**`; `Billing.Web` depends on
   them, references them as TypeScript projects, generates their clients in `build:modules`, and registers each
   with one route line, as it does for the help and time-tracking packages.
2. Each package gets `client.ts` over the shell's transport, its schema and generated client, a kit bound to its
   own vocabulary, a route factory with a module-relative navigation target (ADR-0201) instead of the import of
   `rootRoute`, and its labels (`clients.*`, `invoicing.*`) taken out of `platform/labels.ts`.
3. The cross-module cases change as the table in decision 3 says.
4. `Billing.Web` keeps `src/platform/`, `app.tsx` and `main.tsx`. `src/lib/rpc.ts` keeps the session call and
   loses the `billing` binding; the glob, `platform/modules.ts` and the modules' imports of
   `platform/contributions.ts` go.
5. `suite/time-tracking/rpc-schema.json` moves into `web/`, where ADR-0202 puts it; its generated client is no
   longer committed; its test project gets the schema test; its entry exports its vocabulary constants.
6. `Billing.Web/module-packages/help`, a UI-only module, and the backend of the sample stay as they are.

**The TimeTracking sample** has no web application and shows stages 2 and 3 on the backend; it does not change.

**An application shaped like Billing** does steps 1 to 4 per module. The work that is not mechanical is step 3:
every call to another module's operation becomes a rendered UI entry or an operation of the module's own, and
every path of another module's page a link component. The calls are easy to find, because after step 2 each one
is a type error; the paths are strings and are found by search.

## Consequences

- A module has one owner, one folder and one review from its first day, and its user interface survives every
  stage unchanged. From stage 3 to stage 4, and only there, packaging is a move and a change of references;
  reaching stage 3 moves the backend's files and the folder, and reaching stage 2 is the data work.
- A call from one module's UI to another module's operation stops compiling. The Billing sample's two cases
  become one exported component.
- Adding an application module costs more than today: a `package.json` and a `tsconfig.json` in `web/`, a
  dependency line in the web application beside the route line, and an entry in the npm workspace (a glob,
  `Modules/*/web`, in an application's own workspace).
- **What an application module gives up of the router's types.** It no longer imports the application's root
  route. A link between modules is typed by the owner's props, not by the route tree, so a renamed route of
  another module is a compile error only through that module's link component, and a path written past it is a
  string nobody checks. A page gets its params as props from its route instead of from the router's inference.
  The application's own route tree stays typed (ADR-0165, decision 5).
- A module that offers pages to link to writes a link component for each, and the shell contract grows by the
  mount-aware navigation.
- Each UI package emits declarations for the web application's build (`composite` requires it), and the web
  application's `tsconfig.json` lists the UI packages. The emitted route types name `@tanstack/router-core`, a
  dependency of the router the package does not declare; npm's hoisting resolves it. An application on an installer
  that does not hoist declares it in each UI package.
- The repository stops committing generated clients; a fresh clone generates them in the first build. The
  schemas stay committed.
- The application project contains folders it does not compile. The exclude is one line, and forgetting it costs
  only the SDK's scan of the `web/` folders.
- The backend still moves once, at stage 3. An application that wants no move may start a module at stage 3 with
  the module template, at the cost of two projects and a reference host for that module.
- ADR-0007 and the shared-kernel default are untouched. So is the rule that a project exists only where a
  dependency needs one ([packaged modules](../packaged-modules.md), section 4).

## Rejected alternatives

All are revisable.

- **A .NET project per module from stage 1.** The uniform backend layout would make stage 3 no move at all. It
  costs a contract assembly for every module another one calls, a shared-kernel assembly, a host-wide form for
  the application's decorators, and thirty to forty projects for a mid-sized application, to hold with the
  compiler what the analyzer and the database already hold. Reconsider when a measured build or a team boundary
  asks for it; a single module can take stage 3 today.
- **One application project that compiles module folders outside its own folder** (`<Compile Include>` over
  `modules/*/src`). The folder tree would match the packaged one at every stage, but the files are linked items
  in every IDE, and the project must leave out each folder that grew a project of its own.
- **Keeping the frontend in the web application and adding only a lint rule against cross-module calls.** The
  frontend would still be rewritten on graduation, and the rule would name operations by string where the package
  boundary needs no rule.
- **One client for the application, narrowed per module by a type** (`Pick` of the module's methods). The
  narrowing is a convention any file can skip, and the module's code still depends on a client that names the
  application.
- **A module option on the client generator, reading the host's schema.** ADR-0162 rejected it: the schema
  already holds what a client needs, and filtering at the export keeps one generator and one input.
- **Exporting each module's schema with a run of its own, or by a path pattern with the module's name.** One run
  per module loads the host once per module; a pattern guesses the folder from the name. The marker already ties
  the package to the module.
- **Committing the generated client.** A second copy of the schema's content in every review, and two files that
  can disagree; ADR-0202 decided the same for the template.
- **A reference host for a module over shared data,** composing the application's schema beside it. It would
  name the application, so the test would prove nothing a package needs.
- **Data hooks in a UI entry** (`useClients()`). The owner's result type becomes a contract of its frontend, and
  the caller computes in the browser with data the rule sends to the server. Components keep the owner free to
  change its operation.
- **A pass-through operation as the default** (`invoices.searchClients`). Every module that needs a picker would
  grow one, each with its own permission over the same data. It stays the answer where the module cannot depend
  on the owner (a packaged module and the application) or computes with the data.
- **Built packages (`dist`) at every stage.** The package file would not change at stage 4, but the modules a
  team edits all day would need a build before each start and lose hot reload across packages.
- **A custom export condition** that serves sources in the workspace and `dist` when published, so `exports`
  never changes. It needs the condition in Vite's and TypeScript's configuration of every application, to save
  one edit at stage 4. Reconsider if that edit proves easy to get wrong.
- **Typed links between modules through the application's router registration.** A UI package would type-check
  differently alone and inside the application.
- **Untyped links between modules through `ShellLink` with an absolute path**, as ADR-0165 (decision 6) leaves
  them. The caller spells the owner's URL and where the application mounted it.
- **`rootDir` in each package's `tsconfig.json` as the containment**, checked by the package's own type check
  alone. It is reported without emit (TS6059, spike), but it holds only where someone runs each package's check;
  a referenced `composite` project is checked by the application's build.
- **`NodeNext` in the UI package's referenced configuration**, so one configuration serves the application and the
  published build. Inside the application's `bundler` program it resolved the router's CommonJS types and broke the
  route factory's types (spike, finding 1). The published build gets a configuration of its own.
- **A lazy page that reads its params loosely** (`useParams({ strict: false })`). The route in the factory can
  read them typed and pass them on.

## Before acceptance

A spike moves `Invoicing` into the new shape on a branch, and this record is accepted when all of these hold. The
spike of 2026-12-14 below ran them; criterion 8 is as revised after it.

1. `npm run build` at the repository root passes.
2. The web application's dev server starts without building a module first, and an edit in a UI package reloads
   in place.
3. `elarionUiModules()` finds a UI package that exports its sources, and Tailwind's `@source` covers its classes.
4. The web application's `tsc -b` passes with the UI packages as referenced `composite` projects.
5. A relative import that leaves a UI package fails, and so does an import of another module's generated client.
6. Declaration emit (`composite` turns on `declaration`; `emitDeclarationOnly` limits the output to it) succeeds
   for a route factory that is generic in its parent and path, without an error that an inferred type cannot be
   named (TS2742 and the like).
7. The route factory with params parsed in the route and passed to a lazy page as props compiles, generic in the
   parent and the path, and the application's route line keeps its types.
8. A UI package type-checks under its own configuration, with the application's `bundler` resolution, both alone
   and as a referenced project of the application, and its sources compile in Vite. (As first written: under
   `NodeNext`; that failed, finding 1.)

**If 4 or 6 fails,** the fallback is the plugin's two checks (decision 6) plus each package's own `typecheck`,
which `npm test --workspaces` runs in CI; the containment is then held by CI and not by the application's build,
and decision 3 says so.

### Spike result, 2026-12-14

The spike moved both `Clients` and `Invoicing` (Invoicing's picker needs a Clients UI entry) into
`Billing.Application/Modules/{Clients,Invoicing}/web` on TypeScript 6.0.3, Vite 8 and TanStack Router 1.171, and
ran the application against a local PostgreSQL. The branch was not committed.

| Criterion | Result |
|---|---|
| 1. Root build | Passes, from a clean state too, once the web application's build generates the packages' clients first (finding 2) |
| 2. Dev server, hot reload | Passes: no module built first; an edit in a UI package hot-updated in place, page state kept |
| 3. Discovery, Tailwind | Passes: both packages found by their marker, navigation resolved against their mounts, a class used only in a package is in the built CSS |
| 4. `tsc -b` with referenced `composite` projects | Passes, after the packages switched to `bundler` resolution (finding 1) |
| 5. Forbidden imports | Pass: a relative import into the web application (TS6059, TS6307) and deep imports of another module's client (TS2307) fail; an undeclared import of another module's entry resolves, as expected |
| 6. Declaration emit | Passes, no TS2742. The emitted route types name `@tanstack/router-core`, a transitive dependency, which resolves only because npm hoists it |
| 7. Params as props | Passes: the detail route's component hands `clientId` to the lazy page; the application keeps typed links (`/clients/$clientId` with its param; a wrong path or a missing param fails) |
| 8. `NodeNext` and the bundler | **Failed as first written** (finding 1); passes as revised, with `bundler` |

End to end, Invoicing created an invoice through its own client, the picker was the Clients package's `ClientField`
over `clients.list`, and the Clients table showed both contributed row actions, the book-time action gated on the
merged vocabulary.

Findings, folded into decisions 2, 3, 4 and 6 and the consequences:

1. **A UI package in the application resolves like the application (`bundler`), not `NodeNext`.** A referenced
   project's imports are resolved with its own options. Under `NodeNext` inside the application's `bundler` program
   they picked the router's CommonJS types (`index.d.cts`) while the application had the ESM ones, so the route
   factory's return type no longer fit the application's root route. `NodeNext` belongs to the published build of
   stage 4.
2. **The application's build generates its packages' clients before `tsc -b`.** npm does not run workspace builds
   in the listed order, and `tsc -b` reaches into the referenced packages. The web application's `build:modules`
   runs each package's `gen:rpc`, as it already builds its other module packages.
3. **A route guard in a route factory does not type-check.** `redirectUnless` reads the capability snapshot from the
   router context, and a factory's parent is any route, so TanStack cannot know that context carries it. The spike
   widened the guard with a cast; Elarion needs a guard form for route factories.
4. **`rootDir` alone reports an escaping import under `noEmit`** (TS6059 on TypeScript 6.0.3), contrary to the doubt
   above; `composite` adds TS6307 and the declarations.
5. `tsBuildInfoFile` goes inside the output folder, so deleting that folder rebuilds the project.

## Implementation

[Spec 0062](../../specs/0062-module-ui-packages.md) implements decisions 1 to 3 and, of decision 6, items 1 to 6 and
8 of "What Elarion must add", with the Billing sample's migration. Item 7, the command that performs the stage 3 move,
is not implemented and needs a spec of its own. This record stays proposed until a person accepts it.

## Open questions

- Whether the plugin should fail a build when a public entry exports a generated client. Today that is review.
- Whether a dashboard on the shell's home page may call module operations through the application's client, or
  must be an extension point of the shell contract that modules contribute widgets to. This record assumes the
  second.
- The exact form of the mount-aware navigation, of the export's `--ui-package` option and of the helper type
  that merges vocabularies; each is settled in its spec.
