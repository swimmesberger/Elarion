import type {ReactNode} from "react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import axe from "axe-core"
import {defineElarionClient} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, type Shell} from "@swimmesberger/elarion-ui-headless/react"
import {z} from "zod"

export interface Invoice {
  readonly id: string
  readonly number: string
  readonly amountCents: number
  readonly currency: string
}

export interface Methods {
  "invoices.list": {
    params: { page?: number; size?: number; sort?: string; status?: string }
    result: { items: Invoice[]; total: number; hasNext: boolean; hasPrevious: boolean }
  }
  "invoices.create": {
    params: { number: string; amountCents: number; note?: string | null }
    result: { id: string }
  }
  "invoices.void": {
    params: { id: string }
    result: { id: string }
  }
  "invoices.import": {
    params: { file: string; preview?: boolean; previewFingerprint?: string | null; decisions?: unknown[] }
    result: { lines: number; previewFingerprint: string | null }
  }
}

export interface Call {
  readonly method: string
  readonly params: Record<string, unknown>
}

export type Handler = (method: string, params: Record<string, unknown>) => Promise<unknown>

/** A client over a fake server: `handler` answers every call, `calls` records them. */
export function fakeClient(handler?: Handler) {
  const calls: Call[] = []
  const answer: Handler = handler ?? (async (method, params) => {
    if (method === "invoices.list") {
      const page = (params.page as number | undefined) ?? 1
      const rows = page === 1
        ? [{id: "a", number: "INV-1", amountCents: 1999, currency: "EUR"}, {id: "b", number: "INV-2", amountCents: 500, currency: "EUR"}]
        : [{id: "c", number: "INV-3", amountCents: 100, currency: "EUR"}]
      return {items: rows, total: 3, hasNext: page === 1, hasPrevious: page > 1}
    }
    return {id: "new"}
  })
  const client = defineElarionClient<Methods>({
    call: (async (method: string, params: Record<string, unknown>) => {
      calls.push({method, params})
      return answer(method, params)
    }) as never,
    methodInfo: {
      "invoices.list": {requires: {authenticated: true, permissions: ["invoices.list"]}},
      "invoices.create": {requires: {authenticated: true, permissions: ["invoices.create"]}},
      "invoices.void": {requires: {authenticated: true, permissions: ["invoices.void"]}},
    },
    sortKeys: {"invoices.list": [{key: "number", direction: "ascending", default: true}]},
    presets: {"invoices.list": {open: {status: "open"}}},
    paramsSchemas: {
      "invoices.create": z.object({
        number: z.string().min(1),
        amountCents: z.number().int().gte(1),
        note: z.string().max(20).nullish().optional(),
      }),
    },
    invalidatedBy: (method) => (method === "invoices.create" ? ["invoices.list"] : []),
  })
  return {client, calls}
}

export function capabilities(permissions: readonly string[]) {
  return {
    user: {isAuthenticated: true},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
}

/** The providers a module's page runs in: a QueryClient and a shell. */
export function providers(shell: Partial<Shell> & { permissions?: readonly string[] } = {}) {
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const {permissions = ["invoices.list", "invoices.create"], ...rest} = shell
  const value = createShell({capabilities: capabilities(permissions), transport: {rpcUrl: "/rpc"}, ...rest})
  const wrapper = ({children}: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      <ShellProvider value={value}>{children}</ShellProvider>
    </QueryClientProvider>
  )
  return {wrapper, queryClient, shell: value}
}

/** The accessibility violations axe finds in `container`; colour contrast needs a layout jsdom does not have. */
export async function violations(container: Element): Promise<string[]> {
  const result = await axe.run(container, {rules: {"color-contrast": {enabled: false}}})
  return result.violations.map((violation) => `${violation.id}: ${violation.help}`)
}
