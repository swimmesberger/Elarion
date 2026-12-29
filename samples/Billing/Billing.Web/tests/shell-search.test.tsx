// The search field over two modules (spec 0166, FR-034): the providers of Clients and Invoicing, as the application composes
// them, over a server the test plays. Each is asked under its own permission, and one that fails leaves the other's hits.
import {afterEach, describe, expect, it} from "vitest"
import {cleanup, render, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {createMemoryHistory, createRootRouteWithContext, createRoute, createRouter, Outlet, RouterProvider} from "@tanstack/react-router"
import {createContributionRegistry, type ModuleManifest} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createShell, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {manifest as clients, routes as clientRoutes} from "@billing/clients"
import {manifest as invoicing, routes as invoicingRoutes} from "@billing/invoicing"
import {labels} from "@/platform/labels"
import {ShellSearch} from "@/platform/ShellSearch"

afterEach(cleanup)
// The router restores the scroll position, which jsdom cannot.
window.scrollTo = () => {}

const CLIENT = {id: "0190f3a2-0000-7000-8000-000000000001", number: "C-000117", name: "Müller Straßenbau GmbH", email: "office@mueller-bau.example", position: 1}
const INVOICE = {id: "0190f3a2-0000-7000-8000-000000000002", number: "I-000117", status: "Overdue", position: 3}

const found = (items: readonly unknown[], similar = false) => ({
  items, page: 1, size: 5, total: items.length, hasNext: false, hasPrevious: false, similar,
})

// Each is typed against its own module's vocabulary; the registry takes them as one list, as in app.tsx.
const manifests: ReadonlyArray<ModuleManifest> = [clients, invoicing]

type Answers = Readonly<Record<string, () => unknown>>

function application(answers: Answers, permissions: readonly string[] = ["clients.list", "invoices.list"]) {
  const calls: string[] = []
  const fetch = (async (input: string | URL | Request) => {
    const url = new URL(String(input), "http://billing.test")
    const method = decodeURIComponent(url.pathname.slice(url.pathname.lastIndexOf("/") + 1))
    calls.push(method)
    const answer = answers[method]
    return answer === undefined
      ? new Response(JSON.stringify({status: 500, code: "internal", title: "broken"}), {status: 500, headers: {"content-type": "application/problem+json"}})
      : new Response(JSON.stringify(answer()), {status: 200, headers: {"content-type": "application/json"}})
  }) as typeof globalThis.fetch
  const caps = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const root = createRootRouteWithContext<{ caps: typeof caps }>()({component: () => <><ShellSearch/><Outlet/></>})
  const home = createRoute({getParentRoute: () => root, path: "/"})
  const router = createRouter({
    routeTree: root.addChildren([home, ...clientRoutes(root), ...invoicingRoutes(root)]),
    history: createMemoryHistory({initialEntries: ["/"]}),
    context: {caps},
  })
  const registry = createContributionRegistry(manifests, caps, {mounts: moduleMounts(router)})
  const shell = createShell({
    capabilities: caps, labels, navigation: createRouterNavigation(router), transport: {rpcUrl: "http://billing.test/rpc", fetch},
  })
  render(
    <QueryClientProvider client={new QueryClient({defaultOptions: {queries: {retry: false}}})}>
      <ContributionProvider registry={registry}>
        <ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider>
      </ContributionProvider>
    </QueryClientProvider>
  )
  return {calls, router}
}

async function type(text: string) {
  await userEvent.type(await screen.findByRole("searchbox"), text)
}

describe("the application's search field", () => {
  it("finds clients and invoices, each in its group and with a link to its page", async () => {
    application({"clients.search": () => found([CLIENT]), "invoices.search": () => found([INVOICE])})
    await type("117")

    const ofClients = within(await screen.findByRole("region", {name: "Clients"}))
    const ofInvoices = within(await screen.findByRole("region", {name: "Invoices"}))
    expect(ofClients.getByRole("link").getAttribute("href")).toBe(`/clients/${CLIENT.id}`)
    expect(ofInvoices.getByRole("link").getAttribute("href")).toBe("/invoices?number=I-000117")
  })

  it("opens the found invoice on the page of the invoices", async () => {
    const row = (number: string) => ({
      id: `0190f3a2-0000-7000-8000-000000${number.slice(2)}`, clientId: CLIENT.id, number, amountCents: 1999, currency: "EUR", status: "Sent", dueDate: "2026-12-28",
    })
    application({
      "clients.search": () => found([]), "invoices.search": () => found([INVOICE]), "clients.list": () => ({clients: [CLIENT]}),
      "invoices.list": () => ({invoices: [row("I-000117"), row("I-000118")]}),
    })
    await type("117")
    await userEvent.click(within(await screen.findByRole("region", {name: "Invoices"})).getByRole("link"))

    expect(await screen.findByRole("cell", {name: "I-000117"})).toBeDefined()
    expect(screen.queryByRole("cell", {name: "I-000118"})).toBeNull()

    await userEvent.click(screen.getByRole("button", {name: "Show all invoices"}))
    expect(await screen.findByRole("cell", {name: "I-000118"})).toBeDefined()
  })

  it("does not ask a module whose permission the person lacks", async () => {
    const {calls} = application({"clients.search": () => found([CLIENT]), "invoices.search": () => found([INVOICE])}, ["clients.list"])
    await type("117")

    await screen.findByRole("region", {name: "Clients"})
    expect(screen.queryByRole("region", {name: "Invoices"})).toBeNull()
    expect(calls).toEqual(["clients.search"])
  })

  it("keeps the clients when the invoices cannot be asked, and says so", async () => {
    application({"clients.search": () => found([CLIENT])})
    await type("117")

    expect(within(await screen.findByRole("region", {name: "Invoices"})).getByText("Could not be asked.")).toBeDefined()
    expect(within(screen.getByRole("region", {name: "Clients"})).getByRole("link")).toBeDefined()
  })

  it("leaves out clients that only resemble the text, and asks nobody for an id", async () => {
    const {calls} = application({"clients.search": () => found([CLIENT], true), "invoices.search": () => found([])})
    await type("Strassenbua")
    await waitFor(() => expect(screen.getByText("Nothing found.")).toBeDefined())
    expect(calls).toHaveLength(2)

    await userEvent.clear(screen.getByRole("searchbox"))
    await userEvent.click(screen.getByRole("searchbox"))
    await userEvent.paste(CLIENT.id)
    await waitFor(() => expect(screen.getByText("Nothing found.")).toBeDefined())
    expect(calls).toHaveLength(2)
  })
})
