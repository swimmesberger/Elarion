// The pages of the service accounts (spec 0168, FR-013 and FR-014).
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {OFFER, READ, account, fakeServer, idOf, open, problem} from "./harness.js"
import {effective} from "../src/rights.js"

const HOME = "/admin/service-accounts"
const click = async (name: string | RegExp, role = "button") => userEvent.click(await screen.findByRole(role, {name}))
const box = (name: string) => screen.findByRole("checkbox", {name})
const effect = () => screen.getByRole("region", {name: "What it may do then"})

describe("the list", () => {
  it("shows the accounts and narrows them", async () => {
    open(HOME, {fetch: fakeServer([
      account("importer", {description: "Reads the orders"}), account("complaints", {allowsAppPasswords: false}),
      account("old", {disabledAt: "2026-06-02T10:00:00Z"}),
    ]).fetch})
    const row = (await screen.findByText("importer")).closest("tr")!
    expect(within(row).getByText("Reads the orders")).toBeTruthy()
    expect(within(row).getByText("Enabled")).toBeTruthy()

    await userEvent.selectOptions(screen.getByLabelText("State"), "Disabled")
    expect(screen.queryByText("importer")).toBeNull()
    expect(screen.getByText("old")).toBeTruthy()
    await userEvent.selectOptions(screen.getByLabelText("App passwords"), "Refused")
    expect(screen.getByText("No service account matches.")).toBeTruthy()
    await click("All")
    await userEvent.type(screen.getByLabelText("Search by name"), "COMP")
    expect(screen.getByText("complaints")).toBeTruthy()
    expect(screen.queryByText("old")).toBeNull()
  })

  it("says that the accounts are the whole application's to somebody of a tenant", async () => {
    open(HOME, {fetch: fakeServer([], {
      "serviceAccounts.list": () => problem(403, "service_account.own_store_required", "Not here."),
    }).fetch})
    expect(await screen.findByText("The service accounts are managed by the people who run the whole application, outside every tenant.")).toBeTruthy()
    expect(screen.queryByText("New account")).toBeNull()
  })
})

describe("one account", () => {
  it("says for each right where it comes from", async () => {
    open(`${HOME}/${idOf("importer")}`, {fetch: fakeServer([
      account("importer", {permissions: ["mail.get", "gone.permission"], roles: ["support"], appPasswords: 2}),
    ]).fetch})
    const rights = await screen.findByRole("table", {name: "What it may do"})
    const reasons = (permission: string) => within(within(rights).getByText(permission).closest("tr")!).getAllByRole("cell")[1]!.textContent
    expect(reasons("mail.get")).toBe("Given to itRole support")
    expect(reasons("mail.list")).toBe("Role support")
    expect(reasons("orders.list")).toBe("Everybody signed in may")
    expect(reasons("gone.permission")).toBe("Given to itUnknown")
    expect(screen.getByText("Allowed, it owns 2")).toBeTruthy()
  })

  it("asks before it deletes, and says how many app passwords go with it", async () => {
    const server = fakeServer([account("importer", {appPasswords: 2})])
    open(`${HOME}/${idOf("importer")}`, {fetch: server.fetch})
    await click("Delete")
    const question = await screen.findByRole("alertdialog")
    expect(question.textContent).toContain("Delete importer?")
    expect(question.textContent).toContain("The 2 app passwords it owns are deleted with it")
    expect(server.of("serviceAccounts.delete")).toEqual([])
    await userEvent.click(within(question).getByRole("button", {name: "Delete"}))
    expect(await screen.findByText("There is no service account yet.")).toBeTruthy()
  })

  it("disables after a question and enables without one", async () => {
    const server = fakeServer([account("importer")])
    open(`${HOME}/${idOf("importer")}`, {fetch: server.fetch})
    await click("Disable")
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Disable"}))
    await click("Enable")
    await screen.findByRole("button", {name: "Disable"})
    expect(server.of("serviceAccounts.enable")).toEqual([{id: idOf("importer")}])
  })

  it("is what an audit entry about it leads to", async () => {
    open("/", {fetch: fakeServer([account("importer")]).fetch})
    await click(idOf("importer"), "link")
    expect(await screen.findByRole("heading", {name: "importer"})).toBeTruthy()
  })

  it("leads to the agent that acts as the account, where the application has that page", async () => {
    const {fetch} = fakeServer([account("clerk", {allowsAppPasswords: false}), account("importer")])
    const first = open(`${HOME}/${idOf("clerk")}`, {fetch, hasAgents: true})
    expect((await screen.findByRole("link", {name: "What it does as an agent"})).getAttribute("href")).toBe(`/agents/${idOf("clerk")}`)
    first.unmount()

    // An account that signs in with app passwords is no agent.
    const second = open(`${HOME}/${idOf("importer")}`, {fetch, hasAgents: true})
    await screen.findByText("Allowed, it owns 0")
    expect(screen.queryByText("What it does as an agent")).toBeNull()
    second.unmount()

    open(`${HOME}/${idOf("clerk")}`, {fetch})
    await screen.findByText("Refused")
    expect(screen.queryByText("What it does as an agent")).toBeNull()
  })

  it("offers nothing to change to a caller who may only look", async () => {
    open(`${HOME}/${idOf("importer")}`, {fetch: fakeServer([account("importer")]).fetch, permissions: READ})
    await screen.findByRole("table", {name: "What it may do"})
    for (const name of ["Change", "Disable", "Delete"]) expect(screen.queryByRole("button", {name})).toBeNull()
  })
})

