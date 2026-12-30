// The module under test as an application composes it: its real client and generated schemas over a fake server (the shell's
// transport's fetch), its route factory below /admin on a real router, and its manifest in a registry.
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {Outlet, RouterProvider, createMemoryHistory, createRootRouteWithContext, createRoute, createRouter} from "@tanstack/react-router"
import {createContributionKit, createContributionRegistry, type CapabilityReader} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, RecordLink, ShellLink, shellRecordPages, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import {effective} from "../src/rights.js"
import type {Account, AccountView, Offer} from "../src/types.js"

/** The operations that look: the set `read`. */
export const READ = ["serviceAccounts.list", "serviceAccounts.get", "serviceAccounts.permissions.list"] as const
/** The set `operate`. */
export const OPERATE = [
  ...READ, "serviceAccounts.create", "serviceAccounts.update", "serviceAccounts.disable", "serviceAccounts.enable", "serviceAccounts.delete",
] as const

/** An application with mails and orders. The caller may give everything but sending mails and the role `admin`. */
export const OFFER: Offer = {
  modules: [
    {
      module: "Mail",
      sets: [
        {id: "mail:read", label: "Read mails", description: "Look at the mails.", permissions: ["mail.get", "mail.list"], canGive: true},
        {id: "mail:operate", label: "Operate mails", description: null, permissions: ["mail.get", "mail.list", "mail.send"], canGive: false},
      ],
      permissions: [
        {permission: "mail.get", canGive: true, roles: ["admin", "support"], isOfEverybody: false},
        {permission: "mail.list", canGive: true, roles: ["admin", "support"], isOfEverybody: false},
        {permission: "mail.send", canGive: false, roles: ["admin"], isOfEverybody: false},
      ],
    },
    {
      module: "Orders", sets: [],
      permissions: [{permission: "orders.list", canGive: true, roles: ["admin"], isOfEverybody: true}],
    },
  ],
  roles: [{role: "admin", canGive: false}, {role: "support", canGive: true}],
}

export interface Stored extends Account {
  readonly version: number
  readonly permissions: readonly string[]
  readonly roles: readonly string[]
  readonly appPasswords: number
}

/** The id of the account with this name: a UUID, as the schema asks for. */
export function idOf(name: string): string {
  const digits = [...name].map((letter) => letter.charCodeAt(0).toString(16)).join("").padEnd(12, "0").slice(0, 12)
  return `00000000-0000-4000-8000-${digits}`
}

export function account(name: string, overrides: Partial<Stored> = {}): Stored {
  return {
    id: idOf(name), name, description: null, allowsAppPasswords: true, createdAt: "2026-06-01T10:00:00Z", disabledAt: null,
    version: 1, permissions: [], roles: [], appPasswords: 0, ...overrides,
  }
}

function viewOf({version, permissions, roles, appPasswords, ...summary}: Stored): AccountView {
  return {
    account: summary, version, permissions: [...permissions], roles: [...roles], appPasswords,
    rights: [...effective(OFFER, {permissions, roles})],
  }
}

type Params = Record<string, unknown>
type Answer = (params: Params) => unknown

/** A server with these accounts; `answers` replaces an operation. */
export function fakeServer(accounts: readonly Stored[], answers: Readonly<Record<string, Answer>> = {}) {
  const store = new Map(accounts.map((one) => [one.id, one]))
  const calls: { readonly method: string; readonly params: Params }[] = []
  const missing = () => problem(404, "service_account.not_found", "There is no such service account.")
  const change = ({id}: Params, next: Partial<Stored>) => {
    const stored = store.get(String(id))
    if (stored === undefined) return missing()
    const changed = {...stored, ...next, version: stored.version + 1}
    store.set(changed.id, changed)
    return viewOf(changed)
  }
  const operations: Record<string, Answer> = {
    "serviceAccounts.list": () => ({
      accounts: [...store.values()].map((one) => viewOf(one).account),
    }),
    "serviceAccounts.get": ({id}) => store.has(String(id)) ? viewOf(store.get(String(id))!) : missing(),
    "serviceAccounts.permissions.list": () => OFFER,
    "serviceAccounts.create": (params) => {
      const made = account(String(params.name), params as Partial<Stored>)
      store.set(made.id, made)
      return viewOf(made)
    },
    "serviceAccounts.update": ({id, version, ...details}) => version === store.get(String(id))?.version
      ? change({id}, details as Partial<Stored>)
      : problem(409, "service_account.changed", "Somebody changed it."),
    "serviceAccounts.disable": (params) => change(params, {disabledAt: "2026-06-02T10:00:00Z"}),
    "serviceAccounts.enable": (params) => change(params, {disabledAt: null}),
    "serviceAccounts.delete": ({id}) => store.delete(String(id)) ? new Response(null, {status: 204}) : missing(),
    ...answers,
  }
  const fetch = (async (input: string | URL | Request, init?: RequestInit) => {
    const url = String(input)
    const method = decodeURIComponent(url.slice(url.lastIndexOf("/") + 1))
    const params = JSON.parse(String(init?.body ?? "{}")) as Params
    calls.push({method, params})
    const result = await (operations[method] ?? (() => problem(404, "not_found", `No fake for ${method}`)))(params)
    return result instanceof Response ? result
      : new Response(JSON.stringify(result), {status: 200, headers: {"content-type": "application/json"}})
  }) as typeof globalThis.fetch
  return {
    fetch,
    of: (method: string) => calls.filter((call) => call.method === method).map(({params}) => params),
    /** Another person changes the account behind the page's back. */
    change: (id: string, next: Partial<Stored>) => void change({id}, next),
  }
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {status, headers: {"content-type": "application/problem+json"}})
}

// What the page of the independent agents contributes, which lives in another package.
const {defineModule, contribute} = createContributionKit()
const agents = defineModule({
  name: "IndependentAgents", contributes: [contribute(shellRecordPages, [{id: "agent", resource: "independentAgents", to: "/agents/$id"}])],
})

/**
 * Opens the application at `path`; the module is mounted at /admin/service-accounts. The start page links to an account's record and,
 * as the page of the agents does, to the form for an account without app passwords.
 */
export function open(path: string, options: { readonly fetch: typeof globalThis.fetch; readonly permissions?: readonly string[]; readonly hasAgents?: boolean }) {
  const permissions: readonly string[] = options.permissions ?? OPERATE
  const capabilities = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const root = createRootRouteWithContext<{ caps: CapabilityReader }>()({component: Outlet})
  const home = createRoute({getParentRoute: () => root, path: "/", component: () => (
    <p>
      Start <RecordLink resource="serviceAccounts" id={idOf("importer")}/>
      <ShellLink module="AppPasswords" to="~/new?appPasswords=false">New agent</ShellLink>
    </p>
  )})
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const router = createRouter({
    routeTree: root.addChildren([home, admin.addChildren([...routes(admin)])]),
    history: createMemoryHistory({initialEntries: [path]}),
    context: {caps: capabilities},
  })
  const registry = createContributionRegistry(options.hasAgents === true ? [manifest, agents] : [manifest], capabilities, {mounts: moduleMounts(router)})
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
