// The list of the settings (spec 0163: "An operator works on the page", "An application without settings").
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {fakeServer, member, open, problem, setting} from "./harness.js"

const THREE = [
  setting({key: "company", module: null, description: "The name on every page.", field: {kind: "Text"}, value: "Acme"}),
  setting({key: "invoices:terms", module: "Invoicing", description: "Days to pay.", value: 14, source: "Store", version: 3, changedAt: "2026-06-01T10:00:00Z"}),
  setting(),
]

const groups = () => screen.getAllByRole("region").map((region) => [region.getAttribute("aria-label"), within(region).getAllByRole("link").map((link) => link.textContent)])

describe("the settings page", () => {
  it("groups the settings by module, those of the application first, each with its value and where it comes from", async () => {
    open("/admin/settings", {fetch: fakeServer(THREE).fetch})

    await screen.findByRole("link", {name: "company"})
    expect(groups()).toEqual([["Application", ["company"]], ["Invoicing", ["invoices:terms"]], ["Mail", ["mail:retries"]]])
    const row = screen.getByRole("link", {name: "invoices:terms"}).closest("li")!
    expect(row.textContent).toContain("Days to pay.")
    expect(within(row).getByText("14")).toBeTruthy()
    expect(within(row).getByText("Set here")).toBeTruthy()
  })

  it("shows settings of which none is stored with their defaults, and nothing that looks like an error", async () => {
    open("/admin/settings", {fetch: fakeServer([setting()]).fetch})
    const row = (await screen.findByRole("link", {name: "mail:retries"})).closest("li")!
    expect(within(row).getByText("5")).toBeTruthy()
    expect(within(row).getByText("Default")).toBeTruthy()
    expect(screen.queryByRole("alert")).toBeNull()
  })

  it("finds a setting by a part of its key or description, and keeps the search in the address", async () => {
    const {router} = open("/admin/settings", {fetch: fakeServer(THREE).fetch})
    const input = await screen.findByRole("searchbox", {name: "Search settings"})

    await userEvent.type(input, "DAYS")
    expect(groups()).toEqual([["Invoicing", ["invoices:terms"]]])
    expect(screen.getByRole("status").textContent).toBe("1 of 3 settings")
    await userEvent.clear(input)
    await userEvent.type(input, "l:ret")
    expect(groups()).toEqual([["Mail", ["mail:retries"]]])
    await waitFor(() => expect(router.state.location.search).toEqual({search: "l:ret"}))
    expect((input as HTMLInputElement).value).toBe("l:ret")
  })

  it("starts with the search of its address, and follows another address", async () => {
    const {router} = open("/admin/settings?search=days", {fetch: fakeServer(THREE).fetch})
    const input = await screen.findByRole<HTMLInputElement>("searchbox")
    expect(input.value).toBe("days")
    expect(groups()).toHaveLength(1)
    await router.navigate({to: "/admin/settings", search: {} as never})
    await waitFor(() => expect(input.value).toBe(""))
  })

  it("says that no setting matches and offers to clear the search", async () => {
    open("/admin/settings?search=nothing", {fetch: fakeServer(THREE).fetch})
    expect(await screen.findByText("No setting matches “nothing”.")).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Clear search"}))
    expect(groups()).toHaveLength(3)
  })

  it("says that no module declares a setting and links to how one is declared", async () => {
    open("/admin/settings", {fetch: fakeServer([]).fetch})
    expect(await screen.findByText("The application's modules declare no settings.")).toBeTruthy()
    expect(screen.getByRole("link", {name: "How a setting is declared"}).getAttribute("href")).toMatch(/\/docs\/concepts\/settings$/)
    expect(screen.queryByRole("searchbox")).toBeNull()
  })

  it("uses the application's words in place of keys, declared descriptions, members and modules", async () => {
    const smtp = setting({
      key: "mail:smtp", value: {host: "mx", mode: 1},
      field: {kind: "Record", members: [member("host", {kind: "Text"}), member("mode", {kind: "Choice", choices: [{value: 1, name: "Tls"}]})]},
    })
    open("/admin/settings", {
      fetch: fakeServer([smtp]).fetch,
      messages: {
        "settings.mail:smtp.label": "Postausgang", "settings.mail:smtp.description": "Der Server.", "settings.mail:smtp.host.label": "Rechner",
        "settings.mail:smtp.mode.choice.Tls": "verschlüsselt", "settings.module.Mail": "Post",
      },
    })
    const row = (await screen.findByRole("link", {name: "Postausgang"})).closest("li")!
    expect(groups()[0]![0]).toBe("Post")
    expect(row.textContent).toContain("Der Server.")
    expect(row.textContent).toContain("Rechner: mx, mode: verschlüsselt")
    expect(row.textContent).not.toContain("How often")
  })

  it("marks a secret, a value outside its limits and one that cannot be read, without a value", async () => {
    open("/admin/settings", {
      fetch: fakeServer([
        setting({key: "a", isSecret: true, value: null, field: {kind: "Text"}}), setting({key: "b", isOutOfLimits: true, value: 99}),
        setting({key: "c", unreadableReason: "Written with a lost key.", value: null}),
      ]).fetch,
    })
    const row = async (key: string) => (await screen.findByRole("link", {name: key})).closest("li")!.textContent
    expect(await row("a")).toContain("Set, not shown")
    expect(await row("a")).toContain("Secret")
    expect(await row("b")).toContain("Outside its limits")
    expect(await row("c")).toContain("Not readable")
    expect(await row("c")).not.toContain("Not set")
  })

  it.each([
    ["settings.application_wide", "These settings are those of the whole application, and you are working for one tenant."],
    ["settings.tenant_required", "Each tenant has settings of its own. Choose the tenant whose settings you want to see."],
  ])("says why it shows nothing for %s", async (code, text) => {
    open("/admin/settings", {fetch: fakeServer([], {"settings.list": () => problem(403, code, "Refused.")}).fetch})
    expect(await screen.findByText(text)).toBeTruthy()
  })
})
