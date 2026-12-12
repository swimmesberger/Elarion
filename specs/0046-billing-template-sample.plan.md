---
type: Plan
title: "Plan 0046: the Billing sample as the template of a full-stack application"
description: "How spec 0046 is built: the packaged time-tracking module's folder and projects inside the Billing sample, the port Clients implements, the event Invoicing consumes, the UI package and its client, the web app's shell, theme and labels, and the tests and checks."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T12:00:00Z }
status: stable
---
# Plan 0046: the Billing sample as the template of a full-stack application

## Order

Built after `feat/ui-picker-fields` (spec 0045, pull request #271) is merged into `main`: the picker fields and `Sheet`
are used by every form here. That branch already moves `clients.list` to a `Search` filter (a declared query with the
prefix as an optional filter) and the invoice form to `ComboboxField` and `DateField`; this plan builds on both.
One branch, `feat/billing-template-sample`; one pull request, or a stack of three if review needs it: backend module,
UI package and pages, README.

## Folder

The packaged module sits in `samples/Billing/suite/time-tracking/`, laid out as `docs/packaged-modules.md` section 4
and the `elarion-module` template lay out a module of a suite. `Acme` stands for the suite's prefix, as on that page.

```
samples/Billing/suite/time-tracking/
  src/Acme.TimeTracking.Contract/   [assembly: ModuleContracts("TimeTracking")]
    Entries.cs                      BookTimeCommand, ListTimeEntriesQuery, TimeEntry, TimeEntryPage
    Tasks.cs                        AddTaskCommand, ListTasksQuery, TimeTask
    Targets.cs                      SearchTargetsQuery, BookingTarget; IBookingTargets [RequiredPort]
    Errors.cs                       TargetUnknown, TaskUnknown [DeclaredError]
    TimeBooked.cs                   integration event
  src/Acme.TimeTracking/            [AppModule("TimeTracking", Schema = "time_tracking")]
    TimeTrackingModule.cs
    Rows.cs                         [SqlRecord] EntryRow, TaskRow (internal)
    Handlers/                       BookTime, ListTimeEntries, AddTask, ListTasks, SearchTargets
    Migrations/V1__create_time_tracking.sql
    elarion-sql-schema.json         the module's snapshot, checked at build
  tests/Acme.TimeTracking.Tests/    ReferenceHost, InstallTests, MissingPortTests, BookTimeTests
  web/                              @acme/time-tracking (UI package, marker, peers)
    src/index.ts                    manifest, routes, labels, BookTimeSheet
    src/routes.tsx                  route factory, default path "time"
    src/TimePage.tsx, BookTimeSheet.tsx, TaskField.tsx
    src/labels.ts                   namespace timeTracking.*
    src/generated/                  the module's client (--module TimeTracking)
  README.md                         what it does, its port, event and settings
```

Operations: `timeTracking.book`, `timeTracking.listEntries`, `timeTracking.addTask`, `timeTracking.listTasks`,
`timeTracking.searchTargets`. Each requires its own permission (ADR-0141); Billing's `GrantAll("admin")` covers them.

`IBookingTargets`: `SearchAsync(string text, int limit, ct)` and `FindAsync(string id, ct)` returning
`BookingTarget(string Id, string Name)`. A target id is a string so the module knows no key type of an application.

Schema `time_tracking`: `tasks(id, target_id, name, unique(target_id, name))`, `entries(id, person, target_id,
target_name, task_id null fk, day date, minutes int check > 0, note text null, booked_at)`. The target's name is copied
at booking so the list needs no port call per row.

`BookTime` resolves the target through the port, checks the task belongs to it, inserts the row and publishes
`TimeBooked(EntryId, Person, TargetId, Day, Minutes)` through the outbox in the same transaction.

## Billing changes

- `Billing.Api.csproj` references `Acme.TimeTracking`; the host adds nothing else (the generated `AddElarion` composes the
  module and registers its stream). `TimeTracking` is added to `[assembly: SwitchableModules]`.
- Clients: `ClientBookingTargets : IBookingTargets` as an internal `[Service]` in the Clients module, a search over
  the clients' names that reuses the declared query behind `clients.list`'s `Search` filter, and a lookup by Guid. `Billing.Application` references `Acme.TimeTracking.Contract`
  only (ELMOD018 keeps it from the implementation).
- Invoicing: a consumer of `TimeBooked` inserts into `booked_time(entry_id key, client_id, day, minutes, invoice_id null)`
  (idempotent on the entry id, also after billing); query `invoices.unbilledTime(ClientId)` sums the rows without an
  invoice, and `invoices.create` sets the invoice on the client's unbilled rows with a declared query that answers the
  rows changed, in its unit of work. The table goes into the application stream as a new
  script, and the snapshot `Billing.Api/elarion-sql-schema.json` is refreshed.
- `Billing.Tests`: a test of the consumer (idempotent, ignores a target that is no Guid) and of the port implementation,
  in the style of the existing tests.

## Web app

- `package.json` adds `"@acme/time-tracking": "file:../suite/time-tracking/web"`; `build:modules` builds it before the app.
- `app.tsx`: `...timeTracking(rootRoute)` beside `...help(rootRoute)`.
- `platform/labels.ts`: `createLabels({ locale: "en-GB", timeZone: "Europe/Vienna", messages: { ...timeTrackingLabels,
  ...billing } })` with one override of a module key, commented.
- `index.css`: the app's own token values, light and `.dark`, a distinct palette instead of the neutral defaults.
- Clients: a row action contributed by the app's own clients module that opens the package's `BookTimeSheet` with the
  client preset as target.
- Invoicing: the invoice sheet shows `invoices.unbilledTime` for the chosen client.
- Every create form opens in a `Sheet` with `CommandForm` and the picker fields (Create client, Create invoice already
  moved by the picker-fields branch).

## Contract and clients

- `rpc-schema.json` re-exported from `Billing.Api` and the web client regenerated (`npm run gen:rpc`).
- The UI package's client: export with `--module TimeTracking` from `Billing.Api` into
  `suite/time-tracking/rpc-schema.json`, generate into `web/src/generated/` with a `gen:rpc` script. In a real suite the
  suite's reference host exports it; the README says so. The client takes the shell's transport.

## Tests and checks

- `Acme.TimeTracking.Tests` (in `Elarion.slnx`): install test, missing-port test, booking scenarios (unknown target,
  foreign task, zero minutes, event written to the outbox), skipped without a container runtime like the template's.
- `Billing.Tests`: consumer and port tests.
- Web: `npm run build` of the web app (builds both packages, then `tsc -b` and `vite build`); the UI package's
  `typecheck`.
- `dotnet build Elarion.slnx -c Release`, `dotnet test` of the touched test projects, `make check`.
- FR-020: the README's regeneration commands run on the finished sample and leave `git status` clean.

## Docs

- `samples/Billing/README.md`: a "Start a new application from this sample" section (copy, rename table, regenerate,
  remove or add a packaged module) and the packaged module in the layout table.
- `docs/packaged-modules.md` section 12: the Billing sample composes a packaged module with backend and UI.
- `CHANGELOG.md`: not needed (no package changes), unless a framework gap is found and fixed on the way; such a gap
  gets its own commit, test and entry.
- `docs/log.md`: entry for the page change.

No ADR: every decision here applies ADRs that exist.
