import {afterEach, describe, expect, it, vi} from "vitest"
import {act, fireEvent, screen, waitFor, within} from "@testing-library/react"
import {focusManager} from "@tanstack/react-query"
import {userEvent} from "@testing-library/user-event"
import {fakeServer, item, open, page, problem, READ, STATUS, TRACE} from "./harness.js"

const LIST = "auditTrail.list"
const EXPORT = "https://api.test/audit-trail/export"

afterEach(() => {
  vi.restoreAllMocks()
  focusManager.setFocused(undefined)
})

describe("the entries", () => {
  it("say who did what to which record, by name, and lead to the record, the person and the entry (FR-031, FR-033)", async () => {
    const shown = item()
    const server = fakeServer({...STATUS, [LIST]: () => page([
      shown, item({userId: null, userName: null, resource: "orders", resourceId: "42", outcome: "Denied", changeCount: 0}),
    ])})
    open("/admin/audit-trail", {fetch: server.fetch, messages: {"audit.resource.invoices": "Invoice", "audit.action.invoices.send": "Sent an invoice"}})

    await screen.findByText("Nobody signed in")
    const rows = screen.getAllByRole("row").slice(1).map((row) => within(row))
    expect(rows[0]!.getByRole("link", {name: "1 Jun 2026, 14:00:05"}).getAttribute("href")).toBe(`/admin/audit-trail/${shown.id}`)
    expect(rows[0]!.getByRole("link", {name: "Ada Lovelace"}).getAttribute("href")).toBe("/admin/audit-trail?user=u-1")
    expect(rows[0]!.getByText("Sent an invoice").title).toBe("invoices.send")
    expect(rows[0]!.getByText("Invoice")).toBeTruthy()
    expect(rows[0]!.getByRole("link", {name: "7"}).getAttribute("href")).toBe("/invoices/7")
    // Nobody signed in, a resource without a page or a label, and the refusal.
    expect(rows[1]!.getByText("Nobody signed in")).toBeTruthy()
    expect(rows[1]!.getByText("orders")).toBeTruthy()
    expect(rows[1]!.queryByRole("link", {name: "42"})).toBeNull()
    expect(rows[1]!.getByText("Refused")).toBeTruthy()
    expect(server.of(LIST)[0]!.params).toEqual({size: 20})
    expect(screen.getByText("Entries since 2 May 2026, 14:00.")).toBeTruthy()
  })

  it("offer no entry to a person who may only list, and no export", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()])})
    open("/admin/audit-trail", {fetch: server.fetch, permissions: [LIST]})

    expect(await screen.findByText("1 Jun 2026, 14:00:05")).toBeTruthy()
    expect(screen.queryByRole("link", {name: "1 Jun 2026, 14:00:05"})).toBeNull()
    expect(screen.queryByRole("button", {name: "Export"})).toBeNull()
    expect(server.of("auditTrail.status")).toHaveLength(0)
  })

  it("are refused to a person in no tenant with what to do about it, and nothing is offered that is refused too (FR-023)", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => problem(403, "audit_trail.store_required", "The call is in no tenant.")})
    open("/admin/audit-trail", {fetch: server.fetch})

    expect((await screen.findByRole("alert")).textContent).toContain("Each tenant has a trail of its own.")
    expect(screen.queryByRole("table")).toBeNull()
    expect(screen.queryByRole("button", {name: "Export"})).toBeNull()
  })

  it("name the time that was looked at when there is none", async () => {
    const server = fakeServer({...STATUS, [LIST]: ({filter}) => page([], {from: (filter as { resource?: string } | undefined)?.resource === undefined ? "2026-05-02T14:00:00Z" : null})})
    const {router} = open("/admin/audit-trail", {fetch: server.fetch})
    expect(await screen.findByText(/^No entry since 2 May 2026, 14:00\./)).toBeTruthy()

    await act(() => router.navigate({to: "/admin/audit-trail", search: {resource: "invoices", id: "7"}} as never))
    expect(await screen.findByText("No entry in the whole trail.")).toBeTruthy()
  })

  it("are read again only when somebody asks, because every read leaves an entry", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()])})
    open("/admin/audit-trail", {fetch: server.fetch})
    await screen.findByText("invoices.send")

    focusManager.setFocused(false)
    act(() => focusManager.setFocused(true))
    await act(() => new Promise((resolve) => setTimeout(resolve, 30)))
    expect(server.of(LIST)).toHaveLength(1)
    expect(server.of("auditTrail.status")).toHaveLength(1)

    await userEvent.click(screen.getByRole("button", {name: "Refresh"}))
    await waitFor(() => expect(server.of(LIST)).toHaveLength(2))
  })
})

