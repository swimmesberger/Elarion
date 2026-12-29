// The module under test as an application composes it: its real client and generated schemas over a fake server (the shell's
// transport's fetch), its route factory below /admin on a real router, and its manifest in a registry beside one that shows
// the audit entries of a record.
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {Outlet, RouterProvider, createMemoryHistory, createRootRouteWithContext, createRoute, createRouter} from "@tanstack/react-router"
import {contribute, createContributionRegistry, type CapabilityReader} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, RecordLink, shellRelatedLinks, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import type {Setting} from "../src/types.js"

/** The operation that looks: the set `read`. */
export const READ = ["settings.list"] as const
/** The set `operate`. */
export const OPERATE = [...READ, "settings.set", "settings.reset"] as const

type Answer = (params: Record<string, unknown>) => unknown

/** A setting as the list answers it: a number of the module Mail with its default in force. */
export function setting(overrides: Partial<Omit<Setting, "field">> & { readonly field?: Partial<Setting["field"]> } = {}): Setting {
  const {field, ...rest} = overrides
  return {
    key: "mail:retries", module: "Mail", description: "How often a mail is tried.", isSecret: false, access: "Editable", source: "Default", value: 5,
    hasValue: true, version: 0, changedAt: null, configurationKey: null, environmentVariable: null, isOutOfLimits: false, unreadableReason: null,
    ...rest,
    field: {
      kind: "Integer", isRequired: true, minimum: null, maximum: null, minimumIsExclusive: false, maximumIsExclusive: false, minLength: null, maxLength: null,
      maxDecimalPlaces: null, pattern: null, choices: null, members: null, ...field,
    } as Setting["field"],
  }
}

/** A member of a record's field. */
export function member(name: string, field: Partial<Setting["field"]>): NonNullable<Setting["field"]["members"]>[number] {
  const {members: _members, ...shape} = setting({field: {isRequired: false, ...field}}).field
  return {name, description: null, ...shape}
}

/** A server with these settings that keeps versions as the module does; `answers` replaces an operation. */
export function fakeServer(settings: readonly Setting[], answers: Readonly<Record<string, Answer>> = {}) {
  const store = new Map(settings.map((one) => [one.key, one]))
  const calls: { readonly method: string; readonly params: Record<string, unknown> }[] = []
  const change = (params: Record<string, unknown>, next: (current: Setting) => Partial<Setting>) => {
    const current = store.get(String(params.key))!
    if (current.version !== params.version) return problem(409, "settings.concurrency_conflict", "The setting was changed since.", {data: {key: current.key}})
    store.set(current.key, {...current, ...next(current)})
    return store.get(current.key)
  }
  const operations: Record<string, Answer> = {
    "settings.list": () => ({settings: [...store.values()]}),
    "settings.set": (params) => change(params, (current) => ({
      value: current.isSecret ? null : params.value, hasValue: true, source: "Store", version: current.version + 1, changedAt: "2026-12-01T10:00:00Z",
    })),
    "settings.reset": (params) => change(params, () => ({value: 5, source: "Default", version: 0, changedAt: null})),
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
  return {
    fetch, calls, of: (method: string) => calls.filter((call) => call.method === method).map(({params}) => params),
    /** What somebody else stores. */
    store: (key: string, next: Partial<Setting>) => store.set(key, {...store.get(key)!, ...next}),
  }
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string, more: object = {}): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail, ...more}), {status, headers: {"content-type": "application/problem+json"}})
}

export interface AppOptions {
  readonly fetch: typeof globalThis.fetch
  readonly permissions?: readonly string[]
  /** Labels of the application. */
  readonly messages?: Readonly<Record<string, string>>
}

/** Opens the application at `path`; the module is mounted at /admin/settings, and the start page links to a setting's record. */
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
  const home = createRoute({getParentRoute: () => root, path: "/", component: () => <p>Start <RecordLink resource="settings" id="mail:retries"/></p>})
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const router = createRouter({
    routeTree: root.addChildren([home, admin.addChildren([...routes(admin)])]),
    history: createMemoryHistory({initialEntries: [path]}),
    context: {caps: capabilities},
  })
  const registry = createContributionRegistry([
    manifest,
    {
      name: "AuditTrail",
      contributes: [contribute(shellRelatedLinks, [{
        id: "audit", label: "Audit entries", to: "/admin/audit-trail?resource=$resource&id=$id", needs: ["resource", "id"], when: {permission: "auditTrail.list"},
      }])],
    },
  ], capabilities, {mounts: moduleMounts(router)})
  const shell = createShell({
    capabilities,
    transport: {rpcUrl: "https://api.test/rpc", fetch: options.fetch},
    labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: {...labels, ...options.messages}}),
    navigation: createRouterNavigation(router),
  })
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const view = render(
    <QueryClientProvider client={queryClient}>
      <ContributionProvider registry={registry}><ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider></ContributionProvider>
    </QueryClientProvider>
  )
  return {...view, router, registry, shell, queryClient}
}
