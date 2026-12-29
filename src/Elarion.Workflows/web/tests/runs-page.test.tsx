// The list of runs: what each waits for or failed at, its filter in the address, and what an empty list means.
import {useState} from "react"
import {describe, expect, it} from "vitest"
import {act, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {toAddress, type RunsAddress} from "../src/address.js"
import {RunsPage} from "../src/RunsPage.js"
import {fakeEvents, fakeServer, page, problem, READ, renderPage, run, workflow, workflows, type PageOptions} from "./harness.js"

const list = () => workflows(workflow())
const error = {kind: "Internal", message: "The carrier did not answer.", code: "carrier.down"} as const

// The page with an address that follows it, as its route keeps it.
function Routed({address, onMove}: { readonly address: RunsAddress; readonly onMove?: (address: RunsAddress) => void }) {
  const [current, setCurrent] = useState(address)
  return <RunsPage address={current} onAddress={(next) => {
    onMove?.(next)
    setCurrent(toAddress(next as Record<string, unknown>))
  }}/>
}

const show = (address: RunsAddress, options: PageOptions) => renderPage(<Routed address={address}/>, options)

describe("the runs", () => {
  it("shows a run by its key, with what it waits for or failed at", async () => {
    const runs = [
      run({key: "A", waitsFor: {kind: "Signal", record: "@signal:approval#1", signal: "approval", jobId: null, until: "2026-06-03T10:00:00Z"}}),
      run({key: "B", waitsFor: {kind: "Job", record: "ship", signal: null, jobId: run().id, until: null}}),
      run({key: "C", error, trouble: {attempts: 3, nextAt: "2026-06-01T15:00:00Z"}}),
      run({key: "D", state: "Stalled", stalledAt: "2026-06-01T15:00:00Z"}),
      run({key: "E", state: "Failed", endedAt: "2026-06-01T15:00:00Z", error}),
      run({key: "F", state: "Cancelled", endedAt: "2026-06-01T15:00:00Z", undoIncomplete: true, error: {...error, message: "The run was cancelled."}}),
    ]
    const server = fakeServer({"workflows.runs.list": () => page(runs), "workflows.list": list})
    show({}, {fetch: server.fetch})

    expect((await screen.findByRole("link", {name: "A"})).getAttribute("href")).toBe(`/workflows/runs/${runs[0]!.id}`)
    const cells = (key: string) => screen.getByRole("link", {name: key}).closest("tr")!.textContent
    expect(cells("A")).toContain("Waits for the signal approval until 3 Jun 2026")
    expect(cells("B")).toContain("Waits for the job of ship")
    expect(cells("C")).toMatch(/In trouble.*The carrier did not answer\..*Attempts: 3, next at 1 Jun 2026/)
    expect(cells("D")).toMatch(/Stalled.*Since 1 Jun 2026/)
    expect(cells("E")).toMatch(/Failed.*The carrier did not answer\./)
    expect(cells("F")).toMatch(/Cancelled.*Not every step was undone\./)
    expect(cells("F")).not.toContain("The run was cancelled.")
    expect(screen.queryByRole("columnheader", {name: "Tenant"})).toBeNull()
  })

  it("names the tenant of each run for a caller who sees those of every tenant", async () => {
    const server = fakeServer({"workflows.runs.list": () => page([run({tenantId: "north"}), run()]), "workflows.list": list})
    show({}, {fetch: server.fetch})
    expect(await screen.findByRole("columnheader", {name: "Tenant"})).toBeTruthy()
    expect(screen.getByText("north")).toBeTruthy()
  })

  it("asks with the filter of the address, and with what is applied, which moves the address", async () => {
    const moves: RunsAddress[] = []
    const server = fakeServer({"workflows.runs.list": () => page([run()]), "workflows.list": list})
    renderPage(<Routed address={{workflow: "orders.fulfil", state: "InTrouble"}} onMove={(next) => moves.push(next)}/>, {fetch: server.fetch})
    await screen.findByRole("table", {name: "Runs"})
    expect(server.of("workflows.runs.list").map(({params}) => params.filter)).toEqual([{workflow: "orders.fulfil", inTrouble: true}])
    expect(await screen.findByRole("combobox", {name: "Workflow"})).toHaveProperty("textContent", "orders.fulfil")

    await userEvent.type(screen.getByLabelText("Key"), "2026-0117")
    await userEvent.click(screen.getByRole("combobox", {name: "State"}))
    await userEvent.click(screen.getByRole("option", {name: "Failed"}))
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    await waitFor(() => expect(server.of("workflows.runs.list").at(-1)!.params.filter).toEqual({workflow: "orders.fulfil", state: "Failed", key: "2026-0117"}))
    expect(moves).toEqual([{workflow: "orders.fulfil", state: "Failed", key: "2026-0117"}])

    await userEvent.click(screen.getByRole("button", {name: "Clear"}))
    await waitFor(() => expect(server.of("workflows.runs.list").at(-1)!.params.filter).toBeUndefined())
    expect((screen.getByLabelText("Key") as HTMLInputElement).value).toBe("")
  })

  it("does not ask again and again for a trace, whose time reaches up to now", async () => {
    const server = fakeServer({"workflows.runs.list": () => page([run()]), "workflows.list": list})
    show({trace: "4bf92f3577b34da6a3ce929d0e0e4736"}, {fetch: server.fetch})
    await screen.findByRole("table", {name: "Runs"})
    await new Promise((resolve) => setTimeout(resolve, 100))
    expect(server.of("workflows.runs.list")).toHaveLength(1)
  })

  it.each([
    [{}, "No workflow has a run: none has run yet, or those that ended were deleted."],
    [{state: "Failed"}, "No run failed."],
    [{state: "Stalled", workflow: "orders.fulfil"}, "No run is stalled."],
    [{state: "Failed", key: "7"}, "No run matches the filter."],
    [{workflow: "orders.fulfil"}, "No run matches the filter."],
  ] as const)("says what an empty list means, and how long ended runs are kept: %o", async (address, expected) => {
    const server = fakeServer({"workflows.runs.list": () => page([]), "workflows.list": list})
    show(address, {fetch: server.fetch})
    expect(await screen.findByText(expected)).toBeTruthy()
    expect(await screen.findByText(/deleted 7 days after it ended, one that failed after 90 days\./)).toBeTruthy()
  })

  it("says that a tenant has to be entered, to a person in none who may not see those of all", async () => {
    const server = fakeServer({
      "workflows.runs.list": () => problem(403, "workflows.tenant_required", "Name a tenant."),
      "workflows.list": () => workflows(workflow({runs: null})),
    })
    show({}, {fetch: server.fetch})
    expect(await screen.findByText("You are in no tenant, and cannot see the runs of all tenants here. Enter a tenant first.")).toBeTruthy()
  })

  it("reads again when a run changes, and offers no change to a person who may only look", async () => {
    const events = fakeEvents()
    const shown = run({key: "A"})
    let state: "Running" | "Succeeded" = "Running"
    const server = fakeServer({"workflows.runs.list": () => page([{...shown, state}]), "workflows.list": list})
    show({state: "Running"}, {fetch: server.fetch, events: events.source, permissions: READ})
    const row = (await screen.findByRole("link", {name: "A"})).closest("tr")!
    expect(screen.queryByRole("region", {name: "Many at once"})).toBeNull()

    state = "Succeeded"
    act(() => events.emit("workflows.changed", {runId: shown.id, runState: "Succeeded", readAgain: false}))
    await waitFor(() => expect(row.textContent).toContain("Succeeded"), {timeout: 2000})
  })
})
