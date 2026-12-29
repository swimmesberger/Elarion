// The module under test as an application composes it: its real client and generated schemas over a fake server (the shell's
// transport's fetch), its route factory below /admin on a real router, and its manifest in a registry with one of the application.
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {Outlet, RouterProvider, createMemoryHistory, createRootRouteWithContext, createRoute, createRouter} from "@tanstack/react-router"
import {contribute, createContributionRegistry, type CapabilityReader} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, shellRecordPages, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import type {TrailEntry, TrailItem, TrailPageResult} from "../src/types.js"

/** The operations that look: the set `read`. */
export const READ = ["auditTrail.list", "auditTrail.get", "auditTrail.status"] as const
/** The set `operate`. */
export const OPERATE = [...READ, "auditTrail.export"] as const

type Answer = (params: Record<string, unknown>) => unknown

/** A server that answers each operation, and each route with its query, with its function; every call is recorded. */
export function fakeServer(answers: Readonly<Record<string, Answer>>) {
  const calls: { readonly method: string; readonly url: string; readonly params: Record<string, unknown> }[] = []
  const fetch = (async (input: string | URL | Request, init?: RequestInit) => {
    const url = String(input)
    const [path, query] = url.split("?") as [string, string | undefined]
    const method = path.includes("/rpc/") ? decodeURIComponent(path.slice(path.lastIndexOf("/") + 1)) : path
    const params = path.includes("/rpc/")
      ? JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>
      : Object.fromEntries(new URLSearchParams(query))
    calls.push({method, url, params})
    const answer = answers[method]
    const result = answer === undefined ? problem(404, "not_found", `No fake for ${method}`) : await answer(params)
    if (result instanceof Response) return result
    return new Response(JSON.stringify(result), {status: 200, headers: {"content-type": "application/json"}})
  }) as typeof globalThis.fetch
  return {fetch, calls, of: (method: string) => calls.filter((call) => call.method === method)}
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {status, headers: {"content-type": "application/problem+json"}})
}

export const TRACE = "0af7651916cd43dd8448eb211c80319c"
let sequence = 0

/** An entry as the list answers it. */
export function item(overrides: Partial<TrailItem> = {}): TrailItem {
  sequence++
  return {
    id: `0190f3a2-0000-7000-8000-${String(sequence).padStart(12, "0")}`, occurredAt: "2026-06-01T14:00:05Z", action: "invoices.send",
    module: "Invoicing", userId: "u-1", userName: "Ada Lovelace", tenantId: null, resource: "invoices", resourceId: "7", parentResource: null,
    parentResourceId: null, outcome: "Succeeded", errorKind: null, traceId: TRACE, changeCount: 1, ...overrides,
  }
}

/** A page of entries, from thirty days back as the server says it. */
export function page(items: readonly TrailItem[], overrides: Partial<TrailPageResult> = {}): TrailPageResult {
  return {
    items: [...items], startCursor: null, endCursor: null, hasNext: false, hasPrevious: false, from: "2026-05-02T14:00:00Z", readsLeftOut: true,
    ...overrides,
  }
}

/** One entry as `auditTrail.get` answers it. */
export function entry(shown: Partial<TrailItem> = {}, more: Partial<Omit<TrailEntry, "item">> = {}): TrailEntry {
  return {
    item: item(shown), changes: [], details: {}, unreadable: false,
    seal: {state: "NotSealed", number: null, sealedAt: null, tenantNotCovered: false}, ...more,
  }
}

/** A trail that is not sealed and kept for ever. */
export const STATUS = {"auditTrail.status": () => ({sealed: false, retainFor: null, extent: null})}

export interface AppOptions {
  readonly fetch: typeof globalThis.fetch
  readonly permissions?: readonly string[]
  /** Labels of the application. */
  readonly messages?: Readonly<Record<string, string>>
  readonly timeZone?: string
}

/** Opens the application at `path`; the module is mounted at /admin/audit-trail, and /invoices/$id is a page of the application. */
export function open(path: string, options: AppOptions) {
  const permissions: readonly string[] = options.permissions ?? OPERATE
  const capabilities = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const root = createRootRouteWithContext<{ caps: CapabilityReader }>()({component: Outlet})
  const home = createRoute({getParentRoute: () => root, path: "/", component: () => <p>Start</p>})
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const router = createRouter({
    routeTree: root.addChildren([home, admin.addChildren([...routes(admin)])]),
    history: createMemoryHistory({initialEntries: [path]}),
    context: {caps: capabilities},
  })
  const registry = createContributionRegistry([
    manifest,
    {name: "Invoicing", contributes: [contribute(shellRecordPages, [{id: "invoice", resource: "invoices", to: "/invoices/$id"}])]},
  ], capabilities, {mounts: moduleMounts(router)})
  const shell = createShell({
    capabilities,
    transport: {rpcUrl: "https://api.test/rpc", fetch: options.fetch},
    labels: createLabels({locale: "en-GB", timeZone: options.timeZone ?? "UTC", messages: {...labels, ...options.messages}}),
    navigation: createRouterNavigation(router),
  })
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const view = render(
    <QueryClientProvider client={queryClient}>
      <ContributionProvider registry={registry}><ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider></ContributionProvider>
    </QueryClientProvider>
  )
  return {...view, router, registry, shell, search: () => router.state.location.search as Record<string, unknown>}
}
