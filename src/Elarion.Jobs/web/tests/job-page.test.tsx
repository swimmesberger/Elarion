import {describe, expect, it} from "vitest"
import {screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {JobPage} from "../src/JobPage.js"
import {fakeServer, job, problem, READ, renderPage} from "./harness.js"

function details(overrides: Parameters<typeof job>[0] = {}, savedState: unknown = null) {
  const shown = job({
    key: "invoice:7",
    lastError: {kind: "Internal", code: "mail.unavailable", message: "mail server down"},
    progress: {percent: 40, text: "page 4 of 10", reportedAt: "2026-06-01T14:01:00Z"},
    ...overrides,
  })
  return {job: shown, command: {invoiceId: 7, to: "a@example.com"}, savedState}
}

describe("a job's detail", () => {
  it("shows the job, its error, its progress with its time, the command and the saved state as JSON", async () => {
    const answer = details({}, {page: 4})
    const server = fakeServer({"jobs.get": () => answer})
    renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch})

    expect(await screen.findByRole("heading", {name: "Job invoices.sendEmail"})).toBeTruthy()
    expect(server.of("jobs.get")[0].params).toEqual({id: answer.job.id})
    expect(screen.getByText("invoice:7")).toBeTruthy()
    expect(screen.getByText("mail server down")).toBeTruthy()
    expect(screen.getAllByRole("term")[0]!.textContent).toBe("Name")
    expect(screen.getByRole("progressbar", {name: "Progress"}).getAttribute("aria-valuenow")).toBe("40")
    expect(screen.getByText("40 % · page 4 of 10")).toBeTruthy()
    expect(screen.getByText(/^Reported /)).toBeTruthy()
    expect(screen.getByRole("region", {name: "Command"}).querySelector("pre")!.textContent)
      .toBe(JSON.stringify(answer.command, null, 2))
    expect(screen.getByRole("region", {name: "Saved state"}).querySelector("pre")!.textContent).toBe('{\n  "page": 4\n}')
  })

  it("shows a postponed job as postponed, with its postponed time beside its limit and its reason", async () => {
    const answer = details({
      state: "Waiting", endedAt: null, lastError: null,
      postponement: {waits: true, count: 30, total: "02:30:00", limit: "1.00:00:00", reason: "The mail service is busy."},
    })
    const server = fakeServer({"jobs.get": () => answer})
    renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch})

    expect(await screen.findByText("Postponed", {selector: "[data-state]"})).toBeTruthy()
    expect(screen.queryByText("Waiting")).toBeNull()
    expect(screen.getByText("2 hrs 30 mins of at most 1 day, 30 times")).toBeTruthy()
    expect(screen.getByText("The mail service is busy.")).toBeTruthy()
    expect(screen.getByText("No error.")).toBeTruthy()
  })

  it("shows a job of an ordered key as blocked, and one that holds the key up with what to do", async () => {
    const behind = details({state: "Waiting", endedAt: null, lastError: null, blocked: true, role: "gateway"})
    const first = renderPage(<JobPage jobId={behind.job.id}/>, {fetch: fakeServer({"jobs.get": () => behind}).fetch})
    expect(await screen.findByText("Blocked", {selector: "[data-state]"})).toBeTruthy()
    expect(screen.getByText(/^Waits behind another job of its key/)).toBeTruthy()
    expect(screen.getByText("gateway")).toBeTruthy()
    first.unmount()

    const failed = details({state: "Failed", holdsKey: true})
    renderPage(<JobPage jobId={failed.job.id}/>, {fetch: fakeServer({"jobs.get": () => failed}).fetch})
    expect(await screen.findByText("Failed", {selector: "[data-state]"})).toBeTruthy()
    expect(screen.getByText(/^Holds up the jobs of its key/)).toBeTruthy()
  })

  it("shows a job that runs again as running, and leaves out a limit the node does not know", async () => {
    const answer = details({
      state: "Running", endedAt: null,
      postponement: {waits: false, count: 2, total: "00:00:20", limit: null, reason: null},
    })
    const server = fakeServer({"jobs.get": () => answer})
    renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch})

    expect(await screen.findByText("Running")).toBeTruthy()
    expect(screen.getByText("20 secs in all, 2 times")).toBeTruthy()
  })

  it("says that there is no such job, in the module's words", async () => {
    const server = fakeServer({"jobs.get": () => problem(404, "jobs.not_found", "Not found")})
    renderPage(<JobPage jobId="0190f3a2-0000-7000-8000-000000000000"/>, {fetch: server.fetch})
    expect((await screen.findByRole("alert")).textContent).toBe("No such job, or not one of yours.")
  })

  it("shows the outcome of a retry in words", async () => {
    const answer = details()
    const server = fakeServer({"jobs.get": () => answer, "jobs.retry": () => ({outcome: "NewerWaits"})})
    renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Retry"}))

    expect(await screen.findByText("Not retried: a newer job of its key waits in its place.")).toBeTruthy()
    expect(server.of("jobs.retry")[0].params).toEqual({id: answer.job.id})
  })

  it("cancels only after the operator confirms, and says that a running job was asked to stop", async () => {
    const answer = details({state: "Running", endedAt: null})
    const server = fakeServer({"jobs.get": () => answer, "jobs.cancel": () => ({outcome: "StopRequested"})})
    let answerOfOperator = false
    const view = renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch, confirm: () => answerOfOperator})

    await userEvent.click(await screen.findByRole("button", {name: "Cancel job"}))
    await waitFor(() => expect(view.confirms).toHaveLength(1))
    expect(server.of("jobs.cancel")).toHaveLength(0)

    answerOfOperator = true
    await userEvent.click(screen.getByRole("button", {name: "Cancel job"}))
    expect(await screen.findByText("The job was asked to stop. It ends as cancelled once its handler stops.")).toBeTruthy()
    expect(server.of("jobs.cancel")).toHaveLength(1)
  })

  it("offers neither retry nor cancel to a caller who holds only the reading permissions", async () => {
    const answer = details()
    const server = fakeServer({"jobs.get": () => answer})
    renderPage(<JobPage jobId={answer.job.id}/>, {fetch: server.fetch, permissions: READ})
    await screen.findByRole("heading", {name: "Job invoices.sendEmail"})
    expect(screen.queryByRole("button", {name: "Retry"})).toBeNull()
    expect(screen.queryByRole("button", {name: "Cancel job"})).toBeNull()
  })
})
