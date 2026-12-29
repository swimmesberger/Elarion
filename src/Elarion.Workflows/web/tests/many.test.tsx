// A change of every run of the filter (FR-020): the number first, then the question, then what became of them.
import {describe, expect, it} from "vitest"
import {screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import type {RunsAddress} from "../src/address.js"
import {RunsPage} from "../src/RunsPage.js"
import {fakeServer, OPERATE, page, renderPage, run, workflow, workflows, type PageOptions} from "./harness.js"

type Answers = Parameters<typeof fakeServer>[0]

function show(address: RunsAddress, answers: Answers, options: Partial<PageOptions> = {}) {
  const server = fakeServer({"workflows.runs.list": () => page([run()]), "workflows.list": () => workflows(workflow()), ...answers})
  return {server, ...renderPage(<RunsPage address={address} onAddress={() => {}}/>, {fetch: server.fetch, ...options})}
}

const offered = () => screen.getByRole("region", {name: "Many at once"}).querySelectorAll("button")
const names = () => [...offered()].map((button) => button.textContent)

describe("a change to many runs", () => {
  it("needs a filter, since the operations refuse an empty one", async () => {
    show({}, {})
    await screen.findByRole("table", {name: "Runs"})
    expect(names()).toEqual(["Let all go on", "Accept the change for all", "Cancel all", "Undo and cancel all"])
    expect([...offered()].every((button) => button.disabled)).toBe(true)
    expect(screen.getByText("Set a filter to change many runs at once.")).toBeTruthy()
  })

  it.each([
    ["Stalled", ["Accept the change for all", "Cancel all", "Undo and cancel all"]],
    ["Failed", ["Let all go on"]],
    ["InTrouble", ["Let all go on", "Cancel all", "Undo and cancel all"]],
  ] as const)("offers what can act on the runs of the filter: %s", async (state, expected) => {
    show({state}, {})
    await screen.findByRole("table", {name: "Runs"})
    expect(names()).toEqual(expected)
  })

  it("offers nothing for runs that succeeded, and only what the person may do", async () => {
    const {unmount} = show({state: "Succeeded"}, {})
    await screen.findByRole("table", {name: "Runs"})
    expect(screen.queryByRole("region", {name: "Many at once"})).toBeNull()
    unmount()

    show({state: "Stalled"}, {}, {permissions: OPERATE.filter((name) => name !== "workflows.runs.cancelMany")})
    await screen.findByRole("table", {name: "Runs"})
    expect(names()).toEqual(["Accept the change for all"])
  })

  it("lets two hundred stalled runs go on after one decision, and says why some do not", async () => {
    const counted = {repaired: 0, notRepaired: [], matched: 200, more: false, next: null}
    const {server, confirms} = show({workflow: "orders.fulfil", state: "Stalled"}, {
      "workflows.runs.acceptChangeMany": ({countOnly}) => countOnly === true ? counted
        : {...counted, repaired: 197, notRepaired: [{code: "workflows.step_undone", count: 2}, {code: "app.other", count: 1}]},
    })
    await userEvent.click(await screen.findByRole("button", {name: "Accept the change for all"}))

    expect(await screen.findByText("197 go on.")).toBeTruthy()
    expect(screen.getByText("Not changed: 2, steps were undone.")).toBeTruthy()
    expect(screen.getByText("Not changed: 1, app.other.")).toBeTruthy()
    expect(confirms.map(({title, confirmLabel}) => [title, confirmLabel])).toEqual([["Go on with the current code for 200 runs?", "Accept for 200"]])
    const filter = {workflow: "orders.fulfil", state: "Stalled"}
    expect(server.of("workflows.runs.acceptChangeMany").map(({params}) => params)).toEqual([{filter, countOnly: true}, {filter}])
  })

  it.each([
    ["Failed", "Let all go on", "Let 1 run go on?"],
    ["Stalled", "Accept the change for all", "Go on with the current code for 1 run?"],
    ["Running", "Cancel all", "Cancel 1 run?"],
    ["Running", "Undo and cancel all", "Undo the steps of 1 run and cancel it?"],
  ] as const)("asks about one run in the singular: %s, %s", async (state, button, title) => {
    const one = {matched: 1, more: false, next: null}
    const repaired = () => ({...one, repaired: 0, notRepaired: []})
    const {confirms} = show({state}, {
      "workflows.runs.retryMany": repaired, "workflows.runs.acceptChangeMany": repaired,
      "workflows.runs.cancelMany": () => ({...one, cancelled: 0, undoing: 0, stopRequested: 0, alreadyEnded: 0, notFound: 0}),
    }, {confirm: () => false})
    await userEvent.click(await screen.findByRole("button", {name: button}))
    await waitFor(() => expect(confirms.map((asked) => asked.title)).toEqual([title]))
  })

  it("changes nothing when the operator says no", async () => {
    const {server} = show({state: "Failed"}, {"workflows.runs.retryMany": () => ({repaired: 0, notRepaired: [], matched: 3, more: false, next: null})}, {confirm: () => false})
    await userEvent.click(await screen.findByRole("button", {name: "Let all go on"}))
    await waitFor(() => expect(screen.queryByText("Counting…")).toBeNull())
    expect(server.of("workflows.runs.retryMany").map(({params}) => params.countOnly)).toEqual([true])
  })

  it("cancels with and without the undos, and goes on when more runs match", async () => {
    const counts = {cancelled: 0, undoing: 0, stopRequested: 0, alreadyEnded: 0, notFound: 0, matched: 1000}
    const {server, confirms} = show({state: "Running"}, {
      "workflows.runs.cancelMany": ({after, undo}) => after === "next-1"
        ? {...counts, undoing: 4, matched: 4, more: false, next: null}
        : {...counts, ...(undo === true ? {undoing: 1000} : {cancelled: 1000}), more: true, next: "next-1"},
    })
    await userEvent.click(await screen.findByRole("button", {name: "Undo and cancel all"}))
    expect(await screen.findByText(/^Cancelled: 0\. Undoing their steps: 1,000\./)).toBeTruthy()
    expect(confirms[0]!.description).toContain("The filter holds more than 1,000")
    expect(confirms[0]!.destructive).toBe(true)

    await userEvent.click(screen.getByRole("button", {name: "Go on with the next runs"}))
    expect(await screen.findByText(/Undoing their steps: 4\./)).toBeTruthy()
    expect(server.of("workflows.runs.cancelMany").at(-1)!.params).toEqual({filter: {state: "Running"}, undo: true, after: "next-1"})

    await userEvent.click(screen.getByRole("button", {name: "Cancel all"}))
    await waitFor(() => expect(server.of("workflows.runs.cancelMany").at(-1)!.params).toEqual({filter: {state: "Running"}, undo: false}))
  })
})
