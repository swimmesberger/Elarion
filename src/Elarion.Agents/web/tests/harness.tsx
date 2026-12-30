// The module under test as an application composes it: its real client and generated schemas over a fake server (the shell's
// transport's fetch), its route factory below /admin on a real router, and its manifest in a registry. The page of the service
// accounts, which lives in another package, is there as its routes and its record page.
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {Outlet, RouterProvider, createMemoryHistory, createRootRouteWithContext, createRoute, createRouter, useRouterState} from "@tanstack/react-router"
import {createContributionKit, createContributionRegistry, type CapabilityReader} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, RecordLink, shellRecordPages, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels, manifest, routes} from "../src/index.js"
import type {Agent, HeardOccasion, Task, TaskView} from "../src/types.js"

const TASKS = "independentAgents.tasks"
/** The operations that look: the set `read`. */
export const READ = ["independentAgents.list", "independentAgents.occasions.list", `${TASKS}.list`, `${TASKS}.get`] as const
/** The set `operate`. */
export const OPERATE = [
  ...READ, `${TASKS}.readReport`, "independentAgents.update", "independentAgents.turnOn", "independentAgents.turnOff", "independentAgents.runNow",
  `${TASKS}.cancel`, `${TASKS}.repeat`,
] as const

export const LIMITS = {tasksPerDay: 100, tasksPerKeyAndDay: 5, tokensPerTask: 200_000, minutesPerTask: 10}

/** The id of what has this name: a UUID, as the schema asks for. */
export function idOf(name: string): string {
  const digits = [...name].map((letter) => letter.charCodeAt(0).toString(16)).join("").padEnd(12, "0").slice(0, 12)
  return `00000000-0000-4000-8000-${digits}`
}

export const MAIL: HeardOccasion = {name: "mail.received", title: "A mail came in", permission: "mail.get", holdsPermission: true, isMuted: false}
export const ORDER: HeardOccasion = {name: "order.placed", title: "An order was placed", permission: "orders.get", holdsPermission: false, isMuted: false}

export function agent(name: string, overrides: Partial<Agent> = {}): Agent {
  return {
    serviceAccountId: idOf(name), name, description: null, isOn: true, hindrance: null, responsibleUserId: "anna", onSince: "2026-06-01T10:00:00Z",
    version: 3, instructions: "Draft an answer.", schedule: null, nextRunAt: null, mutedOccasions: [], occasions: [MAIL, ORDER],
    operations: ["mail.get", "drafts.create"], tasksStartedInDay: 7, waitingTasks: 0, runningTasks: 1, ...overrides,
  }
}

export function task(name: string, overrides: Partial<Task> = {}): Task {
  return {
    id: idOf(name), serviceAccountId: idOf("clerk"), agentName: "clerk", wokenBy: "Occasion", occasions: ["mail.received"], key: `mail ${name}`,
    state: "Completed", changedSomething: true, givenAt: "2026-06-01T10:00:00Z", startedAt: "2026-06-01T10:00:01Z", endedAt: "2026-06-01T10:01:00Z",
    waitsFor: null, waitsUntil: null, errorCode: null, tokens: 1234, hasReport: true, ...overrides,
  }
}

export function viewOf(summary: Task, overrides: Partial<TaskView> = {}): TaskView {
  return {
    task: summary, texts: [{occasion: "mail.received", text: "Mail 17 came in.", at: "2026-06-01T10:00:00Z"}], textsLeftOut: 0, ranBy: null,
    followsFrom: null, attempts: 1, instructions: "Draft an answer.", report: "I drafted an answer.", errorMessage: null, model: "auto",
    inputTokens: 1000, outputTokens: 234, ranSeconds: 58,
    calls: [{operation: "mail.get", kind: "Query", attempt: 1, startedAt: "2026-06-01T10:00:05Z", endedAt: "2026-06-01T10:00:06Z", errorCode: null, wasRefused: false}],
    ...overrides,
  }
}

type Params = Record<string, unknown>
type Answer = (params: Params) => unknown

