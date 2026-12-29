import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {DeadMessagesPage} from "../src/DeadMessagesPage.js"
import {JobsHome} from "../src/JobsHome.js"
import {fakeServer, READ, renderPage} from "./harness.js"

const mail = {
  id: "0190f3a2-0000-7000-8000-0000000000a1", name: "event:orders.mail", queue: "events", key: null, attempts: 10,
  enqueuedAt: "2026-06-01T14:00:00Z", startedAt: "2026-06-01T15:00:00Z",
  error: {kind: "Internal", code: "mail.down", message: "The mail server is down.", details: null},
}
const dead = {items: [mail], startCursor: "a1", endCursor: "a1", hasNext: false, hasPrevious: false}
const many = {retried: 0, anotherWaits: 0, notDead: 0, matched: 40, more: false, next: null}

describe("the dead messages", () => {
  it("Spec0122 FR-011: shows each with its error, shows one's body and sends it again", async () => {
    const server = fakeServer({
      "jobs.deadMessages.list": () => dead,
      "jobs.deadMessages.get": () => ({message: mail, body: {event: {order: 7}}}),
      "jobs.deadMessages.retry": () => ({outcome: "Waiting"}),
    })
    renderPage(<DeadMessagesPage/>, {fetch: server.fetch})
    const table = await screen.findByRole("table", {name: "Dead messages"})
    expect(await within(table).findByText("The mail server is down.")).toBeTruthy()

    await userEvent.click(within(table).getByRole("button", {name: "Show"}))
    expect((await screen.findByLabelText("Stored message")).textContent).toContain('"order": 7')
    await userEvent.keyboard("{Escape}")

    await userEvent.click(await screen.findByRole("button", {name: "Send again"}))
    expect((await screen.findByRole("status")).textContent).toBe("The message waits again, due now.")
    expect(server.of("jobs.deadMessages.retry").map((call) => call.params)).toEqual([{id: mail.id}])
  })

  it("Spec0122 FR-011: removes one only after the operator confirmed", async () => {
    const server = fakeServer({"jobs.deadMessages.list": () => dead, "jobs.deadMessages.remove": () => ({outcome: "Removed"})})
    let agree = false
    const view = renderPage(<DeadMessagesPage/>, {fetch: server.fetch, confirm: () => agree})
    await userEvent.click(await screen.findByRole("button", {name: "Remove"}))
    expect(view.confirms).toHaveLength(1)
    expect(server.of("jobs.deadMessages.remove")).toHaveLength(0)

    agree = true
    await userEvent.click(screen.getByRole("button", {name: "Remove"}))
    expect((await screen.findByRole("status")).textContent).toBe("The message is removed.")
    expect(server.of("jobs.deadMessages.remove").map((call) => call.params)).toEqual([{id: mail.id}])
  })

  it("asks about one dead message in the singular", async () => {
    const server = fakeServer({"jobs.deadMessages.list": () => dead, "jobs.deadMessages.retryMany": () => ({...many, matched: 1})})
    const view = renderPage(<DeadMessagesPage/>, {fetch: server.fetch, confirm: () => false})
    await userEvent.type(await screen.findByLabelText("Name"), "event:orders.mail")
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    await userEvent.click(screen.getByRole("button", {name: "Send all again"}))

    await waitFor(() => expect(view.confirms).toHaveLength(1))
    expect(view.confirms[0]).toMatchObject({
      title: "Send this message again?",
      description: "The filter holds 1 dead message. It waits again, due now.",
      confirmLabel: "Send 1 again",
    })
  })

  it("Spec0122 FR-011: sends all of a filter again after it said how many there are", async () => {
    const server = fakeServer({
      "jobs.deadMessages.list": () => dead,
      "jobs.deadMessages.retryMany": (params) => params.countOnly === true ? many : {...many, retried: 40},
    })
    const view = renderPage(<DeadMessagesPage/>, {fetch: server.fetch})
    expect(await screen.findByRole("button", {name: "Send all again"})).toHaveProperty("disabled", true)

    await userEvent.type(screen.getByLabelText("Name"), "event:orders.mail")
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    await userEvent.click(screen.getByRole("button", {name: "Send all again"}))

    expect((await screen.findByRole("status")).textContent).toContain("Sent again: 40.")
    expect(view.confirms[0].confirmLabel).toBe("Send 40 again")
    const filter = {name: "event:orders.mail"}
    expect(server.of("jobs.deadMessages.list").at(-1)?.params.filter).toEqual(filter)
    expect(server.of("jobs.deadMessages.retryMany").map((call) => call.params)).toEqual([{filter, countOnly: true}, {filter}])

    await userEvent.clear(screen.getByLabelText("Name"))
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    expect(screen.queryByText(/^Sent again: 40/)).toBeNull()
  })

  it("Spec0122 FR-011: offers no change to a caller who only reads, and is the first page of one who reads nothing else", async () => {
    const server = fakeServer({"jobs.deadMessages.list": () => dead})
    const view = renderPage(<DeadMessagesPage/>, {fetch: server.fetch, permissions: READ})
    await screen.findByText("event:orders.mail")
    for (const name of ["Send again", "Remove", "Send all again"]) expect(screen.queryByRole("button", {name})).toBeNull()
    view.unmount()

    renderPage(<JobsHome/>, {fetch: server.fetch, permissions: ["jobs.deadMessages.list"]})
    expect(await screen.findByRole("table", {name: "Dead messages"})).toBeTruthy()
  })
})
