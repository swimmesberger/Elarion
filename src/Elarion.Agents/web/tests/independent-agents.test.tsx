// The pages of the independent agents (spec 0167, FR-044 to FR-053 and FR-057; spec 0168, FR-015).
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {agent, fakeServer, idOf, MAIL, open, OPERATE, problem, READ, task, viewOf} from "./harness.js"
import {fromForm, toAddress, toFilter, toForm} from "../src/address.js"
import {stateOf} from "../src/words.js"

const HOME = "/admin/independent-agents"
const CLERK = `${HOME}/${idOf("clerk")}`
const click = async (name: string | RegExp, role = "button") => userEvent.click(await screen.findByRole(role, {name}))
const box = (name: string) => screen.findByRole("checkbox", {name})
const region = (name: string) => screen.findByRole("region", {name})

describe("the agents", () => {
  it("shows for each whether it runs, what it hears and how much it did", async () => {
    open(HOME, {fetch: fakeServer([
      agent("clerk"), agent("stuck", {hindrance: "AccountDisabled"}), agent("new", {isOn: false, hindrance: "NoInstructions", instructions: ""}),
    ]).fetch})
    const rowOf = async (name: string) => within((await screen.findByText(name)).closest("tr")!)
    const clerk = await rowOf("clerk")
    expect(clerk.getByText("On")).toBeTruthy()
    expect(clerk.getByText("A mail came in")).toBeTruthy()
    expect(clerk.queryByText(/An order was placed/)).toBeNull()
    expect(clerk.getByText("7 of at most 100")).toBeTruthy()
    expect(clerk.getByText("1 running, 0 waiting")).toBeTruthy()
    expect((await rowOf("stuck")).getByText("On, but cannot run")).toBeTruthy()
    expect((await rowOf("new")).getByText("Not set up")).toBeTruthy()

    const occasions = await screen.findByRole("table", {name: "What can wake an agent"})
    const mail = within(within(occasions).getByText("A mail came in").closest("tr")!)
    expect(mail.getByText("mail.get")).toBeTruthy()
    expect(mail.getByText("2")).toBeTruthy()
  })

  it("leads to the form for an account without app passwords, where the application has that page and the person may", async () => {
    const {fetch} = fakeServer([])
    const permissions = [...OPERATE, "serviceAccounts.create"]
    const first = open(HOME, {fetch, permissions, hasAccounts: true})
    await click("New agent", "link")
    expect((await screen.findByText(/^At/)).textContent).toContain("/admin/accounts/new?appPasswords=")
    first.unmount()

    for (const less of [{permissions}, {hasAccounts: true}]) {
      const view = open(HOME, {fetch, ...less})
      expect(await screen.findByText("There is no agent yet.")).toBeTruthy()
      expect(screen.queryByText("New agent")).toBeNull()
      view.unmount()
    }
  })

  it("asks a person who works for all tenants to choose one", async () => {
    open(HOME, {fetch: fakeServer([], [], {
      "independentAgents.list": () => problem(403, "independent_agents.store_required", "Not here."),
    }).fetch})
    expect(await screen.findByText("The agents belong to a tenant. Choose one first.")).toBeTruthy()
  })
})

