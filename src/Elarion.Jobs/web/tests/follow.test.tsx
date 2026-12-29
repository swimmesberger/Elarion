import {describe, expect, it} from "vitest"
import {act, screen, waitFor} from "@testing-library/react"
import {JobPage} from "../src/JobPage.js"
import {JobsPage} from "../src/JobsPage.js"
import {FOLLOW_DELAY_MS} from "@swimmesberger/elarion-ui-headless/react"
import {JOBS_CHANGED} from "../src/follow.js"
import {fakeEvents, fakeServer, job, page, renderPage} from "./harness.js"

type Shown = ReturnType<typeof job>

// What `jobs.changed` carries of a job as it stands: never its key, its error or its command.
function changed(shown: Shown, overrides: Record<string, unknown> = {}) {
  return {
    id: shown.id,
    name: shown.name,
    queue: shown.queue,
    state: shown.state,
    attempts: shown.attempts,
    progress: shown.progress,
    endedAt: shown.endedAt,
    postponed: shown.postponement?.waits ?? false,
    readAgain: false,
    ...overrides,
  }
}

const readAgain = {readAgain: true}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms))

describe("an open job follows its client events", () => {
  function openJob(shown: Shown, options: { permissions?: readonly string[]; withEvents?: boolean } = {}) {
    let current = shown
    const server = fakeServer({"jobs.get": () => ({job: current, command: {}, savedState: null})})
    const events = fakeEvents()
    const view = renderPage(<JobPage jobId={shown.id}/>, {
      fetch: server.fetch,
      permissions: options.permissions,
      events: options.withEvents === false ? undefined : events.source,
    })
    return {server, events, view, set: (next: Shown) => (current = next)}
  }

  it("reads a job again when the event says another postponement than it shows, though its state and attempts stay", async () => {
    const waiting = job({
      state: "Waiting", attempts: 1, endedAt: null,
      postponement: {waits: true, count: 1, total: "00:05:00", limit: "1.00:00:00", reason: "busy"},
    })
    const {server, events, set} = openJob(waiting)
    expect(await screen.findByText("busy")).toBeTruthy()

    set({...waiting, postponement: null})
    act(() => events.emit(JOBS_CHANGED, changed(waiting, {postponed: false})))

    expect(await screen.findByText("Never postponed.")).toBeTruthy()
    expect(server.of("jobs.get")).toHaveLength(2)
  })

  it("reads the job again when its state changes, and shows the new state", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null})
    const {server, events, set} = openJob(running)
    expect(await screen.findByText("Running")).toBeTruthy()

    const done = {...running, state: "Succeeded" as const, endedAt: "2026-06-01T14:05:00Z"}
    set(done)
    act(() => events.emit(JOBS_CHANGED, changed(done)))

    expect(await screen.findByText("Succeeded")).toBeTruthy()
    expect(server.of("jobs.get")).toHaveLength(2)
  })

  it("takes a progress report into the job without reading it again", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null, progress: {percent: 40, text: "page 4 of 10", reportedAt: "2026-06-01T14:01:00Z"}})
    const {server, events} = openJob(running)
    expect(await screen.findByText("40 % · page 4 of 10")).toBeTruthy()

    act(() => events.emit(JOBS_CHANGED, changed(running, {progress: {percent: 60, text: "page 6 of 10", reportedAt: "2026-06-01T14:02:00Z"}})))

    expect(await screen.findByText("60 % · page 6 of 10")).toBeTruthy()
    expect(server.of("jobs.get")).toHaveLength(1)
  })

  it("ignores another job's change, and reads again on an event that names no job and on a reconnect", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null})
    const {server, events} = openJob(running)
    await screen.findByText("Running")

    act(() => events.emit(JOBS_CHANGED, changed(job({state: "Failed"}))))
    await sleep(FOLLOW_DELAY_MS + 100)
    expect(server.of("jobs.get")).toHaveLength(1)

    act(() => events.emit(JOBS_CHANGED, readAgain))
    await waitFor(() => expect(server.of("jobs.get")).toHaveLength(2))

    act(() => events.reconnect())
    await waitFor(() => expect(server.of("jobs.get")).toHaveLength(3))
  })

  it("ignores an event it cannot read", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null})
    const {server, events} = openJob(running)
    await screen.findByText("Running")

    act(() => events.emit(JOBS_CHANGED, {id: running.id, state: "Exploded"}))
    await sleep(FOLLOW_DELAY_MS + 100)

    expect(server.of("jobs.get")).toHaveLength(1)
  })

  it("subscribes to nothing for a user without the permission of jobs.get, and works without client events", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null})
    const {events} = openJob(running, {permissions: ["jobs.list"]})
    await waitFor(() => expect(events.subscribers(JOBS_CHANGED)).toBe(0))

    const without = openJob(job({state: "Running", attempts: 1, endedAt: null}), {withEvents: false})
    await waitFor(() => expect(without.server.of("jobs.get")).toHaveLength(1))
  })

  it("lets go of its subscription when the page closes", async () => {
    const running = job({state: "Running", attempts: 1, endedAt: null})
    const {events, view} = openJob(running)
    await screen.findByText("Running")
    expect(events.subscribers(JOBS_CHANGED)).toBe(1)

    view.unmount()

    expect(events.subscribers(JOBS_CHANGED)).toBe(0)
  })
})

describe("the jobs list follows the jobs' client events", () => {
  function openList(permissions?: readonly string[]) {
    const server = fakeServer({"jobs.list": () => page([job()])})
    const events = fakeEvents()
    renderPage(<JobsPage/>, {fetch: server.fetch, events: events.source, permissions})
    return {server, events}
  }

  it("reads the list once for many events in a short time", async () => {
    const {server, events} = openList()
    await screen.findByRole("table", {name: "Jobs"})
    expect(server.of("jobs.list")).toHaveLength(1)

    act(() => {
      for (let i = 0; i < 50; i++) events.emit(JOBS_CHANGED, changed(job({state: "Running", endedAt: null})))
    })
    await sleep(FOLLOW_DELAY_MS / 2)
    expect(server.of("jobs.list")).toHaveLength(1)

    await waitFor(() => expect(server.of("jobs.list")).toHaveLength(2), {timeout: 3 * FOLLOW_DELAY_MS})
    await sleep(FOLLOW_DELAY_MS + 100)
    expect(server.of("jobs.list")).toHaveLength(2)
  })

  it("reads the list on an event that names no job, and at once on a reconnect", async () => {
    const {server, events} = openList()
    await screen.findByRole("table", {name: "Jobs"})

    act(() => events.emit(JOBS_CHANGED, readAgain))
    await waitFor(() => expect(server.of("jobs.list")).toHaveLength(2), {timeout: 3 * FOLLOW_DELAY_MS})

    act(() => events.reconnect())
    await waitFor(() => expect(server.of("jobs.list")).toHaveLength(3), {timeout: FOLLOW_DELAY_MS / 2})
  })

  it("subscribes to nothing for a user who may list the jobs but not read one", async () => {
    const {events} = openList(["jobs.list"])
    await screen.findByRole("table", {name: "Jobs"})

    expect(events.subscribers(JOBS_CHANGED)).toBe(0)
  })
})
