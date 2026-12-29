import {describe, expect, it} from "vitest"
import {screen, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {JobsHome} from "../src/JobsHome.js"
import {QueuesPage} from "../src/QueuesPage.js"
import {SchedulesPage} from "../src/SchedulesPage.js"
import {fakeServer, problem, READ, renderPage} from "./harness.js"

const queues = {
  queues: [
    {name: "default", waiting: 8, running: 1, oldestOverdueAt: "2026-06-01T09:30:00Z", perNode: 4, acrossNodes: null, priority: 0, weight: 1, pausedAt: null, pauseNote: null, heldUntil: null, holdReason: null},
    {name: "payments", waiting: 2, running: 0, oldestOverdueAt: null, perNode: null, acrossNodes: null, priority: 10, weight: 8, pausedAt: "2026-06-01T09:36:20Z", pauseNote: "provider maintenance", heldUntil: null, holdReason: null},
  ],
}

const schedules = {
  schedules: [
    {name: "invoices.nightly", cron: "0 2 * * *", timeZone: "Europe/Vienna", every: null, isEnabled: true, nextAt: "2026-06-02T00:00:00Z", handledUntil: null, lastJobId: null, pausedAt: null, pauseNote: null, isPaused: false},
  ],
}

describe("the queues", () => {
  it("shows each queue with its counts, limits, priority, weight and pause, and pauses one with a note", async () => {
    const server = fakeServer({"jobs.queues.list": () => queues, "jobs.queues.pause": () => ({})})
    renderPage(<QueuesPage/>, {fetch: server.fetch})
    const table = await screen.findByRole("table", {name: "Queues"})
    await within(table).findByText("payments")
    const [, first, second] = within(table).getAllByRole("row")
    expect(within(first).getByText("4 per node, none across nodes")).toBeTruthy()
    expect(within(table).getByRole("columnheader", {name: "Weight"})).toBeTruthy()
    expect(within(second).getByRole("cell", {name: "8"})).toBeTruthy()
    expect(within(second).getByText("provider maintenance")).toBeTruthy()
    expect(within(second).getByRole("button", {name: "Resume"})).toBeTruthy()

    await userEvent.click(within(first).getByRole("button", {name: "Pause"}))
    await userEvent.type(await screen.findByLabelText("Note"), "until 14:00")
    await userEvent.click(within(screen.getByRole("dialog")).getByRole("button", {name: "Pause"}))

    await screen.findByRole("table", {name: "Queues"})
    expect(server.of("jobs.queues.pause").map((call) => call.params)).toEqual([{name: "default", note: "until 14:00"}])
  })

  it("shows a held queue with the end and the reason of its hold, and lets it be resumed or paused", async () => {
    const [first] = queues.queues
    const held = {...first, heldUntil: "2026-06-01T14:05:00Z", holdReason: "The mail service is busy."}
    const server = fakeServer({"jobs.queues.list": () => ({queues: [held]}), "jobs.queues.resume": () => first})
    renderPage(<QueuesPage/>, {fetch: server.fetch})
    const table = await screen.findByRole("table", {name: "Queues"})

    expect(await within(table).findByText("The mail service is busy.")).toBeTruthy()
    expect(within(table).getByText(/^until .*2026/)).toBeTruthy()
    expect(within(table).getByRole("button", {name: "Pause"})).toBeTruthy()
    await userEvent.click(within(table).getByRole("button", {name: "Resume"}))
    expect(server.of("jobs.queues.resume").map((call) => call.params)).toEqual([{name: "default"}])
  })

  it("says what the refusal jobs.application_wide means", async () => {
    const server = fakeServer({
      "jobs.queues.list": () => queues,
      "jobs.queues.resume": () => problem(403, "jobs.application_wide", "The change holds for the whole application."),
    })
    renderPage(<QueuesPage/>, {fetch: server.fetch})
    const table = await screen.findByRole("table", {name: "Queues"})
    await userEvent.click(await within(table).findByRole("button", {name: "Resume"}))
    expect((await screen.findByRole("alert")).textContent).toBe(
      "This change holds for the whole application, and you are working in one tenant. Make it outside a tenant.")
  })

  it("says what the refusal jobs.tenant_required means, to a person in no tenant (FR-047)", async () => {
    const server = fakeServer({"jobs.queues.list": () => problem(403, "jobs.tenant_required", "The call is in no tenant.")})
    renderPage(<QueuesPage/>, {fetch: server.fetch})
    expect((await screen.findByRole("alert")).textContent).toContain(
      "You are in no tenant. Enter one to see its jobs, or ask for the permission to see those of every tenant.")
  })

  it("offers no pause or resume to a caller who holds only the reading permissions", async () => {
    const server = fakeServer({"jobs.queues.list": () => queues})
    renderPage(<QueuesPage/>, {fetch: server.fetch, permissions: READ})
    await screen.findByText("payments")
    expect(screen.queryByRole("button", {name: "Pause"})).toBeNull()
    expect(screen.queryByRole("button", {name: "Resume"})).toBeNull()
  })

  it("is not shown at all to a caller who may not list the queues", async () => {
    const server = fakeServer({"jobs.queues.list": () => queues})
    renderPage(<QueuesPage/>, {fetch: server.fetch, permissions: ["jobs.list"]})
    expect(screen.queryByRole("table")).toBeNull()
    expect(screen.getByText("You may not look at this.")).toBeTruthy()
    expect(server.calls).toHaveLength(0)
  })
})

describe("the schedules", () => {
  it("shows each schedule with its next time and runs one now", async () => {
    const server = fakeServer({
      "jobs.schedules.list": () => schedules,
      "jobs.schedules.runNow": () => ({id: "0190f3a2-0000-7000-8000-00000000ffff", outcome: "Created"}),
    })
    const view = renderPage(<SchedulesPage/>, {fetch: server.fetch})
    const table = await screen.findByRole("table", {name: "Schedules"})
    expect(await within(table).findByText("0 2 * * * Europe/Vienna")).toBeTruthy()

    await userEvent.click(within(table).getByRole("button", {name: "Run now"}))

    await screen.findByRole("table", {name: "Schedules"})
    expect(server.of("jobs.schedules.runNow").map((call) => call.params)).toEqual([{name: "invoices.nightly"}])
    expect(view.notifications.at(-1)).toEqual({kind: "success", title: "Enqueued a run of invoices.nightly"})
  })

  it("offers no pause or run to a caller who holds only the reading permissions", async () => {
    const server = fakeServer({"jobs.schedules.list": () => schedules})
    renderPage(<SchedulesPage/>, {fetch: server.fetch, permissions: READ})
    await screen.findByText("invoices.nightly")
    expect(screen.queryByRole("button", {name: "Pause"})).toBeNull()
    expect(screen.queryByRole("button", {name: "Run now"})).toBeNull()
  })
})

describe("the module's first page", () => {
  it("shows the first section the caller may read when they may not list the jobs", async () => {
    const server = fakeServer({"jobs.schedules.list": () => schedules})
    renderPage(<JobsHome/>, {fetch: server.fetch, permissions: ["jobs.schedules.list"]})
    expect(await screen.findByRole("table", {name: "Schedules"})).toBeTruthy()
    expect(server.calls.map((call) => call.method)).toEqual(["jobs.schedules.list"])
  })
})
