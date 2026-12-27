---
type: Specification
title: "Spec 0132: The device example"
description: "The EdgeTelemetry sample gives up its shared device key, its own device table and its hand-made silence alarm for Elarion.Devices, and gains firmware for an ESP32 in C: it pairs, reports, sends readings, takes a configuration, runs a command and updates itself. CI builds the firmware and plays the protocol's vectors against it."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T23:30:00Z }
status: stable
---
# Spec 0132: The device example

## Intent

The baseline is the sample `samples/EdgeTelemetry` and the published pages [Devices](../docs/capabilities/devices.mdx),
[Device updates](../docs/capabilities/device-updates.mdx) and [Device protocol](../docs/reference/device-protocol.mdx). The sample shows how
an application did without `Elarion.Devices`: all devices share one key, a table holds their names, and a durable object per
device notices silence. And nothing shows a firmware author code that speaks the protocol on a real chip, only what it has to say.
After this change the sample uses `Elarion.Devices`, and `samples/EdgeTelemetry/firmware` is an ESP32 that is one of its devices. It is
the seventh and last slice of [Devices](../docs/devices.md).

## User scenarios

### A device sends its readings (P1)

- Given an operator who installs a device "Roof", when they type its code into the firmware's console, then the device pairs and its
  readings arrive under its own id.
- Given a paired device, when it sends a reading, then it cannot choose another device's id.
- Given a request with no credential, when it reads or writes, then it is refused with 401.

### An operator watches and sets a device (P1)

- Given a device that has been silent for 15 minutes, when the operator lists devices, then it is offline.
- Given a connected device, when the operator changes how often it measures, then it measures at the new interval without a restart.
- Given a connected device, when the operator sends `identify`, then its light blinks and the command succeeds when it is done.

### A device gets new firmware (P1)

- Given a release that the build signed and a rollout, when the device reports, then it checks, installs and starts it, and keeps it
  only after the server answered it.
- Given new firmware that does not reach the server, when it restarts, then the old one runs again and says that the update failed.

### Somebody writes firmware of their own (P1)

- Given the example, when they read it, then what concerns the protocol is in files without ESP-IDF, and what concerns the chip in others.
- Given a change of the protocol, when CI runs, then the firmware is built and its protocol part plays the vectors.

## Requirements

The sample:

- FR-001: A device MUST sign in with its own credential of `Elarion.Devices`, and the shared device key MUST be gone.
- FR-002: The sample MUST declare the kind `edge.sensor` with a status, a configuration, the command `identify` and `OfflineAfter` of 15 minutes.
- FR-003: `POST /devices` MUST create the device and the sample's own row about it, the installation, in one unit of work and answer a
  pairing code; the name and the state of a device MUST NOT be kept a second time.
- FR-004: `telemetry.ingest` MUST store readings under the id of the device that calls, over a link, over `POST` and at `/readings`, and MUST
  refuse a caller that is no device.
- FR-005: An operator MUST sign in with an operator key, whose role holds the permissions of the sample's module, `Devices` and
  `DeviceUpdates`; a device MUST hold the permission for `telemetry.ingest` alone.
- FR-006: An operator MUST be able to set how often a device measures, in the same unit of work as the sample's row.
- FR-007: The durable object `DeviceSilence` MUST be gone. The Native AOT check of durable objects MUST NOT be lost with it.
- FR-008: The sample MUST accept releases when a public key is configured, and start without one.
- FR-009: The sample MUST publish with Native AOT without a trim or AOT warning.

The firmware:

- FR-010: It MUST build with ESP-IDF 6.1 for the ESP32 and the ESP32-C3, with warnings as errors, and CI MUST build both.
- FR-011: What concerns the protocol, the parts that decide what to say, what to do with an answer, when to return and whether to install a
  release, MUST NOT depend on ESP-IDF's headers, the network, the clock or the flash.
- FR-012: CI MUST run that part against `vectors.json` and `releases.json`. A vector it does not play MUST be named with the reason.
- FR-013: WLAN, server and pairing code MUST be entered on the serial console and MUST NOT be part of the image, so one signed image fits
  every device.
- FR-014: It MUST store its token before it sends it, repeat a pairing whose answer was lost with the same token, and forget the credential only
  when somebody pairs it again.
- FR-015: It MUST hold a link, return after a random and growing time, and act on the answers of the upgrade and the close statuses as the
  protocol page says.
- FR-016: It MUST keep readings while it has no link, up to a number, with the time they were taken.
- FR-017: It MUST store the last command and its outcome before it reports it, and answer a repeated one from there.
- FR-018: It MUST install a release only after the checks of the protocol page, continue a cut download, and make new firmware permanent only
  after the server answered a hello.
- FR-019: It is an example: Elarion MUST NOT publish it as a component or promise compatibility.

## Success criteria

- SC-001: A firmware author finds each section of the protocol page in one function or file of the example.
- SC-002: The protocol part has fewer than 800 lines.

## Out of scope

- A WLAN setup by access point, Bluetooth or the browser, devices that sleep, Ethernet, and any sensor hardware: the example measures its own
  signal strength and free memory.
- Encrypted flash and secure boot. The page says what they add.
