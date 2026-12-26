// The page under test: the module's real client and its generated schemas over a fake server (the shell's transport's
// fetch), a QueryClient, and a shell whose capabilities, confirmation, notifications and labels the test controls.
import type {ReactNode} from "react"
import {render} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {contribute, createContributionRegistry, resolveModuleLink, type Contribution} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createLabels, type ClientEventSource} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, type ConfirmRequest, type ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {labels} from "../src/labels.js"
import type {Device, DeviceDetails} from "../src/client.js"
import {deviceKinds, type DeviceKindContribution} from "../src/kinds.js"

/** Every permission of the module: the set `operate`. */
export const OPERATE = [
  "devices.list", "devices.get", "devices.history", "devices.kinds", "devices.create", "devices.rename", "devices.assignKind",
  "devices.issueCode", "devices.revokeCodes", "devices.block", "devices.unblock", "devices.retire", "devices.commands.list",
  "devices.commands.cancel",
] as const

/** The operations that change nothing: the set `read`. */
export const READ = ["devices.list", "devices.get", "devices.history", "devices.kinds", "devices.commands.list"] as const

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

/** A device as the operations answer it; every member the schema requires, and what `overrides` sets. */
export function device(overrides: Partial<Device> = {}): Device {
  sequence++
  return {
    id: `0190f3a2-0000-7000-8000-${String(sequence).padStart(12, "0")}`,
    kind: "greenhouse.valve",
    name: "Valve north",
    state: "Active",
    hardwareId: "chip-1",
    tenantId: null,
    needsKind: false,
    createdAt: "2026-06-01T10:00:00Z",
    pairedAt: "2026-06-01T10:05:00Z",
    refusal: null,
    lastSeenAt: "2026-06-01T14:00:00Z",
    presence: "Online",
    softwareVersion: "1.4.0",
    hardwareModel: "rev-b",
    protocolVersion: "1",
    startedAt: "2026-06-01T08:00:00Z",
    restartReason: null,
    ...overrides,
  }
}

/** A device's details as `devices.get` answers them. */
export function details(shown: Partial<Device> = {}, more: Partial<Omit<DeviceDetails, "device">> = {}): DeviceDetails {
  return {device: device(shown), status: null, statusReportedAt: null, configuration: null, ...more}
}

/** The answers a device's page reads besides `devices.get`: empty lists and two kinds. */
export const NOTHING_ELSE = {
  "devices.history": () => ({items: [], next: null}),
  "devices.commands.list": () => ({items: [], next: null}),
  "devices.kinds": () => ({
    kinds: [
      {name: "greenhouse.sensor", offlineAfter: null, isConfigured: false, commands: []},
      {name: "greenhouse.valve", offlineAfter: "00:03:00", isConfigured: true, commands: ["water"]},
    ],
  }),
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
  /** What the application adds to the device kinds. */
  readonly kinds?: readonly Contribution<DeviceKindContribution>[]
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

/** Renders a page of the module as an application composes it, mounted at /devices. */
export function renderPage(ui: ReactNode, options: PageOptions) {
  const confirms: ConfirmRequest[] = []
  const notifications: ShellNotification[] = []
  const navigations: string[] = []
  const permissions = options.permissions ?? OPERATE
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const capabilities = {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
  const registry = createContributionRegistry([{name: "Greenhouse", contributes: [contribute(deviceKinds, options.kinds ?? [])]}], capabilities)
  const shell = createShell({
    capabilities,
    transport: {rpcUrl: "/rpc", fetch: options.fetch},
    events: options.events,
    labels: createLabels({locale: "en-GB", timeZone: "UTC", messages: {...labels, ...options.messages}}),
    navigation: {
      Link: ({to, module, params, replace: _replace, children, ...rest}) => (
        <a href={resolveModuleLink(to, {module, params}, {Devices: "/devices"})} {...rest}>{children}</a>
      ),
      navigate: (to, target) => void navigations.push(resolveModuleLink(to, {module: target?.module, params: target?.params}, {Devices: "/devices"})),
    },
    confirm: async (request) => {
      confirms.push(request)
      return options.confirm?.(request) ?? true
    },
    notify: (notification) => notifications.push(notification),
  })
  const view = render(
    <QueryClientProvider client={queryClient}>
      <ContributionProvider registry={registry}><ShellProvider value={shell}>{ui}</ShellProvider></ContributionProvider>
    </QueryClientProvider>
  )
  return {...view, confirms, notifications, navigations, queryClient}
}
