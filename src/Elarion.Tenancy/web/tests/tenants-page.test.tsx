// The page of the people who run an application with several tenants (ADR-0327).
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"
import {READ, fakeServer, open, problem, tenant} from "./harness.js"

const rowOf = async (id: string) => (await screen.findByText(id)).closest("tr")!
const buttonsOf = (row: HTMLElement) => within(row).queryAllByRole("button").map((button) => button.textContent)

describe("the tenants page", () => {
  it("shows each tenant with its state, and offers what the state allows", async () => {
    open("/admin/tenants", {fetch: fakeServer([
      tenant("acme", {name: "Acme Ltd"}), tenant("bolt", {state: "Suspended"}), tenant("cork", {isBehind: true}),
      tenant("dune", {state: "Provisioning"}), tenant("echo", {state: "Erased"}),
    ]).fetch})

    const acme = await rowOf("acme")
    expect(within(acme).getByText("Acme Ltd")).toBeTruthy()
    expect(within(acme).getByText("Active")).toBeTruthy()
    expect(buttonsOf(acme)).toEqual(["Suspend"])
    expect(buttonsOf(await rowOf("bolt"))).toEqual(["Let back in"])
    expect(within(await rowOf("cork")).getByText("Waits for a migration")).toBeTruthy()
    expect(buttonsOf(await rowOf("cork"))).toEqual(["Migrate", "Suspend"])
    expect(buttonsOf(await rowOf("dune"))).toEqual(["Finish creating"])
    expect(buttonsOf(await rowOf("echo"))).toEqual([])
  })

  it("creates a tenant and shows it", async () => {
    const server = fakeServer([])
    open("/admin/tenants", {fetch: server.fetch})
    expect(await screen.findByText("The application has no tenant yet.")).toBeTruthy()

    await userEvent.click(screen.getByRole("button", {name: "New tenant"}))
    const dialog = await screen.findByRole("dialog")
    await userEvent.type(within(dialog).getByLabelText(/^Id/), "acme")
    await userEvent.click(within(dialog).getByRole("button", {name: "Create"}))

    await rowOf("acme")
    expect(server.of("tenants.create")).toEqual([{id: "acme", name: null}])
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
  })

  it("keeps the form open with what is wrong when the id is taken", async () => {
    open("/admin/tenants", {fetch: fakeServer([], {"tenants.create": () => problem(409, "tenants.exists", "It exists.")}).fetch})
    await userEvent.click(await screen.findByRole("button", {name: "New tenant"}))
    const dialog = await screen.findByRole("dialog")
    await userEvent.type(within(dialog).getByLabelText(/^Id/), "acme")
    await userEvent.click(within(dialog).getByRole("button", {name: "Create"}))
    expect(await within(dialog).findByText("This id is taken. The id of an erased tenant is never given out again.")).toBeTruthy()
  })

  it("asks before it suspends a tenant, and lets it back in without a question", async () => {
    const server = fakeServer([tenant("acme")])
    open("/admin/tenants", {fetch: server.fetch})

    await userEvent.click(within(await rowOf("acme")).getByRole("button", {name: "Suspend"}))
    const question = await screen.findByRole("alertdialog")
    expect(question.textContent).toContain("Suspend the tenant acme?")
    expect(server.of("tenants.suspend")).toEqual([])
    await userEvent.click(within(question).getByRole("button", {name: "Suspend"}))
    await userEvent.click(await screen.findByRole("button", {name: "Let back in"}))

    await screen.findByRole("button", {name: "Suspend"})
    expect(server.of("tenants.suspend")).toEqual([{id: "acme"}])
    expect(server.of("tenants.activate")).toEqual([{id: "acme"}])
  })

  it("migrates a tenant whose store is behind, and says why it could not", async () => {
    const server = fakeServer([tenant("acme", {isBehind: true})], {"tenants.migrate": () => problem(409, "tenants.wrong_state", "Not now.")})
    open("/admin/tenants", {fetch: server.fetch})
    await userEvent.click(within(await rowOf("acme")).getByRole("button", {name: "Migrate"}))
    expect((await screen.findByRole("alert")).textContent).toContain("The tenant's state has changed since.")
    expect(server.of("tenants.migrate")).toEqual([{id: "acme"}])
  })

  it("offers nothing to change to a caller who may only look", async () => {
    open("/admin/tenants", {fetch: fakeServer([tenant("acme"), tenant("bolt", {state: "Suspended"})]).fetch, permissions: READ})
    expect(buttonsOf(await rowOf("acme"))).toEqual([])
    expect(buttonsOf(await rowOf("bolt"))).toEqual([])
    expect(screen.queryByRole("button", {name: "New tenant"})).toBeNull()
  })

  it("says who manages the tenants to a person who is refused", async () => {
    open("/admin/tenants", {fetch: fakeServer([], {
      "tenants.list": () => problem(403, "tenants.whole_application_required", "Not for a tenant."),
    }).fetch})
    expect((await screen.findByRole("alert")).textContent).toContain("managed by the people who run the whole application")
    expect(screen.queryByRole("button", {name: "New tenant"})).toBeNull()
  })

  it("is in the navigation and the target of a tenant's record, only for a caller who may list them", async () => {
    const {registry} = open("/", {fetch: fakeServer([]).fetch})
    expect(registry.get(shellNavigation).map(({id, to}) => [id, to])).toEqual([["tenants.all", "/admin/tenants"]])
    expect((await screen.findByRole("link")).getAttribute("href")).toBe("/admin/tenants")
    expect(open("/", {fetch: fakeServer([]).fetch, permissions: []}).registry.get(shellNavigation)).toEqual([])
  })
})
