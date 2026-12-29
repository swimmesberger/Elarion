// The page under test: the module's real client and its generated schemas over a fake server (the shell's transport's
// fetch), a QueryClient, and a shell whose capabilities, confirmation, notifications and labels the test controls.
import type {ReactNode} from "react"
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {createContributionRegistry, resolveModuleLink} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createLabels, type ClientEventSource} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, type ConfirmRequest, type ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {labels} from "../src/labels.js"
import type {Run, RunDetails, RunStep, Workflow, WorkflowList, WorkflowSignal} from "../src/types.js"

/** The operations that change nothing: the set `read`. */
export const READ = ["workflows.list", "workflows.runs.list", "workflows.runs.get"] as const

/** Every permission of the module: the set `operate`. */
export const OPERATE = [
  ...READ, "workflows.runs.cancel", "workflows.runs.cancelMany", "workflows.runs.retry", "workflows.runs.retryMany",
  "workflows.runs.retryFrom", "workflows.runs.acceptChange", "workflows.runs.acceptChangeMany", "workflows.runs.signal",
] as const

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

/** A problem details answer, as the host writes a refused call; `data` is what the error declares, `errors` its fields. */
export function problem(status: number, code: string, detail: string, more: { readonly data?: unknown; readonly errors?: unknown } = {}): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail, ...more}), {
    status,
    headers: {"content-type": "application/problem+json"},
  })
}

let sequence = 0

/** The id of the n-th thing a test names. */
export const idOf = (number: number) => `0190f3a2-0000-7000-8000-${String(number).padStart(12, "0")}`

/** A run as the list answers it: open and due, and what `overrides` sets. */
export function run(overrides: Partial<Run> = {}): Run {
  sequence++
  return {
    id: idOf(sequence), workflow: "orders.fulfil", key: `2026-${sequence}`, tenantId: null, state: "Running", advances: 1,
    startedAt: "2026-06-01T14:00:00Z", endedAt: null, stalledAt: null, undoIncomplete: false, error: null, trouble: null, waitsFor: null,
    ...overrides,
  }
}

export function step(name: string, position: number, overrides: Partial<RunStep> = {}): RunStep {
  return {
    name, position, kind: "Step", state: "Succeeded", stepId: idOf(900 + position), recordedAt: "2026-06-01T14:00:01Z",
    until: null, answer: null, error: null, job: null, ...overrides,
  }
}

/** What `workflows.runs.get` answers for a run. */
export function details(shown: Run, overrides: Partial<Omit<RunDetails, "run">> = {}): RunDetails {
  return {
    run: shown, dueAt: null, input: {orderId: 7}, traceId: null, stall: null, cancelRequested: false, undoing: false, steps: [], keptSignals: [],
    ...overrides,
  }
}

/** A field of a signal's value, as the server describes it. */
export function field(overrides: Partial<WorkflowSignal["value"]> & Pick<WorkflowSignal["value"], "kind">): WorkflowSignal["value"] {
  return {isRequired: true, minimumIsExclusive: false, maximumIsExclusive: false, ...overrides}
}

/** A record of a decision and a comment. */
export const APPROVAL: WorkflowSignal = {
  name: "approval",
  value: field({kind: "Record", members: [
    {name: "granted", ...field({kind: "Boolean"})} as never, {name: "comment", ...field({kind: "Text", isRequired: false})} as never,
  ]}),
}

export function workflow(overrides: Partial<Workflow> = {}): Workflow {
  return {
    name: "orders.fulfil", isKnown: true, formerNames: [], module: "Orders", signals: [], schedule: null,
    runs: {open: 0, inTrouble: 0, stalled: 0, failed: 0}, ...overrides,
  }
}

/** What `workflows.list` answers. */
export function workflows(...items: readonly Workflow[]): WorkflowList {
  return {workflows: [...items], succeededRetention: "7.00:00:00", failedRetention: "90.00:00:00"}
}

/** A page of runs as `workflows.runs.list` answers it. */
export function page(items: readonly Run[], more: { hasNext?: boolean; endCursor?: string; hasPrevious?: boolean } = {}) {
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
  /** What other modules contribute. */
  readonly registry?: ContributionRegistry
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

type ContributionRegistry = ReturnType<typeof createContributionRegistry>

const NO_OTHERS = createContributionRegistry([], {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true})

/** Renders a page of the module as an application composes it, mounted at /workflows. */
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
        <a href={resolveModuleLink(to, {module, params}, {Workflows: "/workflows"})} {...rest}>{children}</a>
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
      <ContributionProvider registry={options.registry ?? NO_OTHERS}><ShellProvider value={shell}>{ui}</ShellProvider></ContributionProvider>
    </QueryClientProvider>
  )
  return {...view, confirms, notifications, queryClient}
}
