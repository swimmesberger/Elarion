import {afterEach, describe, expect, it, vi} from "vitest"
import {act, fireEvent, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {FOLLOW_MS, UpdatesPage} from "../src/UpdatesPage.js"
import {fakeServer, problem, READ, release, renderPage, rollout} from "./harness.js"

const EMPTY = {
  "deviceUpdates.releases.list": () => ({items: []}),
  "deviceUpdates.rollouts.list": () => ({items: []}),
}

afterEach(() => vi.useRealTimers())

describe("the rollouts", () => {
  it("shows how far each is and by which rule it goes", async () => {
    const window = {from: "02:00:00", to: "05:00:00", timeZone: "Europe/Vienna"}
    const server = fakeServer({
      ...EMPTY,
      "deviceUpdates.rollouts.list": () => ({items: [rollout({options: {first: 2, firstDevices: [], atOnce: 10, stopAfter: 3, window}})]}),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    const item = within(await screen.findByRole("listitem", {name: "greenhouse.valve 1.5.0"}))
    expect(item.getByText("Running")).toBeTruthy()
    const bar = item.getByRole("progressbar")
    expect([bar.getAttribute("aria-valuenow"), bar.getAttribute("aria-valuemax")]).toEqual(["5", "20"])
    expect(item.getByText(/First 2, then 10 at once. Stops after 3 failures. Begins from 02:00 to 05:00 \(Europe\/Vienna\)/)).toBeTruthy()
    expect(item.queryByRole("button", {name: "Show failures"})).toBeNull()
  })

  it("says why devices failed, when asked", async () => {
    const server = fakeServer({
      ...EMPTY,
      "deviceUpdates.rollouts.list": () => ({items: [rollout({state: "Failed", progress: {updating: 0, updated: 5, failed: 1, others: 1}})]}),
      "deviceUpdates.rollouts.failures": () => ({items: [{deviceId: "d1", deviceName: "Valve north", error: "flash is full", at: "2026-06-01T11:00:00Z"}]}),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Show failures"}))
    expect(await screen.findByText("flash is full")).toBeTruthy()
    expect(screen.getByText("Valve north")).toBeTruthy()
    expect(screen.getByText("Stopped after failures")).toBeTruthy()
  })

  it("stops one after asking, and reads the rollouts again", async () => {
    let state: "Running" | "Stopped" = "Running"
    const server = fakeServer({
      ...EMPTY,
      "deviceUpdates.rollouts.list": () => ({items: [rollout({state})]}),
      "deviceUpdates.rollouts.stop": () => rollout({state: state = "Stopped"}),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Stop"}))
    const dialog = within(await screen.findByRole("alertdialog", {name: "Stop the rollout of greenhouse.valve 1.5.0?"}))
    expect(server.of("deviceUpdates.rollouts.stop")).toHaveLength(0)
    await userEvent.click(dialog.getByRole("button", {name: "Stop"}))

    expect(await screen.findByRole("button", {name: "Resume"})).toBeTruthy()
    expect(server.of("deviceUpdates.rollouts.stop")[0]!.params).toEqual({id: rollout().id})
  })

  it("follows a running rollout, and rests when none runs", async () => {
    vi.useFakeTimers({shouldAdvanceTime: true})
    let state: "Running" | "Stopped" = "Running"
    const server = fakeServer({...EMPTY, "deviceUpdates.rollouts.list": () => ({items: [rollout({state})]})})
    renderPage(<UpdatesPage/>, {fetch: server.fetch})
    await screen.findByText("Running")

    state = "Stopped"
    await act(() => vi.advanceTimersByTimeAsync(FOLLOW_MS))
    expect(await screen.findByText("Stopped")).toBeTruthy()
    await act(() => vi.advanceTimersByTimeAsync(3 * FOLLOW_MS))
    expect(server.of("deviceUpdates.rollouts.list")).toHaveLength(2)
  })
})

describe("the releases", () => {
  it("starts a rollout with the options the operator chose", async () => {
    const server = fakeServer({
      ...EMPTY,
      "deviceUpdates.releases.list": () => ({items: [release()]}),
      "deviceUpdates.rollouts.start": () => rollout(),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Roll out"}))
    const dialog = within(await screen.findByRole("dialog", {name: "Roll out greenhouse.valve 1.5.0"}))
    await userEvent.type(dialog.getByLabelText("Which ones"), "d1\nd2")
    await userEvent.clear(dialog.getByLabelText("At once"))
    await userEvent.type(dialog.getByLabelText("At once"), "25")
    await userEvent.click(dialog.getByLabelText("Only at a time of the day"))
    fireEvent.change(dialog.getByLabelText("Time zone"), {target: {value: "Europe/Vienna"}})
    await userEvent.click(dialog.getByRole("button", {name: "Start"}))

    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
    expect(server.of("deviceUpdates.rollouts.start")[0]!.params).toEqual({
      releaseId: release().id,
      options: {
        first: 1, firstDevices: ["d1", "d2"], atOnce: 25, stopAfter: 3,
        window: {from: "02:00:00", to: "05:00:00", timeZone: "Europe/Vienna"},
      },
    })
    expect(server.of("deviceUpdates.rollouts.list")).toHaveLength(2)
  })

  it("adds one from the three files, with the manifest as it was signed", async () => {
    const manifest = '{"format":"elarion.device.release.v1",  "kind":"greenhouse.valve"}'
    let wrong = true
    const server = fakeServer({
      ...EMPTY,
      "deviceUpdates.releases.add": () => wrong ? problem(400, "device_update.signature_invalid", "The signature does not fit.") : release(),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Add a release"}))
    const dialog = within(await screen.findByRole("dialog", {name: "Add a release"}))
    const add = dialog.getByRole("button", {name: "Add"}) as HTMLButtonElement
    await userEvent.upload(dialog.getByLabelText(/Image/), new File([new Uint8Array([1, 2, 3])], "valve.bin"))
    await userEvent.upload(dialog.getByLabelText(/Manifest/), new File([manifest], "valve.json", {type: "application/json"}))
    expect(add.disabled).toBe(true)
    await userEvent.upload(dialog.getByLabelText(/Signature/), new File([new Uint8Array([48, 69, 255])], "valve.sig"))
    await userEvent.click(add)
    expect(await dialog.findByText("The signature does not fit.")).toBeTruthy()

    wrong = false
    await userEvent.click(add)
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
    const params = server.of("deviceUpdates.releases.add")[1]!.params
    expect(params).toMatchObject({manifest, signature: "MEX/", image: {data: "AQID"}})
    expect(server.of("deviceUpdates.releases.list")).toHaveLength(2)
  })

  it("sends no file that cannot be a signature, and none that can no longer be read", async () => {
    const server = fakeServer(EMPTY)
    renderPage(<UpdatesPage/>, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Add a release"}))
    const dialog = within(await screen.findByRole("dialog", {name: "Add a release"}))
    const add = dialog.getByRole("button", {name: "Add"})
    await userEvent.upload(dialog.getByLabelText(/Image/), new File([new Uint8Array(3)], "valve.bin"))
    await userEvent.upload(dialog.getByLabelText(/Manifest/), new File(["{}"], "valve.json", {type: "application/json"}))
    await userEvent.upload(dialog.getByLabelText(/Signature/), new File([new Uint8Array(200_000)], "valve.bin"))
    await userEvent.click(add)
    expect((await dialog.findByRole("alert")).textContent).toContain("larger than any signature")

    const gone = new File([new Uint8Array(3)], "valve.sig")
    gone.arrayBuffer = () => Promise.reject(new DOMException("gone", "NotFoundError"))
    await userEvent.upload(dialog.getByLabelText(/Signature/), gone)
    expect(dialog.queryByRole("alert")).toBeNull()
    await userEvent.click(add)
    expect((await dialog.findByRole("alert")).textContent).toContain("could not be read")
    expect(server.of("deviceUpdates.releases.add")).toHaveLength(0)
  })

  it("keeps in the cache what the operations answer", async () => {
    const answer = {items: [release()]}
    const server = fakeServer({...EMPTY, "deviceUpdates.releases.list": () => answer})
    const view = renderPage(<UpdatesPage/>, {fetch: server.fetch})
    await screen.findByText("1.5.0")
    expect(view.queryClient.getQueryData(["deviceUpdates.releases.list", {}])).toEqual(answer)
    expect(view.queryClient.getQueryData(["deviceUpdates.rollouts.list", {}])).toEqual({items: []})
  })

  it("offers neither a rollout nor deleting while one runs, and deletes another after asking", async () => {
    const old = release({id: "0190f3a2-0000-7000-8000-00000000000c", version: "1.4.0", number: 14, models: []})
    const server = fakeServer({
      "deviceUpdates.releases.list": () => ({items: [release(), old]}),
      "deviceUpdates.rollouts.list": () => ({items: [rollout()]}),
      "deviceUpdates.releases.delete": ({id}) => ({id}),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch})

    await screen.findByRole("listitem", {name: "greenhouse.valve 1.5.0"})
    const table = within(await screen.findByRole("table", {name: "Releases"}))
    expect(within(table.getByText("1.5.0").closest("tr")!).queryByRole("button")).toBeNull()
    const row = within(table.getByText("1.4.0").closest("tr")!)
    expect(row.getByText("Every model")).toBeTruthy()
    await userEvent.click(row.getByRole("button", {name: "Delete"}))
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Delete"}))
    await waitFor(() => expect(server.of("deviceUpdates.releases.delete")[0]?.params).toEqual({id: old.id}))
    // Its rollouts are gone with it.
    await waitFor(() => expect(server.of("deviceUpdates.rollouts.list")).toHaveLength(2))
  })
})

describe("who may only read", () => {
  it("sees no action", async () => {
    const server = fakeServer({
      "deviceUpdates.releases.list": () => ({items: [release({id: "0190f3a2-0000-7000-8000-00000000000d"})]}),
      "deviceUpdates.rollouts.list": () => ({items: [rollout()]}),
    })
    renderPage(<UpdatesPage/>, {fetch: server.fetch, permissions: READ})
    await screen.findByRole("table", {name: "Releases"})
    expect(screen.getAllByRole("button").map((button) => button.textContent)).toEqual(["Refresh"])
  })

  it("is told that releases belong to the whole application", async () => {
    const refused = () => problem(403, "device_update.application_wide", "No.")
    const server = fakeServer({"deviceUpdates.releases.list": refused, "deviceUpdates.rollouts.list": refused})
    renderPage(<UpdatesPage/>, {fetch: server.fetch})
    expect(await screen.findAllByText("Releases are the whole application's. Open them in the application's own store.")).toHaveLength(2)
  })
})
