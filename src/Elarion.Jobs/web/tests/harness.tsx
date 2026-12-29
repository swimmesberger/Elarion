// The page under test: the module's real client and its generated schemas over a fake server (the shell's transport's
// fetch), a QueryClient, and a shell whose capabilities, confirmation, notifications and labels the test controls.
import type {ReactNode} from "react"
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {resolveModuleLink} from "@swimmesberger/elarion-contributions"
import {createLabels, type ClientEventSource} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, type ConfirmRequest, type ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {labels} from "../src/labels.js"
import type {JobRow} from "../src/types.js"

/** Every permission of the module: the set `operate`. */
export const OPERATE = [
  "jobs.list", "jobs.get", "jobs.retry", "jobs.cancel", "jobs.retryMany", "jobs.cancelMany", "jobs.queues.list",
  "jobs.queues.pause", "jobs.queues.resume", "jobs.schedules.list", "jobs.schedules.pause", "jobs.schedules.resume",
  "jobs.schedules.runNow", "jobs.deadMessages.list", "jobs.deadMessages.get", "jobs.deadMessages.retry",
  "jobs.deadMessages.remove", "jobs.deadMessages.retryMany",
] as const

/** The operations that change nothing: the set `read`. */
export const READ = ["jobs.list", "jobs.get", "jobs.queues.list", "jobs.schedules.list", "jobs.deadMessages.list", "jobs.deadMessages.get"] as const

export interface Call {
  readonly method: string
  readonly params: Record<string, unknown>
}

type Answer = (params: Record<string, unknown>) => unknown

/** A server that answers each operation with its function; every call is recorded. */
export function fakeServer(answers: Readonly<Record<string, Answer>>) {
  const calls: Call[] = []
  const fetch = (async (input: string | URL | Request, init?: RequestInit) => {
    const url = String(input)
    const method = decodeURIComponent(url.slice(url.lastIndexOf("/") + 1))
    const params = JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>
    calls.push({method, params})
    const answer = answers[method]
    const result = answer === undefined ? problem(404, "not_found", `No fake for ${method}`) : await answer(params)
    if (result instanceof Response) return result
    return new Response(JSON.stringify(result), {status: 200, headers: {"content-type": "application/json"}})
  }) as typeof globalThis.fetch
  return {fetch, calls, of: (method: string) => calls.filter((call) => call.method === method)}
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {
    status,
    headers: {"content-type": "application/problem+json"},
  })
}

let sequence = 0

/** A job as the list answers it; every member the schema requires, and what `overrides` sets. */
export function job(overrides: Partial<JobRow> = {}): JobRow {
  sequence++
  const id = `0190f3a2-0000-7000-8000-${String(sequence).padStart(12, "0")}`
  return {
    id,
    name: "invoices.sendEmail",
    key: null,
    queue: "default",
    state: "Failed",
    attempts: 3,
    enqueuedAt: "2026-06-01T14:00:00Z",
    dueAt: "2026-06-01T14:00:00Z",
    startedAt: "2026-06-01T14:00:01Z",
    endedAt: "2026-06-01T14:00:02Z",
    plannedFor: null,
    lastError: null,
    progress: null,
    postponement: null,
    blocked: false,
    holdsKey: false,
    parent: null,
    traceId: null,
    ...overrides,
  }
}

/** A page of jobs as `jobs.list` answers it. */
export function page(items: readonly JobRow[], more: { hasNext?: boolean; endCursor?: string; hasPrevious?: boolean } = {}) {
  return {
    items,
    startCursor: items.length === 0 ? null : "start",
    endCursor: more.endCursor ?? (items.length === 0 ? null : "end"),
    hasNext: more.hasNext ?? false,
    hasPrevious: more.hasPrevious ?? false,
  }
}

export interface PageOptions {
  readonly fetch: typeof globalThis.fetch
  readonly permissions?: readonly string[]
  /** What the operator answers when the page asks to confirm. */
  readonly confirm?: (request: ConfirmRequest) => boolean
  /** Labels the application replaces. */
  readonly messages?: Readonly<Record<string, string>>
  /** The host's client events; none when omitted, as in a host without them. */
  readonly events?: ClientEventSource
}

/** Client events the test sends: what the page subscribed to, an event of a topic, and a reconnect. */
export function fakeEvents() {
  const handlers = new Map<string, Set<(payload: unknown) => void>>()
  const connected = new Set<() => void>()
  const source: ClientEventSource = {
    subscribe(topic, handler) {
      const set = handlers.get(topic) ?? new Set()
      handlers.set(topic, set)
      set.add(handler)
      return () => void set.delete(handler)
    },
    onConnected(handler) {
      connected.add(handler)
      return () => void connected.delete(handler)
    },
  }
  return {
    source,
    /** How many handlers are subscribed to `topic` now. */
    subscribers: (topic: string) => handlers.get(topic)?.size ?? 0,
    emit: (topic: string, payload: unknown) => {
      for (const handler of [...(handlers.get(topic) ?? [])]) handler(payload)
    },
    reconnect: () => {
      for (const handler of [...connected]) handler()
    },
  }
}

/** Renders a page of the module as an application composes it, mounted at /jobs. */
export function renderPage(ui: ReactNode, options: PageOptions) {
  const confirms: ConfirmRequest[] = []
  const notifications: ShellNotification[] = []
  const permissions = options.permissions ?? OPERATE
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const shell = createShell({
    capabilities: {
      user: {isAuthenticated: true},
      isModuleEnabled: () => true,
      hasPermission: (permission: string) => permissions.includes(permission),
      hasRole: () => false,
      isFlagEnabled: () => true,
    },
    transport: {rpcUrl: "/rpc", fetch: options.fetch},
    events: options.events,
    labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: {...labels, ...options.messages}}),
    navigation: {
      Link: ({to, module, params, replace: _replace, children, ...rest}) => (
        <a href={resolveModuleLink(to, {module, params}, {Jobs: "/jobs"})} {...rest}>{children}</a>
      ),
      navigate: () => {},
    },
    confirm: async (request) => {
      confirms.push(request)
      return options.confirm?.(request) ?? true
    },
    notify: (notification) => notifications.push(notification),
  })
  const view = render(
    <QueryClientProvider client={queryClient}>
      <ShellProvider value={shell}>{ui}</ShellProvider>
    </QueryClientProvider>
  )
  return {...view, confirms, notifications, queryClient}
}