describe("the form", () => {
  it("makes an account with a set, shows what it may do then, and opens it", async () => {
    const server = fakeServer([])
    open(HOME, {fetch: server.fetch})
    await click("New account", "link")
    await userEvent.type(await screen.findByLabelText(/^Name/), "importer")
    expect(effect().textContent).toContain("It may do the same as now.")
    await userEvent.click(await box("Read mails"))
    expect(within(effect()).getByRole("status").textContent).toBe("New: mail.get, mail.list")
    await click("Create")

    expect(await screen.findByRole("heading", {name: "importer"})).toBeTruthy()
    expect(server.of("serviceAccounts.create")).toEqual([
      {name: "importer", description: null, allowsAppPasswords: true, permissions: ["mail.get", "mail.list"], roles: []},
    ])
  })

  it("starts with app passwords off when the address says so", async () => {
    open(`${HOME}/new?appPasswords=false`, {fetch: fakeServer([]).fetch})
    expect((await box("Signs in with app passwords")).getAttribute("aria-checked")).toBe("false")
  })

  it("starts with app passwords off when the page of the agents leads to it", async () => {
    open("/", {fetch: fakeServer([]).fetch})
    await click("New agent", "link")
    expect((await box("Signs in with app passwords")).getAttribute("aria-checked")).toBe("false")
  })

  it("locks what the person does not hold, and lets them take it away and put it back while the account has it", async () => {
    const server = fakeServer([account("sender", {permissions: ["mail.get", "mail.list", "mail.send"]}), account("reader")])
    const first = open(`${HOME}/${idOf("reader")}`, {fetch: server.fetch})
    await click("Change")
    expect(await box("Operate mails")).toHaveProperty("disabled", true)
    expect(await box("mail.send")).toHaveProperty("disabled", true)
    expect(await box("admin")).toHaveProperty("disabled", true)
    expect(await box("support")).toHaveProperty("disabled", false)
    first.unmount()

    open(`${HOME}/${idOf("sender")}`, {fetch: server.fetch})
    await click("Change")
    const set = await box("Operate mails")
    expect(set.getAttribute("aria-checked")).toBe("true")
    await userEvent.click(set)
    expect(within(effect()).getByRole("status").textContent).toBe("No longer: mail.get, mail.list, mail.send")
    await userEvent.click(set)
    expect(effect().textContent).toContain("It may do the same as now.")
  })

  it("says when an account keeps a right that is taken from it", async () => {
    open(`${HOME}/${idOf("importer")}`, {fetch: fakeServer([account("importer", {permissions: ["mail.list"], roles: ["support"]})]).fetch})
    await click("Change")
    await userEvent.click(await box("mail.list"))
    expect(within(effect()).getByRole("status").textContent)
      .toBe("It may do the same as now.Taken from the account, but it still may: mail.list")
  })

  it("finds a permission by a part of its name", async () => {
    open(`${HOME}/new`, {fetch: fakeServer([]).fetch})
    await userEvent.type(await screen.findByLabelText("Search permissions"), "send")
    expect(screen.queryByRole("checkbox", {name: "orders.list"})).toBeNull()
    expect(await box("mail.send")).toBeTruthy()
    await userEvent.type(screen.getByLabelText("Search permissions"), "xyz")
    expect(screen.getByText("No permission matches.")).toBeTruthy()
  })

  it("does not undo what somebody else changed, and shows the account as it is now", async () => {
    const server = fakeServer([account("importer", {permissions: ["mail.list"]})])
    open(`${HOME}/${idOf("importer")}`, {fetch: server.fetch})
    await click("Change")
    await userEvent.type(await screen.findByLabelText(/^Description/), "Mine")
    server.change(idOf("importer"), {permissions: [], description: "Theirs"})
    await click("Save")
    expect((await screen.findByRole("alert")).textContent).toContain("Somebody changed this account")
    await click("Show the account as it is now")
    expect(await screen.findByText("Theirs")).toBeTruthy()
    expect(server.of("serviceAccounts.update")).toHaveLength(1)
  })

  it("names the right that is missing when the server refuses", async () => {
    open(`${HOME}/${idOf("importer")}`, {fetch: fakeServer([account("importer")], {
      "serviceAccounts.update": () => problem(403, "service_account.right_not_held", "You do not hold the permission 'mail.list'."),
    }).fetch})
    await click("Change")
    await userEvent.click(await box("mail.list"))
    await click("Save")
    expect(await screen.findByText(/You do not hold the permission 'mail.list'/)).toBeTruthy()
    await waitFor(() => expect(screen.getByRole("form", {name: "Change the service account"})).toBeTruthy())
  })
})

describe("effective rights", () => {
  it("come from the account, its roles and everybody, and an unknown permission is marked", () => {
    expect(effective(OFFER, {permissions: ["x.gone", "mail.get"], roles: ["admin"]})).toEqual([
      {permission: "mail.get", isGiven: true, roles: ["admin"], isOfEverybody: false, isDeclared: true},
      {permission: "mail.list", isGiven: false, roles: ["admin"], isOfEverybody: false, isDeclared: true},
      {permission: "mail.send", isGiven: false, roles: ["admin"], isOfEverybody: false, isDeclared: true},
      {permission: "orders.list", isGiven: false, roles: ["admin"], isOfEverybody: true, isDeclared: true},
      {permission: "x.gone", isGiven: true, roles: [], isOfEverybody: false, isDeclared: false},
    ])
  })
})
