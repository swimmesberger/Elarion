import {lazy, type ReactNode} from "react"
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import type {SentCommand} from "../src/types.js"
import {DevicePage} from "../src/DevicePage.js"
import {DEVICES_CHANGED} from "../src/follow.js"
import type {DevicePanelProps} from "../src/kinds.js"
import {details, fakeEvents, fakeServer, NOTHING_ELSE, problem, READ, renderPage} from "./harness.js"

function command(overrides: Partial<SentCommand> = {}): SentCommand {
  return {
    id: "0190f3a2-0000-7000-8000-00000000c001", deviceId: "d", name: "water", state: "Waiting", arguments: {litres: 4.5},
    createdAt: "2026-06-01T14:00:00Z", expiresAt: "2026-06-01T15:00:00Z", sentAt: null, endedAt: null, result: null, error: null,
    ...overrides,
  }
}

async function openMenu(item: string) {
  await userEvent.click(await screen.findByRole("button", {name: "Actions"}))
  await userEvent.click(await screen.findByRole("menuitem", {name: item}))
}

describe("one device", () => {
  it("shows what it is, its status by member, its configuration, its commands and its history", async () => {
    const answer = details({}, {
      status: {position: 40, battery: {volts: 3.9}}, statusReportedAt: "2026-06-01T14:00:00Z",
      configuration: {wanted: 3, applied: 2, appliedAt: "2026-06-01T12:00:00Z", failed: 3, failedAt: "2026-06-01T13:00:00Z", error: "No such zone."},
    })
    const server = fakeServer({
      ...NOTHING_ELSE,
      "devices.get": () => answer,
      "devices.commands.list": () => ({items: [command({state: "Failed", error: "stuck", endedAt: "2026-06-01T14:01:00Z"})], next: null}),
      "devices.history": () => ({
        items: [
          {id: 2, source: "Device", kind: "valve.stuck", at: "2026-06-01T14:01:00Z", deviceAt: null, message: "Motor blocked", data: null},
          {id: 1, source: "Elarion", kind: "offline", at: "2026-06-01T13:00:00Z", deviceAt: null, message: null, data: null},
        ],
        next: null,
      }),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})

    expect(await screen.findByRole("heading", {name: "Valve north"})).toBeTruthy()
    const status = within(screen.getByRole("region", {name: "Status"}))
    expect(status.getByText("position").closest("[data-slot=fact]")!.textContent).toContain("40")
    expect(status.getByText(/3\.9/)).toBeTruthy()
    const configuration = within(screen.getByRole("region", {name: "Configuration"}))
    expect(configuration.getByText("The device could not apply version 3.")).toBeTruthy()
    expect(configuration.getByText("No such zone.")).toBeTruthy()
    expect(configuration.getByText("It runs version 2.")).toBeTruthy()
    expect(await within(screen.getByRole("region", {name: "Commands"})).findByText("stuck")).toBeTruthy()
    const history = within(screen.getByRole("region", {name: "History"}))
    expect(await history.findByText("Went offline")).toBeTruthy()
    expect(history.getByText("valve.stuck")).toBeTruthy()
    expect(history.getByText("Motor blocked")).toBeTruthy()
  })

  it.each([
    [{wanted: 3, applied: 3, appliedAt: "2026-06-01T12:00:00Z", failed: null, failedAt: null, error: null}, "The device runs version 3, the newest."],
    [{wanted: 1, applied: null, appliedAt: null, failed: null, failedAt: null, error: null}, "Version 1 waits for the device."],
  ])("says whether it runs with the newest configuration (%#)", async (configuration, text) => {
    const answer = details({}, {configuration})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: fakeServer({...NOTHING_ELSE, "devices.get": () => answer}).fetch})
    expect(await screen.findByText(text)).toBeTruthy()
  })

  it("shows the panel of its kind with its newest status, renders it again, and no panel of another kind", async () => {
    let position = 40
    const answer = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => ({...answer, status: {position}, statusReportedAt: "2026-06-01T14:00:00Z"})})
    const events = fakeEvents()
    const Panel = ({device, status}: DevicePanelProps) => <p>{device.name} stands at {(status as { position: number }).position}</p>
    renderPage(<DevicePage deviceId={answer.device.id}/>, {
      fetch: server.fetch, events: events.source,
      kinds: [
        {id: "greenhouse.valve", kind: "greenhouse.valve", panel: Panel},
        {id: "greenhouse.sensor", kind: "greenhouse.sensor", panel: () => <p>A sensor</p>},
      ],
    })
    expect(await screen.findByText("Valve north stands at 40")).toBeTruthy()
    expect(screen.queryByText("A sensor")).toBeNull()
    expect(screen.queryByRole("region", {name: "Status"})).toBeNull()

    position = 60
    events.emit(DEVICES_CHANGED, {id: "another", state: "Active", presence: "Online", readAgain: false})
    events.emit(DEVICES_CHANGED, {id: answer.device.id, state: "Active", presence: "Online", readAgain: false})
    expect(await screen.findByText("Valve north stands at 60")).toBeTruthy()
    expect(server.of("devices.get")).toHaveLength(2)
  })

  it("cancels a waiting command only after the operator confirms", async () => {
    const answer = details()
    let state: SentCommand["state"] = "Waiting"
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer, "devices.commands.list": () => ({items: [command({state})], next: null}),
      "devices.commands.cancel": () => {
        state = "Cancelled"
        return command({state})
      },
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Cancel command"}))
    expect(server.of("devices.commands.cancel")).toHaveLength(0)
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Cancel command"}))
    expect(await screen.findByText("Cancelled", {selector: "[data-state]"})).toBeTruthy()
    expect(server.of("devices.commands.cancel")[0]!.params).toEqual({commandId: command().id})
  })

  it("blocks after asking, and shows a refusal in the question", async () => {
    const answer = details()
    let refuse = true
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.block": () => refuse ? problem(409, "device.state", "No") : {...answer.device, state: "Blocked"},
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await openMenu("Block")
    const question = within(await screen.findByRole("alertdialog"))
    await userEvent.click(question.getByRole("button", {name: "Block"}))
    expect(await question.findByRole("alert")).toBeTruthy()
    refuse = false
    await userEvent.click(question.getByRole("button", {name: "Block"}))
    await waitFor(() => expect(screen.queryByRole("alertdialog")).toBeNull())
  })

  it("retires only once the operator typed the device's name", async () => {
    const answer = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => answer, "devices.retire": () => ({...answer.device, state: "Retired"})})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await openMenu("Retire")
    const question = within(await screen.findByRole("alertdialog"))
    expect((question.getByRole("button", {name: "Retire"}) as HTMLButtonElement).disabled).toBe(true)
    await userEvent.type(question.getByRole("textbox"), "Valve north")
    await userEvent.click(question.getByRole("button", {name: "Retire"}))
    await waitFor(() => expect(server.of("devices.retire")).toHaveLength(1))
  })

  it("renames, and offers the kind to a device that has none", async () => {
    const answer = details({needsKind: true, kind: "device"})
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => answer, "devices.rename": () => answer.device})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    expect(await screen.findByText("The device has no kind yet.")).toBeTruthy()
    await openMenu("Rename")
    const dialog = within(await screen.findByRole("dialog"))
    await userEvent.clear(dialog.getByLabelText(/Name/))
    await userEvent.type(dialog.getByLabelText(/Name/), "Valve west")
    await userEvent.click(dialog.getByRole("button", {name: "Rename"}))
    await waitFor(() => expect(server.of("devices.rename")[0]!.params).toEqual({id: answer.device.id, name: "Valve west"}))
    await userEvent.click(await screen.findByRole("button", {name: "Actions"}))
    expect(await screen.findByRole("menuitem", {name: "Set the kind"})).toBeTruthy()
  })

  it("says why a name was refused when the module's rule names no field", async () => {
    const answer = details()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.rename": () => problem(400, "device.name_invalid", "A name may not hold control characters."),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await openMenu("Rename")
    const dialog = within(await screen.findByRole("dialog"))
    await userEvent.click(dialog.getByRole("button", {name: "Rename"}))
    expect(await dialog.findByText("A name may not hold control characters.")).toBeTruthy()
  })

  it("reads all it shows again when the operator refreshes", async () => {
    const answer = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => answer})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await waitFor(() => expect(server.of("devices.history")).toHaveLength(1))
    await userEvent.click(await screen.findByRole("button", {name: "Refresh"}))
    await waitFor(() => {
      for (const method of ["devices.get", "devices.history", "devices.commands.list"]) expect(server.of(method)).toHaveLength(2)
    })
  })

  it("stays while a panel is loaded, and when loading fails", async () => {
    const answer = details()
    let loaded: (module: { default: () => ReactNode }) => void = () => undefined
    const Late = lazy(() => new Promise<{ default: () => ReactNode }>((resolve) => { loaded = resolve }))
    const Broken = lazy(() => Promise.reject(new Error("The file is gone")))
    renderPage(<DevicePage deviceId={answer.device.id}/>, {
      fetch: fakeServer({...NOTHING_ELSE, "devices.get": () => answer}).fetch,
      kinds: [
        {id: "greenhouse.valve", kind: "greenhouse.valve", panel: Late},
        {id: "greenhouse.valve.broken", kind: "greenhouse.valve", panel: Broken},
      ],
    })
    expect(await screen.findByRole("heading", {name: "Valve north"})).toBeTruthy()
    loaded({default: () => <p>The late panel</p>})
    expect(await screen.findByText("The late panel")).toBeTruthy()
    expect(screen.getByRole("heading", {name: "Valve north"})).toBeTruthy()
  })

  it("offers no change to a caller who may only read", async () => {
    const answer = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => answer, "devices.commands.list": () => ({items: [command()], next: null})})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch, permissions: READ})
    expect(await screen.findByText("water")).toBeTruthy()
    for (const name of ["Actions", "Pair again", "Cancel command"]) expect(screen.queryByRole("button", {name})).toBeNull()
  })

  it("leaves out what the caller may not read, and asks for none of it", async () => {
    const answer = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => answer})
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch, permissions: ["devices.get"]})
    expect(await screen.findByRole("heading", {name: "Valve north"})).toBeTruthy()
    expect(screen.queryByRole("region", {name: "History"})).toBeNull()
    expect(screen.queryByRole("region", {name: "Commands"})).toBeNull()
    expect(server.calls.map((call) => call.method)).toEqual(["devices.get"])
  })

  it("says that there is no such device", async () => {
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => problem(404, "device.not_found", "Not found")})
    renderPage(<DevicePage deviceId="gone"/>, {fetch: server.fetch, permissions: ["devices.get"]})
    expect((await screen.findByRole("alert")).textContent).toBe("No such device, or not one of yours.")
  })
})
