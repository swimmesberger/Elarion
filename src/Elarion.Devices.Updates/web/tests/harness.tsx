// The page under test: the module's real client and its generated schemas over a fake server (the shell's transport's
// fetch), a QueryClient, and a shell whose capabilities and confirmation the test controls.
import type {ReactNode} from "react"
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, type ConfirmRequest, type ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {labels} from "../src/labels.js"
import type {Release, Rollout} from "../src/types.js"

/** The operations that change nothing: the set `read`. */
export const READ = ["deviceUpdates.releases.list", "deviceUpdates.rollouts.list", "deviceUpdates.rollouts.failures"] as const

/** Every permission of the module: the set `operate`. */
export const OPERATE = [
  ...READ, "deviceUpdates.releases.add", "deviceUpdates.releases.delete", "deviceUpdates.rollouts.start", "deviceUpdates.rollouts.stop",
  "deviceUpdates.rollouts.resume",
] as const

type Answer = (params: Record<string, unknown>) => unknown

/** A server that answers each operation with its function; every call is recorded. */
export function fakeServer(answers: Readonly<Record<string, Answer>>) {
  const calls: { readonly method: string; readonly params: Record<string, unknown> }[] = []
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
  return {fetch, of: (method: string) => calls.filter((call) => call.method === method)}
}

/** A problem details answer, as the host writes a refused call. */
export function problem(status: number, code: string, detail: string): Response {
  return new Response(JSON.stringify({status, code, detail, title: detail}), {
    status,
    headers: {"content-type": "application/problem+json"},
  })
}

/** A release as the operations answer it. */
export function release(overrides: Partial<Release> = {}): Release {
  return {
    id: "0190f3a2-0000-7000-8000-00000000000a", kind: "greenhouse.valve", version: "1.5.0", number: 15, models: ["valve-r3"],
    size: 1024 * 1024, sha256: "a".repeat(64), createdAt: "2026-06-01T10:00:00Z",
    ...overrides,
  }
}

/** A rollout as the operations answer it. */
export function rollout(overrides: Partial<Rollout> = {}): Rollout {
  return {
    id: "0190f3a2-0000-7000-8000-0000000000b0", release: release(), state: "Running",
    options: {first: 1, firstDevices: [], atOnce: 10, stopAfter: 3, window: null},
    progress: {updating: 2, updated: 5, failed: 0, others: 15},
    createdAt: "2026-06-01T10:00:00Z", changedAt: "2026-06-01T10:00:00Z",
    ...overrides,
  }
}

export interface PageOptions {
  readonly fetch: typeof globalThis.fetch
  readonly permissions?: readonly string[]
  /** What the operator answers when the page asks to confirm. */
  readonly confirm?: (request: ConfirmRequest) => boolean
}

/** Renders a page of the module as an application composes it. */
export function renderPage(ui: ReactNode, options: PageOptions) {
  const confirms: ConfirmRequest[] = []
  const notifications: ShellNotification[] = []
  const permissions: readonly string[] = options.permissions ?? OPERATE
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
    labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: labels}),
    navigation: {Link: ({to, children}) => <a href={to}>{children}</a>, navigate: () => undefined},
    confirm: async (request) => {
      confirms.push(request)
      return options.confirm?.(request) ?? true
    },
    notify: (notification) => notifications.push(notification),
  })
  const view = render(<QueryClientProvider client={queryClient}><ShellProvider value={shell}>{ui}</ShellProvider></QueryClientProvider>)
  return {...view, confirms, notifications, queryClient}
}
