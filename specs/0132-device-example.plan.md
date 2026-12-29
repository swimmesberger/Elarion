---
type: Plan
title: "Plan 0132: the device example"
description: "How spec 0132 is built: the sample moves to Elarion.Devices in one pull request, the ESP-IDF project comes in a second with a protocol part that knows no ESP-IDF, and the test for each requirement."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T23:30:00Z }
status: draft
---
# Plan 0132: the device example

The plan for [spec 0132](0132-device-example.md).

## Pull requests

1. The sample moves to `Elarion.Devices` (FR-001 to FR-009).
2. The firmware, its host test and its builds in CI (FR-010 to FR-019).

## The sample

- **The installation** is a row of the application under the device's id: place, mount, interval, version. A migration of the sample
  drops its old `devices` table. Its devices shared a key and have nothing to pair with, so they are registered again; the readings stay
  under their ids.
- **`RegisterDevice`** is one unit of work: `IDevices.CreateAsync`, the installation, the event, the pairing code. The `[Exclusive]` of the old
  handler is not needed, because `CreateAsync` answers `device.id_taken` by itself.
- **The configuration** is read from the installation by an `IDeviceConfigurationSource`, and `ChangeInstallation` calls `ChangedAsync` when the
  interval differs.
- **Readings** lose their device id. Those of another source come in as a spreadsheet, whose rows name their device.
- **Sign-in**: the devices' scheme is the default and hands a request without a device's credential to the operator's key.
- **Releases** depend on `Telemetry:ReleaseKey`. The program switches the module `DeviceUpdates` from it, so that one setting decides. The schema
  snapshot is written without the key.
- **The Native AOT proof of durable objects** moves to `tests/Elarion.AotHost`: an object with state and an alarm, called by `aot-smoke.sh`. It ran
  only through the trim and AOT analysis before; now the binary's alarm rings.
- **A process has one host of the sample**, because the SQL tier installs its JSON options once per process. The test classes share it, with a
  release key; the start without one is run by the sample's `aot-smoke.sh` on the native binary.

## The firmware

An ESP-IDF project in `samples/EdgeTelemetry/firmware`:

- `components/device`: C with cJSON and mbedTLS and no header of ESP-IDF: `device.c` (what to say, what to do with an answer), `release.c`
  (whether to install), `pairing.c`, `returning.c` (when to come back).
- `main`: WLAN, console, link, readings, flash, light.
- `test`: the component on ESP-IDF's `linux` target, against `tests/device-protocol`.
- `emulator`: the whole firmware in Espressif's QEMU against the sample's native binary. The emulator has an Ethernet chip and no radio, so
  `emulated.c` stands in for `wlan.c`, and the server is reached without TLS. Everything else is the code of a device: flash, the two
  places for the firmware, the bootloader's way back.

## Rejected

- **Keeping the object per device beside the presence of `Elarion.Devices`**, to show a durable object: it would show two answers to one question.
- **A development release key in the repository**: a private key that everybody has signs firmware for everybody who forgot to change it.
- **A component in Espressif's registry**: section 10 of [Devices](../docs/devices.md).

## Tests

| Requirement | Test |
|---|---|
| FR-001, FR-005 | `TelemetryDeviceTests.ADevice_MaySendReadingsAndNothingElse`, `TelemetryApiTests.IngestThenQuery_…` (no and a wrong credential) |
| FR-002, FR-004, FR-006 | `TelemetryDeviceTests.ADevice_PairsSendsReadingsTakesItsIntervalAndBlinks_OverOneLink`, `AnOperator_SendsNoReadings`, `TheKind_IsOfflineAfterAQuarterOfAnHour_AndKnowsIdentify`, `AnIntervalThatNoDeviceCanBeTold_IsNotStored`. That a silent device becomes offline is tested in `tests/Elarion.Tests/Devices/DevicePresenceTests.cs` |
| FR-003 | `TelemetryApiTests.Installation_ChangesThroughTheKeyStatementsAndRefusesAStaleVersion`, `TelemetryDeviceTests.ARegistrationThatFailsHalfway_LeavesNoDevice` |
| FR-007 | `tests/Elarion.AotHost/aot-smoke.sh`, reminders |
| FR-008 | `TelemetryDeviceTests.ADevice_InstallsWhatTheBuildSigned`, `ARelease_AnotherBuildSigned_IsRefused`; without a key `samples/EdgeTelemetry/aot-smoke.sh` |
| FR-009 | the job `NativeAOT sample` in `ci.yml`, which also runs `EdgeTelemetry.Tests` |
| FR-010 | the job `Firmware` in `firmware.yml`, "Build for the ESP32 and the ESP32-C3" |
| FR-011 | the same job builds `components/device` for the `linux` target, where the network and the flash of a chip are missing |
| FR-012 | `firmware/test`: `test_vectors.c`, `test_releases.c` |
| FR-013 | `firmware/emulator/run.sh`, "The first setup, on the console" |
| FR-014, FR-015, FR-017 | `firmware/test/main/test_device.c`; the link, a lost server and a blocked device in `emulator/run.sh`. Not tested: the same code typed twice (`main/console.c`), the waits of `main.c` around `returning.c`. The seconds in `Retry-After` are not read, because the WebSocket client does not show them: the firmware waits 30 to 60 |
| FR-016 | `emulator/run.sh`, "The server goes away and comes back" |
| FR-018 | `test_releases.c`; `emulator/run.sh`, "A release that works" and "A release that crashes". Not tested: continuing a cut download |
| FR-019 | no test: the README says it |