describe("the filter", () => {
  it("is the address: what a link says is asked for, as text, and stands in the form (FR-032)", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()], {from: null})})
    open(`/admin/audit-trail?resource=orders&id=42&trace=${TRACE}`, {fetch: server.fetch})

    await screen.findByText("Entries of the whole trail.")
    expect(server.of(LIST).map(({params}) => params.filter)).toEqual([{resource: "orders", resourceId: "42", traceId: TRACE}])
    expect((screen.getByRole("textbox", {name: "Record id"}) as HTMLInputElement).value).toBe("42")
  })

  it("moves to a new address when it is applied, and back with the browser", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()])})
    const {router, search} = open("/admin/audit-trail?resource=orders", {fetch: server.fetch, timeZone: "Europe/Vienna"})
    await screen.findByText("invoices.send")

    await userEvent.type(screen.getByRole("textbox", {name: "Record id"}), "0042")
    fireEvent.change(screen.getByLabelText("From"), {target: {value: "2026-06-01T14:00"}})
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))

    await waitFor(() => expect(search()).toEqual({resource: "orders", id: "0042", from: "2026-06-01T12:00:00.000Z"}))
    await waitFor(() => expect(server.of(LIST).at(-1)!.params.filter).toEqual({resource: "orders", resourceId: "0042", from: "2026-06-01T12:00:00.000Z"}))

    act(() => router.history.back())
    await waitFor(() => expect(search()).toEqual({resource: "orders"}))
    await waitFor(() => expect((screen.getByRole("textbox", {name: "Record id"}) as HTMLInputElement).value).toBe(""))

    await userEvent.click(screen.getByRole("button", {name: "Clear"}))
    await waitFor(() => expect(search()).toEqual({}))
  })

  it("begins a new filter at its first page", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()], {hasNext: true, endCursor: "c1"})})
    open("/admin/audit-trail", {fetch: server.fetch})
    await screen.findByText("invoices.send")
    await userEvent.click(screen.getByRole("button", {name: "Next page"}))
    await waitFor(() => expect(server.of(LIST).at(-1)!.params).toEqual({after: "c1", size: 20}))

    await userEvent.click(screen.getByRole("link", {name: "Ada Lovelace"}))
    await waitFor(() => expect(server.of(LIST).at(-1)!.params).toEqual({filter: {userId: "u-1"}, size: 20}))
  })

  it("keeps what was typed when a time is chosen, and shows who looked when asked", async () => {
    const server = fakeServer({...STATUS, [LIST]: ({filter}) => page([item()], {readsLeftOut: (filter as { includeReads?: boolean } | undefined)?.includeReads !== true})})
    const {search} = open("/admin/audit-trail", {fetch: server.fetch})
    await screen.findByText("invoices.send")

    await userEvent.type(screen.getByRole("textbox", {name: "Operation"}), "invoices.")
    await userEvent.click(screen.getByRole("button", {name: "Yesterday"}))
    await waitFor(() => expect(search()).toMatchObject({action: "invoices.", from: expect.any(String), before: expect.any(String)}))
    await userEvent.click(screen.getByRole("button", {name: "Last hour"}))
    await waitFor(() => expect(search()).toEqual({action: "invoices.", from: expect.any(String)}))

    await userEvent.click(await screen.findByRole("button", {name: "Show it"}))
    await waitFor(() => expect(search()).toMatchObject({reads: true}))
    await waitFor(() => expect(screen.queryByRole("button", {name: "Show it"})).toBeNull())
  })

  it("does not ask for a record id without its type", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()])})
    const {search} = open("/admin/audit-trail", {fetch: server.fetch})
    await screen.findByText("invoices.send")

    await userEvent.type(screen.getByRole("textbox", {name: "Record id"}), "42{Enter}")

    expect(screen.getByText("Enter the record type too.")).toBeTruthy()
    expect(search()).toEqual({})
  })
})