describe("one agent", () => {
  it("shows its instructions, what it hears and why not, what it may call and what it did", async () => {
    open(CLERK, {fetch: fakeServer(
      [agent("clerk", {occasions: [{...MAIL, isMuted: true}, {...MAIL, name: "x", title: "Another", holdsPermission: false}]})], [viewOf(task("one"))]).fetch,
      hasAccounts: true})
    expect(within(await region("Instructions")).getByText("Draft an answer.")).toBeTruthy()
    const heard = (await region("What it hears")).textContent
    expect(heard).toContain("A mail came in – muted")
    expect(heard).toContain("Another – does not hear it: its account lacks mail.get")
    expect(within(await region("What it may call")).getByText("drafts.create")).toBeTruthy()
    expect(await within(await region("Tasks")).findByText("mail one")).toBeTruthy()
    expect(screen.getByRole("link", {name: "clerk"}).getAttribute("href")).toBe(`/admin/accounts/${idOf("clerk")}`)
  })

  it("is what an audit entry about it leads to", async () => {
    open("/", {fetch: fakeServer([agent("clerk")]).fetch})
    await click("the agent", "link")
    expect(await screen.findByRole("heading", {name: "clerk"})).toBeTruthy()
  })

  it("says so when the account is none", async () => {
    open(CLERK, {fetch: fakeServer([agent("other")]).fetch})
    expect(await screen.findByText("This is no agent.")).toBeTruthy()
  })

  it("asks before it turns the agent on and off, and says who is responsible", async () => {
    const server = fakeServer([agent("clerk", {isOn: false})])
    open(CLERK, {fetch: server.fetch})
    expect(await screen.findByText("Off")).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Run now"})).toBeNull()
    await click("Turn on")
    const question = await screen.findByRole("alertdialog")
    expect(question.textContent).toContain("you are responsible for it")
    expect(server.of("independentAgents.turnOn")).toEqual([])
    await userEvent.click(within(question).getByRole("button", {name: "Turn on"}))
    expect(await screen.findByText("On")).toBeTruthy()

    await click("Turn off")
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Turn off"}))
    expect(await screen.findByText("Off")).toBeTruthy()
    expect(server.of("independentAgents.turnOff")).toEqual([{serviceAccountId: idOf("clerk")}])
  })

  it("runs the agent and opens the task, and says why it did not", async () => {
    const first = open(CLERK, {fetch: fakeServer([agent("clerk")], [viewOf(task("one"))]).fetch})
    await click("Run now")
    expect(await screen.findByRole("heading", {name: "Task of clerk"})).toBeTruthy()
    first.unmount()

    open(CLERK, {fetch: fakeServer([agent("clerk")], [], {"independentAgents.runNow": () => problem(422, "independent_agents.off", "Off.")}).fetch})
    await click("Run now")
    expect(await screen.findByText("The agent is off or cannot run.")).toBeTruthy()
  })

  it("can only be set up while it has no instructions", async () => {
    open(CLERK, {fetch: fakeServer([agent("clerk", {isOn: false, hindrance: "NoInstructions", instructions: "", version: 0})]).fetch})
    expect(await screen.findByRole("button", {name: "Set up"})).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Turn on"})).toBeNull()
  })

  it("offers nothing to change to a caller who may only look", async () => {
    open(CLERK, {fetch: fakeServer([agent("clerk")]).fetch, permissions: READ})
    await region("Instructions")
    for (const name of ["Change", "Run now", "Turn off"]) expect(screen.queryByRole("button", {name})).toBeNull()
  })
})

