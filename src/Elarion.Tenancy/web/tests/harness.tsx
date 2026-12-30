// The module under test as an application composes it: its real client and generated schemas over a fake server (the shell's
// transport's fetch), its route factory below /admin on a real router, and its manifest in a registry.
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {Outlet, RouterProvider, createMemoryHistory, createRootRouteWithContext, createRoute, createRouter} from "@tanstack/react-router"
import {createContributionRegistry, type CapabilityReader} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, RecordLink, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import type {RpcMethods} from "../src/generated/rpc-types.js"

export type Tenant = RpcMethods["tenants.list"]["result"]["tenants"][number]

/** The operation that looks: the set `read`. */
export const READ = ["tenants.list"] as const
/** The set `operate`. */
export const OPERATE = [...READ, "tenants.create", "tenants.suspend", "tenants.activate", "tenants.migrate"] as const

type Answer = (params: Record<string, unknown>) => unknown

export function tenant(id: string, overrides: Partial<Tenant> = {}): Tenant {
  return {id, name: null, state: "Active", isBehind: false, createdAt: "2026-06-01T10:00:00Z", changedAt: "2026-06-01T10:00:00Z", ...overrides}
}

/** A server with these tenants; `answers` replaces an operation. */
export function fakeServer(tenants: readonly Tenant[], answers: Readonly<Record<string, Answer>> = {}) {
  const store = new Map(tenants.map((one) => [one.id, one]))
  const calls: { readonly method: string; readonly params: Record<string, unknown> }[] = []
  const change = (params: Record<string, unknown>, next: Partial<Tenant>) => {
    const id = String(params.id)
    store.set(id, {...(store.get(id) ?? tenant(id)), ...next})
    return store.get(id)
  }
  const operations: Record<string, Answer> = {
    "tenants.list": () => ({tenants: [...store.values()]}),
    "tenants.create": (params) => change(params, {name: params.name as string | null, state: "Active"}),
    "tenants.suspend": (params) => change(params, {state: "Suspended"}),
    "tenants.activate": (params) => change(params, {state: "Active"}),
    "tenants.migrate": (params) => change(params, {isBehind: false}),
    ...answers,
  }
  const fetch = (async (input: string | URL | Request, init?: RequestInit) => {
    const url = String(input)
    const method = decodeURIComponent(url.slice(url.lastIndexOf("/") + 1))
    const params = JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>
    calls.push({method, params})
    const result = await (operations[method] ?? (() => problem(404, "not_found", `No fake for ${method}`)))(params)
    return result instanceof Response ? result
      : new Response(JSON.stringify(result), {status: 200, headers: {"content-type": "application/json"}})
  }) as typeof globalThis.fetch
  return {fetch, of: (method: string) => calls.filter((call) => call.method === method).map(({params}) => params)}
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {status, headers: {"content-type": "application/problem+json"}})
}

/** Opens the application at `path`; the module is mounted at /admin/tenants, and the start page links to a tenant's record. */
export function open(path: string, options: { readonly fetch: typeof globalThis.fetch; readonly permissions?: readonly string[] }) {
  const permissions: readonly string[] = options.permissions ?? OPERATE
  const capabilities = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const root = createRootRouteWithContext<{ caps: CapabilityReader }>()({component: Outlet})
  const home = createRoute({getParentRoute: () => root, path: "/", component: () => <p>Start <RecordLink resource="tenants" id="acme"/></p>})
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const router = createRouter({
    routeTree: root.addChildren([home, admin.addChildren([...routes(admin)])]),
    history: createMemoryHistory({initialEntries: [path]}),
    context: {caps: capabilities},
  })
  const registry = createContributionRegistry([manifest], capabilities, {mounts: moduleMounts(router)})
  const shell = createShell({
    capabilities,
    transport: {rpcUrl: "https://api.test/rpc", fetch: options.fetch},
    labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: labels}),
    navigation: createRouterNavigation(router),
  })
  const view = render(
    <QueryClientProvider client={new QueryClient({defaultOptions: {queries: {retry: false}}})}>
      <ContributionProvider registry={registry}><ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider></ContributionProvider>
    </QueryClientProvider>
  )
  return {...view, router, registry}
}