/** A server with these agents and tasks; `answers` replaces an operation. */
export function fakeServer(agents: readonly Agent[], tasks: readonly TaskView[] = [], answers: Readonly<Record<string, Answer>> = {}) {
  const store = new Map(agents.map((one) => [one.serviceAccountId, one]))
  const calls: { readonly method: string; readonly params: Params }[] = []
  const change = (id: unknown, next: Partial<Agent>) => {
    const changed = {...store.get(String(id))!, ...next}
    store.set(changed.serviceAccountId, changed)
    return {serviceAccountId: changed.serviceAccountId, isOn: changed.isOn, responsibleUserId: changed.responsibleUserId, nextRunAt: changed.nextRunAt}
  }
  const operations: Record<string, Answer> = {
    "independentAgents.list": () => ({agents: [...store.values()], limits: LIMITS}),
    "independentAgents.occasions.list": () => ({
      occasions: [MAIL, ORDER].map(({name, title, permission}) => ({name, title, permission, hearing: name === MAIL.name ? 2 : 0})),
    }),
    "independentAgents.update": ({serviceAccountId, version, instructions, mutedOccasions, schedule, preview}) => {
      const stored = store.get(String(serviceAccountId))!
      if (version !== stored.version) return problem(409, "independent_agents.changed", "Somebody changed it.")
      const outcome = {
        serviceAccountId, version: stored.version + 1, nextTimes: schedule === null ? [] : ["2026-06-02T07:00:00Z", "2026-06-02T08:00:00Z"],
        timesPerDay: schedule === null ? 0 : 24, previewFingerprint: "print",
      }
      if (preview !== true) change(serviceAccountId, {version: stored.version + 1, instructions, mutedOccasions, schedule} as Partial<Agent>)
      return outcome
    },
    "independentAgents.turnOn": ({serviceAccountId}) => change(serviceAccountId, {isOn: true}),
    "independentAgents.turnOff": ({serviceAccountId}) => change(serviceAccountId, {isOn: false}),
    "independentAgents.runNow": () => ({taskId: tasks[0]?.task.id}),
    [`${TASKS}.list`]: ({serviceAccountId}) => ({
      items: tasks.map((view) => view.task).filter((one) => serviceAccountId === undefined || one.serviceAccountId === serviceAccountId),
      startCursor: null, endCursor: null, hasNext: false, hasPrevious: false,
    }),
    [`${TASKS}.get`]: ({id}) => tasks.find((view) => view.task.id === id) ?? problem(404, "independent_agents.task_not_found", "There is no such task."),
    [`${TASKS}.cancel`]: () => new Response(null, {status: 204}),
    [`${TASKS}.repeat`]: () => ({taskId: tasks[0]?.task.id}),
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
    /** Another person changes the agent behind the page's back. */
    change: (id: string, next: Partial<Agent>) => void change(id, next),
  }
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {status, headers: {"content-type": "application/problem+json"}})
}

const {defineModule, contribute} = createContributionKit()
const accountsManifest = defineModule({
  name: "AppPasswords", contributes: [contribute(shellRecordPages, [{id: "account", resource: "serviceAccounts", to: "~/$id"}])],
})

/** Where the router stands, as the page of the service accounts shows it here. */
function Address() {
  return <p>At {useRouterState({select: ({location}) => location.href})}</p>
}

/**
 * Opens the application at `path`; the module is mounted at /admin/independent-agents, and the start page links to the record of an
 * agent and of a task. `hasAccounts` mounts the page of the service accounts at /admin/accounts.
 */
export function open(path: string, options: {
  readonly fetch: typeof globalThis.fetch
  readonly permissions?: readonly string[]
  readonly hasAccounts?: boolean
}) {
  const permissions: readonly string[] = options.permissions ?? OPERATE
  const capabilities = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const root = createRootRouteWithContext<{ caps: CapabilityReader }>()({component: Outlet})
  const home = createRoute({
    getParentRoute: () => root, path: "/",
    component: () => (
      <p>
        Start <RecordLink resource="independentAgents" id={idOf("clerk")}>the agent</RecordLink>
        <RecordLink resource="independentAgents.tasks" id={idOf("one")}>the task</RecordLink>
      </p>
    ),
  })
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const accounts = createRoute({getParentRoute: () => admin, path: "accounts", staticData: {elarion: {module: "AppPasswords"}}})
  const anAccount = createRoute({getParentRoute: () => accounts, path: "$accountId", component: Address})
  const agents = routes(admin)
  const router = createRouter({
    routeTree: root.addChildren([
      home, admin.addChildren(options.hasAccounts === true ? [...agents, accounts.addChildren([anAccount])] as never : [...agents]),
    ]),
    history: createMemoryHistory({initialEntries: [path]}),
    context: {caps: capabilities},
  })
  const registry = createContributionRegistry(
    options.hasAccounts === true ? [manifest, accountsManifest] : [manifest], capabilities, {mounts: moduleMounts(router)})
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
