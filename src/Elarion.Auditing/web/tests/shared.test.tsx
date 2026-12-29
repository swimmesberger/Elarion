// What the module gives to the pages of others and to the application's search (ADR-0317; spec 0164, FR-026 to FR-030).
import {describe, expect, it} from "vitest"
import {screen} from "@testing-library/react"
import {operationsSection, shellNavigation, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {fakeServer, item, open, page, READ, STATUS, TRACE} from "./harness.js"

const LIST = "auditTrail.list"

function search(text: string, server: ReturnType<typeof fakeServer>, permissions: readonly string[] = READ) {
  const {registry, shell, unmount} = open("/", {fetch: server.fetch, permissions})
  const provider = registry.get(shellSearchProviders)[0]!
  unmount()
  return provider.search(text, {
    signal: new AbortController().signal, transport: {rpcUrl: "https://api.test/rpc", fetch: server.fetch}, labels: shell.labels,
    can: (permission) => permissions.includes(permission),
  })
}

describe("what the AuditTrail module shares", () => {
  it("puts its item into the section of the operator modules, and its links on every page of a record or a trace", async () => {
    const {registry} = open("/", {fetch: fakeServer({}).fetch})

    expect(registry.get(shellNavigation).map(({to, section, order}) => [to, section, order])).toEqual([["/admin/audit-trail", operationsSection.id, 96]])
    expect(registry.get(shellRelatedLinks).map(({to, needs}) => [to, needs])).toEqual([
      ["/admin/audit-trail?resource=$resource&id=$id", ["resource", "id"]], ["/admin/audit-trail?trace=$trace", ["trace"]],
    ])
  })

  it("shows nothing to a person who may not list the entries, and leads them away from the page", async () => {
    const server = fakeServer(STATUS)
    const {registry, router} = open("/admin/audit-trail", {fetch: server.fetch, permissions: ["auditTrail.get"]})

    expect(await screen.findByText("Start")).toBeTruthy()
    expect(router.state.location.pathname).toBe("/")
    expect([shellNavigation, shellRelatedLinks, shellSearchProviders].flatMap((point) => registry.get(point as typeof shellNavigation))).toEqual([])
  })

  it("finds the entries of a trace, and asks for nothing else", async () => {
    const found = item({resourceId: null})
    const server = fakeServer({[LIST]: () => page([found])})

    expect(await search(TRACE.toUpperCase(), server)).toEqual([
      {id: found.id, title: "invoices.send", description: "invoices", to: "~/$entryId", module: "AuditTrail", params: {entryId: found.id}},
    ])
    expect(server.of(LIST)[0]!.params).toEqual({filter: {traceId: TRACE}, size: 5})
    expect((await search(TRACE, server, [LIST]))[0]).toMatchObject({to: `~/?trace=${TRACE}`, module: "AuditTrail"})
    for (const text of ["invoice", found.id, "0".repeat(32)]) expect(await search(text, server)).toEqual([])
    expect(server.calls).toHaveLength(2)
  })
})
