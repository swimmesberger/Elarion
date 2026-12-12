// A client and a form for the picker fields: a clients list that takes a search text, and a booking command whose
// members are a client, a date and durations of both kinds.
import type {ReactNode} from "react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {createLabels, defineElarionClient} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, useCommand, useCommandForm, type CommandFormHandle} from "@swimmesberger/elarion-ui-headless/react"
import {vi} from "vitest"
import {z} from "zod"
import {CommandForm} from "../src/index.js"
import {capabilities} from "./harness.js"

export interface Client {
  readonly id: string
  readonly name: string
}

export interface BookingParams {
  clientId?: string | null
  day?: string | null
  minutes?: number | null
  span?: string | null
}

export interface FieldMethods {
  "clients.list": {
    params: { page?: number; size?: number; query?: string }
    result: { items: Client[]; total: number; hasNext: boolean; hasPrevious: boolean }
  }
  "bookings.create": {
    params: BookingParams
    result: { id: string }
  }
}

export const CLIENTS: readonly Client[] = [
  {id: "c1", name: "Acme Corporation"},
  {id: "c2", name: "Acorn Bakery"},
  {id: "c3", name: "Zebra Logistics"},
]

const TIMESPAN = new RegExp("^-?(\\d+\\.)?\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?$")

export interface FieldCall {
  readonly method: string
  readonly params: Record<string, unknown>
}

/** A client over a fake server; `list` answers the clients list, `pageSize` cuts its pages. */
export function fieldClient(options: {
  readonly list?: (params: Record<string, unknown>) => Promise<unknown>
  readonly required?: boolean
} = {}) {
  const calls: FieldCall[] = []
  const list = options.list ?? (async (params: Record<string, unknown>) => {
    const query = String(params.query ?? "").toLowerCase()
    const items = CLIENTS.filter((client) => client.name.toLowerCase().includes(query))
    return {items, total: items.length, hasNext: false, hasPrevious: false}
  })
  const client = defineElarionClient<FieldMethods>({
    call: (async (method: string, params: Record<string, unknown>) => {
      calls.push({method, params})
      return method === "clients.list" ? list(params) : {id: "new"}
    }) as never,
    methodInfo: {},
    paramsSchemas: {
      "bookings.create": z.object({
        clientId: options.required === true ? z.string().min(1) : z.string().nullish(),
        day: z.string().nullish(),
        minutes: z.number().int().nullish(),
        span: z.string().regex(TIMESPAN).nullish(),
      }),
    },
  })
  return {client, calls}
}

/** The providers of a page, with the shell's locale. */
export function fieldProviders(locale = "en") {
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const shell = createShell({
    capabilities: capabilities([]),
    transport: {rpcUrl: "/rpc"},
    labels: createLabels({locale}),
  })
  const wrapper = ({children}: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      <ShellProvider value={shell}>{children}</ShellProvider>
    </QueryClientProvider>
  )
  return {wrapper, queryClient, shell}
}

/** A booking form around `children`; the values show in an output, so a test reads what the form would send. */
export function BookingForm({client, initialValues = {}, children}: {
  readonly client: ReturnType<typeof fieldClient>["client"]
  readonly initialValues?: BookingParams
  readonly children: (form: CommandFormHandle<BookingParams>) => ReactNode
}) {
  const command = useCommand(client, "bookings.create")
  const form = useCommandForm<BookingParams, BookingParams, { id: string }>(command, {initialValues, resetOnSuccess: false})
  return (
    <CommandForm form={form} submitLabel="Book">
      {children(form)}
      <output data-testid="values">{JSON.stringify(form.values)}</output>
    </CommandForm>
  )
}

/** The form's values as the output shows them. */
export function valuesOf(element: HTMLElement): BookingParams {
  return JSON.parse(element.textContent ?? "{}") as BookingParams
}

/** Makes the viewport a phone's (below Tailwind's `sm`) or a desktop's. */
export function viewport(kind: "phone" | "desktop") {
  const matches = kind === "desktop"
  vi.stubGlobal("matchMedia", (query: string) => ({
    matches,
    media: query,
    addEventListener() {},
    removeEventListener() {},
  }))
}
