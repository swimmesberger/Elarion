---
type: Plan
title: "Plan 0131: firmware updates"
description: "How spec 0131 is built: a seam in Elarion.Devices that the protocol asks for an offer and an image, the package Elarion.Devices.Updates with three tables and a module, the client's checks, vectors, and the test for each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T00:00:00Z }
status: draft
---
# Plan 0131: firmware updates

The plan for [spec 0131](0131-device-updates.md). The decisions and the rejected alternatives are in
[ADR-0281](../docs/decisions/0281-the-build-signs-a-release-and-a-device-is-offered-it-when-it-reports.md).

## Pull requests

1. The seam, the package, the module, the protocol, the client, the vectors and the pages (FR-001 to FR-021, FR-023 to FR-026).
2. The UI package (FR-022), `src/Elarion.Devices.Updates/web`. The module has no client event: a page that reads a running rollout every
   ten seconds needs none, and a rollout takes hours.

## The seam

`IDeviceUpdates` in `Elarion.Devices`: `NextAsync(deviceId, failure)` takes what a device says about its last update and answers the
offer after a report, `OpenImageAsync(deviceId, releaseId)` the image. The protocol of `Elarion.Devices.AspNetCore` asks the seam when
the host has it, writes `update` into the answers of `devices.hello` and `devices.report`, and serves `GET {address}/updates/{id}` with
ranges and the device's token. When the seam throws, the report is answered without an offer: it is stored already.

## The package

`Elarion.Devices.Updates`, on the catalog session like the devices, a migration stream of its own:

- `elarion_device_releases`: id, kind, version, number, models, size, sha256, manifest, signature, image, created. Unique per kind and
  version, and per kind and number.
- `elarion_device_rollouts`: id, release, kind, first, first devices, at once, stop after, window, state, created, changed. Partial unique index: one that runs per release.
- `elarion_device_updates`: one row per rollout and device: state, starts, offered at, ended at, error. Partial index on those under way.

`NextAsync`, after the unit of work that took the report, settles what the report decides in one transaction and offers in a second, so that
it never holds the locks of two rollouts:

1. The device, its version, model and start; the running rollouts of its kind, newest first; none: done, one statement.
2. The first whose release fits the model. The device runs its version: note success if it has a row under way. It runs a release with a
   higher number: nothing.
3. Under the lock of the rollout: the device's row. Failed: nothing. Under way: a start since the offer counts; the third is a failure;
   else the same offer. None: the first, the number at once and the window decide.
4. A failure stops the rollout at its number, or at once while the first are not back. Resuming deletes the rows of those that did not
   return, so failures count from zero.

Rows that are over their hour fail when the next device of the rollout asks, and when an operator reads it: no loop.

## Tests

- The rollout's rules as a table of cases over the store on PostgreSQL, with a clock of the test; several nodes that offer at once.
- Signatures made by `openssl` in the vectors, checked by the server and by the client.
- The protocol and the client over `DeviceProtocolHost`: offer, download in ranges, install, return, success; a wrong signature, a lower
  number, another kind, a wrong digest are refused by the client.
- The Native AOT host: one update of the simulated valve.
