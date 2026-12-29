import {describe, expect, it, vi} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {DevicesPage} from "../src/DevicesPage.js"
import {FOLLOW_DELAY_MS} from "@swimmesberger/elarion-ui-headless/react"
import {DEVICES_CHANGED} from "../src/follow.js"
import {device, fakeEvents, fakeServer, NOTHING_ELSE, problem, READ, renderPage} from "./harness.js"

describe("the devices", () => {
  it("shows each device with its kind, state, presence, version and last contact, and leads to it", async () => {
    const shown = device({presence: "Offline"})
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [shown], next: null})})
    renderPage(<DevicesPage/>, {
      fetch: server.fetch, kinds: [{id: "greenhouse.valve", kind: "greenhouse.valve", label: "Water valve"}],
    })

    const link = await screen.findByRole("link", {name: "Valve north"})
    expect(link.getAttribute("href")).toBe(`/devices/${shown.id}`)
    const row = within(link.closest("tr")!)
    for (const text of ["Water valve", "Active", "Offline", "1.4.0"]) expect(row.getByText(text)).toBeTruthy()
    expect(row.getByText(/14:00/)).toBeTruthy()
  })

  it("filters by what the operator chose, once they apply it, and clears it", async () => {
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [], next: null})})
    renderPage(<DevicesPage/>, {fetch: server.fetch})
    expect(await screen.findByText("No device yet.")).toBeTruthy()

    await userEvent.type(screen.getByLabelText("Name or id"), " north ")
    await userEvent.selectOptions(await screen.findByRole("combobox", {name: "Kind"}), "greenhouse.valve")
    await userEvent.selectOptions(screen.getByLabelText("Presence"), "Offline")
    expect(server.of("devices.list")).toHaveLength(1)
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))

    expect(await screen.findByText("No device matches the filter.")).toBeTruthy()
    expect(server.of("devices.list")[1]!.params).toEqual({search: "north", kind: "greenhouse.valve", presence: "Offline", limit: 20})
    await userEvent.click(screen.getByRole("button", {name: "Clear"}))
    expect(await screen.findByText("No device yet.")).toBeTruthy()
  })

  it("reads the next page below the first", async () => {
    const server = fakeServer({
      ...NOTHING_ELSE,
      "devices.list": ({after}) => after === "c1"
        ? {items: [device({name: "Valve south"})], next: null}
        : {items: [device()], next: "c1"},
    })
    renderPage(<DevicesPage/>, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "More devices"}))
    expect(await screen.findByText("Valve south")).toBeTruthy()
    expect(screen.getByText("Valve north")).toBeTruthy()
    expect(screen.queryByRole("button", {name: "More devices"})).toBeNull()
  })

  it("reads again when a device changes, once for many events, and after a reconnect", async () => {
    let presence: "Online" | "Offline" = "Online"
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [device({presence})], next: null})})
    const events = fakeEvents()
    renderPage(<DevicesPage/>, {fetch: server.fetch, events: events.source})
    expect(await screen.findByText("Online", {selector: "[data-presence]"})).toBeTruthy()

    presence = "Offline"
    for (let index = 0; index < 5; index++) events.emit(DEVICES_CHANGED, {id: `d${index}`, state: "Active", presence, readAgain: false})
    expect(await screen.findByText("Offline", {selector: "[data-presence]"})).toBeTruthy()
    expect(server.of("devices.list")).toHaveLength(2)
    events.reconnect()
    await waitFor(() => expect(server.of("devices.list")).toHaveLength(3))
  })

  it("lets a read end when events never pause, and reads once more for them", async () => {
    const events = fakeEvents()
    let answer: (page: unknown) => void = () => undefined
    let slow = false
    const server = fakeServer({
      ...NOTHING_ELSE,
      "devices.list": () => (slow ? new Promise((resolve) => { answer = resolve }) : {items: [device({name: "Before"})], next: null}),
    })
    renderPage(<DevicesPage/>, {fetch: server.fetch, events: events.source})
    await screen.findByText("Before")
    slow = true
    const change = () => events.emit(DEVICES_CHANGED, {id: "d", state: "Active", presence: "Online", readAgain: false})
    change()
    await waitFor(() => expect(server.of("devices.list")).toHaveLength(2), {timeout: 2_000})
    change()
    await new Promise((resolve) => setTimeout(resolve, FOLLOW_DELAY_MS + 200))
    expect(server.of("devices.list")).toHaveLength(2)
    slow = false
    answer({items: [device({name: "After"})], next: null})
    expect(await screen.findByText("After")).toBeTruthy()
    await waitFor(() => expect(server.of("devices.list")).toHaveLength(3), {timeout: 2_000})
  })

  it("shares no cache entry with an application's own query of the list", async () => {
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [device()], next: null})})
    const view = renderPage(<DevicesPage/>, {fetch: server.fetch})
    await screen.findByText("Valve north")
    expect(view.queryClient.getQueryData(["devices.list", {}])).toBeUndefined()
  })

  it("creates a device of a declared kind and opens it", async () => {
    const created = device({state: "Pending", pairedAt: null, name: "Valve east"})
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [], next: null}), "devices.create": () => created})
    const view = renderPage(<DevicesPage/>, {fetch: server.fetch})
    await screen.findByRole("option", {name: "greenhouse.valve"})

    await userEvent.click(screen.getByRole("button", {name: "New device"}))
    const dialog = within(await screen.findByRole("dialog"))
    await userEvent.click(dialog.getByRole("combobox", {name: /Kind/}))
    await userEvent.click(await screen.findByRole("option", {name: "greenhouse.valve"}))
    await userEvent.type(dialog.getByLabelText(/Name/), "Valve east")
    await userEvent.click(dialog.getByRole("button", {name: "Create"}))

    await waitFor(() => expect(view.navigations).toEqual([`/devices/${created.id}`]))
    expect(server.of("devices.create")[0]!.params).toEqual({kind: "greenhouse.valve", name: "Valve east"})
  })

  it("offers no new device and no link to a caller who may only list, and asks for no kinds", async () => {
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => ({items: [device()], next: null})})
    const events = fakeEvents()
    renderPage(<DevicesPage/>, {fetch: server.fetch, permissions: ["devices.list"], events: events.source})
    expect(await screen.findByText("Valve north")).toBeTruthy()
    expect(screen.queryByRole("link", {name: "Valve north"})).toBeNull()
    expect(screen.queryByRole("button", {name: "New device"})).toBeNull()
    expect(server.of("devices.kinds")).toHaveLength(0)
    // The topic asks for devices.get, so the page subscribes to nothing it would be refused.
    expect(events.subscribers(DEVICES_CHANGED)).toBe(0)
  })

  it("says what failed", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {})
    const server = fakeServer({...NOTHING_ELSE, "devices.list": () => problem(403, "forbidden", "Forbidden")})
    renderPage(<DevicesPage/>, {fetch: server.fetch, permissions: READ})
    expect(await screen.findByRole("alert")).toBeTruthy()
  })
})