describe("the form", () => {
  it("shows the next times of the schedule and what they cost before it saves", async () => {
    const server = fakeServer([agent("clerk")])
    open(CLERK, {fetch: server.fetch})
    await click("Change")
    const instructions = await screen.findByRole("textbox", {name: /^Instructions/})
    await userEvent.clear(instructions)
    await userEvent.type(instructions, "Tidy up.")
    await userEvent.type(screen.getByLabelText(/^Schedule/), "0 * * * *")
    await click("Check and save")

    const preview = await screen.findByRole("dialog", {name: "Save these instructions?"})
    expect(preview.textContent).toContain("2 Jun 2026")
    expect(preview.textContent).toContain("Each of them costs a run of the model. On a day with the schedule it takes 24 of the 100 tasks")
    expect(server.of("independentAgents.update")).toHaveLength(1)
    expect(server.of("independentAgents.update")[0]).toMatchObject({
      serviceAccountId: idOf("clerk"), version: 3, instructions: "Tidy up.", mutedOccasions: [], schedule: {cron: "0 * * * *", timeZone: "UTC"}, preview: true,
    })
    await userEvent.click(within(preview).getByRole("button", {name: /apply/i}))
    expect(within(await region("Instructions")).getByText("Tidy up.")).toBeTruthy()
    expect(server.of("independentAgents.update")[1]).toMatchObject({previewFingerprint: "print"})
    expect(server.of("independentAgents.update")[1]!.preview).not.toBe(true)
  })

  it("warns when the schedule uses up the day", async () => {
    const server = fakeServer([agent("clerk")], [], {
      "independentAgents.update": () => ({serviceAccountId: idOf("clerk"), version: 4, nextTimes: ["2026-06-02T07:00:00Z"], timesPerDay: 288, previewFingerprint: "x"}),
    })
    open(CLERK, {fetch: server.fetch})
    await click("Change")
    await userEvent.type(await screen.findByLabelText(/^Schedule/), "*/5 * * * *")
    await click("Check and save")
    expect((await screen.findByRole("dialog")).textContent).toContain("The schedule uses up the limit of the day")
  })

  it("mutes what the agent hears, says what its account may not know of, and keeps what another version declared", async () => {
    const server = fakeServer([agent("clerk", {mutedOccasions: ["gone.occasion"], schedule: {cron: "0 7 * * *", timeZone: "Europe/Vienna"}})])
    open(CLERK, {fetch: server.fetch})
    await click("Change")
    await userEvent.click(await box("A mail came in"))
    const described = (await box("An order was placed")).getAttribute("aria-describedby")
    expect(document.getElementById(described!)!.textContent).toBe("does not hear it: its account lacks orders.get")
    expect((await box("gone.occasion")).getAttribute("aria-checked")).toBe("false")
    // An empty expression is no schedule.
    await userEvent.clear(screen.getByLabelText(/^Schedule/))
    await click("Check and save")
    expect((await screen.findByRole("dialog")).textContent).toContain("Without a schedule the agent wakes only when something happens.")
    expect(server.of("independentAgents.update")[0]).toMatchObject({mutedOccasions: ["gone.occasion", "mail.received"], schedule: null})
  })

  it("shows at the schedule what is wrong with it", async () => {
    open(CLERK, {fetch: fakeServer([agent("clerk")], [], {
      "independentAgents.update": () => new Response(JSON.stringify({
        status: 400, code: "validation", detail: "Wrong.", errors: {schedule: ["A schedule has five fields."]},
      }), {status: 400, headers: {"content-type": "application/problem+json"}}),
    }).fetch})
    await click("Change")
    await userEvent.type(await screen.findByLabelText(/^Schedule/), "daily")
    await click("Check and save")
    expect(await screen.findByText("A schedule has five fields.")).toBeTruthy()
    expect(screen.queryByRole("dialog")).toBeNull()
  })

  it("does not undo what somebody else changed, and shows the agent as it is now", async () => {
    const server = fakeServer([agent("clerk")])
    open(CLERK, {fetch: server.fetch})
    await click("Change")
    await userEvent.type(await screen.findByRole("textbox", {name: /^Instructions/}), " And sign it.")
    server.change(idOf("clerk"), {version: 4, instructions: "Leave everything alone."})
    await click("Check and save")
    expect(await screen.findByText("Somebody changed this agent")).toBeTruthy()
    expect(screen.getByRole("textbox", {name: /^Instructions/})).toHaveProperty("value", "Draft an answer. And sign it.")
    await click("Show the agent as it is now")
    expect(await within(await region("Instructions")).findByText("Leave everything alone.")).toBeTruthy()
  })
})

