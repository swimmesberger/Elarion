import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {encode} from "uqr"
import {DevicePage} from "../src/DevicePage.js"
import {DEVICES_CHANGED} from "../src/follow.js"
import {details, fakeEvents, fakeServer, NOTHING_ELSE, problem, renderPage} from "./harness.js"

const CODE = "K7QF-2M9X"
const inAnHour = () => new Date(Date.now() + 3_600_000).toISOString()
const pending = () => details({state: "Pending", presence: "Unknown", pairedAt: null})

/** The dark modules a QR code draws, by which the test compares it with the encoder's own. */
function modules(text: string) {
  return encode(text, {ecc: "M", border: 4}).data.flat().filter(Boolean).length
}

async function issue(open: string) {
  await userEvent.click(await screen.findByRole("button", {name: open}))
  await userEvent.click(within(await screen.findByRole("dialog")).getByRole("button", {name: "Issue a code"}))
  return screen.findByTestId("pairing-code")
}

describe("pairing a device", () => {
  it("shows the code as text and as a QR code, and says by itself that the device paired", async () => {
    let answer = pending()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    const events = fakeEvents()
    const view = renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch, events: events.source})

    expect((await issue("Pair")).textContent).toBe(CODE)
    expect(server.of("devices.issueCode")[0]!.params).toEqual({id: answer.device.id, adoptKnownHardware: false})
    const path = screen.getByRole("img", {name: "The pairing code as a QR code"}).querySelector("path")!.getAttribute("d")!
    expect(path.match(/M/g)).toHaveLength(modules(CODE))
    expect(JSON.stringify(view.queryClient.getQueryCache().getAll().map((query) => query.state.data))).not.toContain(CODE)

    answer = {...answer, device: {...answer.device, state: "Active", pairedAt: "2026-06-01T15:00:00Z"}}
    events.emit(DEVICES_CHANGED, {id: answer.device.id, state: "Active", presence: "Online", readAgain: false})
    expect(await screen.findByText("The device is paired.")).toBeTruthy()
    expect(screen.queryByTestId("pairing-code")).toBeNull()
  })

  it("asks for the device itself while a code is open in a host without client events", async () => {
    let answer = pending()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await issue("Pair")
    answer = {...answer, device: {...answer.device, state: "Active", pairedAt: "2026-06-01T15:00:00Z"}}
    expect(await screen.findByText("The device is paired.", {}, {timeout: 5_000})).toBeTruthy()
  }, 10_000)

  it("puts the text of the kind's contribution into the QR code", async () => {
    const answer = pending()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    const setup = "http://192.168.4.1/setup?code="
    renderPage(<DevicePage deviceId={answer.device.id}/>, {
      fetch: server.fetch, kinds: [{id: "greenhouse.valve", kind: "greenhouse.valve", pairingText: ({code}) => setup + code}],
    })
    await issue("Pair")
    const path = screen.getByRole("img", {name: "The pairing code as a QR code"}).querySelector("path")!.getAttribute("d")!
    expect(path.match(/M/g)).toHaveLength(modules(setup + CODE))
  })

  it("says before it issues a code that a paired device keeps working, and can take a known chip", async () => {
    const answer = details()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Pair again"}))
    const dialog = within(await screen.findByRole("dialog"))
    expect(dialog.getByText(/credential works until somebody pairs/)).toBeTruthy()
    await userEvent.click(dialog.getByRole("checkbox", {name: "The chip may be a device already"}))
    await userEvent.click(dialog.getByRole("button", {name: "Issue a code"}))
    await screen.findByTestId("pairing-code")
    expect(server.of("devices.issueCode")[0]!.params).toEqual({id: answer.device.id, adoptKnownHardware: true})
  })

  it("says that the chip is its earlier device again when the new entry is gone", async () => {
    const answer = pending()
    let gone = false
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => (gone ? problem(404, "device.not_found", "Not found") : answer),
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    const events = fakeEvents()
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch, events: events.source})
    await issue("Pair")
    gone = true
    events.emit(DEVICES_CHANGED, {id: "the-known-device", state: "Active", presence: "Online", readAgain: false})
    expect(await screen.findByText(/is that device again/)).toBeTruthy()
  })

  it("withdraws a code and forgets it", async () => {
    const answer = pending()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer, "devices.revokeCodes": () => ({revoked: true}),
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: inAnHour()}),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await issue("Pair")
    await userEvent.click(screen.getByRole("button", {name: "Withdraw the code"}))
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
    await userEvent.click(screen.getByRole("button", {name: "Pair"}))
    expect(within(await screen.findByRole("dialog")).getByRole("button", {name: "Issue a code"})).toBeTruthy()
    expect(screen.queryByTestId("pairing-code")).toBeNull()
  })

  it("does not show a code that no longer works", async () => {
    const answer = pending()
    const server = fakeServer({
      ...NOTHING_ELSE, "devices.get": () => answer,
      "devices.issueCode": ({id}) => ({code: CODE, deviceId: id, expiresAt: "2026-01-01T00:00:00Z"}),
    })
    renderPage(<DevicePage deviceId={answer.device.id}/>, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Pair"}))
    await userEvent.click(within(await screen.findByRole("dialog")).getByRole("button", {name: "Issue a code"}))
    expect(await screen.findByText("The code no longer works.")).toBeTruthy()
    expect(screen.queryByTestId("pairing-code")).toBeNull()
  })
})
