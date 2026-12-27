---
type: Decision
title: "ADR-0281: The build signs a release of device software, and a device is offered it when it reports"
description: "A release is an image with a manifest the build signs and the device checks, with a number that only rises; an offer is part of the answer to a report, decided per device from the newest running rollout, with no job, no push and no list of targets; the image is a row beside its release."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T00:00:00Z }
status: stable
---
# ADR-0281: The build signs a release of device software, and a device is offered it when it reports

- Status: Accepted (2026-12-27)
- Related: [spec 0131](../../specs/0131-device-updates.md), [Devices](../devices.md),
  [ADR-0280](0280-a-device-is-told-by-rows-over-one-address.md), on which it rests: what a device should become is rows, and a device is
  told by the answer to what it says

## Context

New software is the most dangerous thing an application sends to a device. A command that goes wrong is a wrong watering; an image
that does not start is a drive to every greenhouse. Two questions decide the design: whom does the device trust, and who picks the
devices that go next.

## Decision

1. **The device trusts the build, not the server.** The build signs a **manifest** (kind, version, number, models, size and SHA-256 of the
   image) with ECDSA over P-256. The server stores and forwards the manifest as the text that was signed, so nobody rebuilds a canonical
   form and the device checks the bytes it got. The server has the public key alone and uses it to refuse a wrong upload early.
2. **A number that only rises guards against old releases.** The device refuses a manifest whose number is not higher than its own. Going
   back is signing the old image again with a new number: a decision of whoever holds the key, not a flag the server could set.
3. **An offer is part of the answer to a report.** When a device says hello or reports, the package looks for the newest running rollout
   that fits, and whether it may begin now. The answer holds `update`, on a link and over HTTP alike. An update is not urgent: a device
   reports every few minutes, and a push would only add a second way.
4. **A rollout has no list of targets.** What it keeps is a row per device that began. A device that is off takes no place, one that was
   created yesterday gets the release too, and "the newest and none in between" needs no code.
5. **A device has succeeded when it reports the new version.** Failure is what it says itself, or three starts with the old version since
   the offer, an hour without a word, or another version after it had returned with the new one. The device keeps the new image only after a hello was answered, so an image that cannot reach
   the server undoes itself.
6. **The rollout decides under one lock.** An offer to begin and the end of an update lock the row of the rollout, count, and write. A device
   that has to wait, which most do most of the time, sees that without the lock: it counts first, and takes the lock only when it may begin
   or something is to be noted. The counts look at the devices that began and at those named to be first, not at every device of the kind.
7. **The image is a row beside its release.** An image of a microcontroller is one to four megabytes and there are tens of them. It commits
   and is deleted with its release, is in the same backup, and is read in ranges.

## Trade-offs

- The key is the application's to guard. Who loses it cannot update the devices that trust it; the documentation says to build two public
  keys into the software.
- A device begins up to one report interval after a place is free. A rollout to 500 devices, ten at once and three minutes each, takes two
  and a half hours; that is the point of ten at once.
- Images go through PostgreSQL. 500 downloads of 1.5 MB are 750 MB once per release.
- A wrong first device blocks the others: the first have to return with the release, and one that fails stops the rollout. That is what
  they are for.
- The package builds on the implementation of `Elarion.Devices` and not on a contract, which the analyzer warns of (`ELMOD018`,
  suppressed there): it writes the device's history and its own rows in one transaction, and is of no use without the devices.

## Rejected

- **The image in the blob store.** It would need a package, a container, rights and a collector of orphans for tens of files, and under a store
  per tenant a place that is no tenant's.
- **An update as a device command.** A command expires, is sent once in an order, and waits behind others; a device that returns after a
  month would get three updates.
- **A flag that allows going back.** The server would set it, and the server is what the signature guards against.
- **TUF or Uptane.** Roles, thresholds and expiring metadata protect against a stolen key and a frozen repository. For one application with one
  build they are more to get wrong than they guard; the manifest has a format name, so a later one can replace it.
- **A job that walks the devices.** It would keep a list that is wrong as soon as a device is created, blocked or off.
- **Growing rates and percentages**, as AWS IoT Jobs has them: at 1 to 1,000 devices a first few and a number at once say the same.
