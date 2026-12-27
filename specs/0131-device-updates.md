---
type: Specification
title: "Spec 0131: Firmware updates"
description: "Elarion.Devices.Updates keeps signed releases of device software and rolls one out: a few devices first, then a number at once, inside a time window, stopping by itself after failures. The device is offered the newest release when it reports, checks the signature itself, and has succeeded once it returns with the new version."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T23:00:00Z }
status: stable
---
# Spec 0131: Firmware updates

## Intent

The baseline is the published page [Devices](../docs/capabilities/devices.mdx). A device reports the version it runs, and nothing
in Elarion can change it: an application that sells hardware builds the upload, the download, the list of who has what and the
care not to break a hundred devices at once itself, or goes without. After this change a package, `Elarion.Devices.Updates`,
keeps **releases** and runs **rollouts**. The build signs a release and the device checks the signature, so a server that is
broken into cannot install software of its own. An update is **a wanted version, not a command**: a device that was off for a
month gets the newest release and none in between. It is the sixth slice of [Devices](../docs/devices.md).

```csharp
services.AddElarionDeviceUpdates(options => options.PublicKeys.Add(File.ReadAllText("release-key.pub.pem")));
```

```bash
# In the build: describe the image, sign the description, hand both over with the image.
jq -nc --arg sha256 "$(sha256sum valve.bin | cut -d' ' -f1)" --argjson size "$(stat -c %s valve.bin)" \
  '{format: "elarion.device.release.v1", kind: "greenhouse.valve", version: "1.5.0", number: 15, models: ["valve-r3"], size: $size, sha256: $sha256}' \
  | tr -d '\n' > valve.json
openssl dgst -sha256 -sign release-key.pem -out valve.sig valve.json
```

## User scenarios

### A new release reaches the devices (P1)

- Given a release and a rollout of it, when a device of its kind and hardware model that runs another version reports, then the
  answer holds the release, and the device downloads the image with its token, checks it, installs it and restarts.
- Given a device that was offered a release, when it returns with that version, then it counts as updated.
- Given a device that was off while three releases were rolled out, when it returns, then it is offered the newest alone.

### A bad release stops by itself (P1)

- Given a rollout past its first devices that stops after 3 failures, when the third device fails, then no further device is offered the release, and an
  operator sees why each failed.
- Given a rollout whose first device fails, when it reports the failure, then the rollout stops at once.
- Given a device whose new software does not start, when it returns with the old version three times, then it counts as failed.

### An operator is careful (P1)

- Given a rollout with 2 devices first and 10 at once, when it starts, then two devices get the release, and the others only once
  both returned with it, ten at a time.
- Given a rollout with a window from 02:00 to 05:00, when it is noon, then no device begins an update.

### A server that is broken into (P1)

- Given somebody who controls the server but not the signing key, when they offer an image of their own or an older release, then
  the device refuses it.

### Tests without hardware (P2)

- Given a test host, when a device of `Elarion.Devices.Client` is offered a release, then its callback gets the checked image, and
  the test sees the rollout go on.

## Requirements

Releases:

- FR-001: A release MUST have a manifest, a signature and an image. The manifest MUST be the JSON text the build signed, with the
  format `elarion.device.release.v1`, the kind, the version, a number that rises with each release of the kind, the hardware models
  it fits (all when there are none), and the size and the SHA-256 of the image.
- FR-002: The signature MUST be ECDSA over P-256 with SHA-256 of the manifest's bytes, in DER, as `openssl dgst -sign` writes it.
- FR-003: `AddElarionDeviceUpdates` MUST need at least one public key, and the host MUST refuse to start without one. A private key
  MUST be refused at start.
- FR-004: Adding a release MUST fail when no public key fits its signature, when size or digest do not fit the image, when its kind
  is not declared, or when its kind has a release with the same version or number.
- FR-005: The image MUST be at most 8 MB, and MUST be stored and deleted together with its release.
- FR-006: A release MUST NOT change. One of which no rollout runs MUST be deletable, with its image and its rollouts.

