// The overview: which workflows there are, how their runs stand, and what it says when there is nothing to show.
import {describe, expect, it} from "vitest"
import {act, screen, waitFor, within} from "@testing-library/react"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {shellRecordPages} from "@swimmesberger/elarion-ui-headless/react"
import {WorkflowsPage} from "../src/WorkflowsPage.js"
import {APPROVAL, fakeEvents, fakeServer, idOf, page, renderPage, run, workflow, workflows} from "./harness.js"

const everything = {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true}
const withJobs = createContributionRegistry([
  {name: "Others", contributes: [contribute(shellRecordPages, [{id: "schedule", resource: "jobs.schedules", to: "/jobs/schedules"}])]},
], everything)

const row = (name: string) => screen.getByText(name).closest("tr")!

describe("the workflows", () => {
  it("shows each with its signals and the numbers of its runs, which lead to those runs", async () => {
    const server = fakeServer({"workflows.list": () => workflows(
      workflow({signals: [APPROVAL], runs: {open: 1205, inTrouble: 2, stalled: 200, failed: 0}}),
      workflow({name: "orders.archive", formerNames: ["orders.cleanup"]}),
    )})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch, messages: {"workflows.workflow.orders.fulfil": "Fulfil an order"}})

    const link = async (name: string) => (await screen.findByRole("link", {name})).getAttribute("href")
    expect(await link("Fulfil an order, Running: 1,005")).toBe("/workflows/runs?workflow=orders.fulfil&state=Running")
    expect(await link("Fulfil an order, In trouble: 2")).toBe("/workflows/runs?workflow=orders.fulfil&state=InTrouble")
    expect(await link("Fulfil an order, Stalled: 200")).toBe("/workflows/runs?workflow=orders.fulfil&state=Stalled")
    expect(screen.queryByRole("link", {name: /Failed/})).toBeNull()
    expect(within(row("Fulfil an order")).getByText("approval")).toBeTruthy()
    expect(screen.getByText("orders.fulfil · Orders")).toBeTruthy()
    expect(screen.getByText("Formerly orders.cleanup")).toBeTruthy()
    expect(screen.getByText("A run that succeeded or was cancelled is deleted 7 days after it ended, one that failed after 90 days.")).toBeTruthy()
    // There are open runs, so nobody asks whether there is one.
    expect(server.of("workflows.runs.list")).toEqual([])
  })

  it("leads from the schedule to the jobs page where the person may open it, and shows it otherwise", async () => {
    const schedule = {name: "workflow:reports", cron: "0 6 * * *", timeZone: "Europe/Vienna", every: null, nextAt: "2026-06-02T04:00:00Z", pausedAt: null}
    const server = fakeServer({
      "workflows.list": () => workflows(
        workflow({name: "reports", schedule}),
        workflow({name: "sweep", schedule: {name: "workflow:sweep", cron: null, timeZone: null, every: "00:30:00", nextAt: null, pausedAt: "2026-06-01T00:00:00Z"}}),
      ),
      "workflows.runs.list": () => page([run()]),
    })
    const view = renderPage(<WorkflowsPage/>, {fetch: server.fetch, registry: withJobs})
    expect((await screen.findByRole("link", {name: "0 6 * * * · Europe/Vienna"})).getAttribute("href")).toBe("/jobs/schedules")
    expect(within(row("sweep")).getByText("Paused")).toBeTruthy()
    view.unmount()

    renderPage(<WorkflowsPage/>, {fetch: server.fetch})
    expect(await screen.findByText("0 6 * * * · Europe/Vienna")).toBeTruthy()
    expect(screen.queryByRole("link", {name: /Vienna/})).toBeNull()
    expect(screen.getByText(/^Every 30 minutes/)).toBeTruthy()
  })

  it("says that none has run, where no run is kept at all", async () => {
    const server = fakeServer({"workflows.list": () => workflows(workflow({signals: [APPROVAL]})), "workflows.runs.list": () => page([])})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch})

    expect((await screen.findByText(/^None of them has a run/)).getAttribute("role")).toBe("status")
    expect(screen.getByText("approval")).toBeTruthy()
    expect(server.of("workflows.runs.list").map(({params}) => params)).toEqual([{size: 1}])
  })

  it("does not say so while runs that succeeded are kept, which the numbers do not count", async () => {
    const server = fakeServer({"workflows.list": () => workflows(workflow()), "workflows.runs.list": () => page([run({state: "Succeeded"})])})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch})
    await waitFor(() => expect(server.of("workflows.runs.list")).toHaveLength(1))
    await screen.findByRole("table", {name: "Workflows"})
    expect(screen.queryByText(/^None of them has a run/)).toBeNull()
  })

  it("says that the application has none, and leads to how one is written", async () => {
    const server = fakeServer({"workflows.list": () => workflows()})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch})
    expect(await screen.findByText("The application has no workflow.")).toBeTruthy()
    expect(screen.getByRole("link", {name: "How to write one"}).getAttribute("href")).toContain("/docs/capabilities/workflows")
  })

  it("names a workflow that only stored runs have as unknown to the build", async () => {
    const server = fakeServer({"workflows.list": () => workflows(workflow({name: "orders.old", isKnown: false, module: null, runs: {open: 3, inTrouble: 0, stalled: 3, failed: 0}}))})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch})
    expect(await screen.findByText("Unknown to this build")).toBeTruthy()
    expect(screen.getByRole("link", {name: "orders.old, Stalled: 3"})).toBeTruthy()
  })

  it("shows the workflows without numbers outside a tenant, and says how to see the runs", async () => {
    const server = fakeServer({"workflows.list": () => workflows(workflow({runs: null}))})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch})
    expect(await screen.findByText("orders.fulfil")).toBeTruthy()
    expect(screen.getByText(/Choose the tenant whose runs you want to see/)).toBeTruthy()
    expect(screen.queryByRole("columnheader", {name: "Stalled"})).toBeNull()
    expect(server.of("workflows.runs.list")).toEqual([])
  })

  it("counts again when a run itself changes, and not at each of its steps", async () => {
    const events = fakeEvents()
    let failed = 1
    const server = fakeServer({"workflows.list": () => workflows(workflow({runs: {open: 1, inTrouble: 0, stalled: 0, failed}}))})
    renderPage(<WorkflowsPage/>, {fetch: server.fetch, events: events.source})
    await screen.findByRole("link", {name: "orders.fulfil, Failed: 1"})

    failed = 2
    act(() => events.emit("workflows.changed", {runId: idOf(1), workflow: "orders.fulfil", step: "ship", position: 2, state: "Succeeded", readAgain: false}))
    await new Promise((resolve) => setTimeout(resolve, 700))
    expect(server.of("workflows.list")).toHaveLength(1)

    act(() => events.emit("workflows.changed", {runId: idOf(1), workflow: "orders.fulfil", runState: "Failed", readAgain: false}))
    expect(await screen.findByRole("link", {name: "orders.fulfil, Failed: 2"}, {timeout: 2000})).toBeTruthy()
  })
})
