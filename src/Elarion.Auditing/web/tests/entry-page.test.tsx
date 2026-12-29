import {describe, expect, it} from "vitest"
import {screen, within} from "@testing-library/react"
import {entry, fakeServer, open, problem, TRACE} from "./harness.js"

const GET = "auditTrail.get"

function show(shown: ReturnType<typeof entry>, messages?: Readonly<Record<string, string>>) {
  const server = fakeServer({[GET]: () => shown})
  return {server, ...open(`/admin/audit-trail/${shown.item.id}`, {fetch: server.fetch, messages})}
}

describe("an entry", () => {
  it("shows what changed, by the application's names, and leads on", async () => {
    const {server} = show(entry({parentResource: "clients", parentResourceId: "3"}, {
      changes: [
        {entity: "Invoice", entityId: "7", property: "Total", oldValue: "10.00", newValue: "12.50", kind: "Modified"},
        {entity: "Line", entityId: "9", property: "", oldValue: null, newValue: null, kind: "Added"},
      ],
      details: {reason: "the client asked"},
    }), {"audit.field.Invoice.Total": "Amount", "audit.action.invoices.send": "Sent an invoice"})

    expect(await screen.findByRole("heading", {name: "Sent an invoice"})).toBeTruthy()
    const changes = within(await screen.findByRole("table", {name: "Changes"})).getAllByRole("row").slice(1)
      .map((row) => within(row).getAllByRole("cell").map((cell) => cell.textContent))
    expect(changes).toEqual([["Invoice7", "Amount", "10.00", "12.50"], ["Line9", "Created", "–", "–"]])
    expect(screen.getByText("the client asked")).toBeTruthy()
    expect(screen.getByRole("link", {name: "7"}).getAttribute("href")).toBe("/invoices/7")
    expect(screen.getByRole("link", {name: "Ada Lovelace"}).getAttribute("href")).toBe("/admin/audit-trail?user=u-1")
    expect(screen.getByRole("link", {name: "Audit entries"}).getAttribute("href"))
      // The router quotes a text of digits, so that the page reads it back as the text it is.
      .toBe("/admin/audit-trail?resource=invoices&id=%227%22")
    expect(screen.getByRole("link", {name: "Audit entries of the trace"}).getAttribute("href")).toBe(`/admin/audit-trail?trace=${TRACE}`)
    // Once: every read leaves an entry.
    expect(server.of(GET)).toHaveLength(1)
  })

  it("says what happened to a value that is not recorded, such as a secret", async () => {
    show(entry({}, {
      changes: (["Added", "Modified", "Deleted"] as const)
        .map((kind) => ({entity: "Setting", entityId: null, property: "mail:apiKey", oldValue: null, newValue: null, kind})),
    }))

    const rows = within(await screen.findByRole("table", {name: "Changes"})).getAllByRole("row").slice(1)
    expect(rows.map((row) => within(row).getAllByRole("cell").at(-1)!.textContent))
      .toEqual(["Set; the value is not recorded", "Replaced; the value is not recorded", "Removed"])
  })

  it("says that no recorded change does not mean that nothing changed", async () => {
    show(entry({changeCount: 0}))
    expect(await screen.findByText(/^No changed values were recorded/)).toBeTruthy()
  })

  it.each([
    ["Holds", "Holds: the entry is as it was when seal 42 was made, 1 Jun 2026, 15:00."],
    ["Waiting", "The entry waits for the next seal: nothing shows yet whether it was changed."],
    ["NotSealed", "The audit trail is not sealed: nothing shows whether the entry was changed."],
  ] as const)("says what its seal is worth: %s", async (state, text) => {
    show(entry({}, {seal: {state, number: 42, sealedAt: "2026-06-01T15:00:00Z", tenantNotCovered: false}}))
    expect(await screen.findByText(text)).toBeTruthy()
    expect(screen.queryByRole("alert")).toBeNull()
  })

  it("warns of a seal that does not hold and of changes that cannot be read, first of all", async () => {
    show(entry({}, {
      unreadable: true, details: {"unreadable.changes": "[{"},
      seal: {state: "Broken", number: 42, sealedAt: "2026-06-01T15:00:00Z", tenantNotCovered: true},
    }))

    const alerts = await screen.findAllByRole("alert")
    expect(alerts[0]!.textContent).toMatch(/^The seal does not holdThis entry or another of seal 42 was changed/)
    expect(alerts[1]!.textContent).toMatch(/^The changes or details of this entry cannot be read/)
    expect(screen.getByText("[{")).toBeTruthy()
    expect(screen.getByText(/^The seal says nothing about the tenant/)).toBeTruthy()
  })

  it("says that an entry is gone", async () => {
    const server = fakeServer({[GET]: () => problem(404, "audit_trail.not_found", "No entry has the id.")})
    open("/admin/audit-trail/0190f3a2-0000-7000-8000-00000000abcd", {fetch: server.fetch})
    expect((await screen.findByRole("alert")).dataset.kind).toBe("not_found")
  })
})