describe("the tasks", () => {
  it("are filtered by what the address says, and the form changes the address", async () => {
    const server = fakeServer([agent("clerk")], [viewOf(task("one")), viewOf(task("two", {wokenBy: "Person", changedSomething: false}))])
    const {router} = open(`${HOME}/tasks?effect=Changed&agent=${idOf("clerk")}`, {fetch: server.fetch})
    const table = within(await screen.findByRole("table", {name: "Tasks"}))
    expect(await table.findByText("A mail came in")).toBeTruthy()
    expect(table.getByText("A person, again for: A mail came in")).toBeTruthy()
    expect(table.getByText("Changed nothing")).toBeTruthy()
    expect(server.of("independentAgents.tasks.list").at(-1)).toMatchObject({effect: "Changed", serviceAccountId: idOf("clerk")})

    await userEvent.type(screen.getByLabelText("Key"), "mail 17")
    await click("Apply")
    await waitFor(() => expect(server.of("independentAgents.tasks.list").at(-1)).toMatchObject({key: "mail 17", effect: "Changed"}))
    expect(router.state.location.search).toMatchObject({key: "mail 17", effect: "Changed"})
    await click("Clear")
    await waitFor(() => expect(router.state.location.search).toEqual({}))
  })

  it("show one with what it called and how each call ended, and mark what the agent says", async () => {
    open(`${HOME}/tasks/${idOf("one")}`, {fetch: fakeServer([], [viewOf(task("one"), {
      calls: [
        {operation: "mail.get", kind: "Query", attempt: 1, startedAt: "2026-06-01T10:00:05Z", endedAt: "2026-06-01T10:00:06Z", errorCode: null, wasRefused: false},
        {operation: "mail.send", kind: "Command", attempt: 1, startedAt: "2026-06-01T10:00:07Z", endedAt: "2026-06-01T10:00:08Z", errorCode: "forbidden", wasRefused: true},
        {operation: "drafts.create", kind: "Command", attempt: 1, startedAt: "2026-06-01T10:00:09Z", endedAt: null, errorCode: null, wasRefused: false},
      ],
    })]).fetch})
    const calls = within(await screen.findByRole("table", {name: "What it called"}))
    const outcome = (operation: string) => within(calls.getByText(operation).closest("tr")!).getAllByRole("cell")[2]!.textContent
    expect(outcome("mail.get")).toBe("Succeeded")
    expect(outcome("mail.send")).toBe("Refusedforbidden")
    expect(outcome("drafts.create")).toBe("Unknown: its process went away")
    const report = await region("What the agent says it did")
    expect(report.textContent).toContain("A model wrote this. It can be wrong")
    expect(within(report).getByText("I drafted an answer.")).toBeTruthy()
    expect(within(await region("What the application told it")).getByText("Mail 17 came in.")).toBeTruthy()
  })

  it("say that there is a report to somebody who may not read it", async () => {
    const {report: _report, ...view} = viewOf(task("one"))
    open("/", {fetch: fakeServer([], [view]).fetch, permissions: READ})
    await click("the task", "link")
    expect(await screen.findByText("The agent left a report that you may not read.")).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Repeat"})).toBeNull()
  })

  it("can be cancelled until they end, and repeated afterwards, with a warning when they changed something", async () => {
    const running = fakeServer([], [viewOf(task("one", {state: "Running", endedAt: null, hasReport: false}))])
    const first = open(`${HOME}/tasks/${idOf("one")}`, {fetch: running.fetch})
    await click("Cancel")
    await waitFor(() => expect(running.of("independentAgents.tasks.cancel")).toEqual([{id: idOf("one")}]))
    expect(screen.queryByRole("button", {name: "Repeat"})).toBeNull()
    first.unmount()

    const ended = fakeServer([], [viewOf(task("one"))])
    open(`${HOME}/tasks/${idOf("one")}`, {fetch: ended.fetch})
    await click("Repeat")
    const question = await screen.findByRole("alertdialog")
    expect(question.textContent).toContain("This task changed something, which stays.")
    await userEvent.click(within(question).getByRole("button", {name: "Repeat"}))
    await waitFor(() => expect(ended.of("independentAgents.tasks.repeat")).toEqual([{id: idOf("one")}]))
  })
})

describe("the filter and the state", () => {
  it("leaves out of an address what cannot be a part of the filter", () => {
    expect(toAddress({agent: "nobody", state: "Broken", effect: "Changed", key: 42, from: "yesterday", before: "2026-06-01T10:00:00Z"}))
      .toEqual({effect: "Changed", key: "42", before: "2026-06-01T10:00:00.000Z"})
    expect(toFilter({agent: "a", from: "x"})).toEqual({serviceAccountId: "a", givenFrom: "x"})
    const address = {effect: "Changed", from: "2026-06-01T10:00:00.000Z"} as const
    expect(fromForm(toForm(address, "Europe/Vienna"), "Europe/Vienna")).toEqual(address)
  })

  it("puts what is missing before whether somebody turned it on", () => {
    expect(stateOf({isOn: true, hindrance: null})).toBe("Running")
    expect(stateOf({isOn: true, hindrance: "Configuration"})).toBe("Hindered")
    expect(stateOf({isOn: false, hindrance: "AccountDisabled"})).toBe("Off")
    expect(stateOf({isOn: false, hindrance: "NoInstructions"})).toBe("NotSetUp")
  })
})
