---
type: Specification
title: "Spec 0046: the Billing sample as the template of a full-stack application"
description: "What a developer gets from the Billing sample once it shows the whole intended Elarion application: a packaged time-tracking module, backend and UI package, adopted the way a module suite supplies it; the application's own shell, theme, labels and locale on Elarion's UI packages; the picker fields on every form; and a README that walks a new application through copying it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-12T12:00:00Z }
status: stable
---
# Spec 0046: the Billing sample as the template of a full-stack application

The baseline is the [Billing sample](../samples/Billing/README.md) as it is: modules on the SQL tier, a module contract,
events, the generated client, the Aspire app host, a web app on `@swimmesberger/elarion-ui-headless` and
`@swimmesberger/elarion-ui`, and one packaged UI module without a backend (`@billing-sample/help`). The direction is
[Packaged modules](../docs/packaged-modules.md); its time-tracking example becomes code here. The picker fields come
from [spec 0045](0045-ui-picker-fields.md) (pull request #271, branch `feat/ui-picker-fields`); this spec is built after
that branch is merged.

## Intent

A developer who starts a new application on Elarion copies one sample and has the whole intended application: modules
with their handlers, schema and events; a packaged module adopted as a module suite would supply it, its backend by a
reference and the implementation of its required port, its pages by a dependency and one route line; a web app whose
shell, theme, labels and locale are its own while every page renders Elarion's bound components; and a generated
contract that carries every operation to a typed client. The Billing sample becomes that template: it adopts a
domain-neutral time-tracking packaged module that books time against clients, Invoicing reacts to booked time through
an integration event, every form uses the picker fields, and its README says what to copy, what to rename and how to
regenerate.

## User scenarios

### Adopt a packaged module's backend (P1)

The Billing host composes the time-tracking packaged module the way it would compose one from a module suite.

- Given the sample's solution, then the packaged module's folder holds its contract assembly
  (`[assembly: ModuleContracts("TimeTracking")]`), its implementation (`[AppModule("TimeTracking", Schema =
  "time_tracking")]`), its test project and its UI package, and none of them names Billing or any type of it.
- Given the Billing host, when it starts against an empty database, then the module's migration stream creates the
  `time_tracking` schema with its own history, beside the application's stream.
- Given the module's required port for booking targets, when the Billing host starts, then the Clients module's
  implementation supplies the clients as the targets; given a host without an implementation, then it refuses to start
  and names the module and the port.
- Given the module's test project, when its tests run, then the install test composes the module alone in its
  reference host with a stub of the port and passes, and the missing-port test refuses to start.

### Book time in the web app (P1)

A person books time against a client from the application's pages.

- Given the signed-in person, when they open the time page, then a data table lists their time entries with the
  date, the target's name, the task, the duration and the note, newest first, paged by the server.
- Given the book-time sheet, when they search the target field, then it lists the targets the application supplies
  whose names match, and the task field lists the chosen target's tasks.
- Given a target, a date, a duration and an optional task and note, when they book, then the entry appears in the list
  and the shell notifies them; given a target the application does not know, or no duration, then the form shows the
  error on its field.
- Given a target, when they add a task, then it can be chosen for that target's entries.

### Adopt a packaged module's pages (P1)

The web app composes the time-tracking UI package like any dependency.

- Given the web app's dependencies, when it builds, then `elarionUiModules()` finds the UI package by its marker
  `"elarion": { "module": "TimeTracking" }`, its navigation item appears in the shell, and its classes are in the
  built stylesheet.
- Given the web app's route tree, then the module's pages hang under one typed line that calls its route factory.
- Given the UI package, then it calls only the time-tracking operations, through a client generated from a schema of
  that module's operations alone, sent through the shell's transport.
- Given the UI package, then it imports nothing from the web app, and its components use design tokens and Elarion's
  components only.

### React to another module's event (P2)

Invoicing learns of booked time without calling the packaged module.

- Given a booked entry against a client, when the integration event `TimeBooked` is delivered, then Invoicing records
  the time as unbilled for that client.
- Given the invoice sheet for a client with unbilled time, then it shows the client's unbilled hours.
- Given a client with unbilled time, when an invoice is created for the client, then the time is billed and no longer
  unbilled, and time booked afterwards is unbilled until the next invoice.

### Use a packaged module's UI entry from the application's own module (P2)

The application places a packaged module's component where the module cannot know about.

- Given the clients table, when the person opens a client's row actions, then "Book time" opens the module's
  book-time sheet with that client chosen as the target.

### See the application's own look and words (P2)

The application shows its own design on Elarion's components.

- Given the web app's stylesheet, then it sets its own values for the design tokens, light and dark, and no palette
  class appears in the module code.
- Given the shell, then it navigates with the app's router, notifies with the app's toasts, confirms with Elarion's
  dialog, and formats dates and numbers in the app's locale and time zone.
- Given the time-tracking UI package's labels, when the application overrides one of its keys, then the override
  shows and the module's other labels keep their own text.
- Given every form of the sample, then a choice among records is a `ComboboxField`, a day a `DateField`, a duration a
  `DurationField`, and a create form opens in a `Sheet`.

### Start a new application from the sample (P3)

A developer copies the sample to start their application.

- Given the sample's README, then it says which folders to copy, which names to rename (solution, projects,
  namespaces, database, npm names, operation and permission prefixes), how to regenerate the schema snapshot,
  `rpc-schema.json` and the clients, and how to drop the packaged module or add another.