describe("the state of the trail", () => {
  it("says whether it is sealed, how long it is kept and how far it reaches", async () => {
    const server = fakeServer({[LIST]: () => page([]), "auditTrail.status": () => ({sealed: true, retainFor: "365.00:00:00", extent: {
      oldestAt: "2025-12-01T10:00:00Z", newestSeal: 12, newestSealAt: "2026-06-01T13:59:00Z", waiting: 3, oldestWaitingAt: "2026-06-01T13:59:30Z",
    }})})
    open("/admin/audit-trail", {fetch: server.fetch})

    expect((await screen.findByText(/^Sealed/)).textContent).toBe("Sealed: a later change shows. The newest seal is of 1 Jun 2026, 13:59. "
      + "Entries that wait for a seal: 3, the oldest since 1 Jun 2026, 13:59. Entries are kept for 365 days. The oldest is of 1 Dec 2025, 10:00.")
  })
})

describe("the export", () => {
  function savedFiles() {
    const files: Blob[] = []
    const names: string[] = []
    vi.stubGlobal("URL", Object.assign(URL, {createObjectURL: (file: Blob) => (files.push(file), "blob:1"), revokeObjectURL: () => {}}))
    vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) { names.push(this.download) })
    return {files, names}
  }

  it("takes the filter and the times, from the host of the operations, and saves the file under its name", async () => {
    const saved = savedFiles()
    const server = fakeServer({...STATUS, [LIST]: () => page([item()]), [EXPORT]: () => new Response("id\r\n", {
      headers: {"content-type": "text/csv", "content-disposition": "attachment; filename=audit-trail.csv"},
    })})
    open("/admin/audit-trail?resource=invoices&reads=true&from=2026-06-01T00:00:00Z&before=2026-06-02T00:00:00Z", {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Export"}))
    const dialog = within(await screen.findByRole("dialog", {name: "Export entries"}))
    expect((dialog.getByLabelText(/^From/) as HTMLInputElement).value).toBe("2026-06-01T00:00")
    expect(dialog.getByText("Filter: invoices")).toBeTruthy()

    fireEvent.change(dialog.getByLabelText(/^Before/), {target: {value: "2026-06-03T00:00"}})
    await userEvent.click(dialog.getByRole("button", {name: "Export"}))

    await waitFor(() => expect(saved.names).toEqual(["audit-trail.csv"]))
    expect(server.of(EXPORT)[0]!.params).toEqual({Resource: "invoices", From: "2026-06-01T00:00:00.000Z", Before: "2026-06-03T00:00:00.000Z"})
    expect(await saved.files[0]!.text()).toBe("id\r\n")
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
  })

  it("says why it was refused, and stays open", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()]),
      [EXPORT]: () => problem(400, "audit_trail.invalid_range", "At most 366 days lie between from and before.")})
    open("/admin/audit-trail", {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Export"}))
    const dialog = within(await screen.findByRole("dialog"))
    await userEvent.click(dialog.getByRole("button", {name: "Export"}))

    expect((await dialog.findByRole("alert")).textContent).toContain("At most 366 days")
  })

  it("is not offered with the set that only looks", async () => {
    const server = fakeServer({...STATUS, [LIST]: () => page([item()])})
    open("/admin/audit-trail", {fetch: server.fetch, permissions: READ})
    await screen.findByText("invoices.send")
    expect(screen.queryByRole("button", {name: "Export"})).toBeNull()
  })
})
