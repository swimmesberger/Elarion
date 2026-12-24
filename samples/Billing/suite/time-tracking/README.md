# TimeTracking: a packaged module

A reusable module, built the way a module suite ships one: a backend package and a UI package that an application
composes without editing them. It keeps time: a person books a day, a duration and a note against a **booking target**
the application supplies (a client, a project, a ticket), optionally on a task of that target. It names no application.
The Billing sample composes it; [`../../README.md`](../../README.md) shows how.

The folder `suite/` stands in for a suite's own repository. In a real suite these projects release to NuGet and npm, and
an application references the packages; inside the sample they build from source with `Elarion.slnx`.

## Layout

| Path | What it is |
| --- | --- |
| `src/Acme.TimeTracking.Contract` | The contract assembly (`[assembly: ModuleContracts("TimeTracking")]`): the requests and responses, the declared errors, the `TimeBooked` integration event, and the `[RequiredPort]` `IBookingTargets`, the one thing the application must implement. It depends on `Elarion.Abstractions` alone. |
| `src/Acme.TimeTracking` | The implementation: the module class, its handlers on the SQL tier, its migration stream in schema `time_tracking`, and its JSON context. Only the module class is public. |
| `tests/Acme.TimeTracking.Tests` | The install tests: a reference host composes the module with a stub port and checks that it migrates in its own stream, books, lists, refuses what it must, and that a host without the port refuses to start. |
| `web/` | The UI package `@acme/time-tracking`: its manifest, its route factory, its pages, the book-time sheet, its labels, and `rpc-schema.json`, the module's operations alone, from which the build generates its own client. |

## The backend

- **Operations**: `timeTracking.book`, `timeTracking.listEntries` (paged, sorted by day, target or minutes),
  `timeTracking.addTask`, `timeTracking.listTasks` and `timeTracking.searchTargets`. Each requires the permission of
  its own name (ADR-0141); the person is always the caller.
- **The port**: `IBookingTargets` searches the application's targets and finds one by id. The host refuses to start
  without an implementation (ADR-0153), with the message "Module TimeTracking requires IBookingTargets, and no
  implementation is registered."
- **Its schema**: tables `time_tracking.tasks` and `time_tracking.entries` and the view `time_tracking.entry_list`, in
  its own migration stream (ADR-0143). An entry keeps the target's name as it was when booked.
- **Its event**: every booking publishes `TimeBooked`, in the transaction of the booking. An application that does not consume it
  writes nothing (ADR-0195).
- **Its schema snapshot**: a packaged module's records and statements are checked against the snapshot of an
  application that composes it. `suite/Directory.Build.props` points `SuiteSqlSchemaSnapshot` at it, so this folder
  never names the application.

## The UI package

`web/package.json` carries the marker `"elarion": { "module": "TimeTracking" }`; the Vite plugin `elarionUiModules()`
finds it among an application's dependencies and serves its manifest. It exports:

- `manifest`: a navigation item to `~/`, the module's routes wherever the application mounts them (ADR-0201), shown
  while the backend module is on and the caller may list entries;
- `routes(parent, path = "time")`: the route factory (ADR-0165), one line in the application's route tree; its top
  route carries `staticData: { elarion: { module: "TimeTracking" } }`, by which the application finds the mount;
- `labels`: its texts in the `timeTracking.*` namespace, for the application to merge and override;
- `BookTimeSheet`: the sheet that books time, which an application's page may open for a target it shows.

It travels in the module's NuGet package: `Acme.TimeTracking.csproj` declares the static web assets SDK and names
`web/package.json` as its `ElarionUiPackage`, so `dotnet pack` (after `npm run build`) takes `package.json`,
`rpc-schema.json` and `dist/` into `staticwebassets/elarion-ui/`, and an application's host copies them into its web
application (ADR-0215). Its navigation item is `time-tracking.time`, the id an application places it by (ADR-0216).

It calls only its own operations, through a client generated from `rpc-schema.json` and bound to the shell's transport.
It imports nothing from an application and styles only with design tokens, so it takes each application's look. React,
the router, TanStack Query, `lucide-react`, `zod` and the Elarion UI packages are peers: the application supplies them.

## Build and test

```bash
dotnet test --project samples/Billing/suite/time-tracking/tests/Acme.TimeTracking.Tests   # needs a container runtime
npm ci                                                        # at the repository root: the npm workspace
npm run build                                                 # the Elarion packages first, then this one
npm run build --workspace samples/Billing/suite/time-tracking/web   # later, this package alone
```

The UI package is a member of the repository's npm workspace, with the application's web app and Elarion's npm
packages, so all of them resolve one copy of React, the router and their types. TypeScript treats two copies of a
package's types as one only when their versions match, so a second copy shows up as "two different types with this
name exist" in the route factory; `make check` fails when the workspace's lockfile holds one. A published package has
no such copies: the application installs its peers once.

After a change to an operation, regenerate the module's schema and client:

```bash
dotnet build samples/Billing/Billing.Api
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- \
  --assembly samples/Billing/Billing.Api/bin/Debug/net11.0/Billing.Api.dll \
  --output samples/Billing/rpc-schema.json --ui-package samples/Billing/suite/time-tracking/web
npm --prefix samples/Billing/suite/time-tracking/web run gen:rpc
```

A suite exports from its reference host instead of an application. See
[Packaged modules](../../../../docs/packaged-modules.md).
