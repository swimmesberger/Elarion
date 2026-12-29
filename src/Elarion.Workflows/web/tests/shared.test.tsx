// What the module gives to the pages of others and to the application's search (ADR-0317), and its routes as an application mounts
// them.
import {Suspense} from "react"
import {describe, expect, it} from "vitest"
import {render, screen} from "@testing-library/react"
import {createMemoryHistory, createRootRoute, createRoute, createRouter, Outlet, RouterProvider} from "@tanstack/react-router"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {userEvent} from "@testing-library/user-event"
import {createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {
  createShell, operationsSection, shellNavigation, ShellProvider, shellRecordPages, shellRelatedLinks, shellSearchProviders,
} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import {details, fakeServer, idOf, OPERATE, page, problem, READ, run, workflow, workflows} from "./harness.js"

const TRACE = "4bf92f3577b34da6a3ce929d0e0e4736"

const capabilities = (permissions: readonly string[]) => ({
  user: {isAuthenticated: true},
  isModuleEnabled: () => true,
  hasPermission: (permission: string) => permissions.includes(permission),
  hasRole: () => false,
  isFlagEnabled: () => true,
})

const composed = (permissions: readonly string[] = READ) =>
  createContributionRegistry([manifest], capabilities(permissions), {mounts: {Workflows: "/admin/workflows"}})

function search(text: string, fetch: typeof globalThis.fetch, permissions: readonly string[] = READ) {
  return composed(permissions).get(shellSearchProviders)[0]!.search(text, {
    signal: new AbortController().signal,
    transport: {rpcUrl: "/rpc", fetch},
    labels: createLabels({messages: labels}),
    can: (permission) => permissions.includes(permission),
  })
}

describe("what the Workflows module shares", () => {
  it("puts its item into the section of the operator modules, and names the page of a run and the runs of a trace", () => {
    const registry = composed()
    expect(registry.get(shellNavigation).map(({to, section}) => [to, section])).toEqual([["/admin/workflows", operationsSection.id]])
    expect(registry.get(shellRecordPages).map(({resource, to}) => [resource, to])).toEqual([["workflows.runs", "/admin/workflows/runs/$id"]])
    expect(registry.get(shellRelatedLinks).map(({to}) => to)).toEqual(["/admin/workflows/runs?trace=$trace&from=$from&before=$before"])
    const nobody = composed([])
    for (const point of [shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders]) expect(nobody.get(point as never)).toEqual([])
  })

  it("finds a run by its key, whatever the key looks like", async () => {
    const found = run({key: "Order 2026/0117", state: "Failed"})
    const server = fakeServer({"workflows.runs.list": () => page([found])})
    expect(await search(found.key, server.fetch)).toEqual([{
      id: found.id, title: "Order 2026/0117", description: "orders.fulfil · Failed", to: "~/runs/$runId", module: "Workflows", params: {runId: found.id},
    }])
    expect(server.calls).toEqual([{method: "workflows.runs.list", params: {filter: {key: found.key}, size: 5}}])
  })

  it("finds a run by its id, and the runs whose key is an id", async () => {
    const byId = run({id: idOf(5000)})
    const byKey = run({key: byId.id})
    const server = fakeServer({"workflows.runs.get": () => details(byId), "workflows.runs.list": () => page([byKey])})
    expect((await search(byId.id, server.fetch)).map(({id}) => id)).toEqual([byId.id, byKey.id])

    const gone = fakeServer({"workflows.runs.get": () => problem(404, "workflows.not_found", "No run"), "workflows.runs.list": () => page([])})
    expect(await search(byId.id, gone.fetch)).toEqual([])
  })

  it("finds the runs of a trace, each once", async () => {
    const found = run()
    const server = fakeServer({"workflows.runs.list": () => page([found])})
    expect(await search(TRACE, server.fetch)).toHaveLength(1)
    const filters = server.of("workflows.runs.list").map(({params}) => params.filter as Record<string, string>)
    expect(filters[0]).toEqual({key: TRACE})
    expect(filters[1]!.traceId).toBe(TRACE)
    expect(Date.parse(filters[1]!.startedBefore!) - Date.parse(filters[1]!.startedFrom!)).toBe(31 * 86_400_000)
  })

  it("asks a person who may not list for nothing but an id, and shows what is no missing run", async () => {
    const server = fakeServer({"workflows.runs.get": () => problem(500, "internal", "broken")})
    expect(await search("2026-0117", server.fetch, ["workflows.runs.get"])).toEqual([])
    expect(server.calls).toEqual([])
    await expect(search(idOf(1), server.fetch, ["workflows.runs.get"])).rejects.toThrow("broken")
  })
})

describe("the routes", () => {
  function open(path: string, permissions: readonly string[] = OPERATE) {
    const found = run({key: "2026-0117", state: "Failed", endedAt: "2026-06-01T15:00:00Z"})
    const server = fakeServer({
      "workflows.list": () => workflows(workflow({runs: {open: 0, inTrouble: 0, stalled: 0, failed: 1}})),
      "workflows.runs.list": () => page([found]), "workflows.runs.get": () => details(found),
    })
    const root = createRootRoute({component: () => <Suspense><Outlet/></Suspense>})
    const start = createRoute({getParentRoute: () => root, path: "/", component: () => <p>Start</p>})
    const router = createRouter({
      routeTree: root.addChildren([start, ...routes(root, "operations")]), history: createMemoryHistory({initialEntries: [path]}),
      context: {caps: capabilities(permissions)} as never,
    })
    const shell = createShell({
      capabilities: capabilities(permissions), transport: {rpcUrl: "/rpc", fetch: server.fetch}, labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: labels}),
      navigation: createRouterNavigation(router as never), confirm: async () => true, notify: () => {},
    })
    render(
      <QueryClientProvider client={new QueryClient({defaultOptions: {queries: {retry: false}}})}>
        <ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider>
      </QueryClientProvider>
    )
    return {server, router, found}
  }

  it("lead from a number to its runs, from a run back to the same list, wherever the application mounts them", async () => {
    const {server, router, found} = open("/operations")
    expect(moduleMounts(router as never)).toEqual({Workflows: "/operations"})
    await userEvent.click(await screen.findByRole("link", {name: "orders.fulfil, Failed: 1"}))
    await userEvent.click(await screen.findByRole("link", {name: "2026-0117"}))
    expect(await screen.findByRole("heading", {level: 1, name: "2026-0117"})).toBeTruthy()
    expect(router.state.location.pathname).toBe(`/operations/runs/${found.id}`)

    router.history.back()
    await screen.findByRole("table", {name: "Runs"})
    expect(router.state.location.search).toEqual({workflow: "orders.fulfil", state: "Failed"})
    expect(server.of("workflows.runs.list").every(({params}) => JSON.stringify(params.filter) === '{"workflow":"orders.fulfil","state":"Failed"}')).toBe(true)
  })

  it("send a person away from a page they may not read", async () => {
    const {router} = open("/operations", ["workflows.list"])
    expect(await screen.findByRole("table", {name: "Workflows"})).toBeTruthy()
    expect(screen.queryByRole("link", {name: "All runs"})).toBeNull()
    router.history.push("/operations/runs")
    expect(await screen.findByText("Start")).toBeTruthy()
  })
})
