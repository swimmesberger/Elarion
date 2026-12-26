---
type: Plan
title: "Plan 0130: the operator's page of the devices"
description: "How spec 0130 is built: one new operation, a UI package in the module's web folder on the model of the Jobs module's, the files of the page, the QR code encoder, and the test for each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T22:30:00Z }
status: draft
---
# Plan 0130: the operator's page of the devices

The plan for [spec 0130](0130-devices-page.md). It follows how the Jobs module ships its page
([ADR-0214](../docs/decisions/0214-a-module-is-one-folder-with-its-backend-and-its-ui-package-at-every-stage.md),
[ADR-0215](../docs/decisions/0215-a-packaged-module-carries-its-ui-package-in-its-nuget-package.md)) and makes no new decision that is hard to
reverse.

## Server

`devices.kinds` (`ListDeviceKinds`, `src/Elarion.Devices/Operations/DeviceOperations.cs`) reads the declared kinds, their
effective silence limit and the names of their commands from what the host registered; it reads no database.

## The UI package

`src/Elarion.Devices/web`, `@swimmesberger/elarion-devices`, a member of the npm workspace. `Elarion.Devices` packs it, so
`dotnet pack` refuses the package while it is not built, and CI builds it before the .NET build.

- `DevicesPage` with the filter and the dialog for a new device; `DevicePage` with notes, facts, configuration, status or panel,
  `CommandList` and `HistoryList`; `PairingDialog` with `QrCode`; `DeviceActions`.
- `kinds.tsx`: the extension point `deviceKinds`, one point for label, panel and QR text. Three points would make the application
  name the kind three times.
- `follow.ts`: `devices.changed` names the device and the page reads what became of it.
- `pages.tsx`: the module's lists answer `next`, not the page envelope of `useList`, so they grow by a button.
- The pairing code lives in the dialog's state and in no query. While it is open and the host has no client events, the device is
  read every three seconds: somebody stands next to it.

**The QR code** is drawn from `uqr` (MIT, no dependencies, 79 KB unpacked), a peer dependency like the icons. Rejected: an encoder
of our own (error correction and masks are 400 lines nobody wants to own) and an image made by the server (the code would travel
twice and be cached).

## Tests

`src/Elarion.Devices/web/tests`: the pages over a fake server with the module's real client, one test per scenario. The operation is
tested in `DevicesModuleTests`, and the committed `rpc-schema.json` against the module as `Elarion.AotHost` composes it, with the schema tool's own check
(`OperationSchemaGenerationToolTests`).
