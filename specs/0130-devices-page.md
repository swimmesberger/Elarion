---
type: Specification
title: "Spec 0130: The operator's page of the devices"
description: "The Devices module ships its page: the devices with their filter, one device with its status, configuration, commands and history, pairing with a code and a QR code, and one extension point where the application adds what it knows about a kind."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T22:00:00Z }
status: stable
---
# Spec 0130: The operator's page of the devices

## Intent

The baseline is the published page [Devices](../docs/capabilities/devices.mdx). The module answers everything a page needs and
no application has that page yet, so each builds the same list, the same dialog with a pairing code and the same line "last heard
3 minutes ago". After this change the Devices module ships its page as the Jobs module does: the application mounts it with one
line and gets a list of its devices, a page per device that follows what happens, and pairing by typing or scanning a code. What
only the application knows about a kind of device, how to draw its status, which buttons it has, it adds at **one extension
point** and builds no second list. It is the fifth slice of [Devices](../docs/devices.md).

```ts
// The application mounts the page.
const routeTree = rootRoute.addChildren([...devices(rootRoute)])

// A module of the application adds what it knows about its kind.
contribute(deviceKinds, [
  {id: "greenhouse.valve", kind: "greenhouse.valve", label: "greenhouse.valve.name", panel: lazy(() => import("./ValvePanel.js"))},
])
```

## User scenarios

### An operator finds a device (P1)

1. Given devices of two kinds, one of them offline, When the operator filters by the offline presence, Then only that one is
   listed, with its name, kind, state, presence, software version and when it was last heard.
2. Given an open list, When a device goes offline, Then the list shows it without a reload.

### An operator looks at one device (P1)

1. Given a device with a status, a configuration, commands and a history, When the operator opens it, Then the page shows whether
   it is there, its versions, its status, whether it runs with the newest configuration or why not, its commands with their
   outcome, and what happened to it, newest first.
2. Given a command that waits, When the operator cancels it, Then the page asks first and then shows it as cancelled.
3. Given an operator who may only read, When they open the device, Then the page offers no change.

### An operator pairs a new device (P1)

1. Given an operator who may create devices, When they give a kind and a name, Then the device exists and the page leads to its
   pairing.
2. Given a pending device, When the operator asks for a code, Then the page shows the code, the same as a QR code, and until when it
   works; and When the device pairs with it, Then the page says so by itself and the code is gone.
3. Given a device that is active, When the operator asks for a code to pair it again, Then the page says that its credential works
   until the new pairing, before it issues one.

### An application adds what it knows about a kind (P1)

1. Given a contribution for a kind with a panel, When a device of that kind is opened, Then the panel is on its page with the
   device and its newest status, and other kinds do not show it.
2. Given a contribution with a text for the QR code, When a code is issued, Then the QR code holds that text, such as the address
   of the device's own setup page with the code in it.

## Requirements

### Operations

- FR-001: `devices.kinds` MUST answer each declared kind with its name, how long it may be silent, whether it has a configuration,
  and the names of its commands; it MUST be in both permission sets and be refused to devices like the other operations.

### The list

- FR-002: The module MUST ship its page as a UI package in the NuGet package `Elarion.Devices`, with a route factory, its labels, its
  manifest with one navigation item, and no brand and no shell.
- FR-003: The list MUST filter by kind, state, presence, software version and text, and page through the devices.
- FR-004: The list MUST offer to create a device only to somebody who may, with the declared kinds to choose from.

### A device

- FR-005: The device's page MUST show its state, presence, last contact, versions, hardware id, its newest status with the time of
  its report, the state of its configuration with the error when applying failed, its commands and its history, and MUST show the
  parts the reader may read and leave out the others.
- FR-006: A status MUST be shown as its members and values when no panel shows it.
- FR-007: The page MUST offer rename, block, unblock, retire, assigning a missing kind, and cancelling a waiting command, each only to
  somebody who may call its operation and in the states that allow it, and MUST ask before blocking, retiring and cancelling.
- FR-008: Older commands and older history MUST be readable from the page.

### Pairing

- FR-009: The page MUST show an issued code as text and as a QR code with the time it works until, and MUST NOT keep it anywhere
  after it is closed or no longer works.
- FR-010: The page MUST say when the device has paired, without a reload, and MUST offer to withdraw a code.
- FR-011: Pairing a chip that is another device already MUST be offered as a choice and off by default.

### The application's part

- FR-012: `deviceKinds` MUST be an extension point with which the application gives a kind a label, a panel on the device's page and the
  text of its QR code; a contribution MUST show only for its kind.
- FR-013: A panel MUST receive the device and its newest status, and MUST be rendered again when either changes.
- FR-014: Labels, the placement of the navigation item and the mount MUST be the application's to change, as for the Jobs module.

### Following

- FR-015: With client events the open list and the open device MUST follow `devices.changed`, and MUST read again after a reconnect and
  when an event says `readAgain`; without client events the page MUST offer a refresh. A contact alone sends no event, so an open page
  MUST also read about once a minute, for when a device was last heard.

### Documentation

- FR-016: The published page MUST say how to mount the page, grant its permissions and add to a kind.

## Success criteria

- SC-001: An application shows its devices to an operator with one line of route and one dependency, and no component of its own.
- SC-002: An operator pairs a device without typing an id, and without leaving the page to see that it worked.

## Out of scope

- Sending a command from the module's page: what a command does is the application's to permit. Its panel has the button.
- Charts of what devices measured, and a map.
- Changing the content of a configuration: the application keeps it and has its form.
- Changes to many devices at once.
- Scanning a QR code with the page: the device or a phone scans it.
