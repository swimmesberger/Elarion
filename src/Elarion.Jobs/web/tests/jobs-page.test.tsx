import {describe, expect, it} from "vitest"
import {fireEvent, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {JobsPage} from "../src/JobsPage.js"
import {fakeServer, job, page, renderPage} from "./harness.js"

describe("the jobs list", () => {
  it("shows each job with its id, name, queue, state, attempts, shortened error and progress", async () => {
    const failed = job({
      name: "invoices.sendEmail",
      queue: "mail",
      lastError: {kind: "Internal", code: "mail.unavailable", message: `mail server down ${"x".repeat(200)}`},
    })
    const running = job({state: "Running", endedAt: null, progress: {percent: 40, text: "page 4 of 10", reportedAt: "2026-06-01T14:01:00Z"}})
    const server = fakeServer({"jobs.list": () => page([failed, running])})
    renderPage(<JobsPage/>, {fetch: server.fetch})

    const table = await screen.findByRole("table", {name: "Jobs"})
    await within(table).findByText("40 % · page 4 of 10")
    const rows = within(table).getAllByRole("row")
    const first = within(rows[1])
    expect(first.getByRole("link", {name: failed.id.slice(0, 8)}).getAttribute("href")).toBe(`/jobs/${failed.id}`)
    expect(first.getByText("mail")).toBeTruthy()
    expect(first.getByText("Failed")).toBeTruthy()
    expect(first.getByText("3")).toBeTruthy()
    const error = first.getByTitle(failed.lastError!.message)
    expect(error.textContent!.length).toBe(80)
    expect(error.textContent!.endsWith("…")).toBe(true)
    expect(within(rows[2]).getByText("40 % · page 4 of 10")).toBeTruthy()
    // How long ago the job was enqueued, and when exactly.
    expect(first.getAllByText(/ago$/).length).toBe(2)
    expect(first.getAllByText("1 Jun 2026, 14:00").length).toBeGreaterThan(0)
    expect(server.of("jobs.list")[0].params).toEqual({size: 20})
  })

  it("shows a postponed job as postponed with its reason, and not as failed", async () => {
    const postponed = job({
      state: "Waiting", endedAt: null,
      postponement: {waits: true, count: 1, total: "00:05:00", limit: "1.00:00:00", reason: "The mail service is busy."},
    })
    const waiting = job({state: "Waiting", endedAt: null, postponement: {...postponed.postponement!, waits: false}})
    const server = fakeServer({"jobs.list": () => page([postponed, waiting])})
    renderPage(<JobsPage/>, {fetch: server.fetch})

    const table = await screen.findByRole("table", {name: "Jobs"})
    expect(await within(table).findByText("The mail service is busy.")).toBeTruthy()
    const [, first, second] = within(table).getAllByRole("row")
    expect(within(first).getByText("Postponed").className).toContain("text-warning")
    expect(within(second).getByText("Waiting")).toBeTruthy()
  })

  it("sends the filter it was given as the request of jobs.list, and nothing for a cleared one", async () => {
    const server = fakeServer({"jobs.list": () => page([job()])})
    renderPage(<JobsPage/>, {fetch: server.fetch})
    await screen.findByRole("table", {name: "Jobs"})

    await userEvent.type(screen.getByLabelText("Name"), "invoices.sendEmail")
    await userEvent.selectOptions(screen.getByLabelText("State"), "Failed")
    fireEvent.change(screen.getByLabelText("Ended from"), {target: {value: "2026-06-01T14:00"}})
    fireEvent.change(screen.getByLabelText("Ended before"), {target: {value: "2026-06-01T15:00"}})
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))

    await waitFor(() => expect(server.of("jobs.list").at(-1)?.params).toEqual({
      filter: {
        name: "invoices.sendEmail",
        state: "Failed",
        endedFrom: "2026-06-01T14:00:00.000Z",
        endedBefore: "2026-06-01T15:00:00.000Z",
      },
      size: 20,
    }))

    await userEvent.click(screen.getByRole("button", {name: "Clear"}))
    await waitFor(() => expect(server.of("jobs.list").at(-1)?.params).toEqual({size: 20}))
  })

  it("pages by cursor: the next page goes on after the page's end cursor, keeping the filter", async () => {
    const server = fakeServer({
      "jobs.list": (params) => params.after === undefined
        ? page([job()], {hasNext: true, endCursor: "cursor-1"})
        : page([job({name: "reports.build"})], {hasPrevious: true}),
    })
    renderPage(<JobsPage/>, {fetch: server.fetch})
    await screen.findByRole("table", {name: "Jobs"})
    await userEvent.type(screen.getByLabelText("Queue"), "mail")
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    await waitFor(() => expect(server.of("jobs.list").at(-1)?.params.filter).toEqual({queue: "mail"}))

    await userEvent.click(await screen.findByRole("button", {name: "Next page"}))

    expect(await screen.findByText("reports.build")).toBeTruthy()
    expect(server.of("jobs.list").at(-1)?.params).toEqual({filter: {queue: "mail"}, size: 20, after: "cursor-1"})
  })

  it("offers no change to a caller who holds only the reading permissions, and no link to a job they may not read", async () => {
    const listed = job()
    const server = fakeServer({"jobs.list": () => page([listed])})
    renderPage(<JobsPage/>, {fetch: server.fetch, permissions: ["jobs.list"]})
    await screen.findByText(listed.id.slice(0, 8))
    expect(screen.queryByRole("button", {name: "Retry all"})).toBeNull()
    expect(screen.queryByRole("button", {name: "Cancel all"})).toBeNull()
    expect(screen.queryByRole("link", {name: listed.id.slice(0, 8)})).toBeNull()
    expect(screen.queryByRole("navigation", {name: "Sections"})).toBeNull()
  })

  it("offers the sections the caller may read", async () => {
    const server = fakeServer({"jobs.list": () => page([])})
    renderPage(<JobsPage/>, {fetch: server.fetch, permissions: ["jobs.list", "jobs.schedules.list"]})
    const sections = await screen.findByRole("navigation", {name: "Sections"})
    expect(within(sections).getAllByRole("link").map((link) => [link.textContent, link.getAttribute("href")])).toEqual([
      ["Jobs", "/jobs"],
      ["Schedules", "/jobs/schedules"],
    ])
  })

  it("takes every text from labels the application can replace", async () => {
    const server = fakeServer({"jobs.list": () => page([job({state: "Waiting"})])})
    renderPage(<JobsPage/>, {
      fetch: server.fetch,
      messages: {"jobs.page.title": "Aufträge", "jobs.state.Waiting": "Wartet", "jobs.retryMany.open": "Alle wiederholen"},
    })
    expect(await screen.findByRole("heading", {name: "Aufträge"})).toBeTruthy()
    expect(await screen.findByText("Wartet")).toBeTruthy()
    expect(screen.getByRole("button", {name: "Alle wiederholen"})).toBeTruthy()
  })
})
