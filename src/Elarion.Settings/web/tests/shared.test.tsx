// What the module gives to the pages of others and to the application's search (ADR-0317; spec 0163, FR-030 to FR-032).
import {describe, expect, it} from "vitest"
import {screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {operationsSection, shellNavigation, shellRecordPages, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {fakeServer, open, setting} from "./harness.js"

function search(text: string, server: ReturnType<typeof fakeServer>, messages: Readonly<Record<string, string>> = {}) {
  const {registry, shell, unmount} = open("/", {fetch: server.fetch, messages})
  const provider = registry.get(shellSearchProviders)[0]!
  unmount()
  return provider.search(text, {signal: new AbortController().signal, transport: shell.transport, labels: shell.labels, can: () => true})
}

describe("what the Settings module shares", () => {
  it("puts its item into the section of the operator modules", () => {
    const {registry} = open("/", {fetch: fakeServer([]).fetch})
    expect(registry.get(shellNavigation).map(({to, section, order}) => [to, section, order])).toEqual([["/admin/settings", operationsSection.id, 95]])
  })

  it("shows nothing to a person who may not list the settings, and leads them away from the page", async () => {
    const {registry, router} = open("/admin/settings", {fetch: fakeServer([]).fetch, permissions: ["settings.set"]})
    expect(await screen.findByText(/Start/)).toBeTruthy()
    expect(router.state.location.pathname).toBe("/")
    expect([shellNavigation, shellRecordPages, shellSearchProviders].flatMap((point) => registry.get(point as typeof shellNavigation))).toEqual([])
  })

  it("leads from a record of the audit trail to the setting, whatever its key holds", async () => {
    const {router} = open("/", {fetch: fakeServer([setting()]).fetch})
    await userEvent.click(await screen.findByRole("link", {name: "mail:retries"}))
    expect(await screen.findByRole("heading", {name: "mail:retries"})).toBeTruthy()
    await waitFor(() => expect(router.state.matches.at(-1)?.params).toEqual({settingKey: "mail:retries"}))
  })

  it("finds a setting by a part of its key, its description and the application's words", async () => {
    const server = fakeServer([setting(), setting({key: "invoices:terms", module: "Invoicing", description: null})])
    const messages = {"settings.invoices:terms.label": "Zahlungsziel"}
    const hit = {id: "invoices:terms", title: "Zahlungsziel", description: undefined, to: "~/$settingKey", module: "Settings", params: {settingKey: "invoices:terms"}}

    expect(await search("ZAHL", server, messages)).toEqual([hit])
    expect(await search("ices:t", server, messages)).toEqual([hit])
    expect((await search("often", server)).map(({id}) => id)).toEqual(["mail:retries"])
    expect(await search("nothing", server)).toEqual([])
  })

  it("asks nothing for one character or the id of a record", async () => {
    const server = fakeServer([setting()])
    for (const text of ["m", "0190f3a2-0000-7000-8000-000000000001", "0af7651916cd43dd8448eb211c80319c"]) expect(await search(text, server)).toEqual([])
    expect(server.calls).toEqual([])
  })
})