- Given the README's regeneration commands, when they run on an unchanged sample, then the committed files do not
  change.

## Requirements

- **FR-001**: The sample MUST contain a packaged module `TimeTracking` with a contract assembly, an implementation
  assembly with schema `time_tracking` and a migration stream of its own, a test project and a UI package, in one
  folder of its own.
- **FR-002**: No file of the packaged module MUST name Billing, a Billing type or a Billing operation.
- **FR-003**: A time entry MUST hold a person, a target, a date, a duration in whole minutes greater than zero, an
  optional task of the same target and an optional note.
- **FR-004**: The person of a booked entry MUST be the signed-in caller.
- **FR-005**: The packaged module MUST declare a `[RequiredPort]` through which the application supplies booking targets:
  a search by text and a lookup by id.
- **FR-006**: Booking against a target the port does not know, or a task of another target, MUST be refused with a
  declared error named in the generated client.
- **FR-007**: The packaged module MUST publish an integration event `TimeBooked` from its contract assembly when an
  entry is booked, delivered through the outbox.
- **FR-008**: The Billing host MUST compose the packaged module by a project reference alone, and the Clients module
  MUST implement its required port.
- **FR-009**: Invoicing MUST consume `TimeBooked` and record the time as unbilled for the target's client, and an
  operation of Invoicing MUST return a client's unbilled minutes. Creating an invoice MUST bill the client's unbilled
  time in the same unit of work, and a redelivered event of billed time MUST NOT make it unbilled again.
- **FR-010**: The packaged module's test project MUST hold an install test and a missing-port test against a
  reference host that composes the module alone.
- **FR-011**: The packaged module's records and statements MUST be checked against a schema snapshot at build time,
  as Billing's are.
- **FR-012**: The UI package MUST carry the marker `"elarion": { "module": "TimeTracking" }`, export a manifest, a route
  factory, its labels and its book-time sheet, and list React, the router, TanStack Query and Elarion's packages as
  peer dependencies.
- **FR-013**: The UI package MUST call only the operations of TimeTracking, through a client generated from a schema
  exported for that module alone.
- **FR-014**: The UI package MUST NOT import from the web app, and its components MUST style only through design tokens
  and Elarion's components.
- **FR-015**: The web app MUST register the module's routes with one line that calls its route factory.
- **FR-016**: The web app MUST implement the shell contract with `ShellProvider`, with its own navigation, notifications,
  labels, locale and time zone.
- **FR-017**: The web app's stylesheet MUST set its own values for the design tokens, in light and dark, by shadcn/ui's
  names, and MUST NOT override a component's classes to restyle it.
- **FR-018**: The web app MUST merge the module's labels with its own and MAY override any key of the module's
  namespace.
- **FR-019**: Every list page of the sample MUST use `DataTable`, and every create form `CommandForm` inside a `Sheet`
  or dialog, with `ComboboxField`, `DateField` and `DurationField` wherever a field holds a record, a day or a duration.
- **FR-020**: The committed `rpc-schema.json`, the web app's generated client and the UI package's generated client MUST
  match what the README's regeneration commands produce.
- **FR-021**: The sample's README MUST describe how to start a new application from it: what to copy, what to rename,
  how to regenerate, and how to remove or add a packaged module.
- **FR-022**: The sample's .NET projects MUST build in `Elarion.slnx`, its tests MUST pass, and its web app and UI
  packages MUST build and type-check.
- **FR-023**: The tutorial's chapters SHOULD stay true of the sample's Clients and Invoicing modules.

## Success criteria

- **SC-001**: Adopting the packaged module changes no file inside the module's folder: on the backend one reference and
  one implementation of its port, on the frontend one dependency, one route line and one labels entry.
- **SC-002**: A person books time against a client, sees it in their list and sees it as unbilled on the invoice sheet,
  without leaving the web app.
- **SC-003**: A developer following the README reaches a renamed copy of the sample that builds, without reading
  another page.
- **SC-004**: Changing only the token values in the app's stylesheet changes the look of every page, the packaged
  module's included.

## Out of scope

- A module suite repository, publishing the packaged module to NuGet or npm, and the suite's reference shell.
- Billing time into an invoice's lines or its amount: an invoice marks the time it bills, and the amount stays what the
  person enters.
- A person directory port: the person is the caller, so booking for someone else is not offered.
- Timers, approvals, locking past weeks and reports over time entries.
- More than one locale, and the suite test that every label exists in every locale.
- Changes to the `samples/TimeTracking` sample or to the `elarion-module` template.
- Changes to the tutorial's text beyond what FR-023 needs.

## Decisions

- [ADR-0140](../docs/decisions/0140-the-module-model.md): the module model, contract assemblies, derived dependencies.
- [ADR-0143](../docs/decisions/0143-module-migration-streams.md): the module's migration stream.
- [ADR-0153](../docs/decisions/0153-required-ports-and-extension-points.md): the required port for booking targets.
- [ADR-0162](../docs/decisions/0162-an-operation-belongs-to-one-module.md): the schema and client of one module's
  operations.
- [ADR-0163](../docs/decisions/0163-module-tooling.md): the module template's shape, the install and missing-port tests.
- [ADR-0165](../docs/decisions/0165-ui-module-discovery-and-route-factories.md): the marker, the Vite plugin, the
  route factory.
- [ADR-0112](../docs/decisions/0112-elarion-ships-ui-components.md) and
  [ADR-0148](../docs/decisions/0148-ui-state-lives-in-the-headless-package.md): the UI packages and the shell contract.
