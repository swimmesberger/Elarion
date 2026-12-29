// One run: why it does not go on, what may be done about it, and that nothing is repeated before the operator saw it.
import {describe, expect, it} from "vitest"
import {act, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {shellRecordPages, shellRelatedLinks} from "@swimmesberger/elarion-ui-headless/react"
import {RunPage} from "../src/RunPage.js"
import type {RunDetails, Workflow} from "../src/types.js"
import {
  APPROVAL, details, fakeEvents, fakeServer, field, idOf, OPERATE, problem, READ, renderPage, run, step, workflow, workflows, type PageOptions,
} from "./harness.js"

const error = {kind: "Internal", message: "The carrier did not answer.", code: "carrier.down"} as const
const everything = {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true}

type Answers = Parameters<typeof fakeServer>[0]

function show(shown: RunDetails | (() => RunDetails), answers: Answers = {}, options: Partial<PageOptions> & { readonly of?: Workflow } = {}) {
  const read = typeof shown === "function" ? shown : () => shown
  const server = fakeServer({"workflows.runs.get": read, "workflows.list": () => workflows(options.of ?? workflow()), ...answers})
  return {server, ...renderPage(<RunPage runId={read().run.id}/>, {fetch: server.fetch, ...options})}
}

const loaded = () => screen.findByRole("region", {name: "Input"})
const buttons = () => screen.getAllByRole("button").map((button) => button.textContent)
const rowOf = (name: string) => within(screen.getByRole("table", {name: "Steps"})).getByText(name).closest("tr")!

describe("a run", () => {
  it("says what it waits for, with its steps, their answers and errors, and the signals it keeps", async () => {
    show(details(
      run({key: "2026-0117", waitsFor: {kind: "Signal", record: "@signal:approval#2", signal: "approval", jobId: null, until: "2026-06-03T10:00:00Z"}}),
      {
        steps: [
          step("reserve", 1, {answer: {shelf: "A-7"}}), step("@signal:approval#1", 2, {kind: "Signal", state: "TimedOut"}), step("@delay#1", 3, {kind: "Delay"}),
          step("charge", 4, {state: "Failed", error}), step("@undo:reserve", 5, {kind: "Undo"}),
          step("@signal:approval#2", 6, {kind: "Signal", state: "Waiting", until: "2026-06-03T10:00:00Z"}),
        ],
        keptSignals: [{name: "changed", sentAt: "2026-06-01T14:05:00Z", value: {line: 3}}],
      },
    ), {}, {messages: {"workflows.workflow.orders.fulfil": "Fulfil an order"}})
    await loaded()

    expect(screen.getByRole("heading", {level: 1}).textContent).toBe("2026-0117")
    expect(screen.getByText(/^Waits for the signal approval until 3 Jun 2026/)).toBeTruthy()
    expect(within(rowOf("reserve")).getByLabelText("Answer").textContent).toContain('"shelf": "A-7"')
    expect(rowOf("Signal approval").textContent).toContain("Timed out")
    expect(rowOf("Signal approval, wait 2").textContent).toMatch(/Waiting.*Until 3 Jun 2026/)
    expect(rowOf("Delay")).toBeTruthy()
    expect(rowOf("Undo of reserve")).toBeTruthy()
    expect(rowOf("charge").textContent).toContain("The carrier did not answer.Internal · carrier.down")
    expect(screen.getByLabelText("changed").textContent).toContain('"line": 3')
    expect(screen.getByRole("region", {name: "Input"}).textContent).toContain('"orderId": 7')
    expect(screen.getAllByText("Fulfil an order")).toHaveLength(2)
  })

  it("says what a run in trouble failed at, how often it was tried and when it is tried again", async () => {
    show(details(run({error, trouble: {attempts: 3, nextAt: "2026-06-01T15:00:00Z"}})))
    await loaded()
    expect(screen.getByText("The last attempt to go on failed")).toBeTruthy()
    expect(screen.getByText("The carrier did not answer.")).toBeTruthy()
    expect(screen.getByText(/^Attempts so far: 3\. It is tried again by itself at 1 Jun 2026/)).toBeTruthy()
    expect(buttons()).toEqual(["Refresh", "Let it go on", "Cancel the run", "Undo and cancel"])
  })

  it("says that no run has the id, and that ended ones are deleted", async () => {
    const server = fakeServer({"workflows.runs.get": () => problem(404, "workflows.not_found", "No run"), "workflows.list": () => workflows(workflow())})
    renderPage(<RunPage runId={idOf(4711)}/>, {fetch: server.fetch})
    expect(await screen.findByText(/^No run has this id\. A run that succeeded or was cancelled is deleted 7 days after it ended/)).toBeTruthy()
  })

  it("offers a person who may only look no way to change it", async () => {
    show(details(run({state: "Stalled", stalledAt: "2026-06-01T15:00:00Z"}), {
      steps: [step("ship", 1)], stall: {reason: "The code asks for 'pack'.", position: 1, repeats: ["ship"]},
    }), {}, {permissions: READ, of: workflow({signals: [APPROVAL]})})
    await loaded()
    expect(screen.getByText("The code asks for 'pack'.")).toBeTruthy()
    expect(buttons()).toEqual(["Refresh"])
  })

  it("shows the job of a step without a link to a person who may not open it", async () => {
    const shown = details(run(), {steps: [step("ship", 1, {
      state: "Waiting", job: {name: "orders.ship", state: "Waiting", attempts: 2, dueAt: "2026-06-01T15:00:00Z", lastError: error},
    })]})
    const {unmount} = show(shown)
    await loaded()
    expect(rowOf("ship").textContent).toMatch(/Job.*orders\.ship.*Waiting, attempts: 2.*Due 1 Jun 2026.*The carrier did not answer\./)
    expect(screen.queryByRole("link", {name: "orders.ship"})).toBeNull()
    unmount()

    const registry = createContributionRegistry([{name: "Others", contributes: [
      contribute(shellRecordPages, [{id: "job", resource: "jobs", to: "/jobs/$id"}]),
      contribute(shellRelatedLinks, [{id: "audit", label: "Audit entries", to: "/audit?resource=$resource&id=$id", needs: ["resource", "id"]}]),
    ]}], everything)
    show(shown, {}, {registry})
    await loaded()
    expect(screen.getByRole("link", {name: "orders.ship"}).getAttribute("href")).toBe(`/jobs/${idOf(901)}`)
    expect(screen.getByRole("link", {name: "Audit entries"}).getAttribute("href")).toBe(`/audit?resource=workflows.runs&id=${shown.run.id}`)
  })

  it("follows the run while it is open: a step that ends on another node shows without a reload", async () => {
    const events = fakeEvents()
    const shown = run()
    let state: "Waiting" | "Succeeded" = "Waiting"
    show(() => details(shown, {steps: [step("ship", 1, {state})]}), {}, {events: events.source})
    await loaded()
    expect(rowOf("ship").textContent).toContain("Waiting")

    state = "Succeeded"
    act(() => events.emit("workflows.changed", {runId: shown.id, step: "ship", position: 1, state: "Succeeded", readAgain: false}))
    await waitFor(() => expect(rowOf("ship").textContent).toContain("Succeeded"), {timeout: 2000})
  })
})

describe("a repair", () => {
  const failed = () => details(run({state: "Failed", endedAt: "2026-06-01T15:00:00Z", error}), {
    steps: [step("reserve", 1), step("charge", 2), step("ship", 3, {state: "Failed", error})],
  })
  const repair = (deleted: string[], previewFingerprint: string | null) =>
    ({from: deleted[0] ?? null, position: 1, deleted, reopened: true, previewFingerprint})

  it("shows which steps run again before it changes anything", async () => {
    const shown = failed()
    const {server} = show(shown, {"workflows.runs.retryFrom": ({preview}) => repair(["charge", "ship"], preview === true ? "f-1" : null)})
    await loaded()
    await userEvent.click(screen.getByRole("button", {name: "Run again from charge"}))

    const dialog = await screen.findByRole("dialog", {name: "Run it again from this step?"})
    expect(within(dialog).getAllByRole("listitem").map((item) => item.textContent)).toEqual(["chargeSucceeded", "shipFailed"])
    expect(within(dialog).getByText("A step that succeeded is among them: it runs a second time.")).toBeTruthy()
    expect(within(dialog).getByText("The run, which has ended, is opened again.")).toBeTruthy()
    const call = {id: shown.run.id, step: "charge", preview: true, previewFingerprint: null}
    expect(server.of("workflows.runs.retryFrom").map(({params}) => params)).toEqual([call])

    await userEvent.click(within(dialog).getByRole("button", {name: "Apply"}))
    expect(await screen.findByText("The run goes on.")).toBeTruthy()
    expect(server.of("workflows.runs.retryFrom")[1]!.params).toMatchObject({id: shown.run.id, step: "charge", previewFingerprint: "f-1"})
    await waitFor(() => expect(server.of("workflows.runs.get").length).toBeGreaterThan(1))
  })

  it("changes nothing when the operator closes the preview", async () => {
    const {server} = show(failed(), {"workflows.runs.retry": () => repair(["ship"], "f-1")})
    await loaded()
    await userEvent.click(screen.getByRole("button", {name: "Let it go on"}))
    const dialog = await screen.findByRole("dialog", {name: "Let the run go on?"})
    expect(within(dialog).queryByText(/runs a second time/)).toBeNull()
    await userEvent.click(within(dialog).getByRole("button", {name: "Cancel"}))
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
    expect(server.of("workflows.runs.retry")).toHaveLength(1)
  })

  it("shows what it would do now when the run went on since the preview", async () => {
    const {server} = show(failed(), {"workflows.runs.retry": ({preview, previewFingerprint}) =>
      preview === true ? repair([], "f-1")
        : previewFingerprint === "f-1" ? problem(409, "preview.changed", "It changed.", {data: repair(["ship"], "f-2")}) : repair(["ship"], null)})
    await loaded()
    await userEvent.click(screen.getByRole("button", {name: "Let it go on"}))
    const dialog = await screen.findByRole("dialog")
    expect(within(dialog).getByText("The run goes on after its last step. No step runs again.")).toBeTruthy()

    await userEvent.click(within(dialog).getByRole("button", {name: "Apply"}))
    expect(await within(dialog).findByRole("status")).toBeTruthy()
    expect(within(dialog).getAllByRole("listitem").map((item) => item.textContent)).toEqual(["shipFailed"])
    await userEvent.click(within(dialog).getByRole("button", {name: "Apply"}))
    expect(await screen.findByText("The run goes on.")).toBeTruthy()
    expect(server.of("workflows.runs.retry").at(-1)!.params.previewFingerprint).toBe("f-2")
  })

  it("starts at the first step that was undone, since the run cannot go on after it", async () => {
    const undone = details(run({state: "Failed", endedAt: "2026-06-01T15:00:00Z", error}), {
      steps: [step("reserve", 1), step("charge", 2), step("ship", 3, {state: "Failed", error}), step("@undo:charge", 4, {kind: "Undo"}), step("@undo:reserve", 5, {kind: "Undo"})],
    })
    const {server} = show(undone, {"workflows.runs.retryFrom": () => repair(["reserve"], "f-1")})
    await loaded()
    expect(screen.getByText(/^Steps of the run were undone/)).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Let it go on"})).toBeNull()
    await userEvent.click(screen.getAllByRole("button", {name: "Run again from reserve"})[0]!)
    await screen.findByRole("dialog")
    expect(server.of("workflows.runs.retryFrom")[0]!.params.step).toBe("reserve")
  })

  it("says why a run is stalled, since when, and what accepting the change repeats", async () => {
    const shown = details(run({state: "Stalled", stalledAt: "2026-06-01T15:00:00Z"}), {
      steps: [step("reserve", 1), step("ship", 2)], stall: {reason: "The code asks for 'pack' where 'ship' is recorded.", position: 2, repeats: ["ship"]},
    })
    const {server} = show(shown, {"workflows.runs.acceptChange": ({preview}) => ({...repair(["ship"], preview === true ? "f-1" : null), reopened: false})})
    await loaded()
    expect(screen.getByText(/^The run is stalled since 1 Jun 2026/)).toBeTruthy()
    expect(screen.getByText("The code asks for 'pack' where 'ship' is recorded.")).toBeTruthy()
    expect(screen.getAllByRole("listitem").map((item) => item.textContent)).toEqual(["shipSucceeded"])

    await userEvent.click(screen.getByRole("button", {name: "Accept the change"}))
    await userEvent.click(within(await screen.findByRole("dialog", {name: "Go on with the current code?"})).getByRole("button", {name: "Apply"}))
    expect(await screen.findByText("The run goes on.")).toBeTruthy()
    expect(server.of("workflows.runs.acceptChange")).toHaveLength(2)
  })

  it("says that the input of a stalled run cannot be read, and offers no change to accept", async () => {
    show(details(run({state: "Stalled", stalledAt: "2026-06-01T15:00:00Z"}), {
      steps: [step("reserve", 1)], stall: {reason: "This build cannot read the stored input of the run.", position: null, repeats: []},
    }))
    await loaded()
    expect(screen.getByText(/^The run is stalled since 1 Jun 2026.*its input cannot be read$/)).toBeTruthy()
    expect(screen.getByText("This build cannot read the stored input of the run.")).toBeTruthy()
    expect(buttons()).not.toContain("Accept the change")
    expect(buttons()).toContain("Cancel the run")
  })

  it("says in the module's words why it was refused, and keeps the sentence that names a step", async () => {
    const answers = [problem(409, "workflows.newer_run", "x"), problem(409, "workflows.step_job_open", "The job of the step 'ship' has not ended.")]
    show(failed(), {"workflows.runs.retry": () => answers.shift()})
    await loaded()
    await userEvent.click(screen.getByRole("button", {name: "Let it go on"}))
    expect(await screen.findByText("The key has a newer run. Repair that one.")).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Let it go on"}))
    expect(await screen.findByText("The job of the step 'ship' has not ended.")).toBeTruthy()
    expect(screen.queryByText("The key has a newer run. Repair that one.")).toBeNull()
  })

  it("repeats nothing of a run that succeeded", async () => {
    show(details(run({state: "Succeeded", endedAt: "2026-06-01T15:00:00Z"}), {steps: [step("ship", 1)]}))
    await loaded()
    expect(buttons()).toEqual(["Refresh"])
  })
})

describe("a cancel", () => {
  it.each([["Cancel the run", false], ["Undo and cancel", true]] as const)("asks first: %s", async (name, undo) => {
    let agree = false
    const shown = run()
    const {server, confirms} = show(details(shown), {"workflows.runs.cancel": () => ({outcome: undo ? "Undoing" : "Cancelled"})}, {confirm: () => agree})
    await loaded()
    await userEvent.click(screen.getByRole("button", {name}))
    expect(server.of("workflows.runs.cancel")).toEqual([])
    agree = true
    await userEvent.click(screen.getByRole("button", {name}))
    expect(await screen.findByText(undo ? "The run undoes its steps and then ends as cancelled." : "The run is cancelled.")).toBeTruthy()
    expect(server.of("workflows.runs.cancel").map(({params}) => params)).toEqual([{id: shown.id, undo}])
    expect(confirms).toHaveLength(2)
  })
})

describe("a signal", () => {
  const waiting = (signal = "approval") => details(run({waitsFor: {kind: "Signal", record: `@signal:${signal}#1`, signal, jobId: null, until: null}}))

  it("is a form of its value for the one the run waits for, which lets the run go on", async () => {
    let shown = waiting()
    const {server} = show(() => shown, {"workflows.runs.signal": () => {
      shown = details({...shown.run, waitsFor: null})
      return {outcome: "Accepted"}
    }}, {of: workflow({signals: [APPROVAL]}), messages: {"workflows.workflow.orders.fulfil.signal.approval.granted.label": "Approved"}})
    const form = await screen.findByRole("region", {name: "Send the signal approval"})
    await userEvent.click(within(form).getByRole("radio", {name: "Yes"}))
    expect(within(form).getByText("Approved")).toBeTruthy()
    await userEvent.type(within(form).getByLabelText("comment"), "Fine")
    await userEvent.click(within(form).getByRole("button", {name: "Send"}))

    expect(await screen.findByText("The signal is sent.")).toBeTruthy()
    expect(server.of("workflows.runs.signal").map(({params}) => params)).toEqual([
      {id: shown.run.id, signal: "approval", value: {granted: true, comment: "Fine"}},
    ])
    await waitFor(() => expect(screen.queryByRole("region", {name: "Send the signal approval"})).toBeNull())
  })

  it("names the member that the server refuses", async () => {
    show(waiting(), {"workflows.runs.signal": () => problem(400, "workflows.signal_unreadable", "It does not read.", {errors: {"value.comment": ["It is too long."]}})},
      {of: workflow({signals: [APPROVAL]})})
    const form = await screen.findByRole("region", {name: "Send the signal approval"})
    await userEvent.click(within(form).getByRole("radio", {name: "No"}))
    await userEvent.click(within(form).getByRole("button", {name: "Send"}))
    expect(await within(form).findByText("It is too long.")).toBeTruthy()
  })

  it("is entered as JSON where its type has no form", async () => {
    const {server} = show(waiting("items"), {"workflows.runs.signal": () => ({outcome: "Accepted"})},
      {of: workflow({signals: [{name: "items", value: field({kind: "Json"})}]})})
    const form = await screen.findByRole("region", {name: "Send the signal items"})
    await userEvent.click(within(form).getByLabelText(/^Value/))
    await userEvent.paste("[1, 2]")
    await userEvent.click(within(form).getByRole("button", {name: "Send"}))
    await waitFor(() => expect(server.of("workflows.runs.signal")[0]?.params.value).toEqual([1, 2]))
  })

  it("can be sent before the run waits for it, and is not offered where that is not possible", async () => {
    const signals = [APPROVAL, {name: "note", value: field({kind: "Text"})}]
    const {server, unmount} = show(details(run()), {"workflows.runs.signal": () => ({outcome: "Accepted"})}, {of: workflow({signals})})
    await userEvent.click(await screen.findByRole("button", {name: "Send a signal"}))
    await userEvent.click(screen.getByRole("combobox", {name: "Signal"}))
    await userEvent.click(screen.getByRole("option", {name: "note"}))
    const form = screen.getByRole("region", {name: "Send the signal note"})
    expect(within(form).getByText(/^The run does not wait for it now/)).toBeTruthy()
    await userEvent.type(within(form).getByLabelText(/^Value/), "Hello")
    await userEvent.click(within(form).getByRole("button", {name: "Send"}))
    expect(await screen.findByRole("button", {name: "Send a signal"})).toBeTruthy()
    expect(server.of("workflows.runs.signal")[0]!.params).toMatchObject({signal: "note", value: "Hello"})
    unmount()

    show(waiting(), {}, {of: workflow({signals}), permissions: OPERATE.filter((name) => name !== "workflows.runs.signal")})
    await loaded()
    expect(screen.queryByRole("region", {name: /^Send the signal/})).toBeNull()
    expect(screen.queryByRole("button", {name: "Send a signal"})).toBeNull()
  })
})