Rollouts:

- FR-007: A rollout MUST offer one release, and MUST have: how many devices come first or which, how many may update at once, how many
  failures stop it, and optionally a window of the day in a time zone. At most one rollout of a release MUST run at a time.
- FR-008: Devices beyond the first MUST NOT be offered the release until all of the first returned with it. A device that runs a higher
  release MUST NOT be named to be first, and MUST NOT be waited for when it gets one later.
- FR-009: No more devices than allowed at once MUST be updating. A device that was offered a release and is not back after an hour,
  unless the host says otherwise, MUST count as failed.
- FR-010: Outside the window no device MUST begin; one that began MAY go on.
- FR-011: A rollout MUST stop when the number of failures is reached or one of the first devices fails, and an operator MUST be able to stop it and to resume it.
  A stopped rollout MUST offer nothing, not even the image. A device that reads the image at that moment MUST get no
  more of it than it was sent already. Resuming MUST give the devices that failed another try and count failures anew; those that
  were installing MUST go on and keep their places.
- FR-012: A device MUST be offered the release of the newest running rollout that fits its kind and hardware model, unless it runs that
  version, or runs a release with a higher number. An update to a lower release that it had begun is then over, and no failure.
- FR-013: A blocked, retired or pending device MUST NOT be offered a release, nor its image.

The device:

- FR-014: The answers of `devices.hello` and `devices.report` MUST hold the offer as `update`, on a link and over HTTP, with the
  release's id, the manifest and the signature; and MUST be offered again while the device runs the old version.
- FR-015: The image MUST be downloadable with the device's token at `updates/{id}` under the address of the device protocol, in ranges, by a
  device it is offered to.
- FR-016: A device MUST count as updated when it reports the release's version. It MUST count as failed when it reports the failure with
  an error of at most 500 characters, or has started three times with the old version since it was offered the release, or reports
  another version after it had returned with the release.
- FR-017: Success, failure and offer MUST be entries of the device history.
- FR-018: The published protocol MUST say what a device checks: the signature with the key built into it, kind, model, that the number is
  higher than its own, size and digest; and that it keeps the new software only once a hello was answered.

The module:

- FR-019: The package MUST have the module `DeviceUpdates` with operations to add, list and delete releases, and to start, list, stop and
  resume rollouts, each with a permission, and the sets `deviceUpdates:read` and `deviceUpdates:operate`. They MUST refuse devices.
- FR-020: A rollout MUST be answered with how many devices are updating, updated and failed, and how many run something else, and its
  failures with the device, its name and the error.
- FR-021: Releases and rollouts MUST be the whole application's: a caller in a tenant MUST be refused.
- FR-022: The module MUST ship a page as a UI package: the releases with their rollouts, their progress and failures, starting, stopping
  and resuming, and adding a release from its three files.

The client:

- FR-023: `DeviceClient` MUST take a public key and a callback for updates, MUST check everything FR-018 names before the callback gets the
  image, and MUST report a failure of either. An image it cannot fetch MUST NOT be reported as a failure of the release.

Hosts:

- FR-024: The package MUST need PostgreSQL and refuse SQLite by name.
- FR-025: A host without the package MUST behave as before, and a device that knows no `update` MUST ignore it.
- FR-026: An application that keeps its own device protocol MUST be able to ask for the offer and open the image from C#.

## Success criteria

- SC-001: An application rolls out new device software with a build step, one line in its host and a click, and writes no table for it.
- SC-002: Whoever controls the server and the database but not the signing key cannot install software on a device, nor bring an older one
  back.
- SC-003: A release that does not start costs at most as many devices as may fail plus those updating at that moment.

## Out of scope

- Groups of devices, percentages and growing rates.
- Differences between two images, and images encrypted for the device.
- Going back to an older release: it is signed again with a higher number.
- Other files of a device, such as models or sounds, and several images in one release.
- Creating or keeping the signing key.
