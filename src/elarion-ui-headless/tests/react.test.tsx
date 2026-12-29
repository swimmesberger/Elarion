// @vitest-environment jsdom
import {afterEach, describe, expect, it, vi} from "vitest"
import {act, cleanup, render, renderHook, screen, waitFor} from "@testing-library/react"
import {focusManager, QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {
  RouterProvider,
  createMemoryHistory,
  createRootRoute,
  createRoute,
  createRouter,
} from "@tanstack/react-router"
import type {ReactNode} from "react"
import {z} from "zod"
import {defineElarionClient, type ClientEventSource} from "../src/index.js"
import {
  createShell,
  phoneTabs,
  shellNavigation,
  shellQuickActions,
  ShellErrorBoundary,
  ShellProvider,
  useCanCall,
  useCommand,
  useCommandForm,
  useList,
  useListFilter,
  useListSearch,
  useShell,
  type Shell,
} from "../src/react/index.js"
import {createRouterNavigation} from "../src/tanstack-router.js"
import {caps, validationError} from "./fakes.js"

afterEach(cleanup)

interface Methods {
  "invoices.list": {
    params: { page?: number; size?: number; sort?: string }
    result: { items: { id: string; number: string }[]; total: number; hasNext: boolean; hasPrevious: boolean }
  }
  "invoices.create": {
    params: { number: string; amountCents: number }
    result: { id: string }
  }
}

function fakeClient(overrides: { create?: (params: Methods["invoices.create"]["params"]) => Promise<{ id: string }> } = {}) {
  const calls: { method: string; params: unknown }[] = []
  const client = defineElarionClient<Methods>({
    call: (async (method: keyof Methods, params: unknown) => {
      calls.push({method, params})
      if (method === "invoices.list") {
        const page = (params as { page: number }).page
        return {items: [{id: `i${page}`, number: `N-${page}`}], total: 45, hasNext: page < 3, hasPrevious: page > 1}
      }
      return (overrides.create ?? (async () => ({id: "new"})))(params as Methods["invoices.create"]["params"])
    }) as never,
    methodInfo: {
      "invoices.list": {requires: {authenticated: true, permissions: ["invoices.list"]}},
      "invoices.create": {requires: {authenticated: true, permissions: ["invoices.create"]}},
    },
    sortKeys: {"invoices.list": [{key: "number", direction: "ascending", default: true}]},
    paramsSchemas: {
      "invoices.create": z.object({number: z.string().min(1), amountCents: z.number().int().gte(1)}),
    },
    invalidatedBy: (method) => (method === "invoices.create" ? ["invoices.list"] : []),
  })
  return {client, calls}
}

function harness(shell: Partial<Shell> = {}) {
  const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
  const value = createShell({capabilities: caps(["invoices.list"]), transport: {rpcUrl: "/rpc"}, ...shell})
  const wrapper = ({children}: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>
      <ShellProvider value={value}>{children}</ShellProvider>
    </QueryClientProvider>
  )
  return {wrapper, queryClient, shell: value}
}

function fakeEvents() {
  const handlers = new Map<string, Set<() => void>>()
  const source: ClientEventSource = {
    subscribe(topic, handler) {
      const set = handlers.get(topic) ?? new Set()
      set.add(handler as () => void)
      handlers.set(topic, set)
      return () => set.delete(handler as () => void)
    },
  }
  return {source, emit: (topic: string) => handlers.get(topic)?.forEach((handler) => handler())}
}

// The shape of the generated events client (`createElarionEventsClient`): typed by its topics and their payloads.
type Topic = "invoices.changed" | "clients.changed"
interface GeneratedEventsClient {
  subscribe<T extends Topic>(topic: T, handler: (payload: { readonly id: string }) => void): () => void
  subscribe<T extends Topic>(
    topic: T,
    options: { readonly resource?: string },
    handler: (payload: { readonly id: string }) => void
  ): () => void
  onConnected(handler: () => void): () => void
  close(): void
}

// What the generated `createElarionEvents` returns: the client under `$client`, beside the topics.
interface GeneratedEventsApi {
  readonly $client: GeneratedEventsClient
  readonly invoices: { readonly changed: { subscribe(handler: (payload: { readonly id: string }) => void): () => void } }
}

function generatedEvents(source: ClientEventSource): GeneratedEventsApi {
  const client: GeneratedEventsClient = {
    subscribe: ((topic: Topic, handler: (payload: unknown) => void) => source.subscribe(topic, handler)) as never,
    onConnected: () => () => {},
    close: () => {},
  }
  return {$client: client, invoices: {changed: {subscribe: (handler) => client.subscribe("invoices.changed", handler)}}}
}

describe("the shell contract", () => {
  it("takes the client events as createElarionEvents returns them, or the generated client itself", () => {
    const events = generatedEvents(fakeEvents().source)
    const init = {capabilities: caps([]), transport: {rpcUrl: "/rpc"}}

    expect(createShell({...init, events}).events).toBe(events.$client)
    expect(createShell({...init, events: events.$client}).events).toBe(events.$client)
    expect(createShell(init).events).toBeUndefined()
  })

  it("gives a module the events of an init whose other services are all supplied", () => {
    const events = generatedEvents(fakeEvents().source)
    const complete = createShell({capabilities: caps([]), transport: {rpcUrl: "/rpc"}})
    const wrapper = ({children}: { children: ReactNode }) => (
      <ShellProvider value={{...complete, events}}>{children}</ShellProvider>
    )
    const {result} = renderHook(() => useShell(), {wrapper})
    expect(result.current.events).toBe(events.$client)
  })

  it("refuses a module outside a shell", () => {
    vi.spyOn(console, "error").mockImplementation(() => {})
    expect(() => renderHook(() => useShell())).toThrow(/ShellProvider/)
  })

  it("completes a shell from what the application supplies", () => {
    const {wrapper} = harness()
    const {result} = renderHook(() => useShell(), {wrapper})
    expect(result.current.labels.t("elarion.action.cancel")).toBe("Cancel")
    expect(typeof result.current.navigation.navigate).toBe("function")
  })

  it("renders the shell's fallback when a part fails", () => {
    vi.spyOn(console, "error").mockImplementation(() => {})
    const Broken = () => {
      throw new Error("boom")
    }
    const {wrapper} = harness()
    render(<ShellErrorBoundary><Broken/></ShellErrorBoundary>, {wrapper})
    expect(screen.getByRole("alert").textContent).toContain("Something went wrong")
  })

  it("ranks phone tabs and leaves unranked items for 'more'", () => {
    const items = [
      {label: "a", to: "/a", phoneTab: 2},
      {label: "b", to: "/b"},
      {label: "c", to: "/c", phoneTab: 1},
    ]
    expect(phoneTabs(items).map((item) => item.label)).toEqual(["c", "a"])
  })

  it("declares the navigation's and the quick actions' targets as paths (spec 0050, FR-010)", () => {
    expect(shellNavigation.paths).toEqual(["to"])
    expect(shellQuickActions.paths).toEqual(["to"])
  })

  it("navigates through a TanStack router", () => {
    const navigate = vi.fn(async () => {})
    createRouterNavigation({navigate} as never).navigate("/invoices/1", {replace: true})
    expect(navigate).toHaveBeenCalledWith({to: "/invoices/1", replace: true})
  })
})

describe("links between modules (spec 0062)", () => {
  // The application mounted the Clients module's routes at /crm/clients.
  function clientsRouter(component: () => ReactNode = () => null) {
    const rootRoute = createRootRoute({component})
    const crm = createRoute({getParentRoute: () => rootRoute, path: "crm"})
    const clients = createRoute({getParentRoute: () => crm, path: "clients", staticData: {elarion: {module: "Clients"}}})
    const client = createRoute({getParentRoute: () => clients, path: "$clientId"})
    return createRouter({
      routeTree: rootRoute.addChildren([crm.addChildren([clients.addChildren([client])])]),
      history: createMemoryHistory({initialEntries: ["/"]}),
    })
  }

  it("navigates to a module's page through the router's module mounts (FR-004, FR-005)", () => {
    const router = clientsRouter()
    const navigate = vi.spyOn(router, "navigate").mockResolvedValue(undefined)
    createRouterNavigation(router).navigate("~/$clientId", {module: "Clients", params: {clientId: 42}, replace: true})
    expect(navigate).toHaveBeenCalledWith({to: "/crm/clients/42", replace: true})
  })

  it("renders a module's link with the resolved path (FR-004)", async () => {
    let navigation: ReturnType<typeof createRouterNavigation> | undefined
    const ClientLink = () => {
      const Link = navigation!.Link
      return <Link module="Clients" to="~/$clientId" params={{clientId: "a b"}}>Client</Link>
    }
    const router = clientsRouter(ClientLink)
    navigation = createRouterNavigation(router)
    render(<RouterProvider router={router}/>)
    const link = await screen.findByRole("link", {name: "Client"})
    expect(link.getAttribute("href")).toBe("/crm/clients/a%20b")
  })

  it("throws for a module the application did not mount, and for a missing param (FR-006)", () => {
    const navigation = createRouterNavigation(clientsRouter())
    expect(() => navigation.navigate("~/", {module: "Invoicing"})).toThrow(/"Invoicing".*not mounted/)
    expect(() => navigation.navigate("~/$clientId", {module: "Clients"})).toThrow(/param "clientId"/)
  })

  it("refuses a module's link in the default navigation, which knows no mounts", () => {
    const {wrapper} = harness()
    const {result} = renderHook(() => useShell(), {wrapper})
    expect(() => result.current.navigation.navigate("~/", {module: "Clients"})).toThrow(/createRouterNavigation/)
  })
})

describe("useList", () => {
  it("asks for the first page, then the next with the chosen sort", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => useList(client, "invoices.list"), {wrapper})
    await waitFor(() => expect(result.current.page.rows).toEqual([{id: "i1", number: "N-1"}]))
    expect(result.current.page.pageCount).toBe(3)
    act(() => result.current.toggleSort("number"))
    act(() => result.current.next())
    await waitFor(() => expect(result.current.page.rows[0]?.id).toBe("i2"))
    expect(calls.at(-1)).toEqual({method: "invoices.list", params: {page: 2, size: 20, sort: "-number"}})
  })

  it("queries again when a client event it names arrives", async () => {
    const {client, calls} = fakeClient()
    const events = fakeEvents()
    const {wrapper} = harness({events: events.source})
    const {result} = renderHook(() => useList(client, "invoices.list", {requeryOn: ["invoices.changed"]}), {wrapper})
    await waitFor(() => expect(result.current.isPending).toBe(false))
    const before = calls.length
    act(() => events.emit("invoices.changed"))
    await waitFor(() => expect(calls.length).toBe(before + 1))
    act(() => events.emit("clients.changed"))
    expect(calls.length).toBe(before + 1)
  })

  it("queries when the window gets the focus again, and not where every read leaves a trace", async () => {
    for (const [requeryOnFocus, expected] of [[undefined, 2], [false, 1]] as const) {
      const {client, calls} = fakeClient()
      const {wrapper} = harness()
      const {result, unmount} = renderHook(() => useList(client, "invoices.list", {requeryOnFocus}), {wrapper})
      await waitFor(() => expect(result.current.isPending).toBe(false))
      focusManager.setFocused(false)
      act(() => focusManager.setFocused(true))
      await waitFor(() => expect(result.current.isFetching).toBe(false))
      expect(calls).toHaveLength(expected)
      focusManager.setFocused(undefined)
      unmount()
    }
  })

  it("queries again on the events of the shell's createElarionEvents", async () => {
    const {client, calls} = fakeClient()
    const events = fakeEvents()
    const queryClient = new QueryClient({defaultOptions: {queries: {retry: false}}})
    const shell = createShell({
      capabilities: caps(["invoices.list"]),
      transport: {rpcUrl: "/rpc"},
      events: generatedEvents(events.source),
    })
    const wrapper = ({children}: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}><ShellProvider value={shell}>{children}</ShellProvider></QueryClientProvider>
    )
    const {result} = renderHook(() => useList(client, "invoices.list", {requeryOn: ["invoices.changed"]}), {wrapper})
    await waitFor(() => expect(result.current.isPending).toBe(false))
    const before = calls.length
    act(() => events.emit("invoices.changed"))
    await waitFor(() => expect(calls.length).toBe(before + 1))
  })

  it("selects rows and drops the selection on another page", async () => {
    const {client} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => useList(client, "invoices.list"), {wrapper})
    await waitFor(() => expect(result.current.page.rows).toHaveLength(1))
    act(() => result.current.setAllSelected(true))
    expect([...result.current.selection]).toEqual(["i1"])
    act(() => result.current.next())
    await waitFor(() => expect(result.current.selection.size).toBe(0))
  })

  it("gates an action by the method's requirements", async () => {
    const {client} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => useList(client, "invoices.list"), {wrapper})
    expect(result.current.canCall("invoices.list").allowed).toBe(true)
    expect(result.current.canCall("invoices.create")).toEqual({allowed: false, reason: "permission", missing: "invoices.create"})
    const gate = renderHook(() => useCanCall(client, "invoices.create"), {wrapper})
    expect(gate.result.current.allowed).toBe(false)
  })

  it("shows a failed query as an error state", async () => {
    const client = defineElarionClient<Methods>({
      call: (async () => {
        throw Object.assign(new Error("Not found"), {status: 404, kind: "not_found", code: "not_found"})
      }) as never,
    })
    const {wrapper} = harness()
    const {result} = renderHook(() => useList(client, "invoices.list"), {wrapper})
    await waitFor(() => expect(result.current.error?.kind).toBe("not_found"))
  })
})

describe("useCommand", () => {
  it("makes the lists the method touches stale and notifies its success", async () => {
    const {client, calls} = fakeClient()
    const notify = vi.fn()
    const {wrapper} = harness({notify})
    const {result} = renderHook(
      () => ({
        list: useList(client, "invoices.list"),
        create: useCommand(client, "invoices.create", {successMessage: (created) => `Created ${created.id}`}),
      }),
      {wrapper}
    )
    await waitFor(() => expect(result.current.list.isPending).toBe(false))
    const listCalls = () => calls.filter((call) => call.method === "invoices.list").length
    const before = listCalls()
    await act(() => result.current.create.submit({number: "7", amountCents: 100}))
    expect(result.current.create.status).toBe("succeeded")
    await waitFor(() => expect(listCalls()).toBe(before + 1))
    expect(notify).toHaveBeenCalledWith({kind: "success", title: "Created new"})
  })

  it("notifies a failure that is not a validation error, through the shell's labels", async () => {
    const {client} = fakeClient({
      create: async () => {
        throw Object.assign(new Error("Closed period"), {status: 422, kind: "business_rule", code: "period.closed"})
      },
    })
    const notify = vi.fn()
    const {wrapper} = harness({notify})
    const {result} = renderHook(() => useCommand(client, "invoices.create"), {wrapper})
    await act(() => result.current.submit({number: "7", amountCents: 100}))
    expect(notify).toHaveBeenCalledWith({kind: "error", title: "Not possible", description: "Closed period"})
  })

  it("reports whether the caller may send it", () => {
    const {client} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => useCommand(client, "invoices.create"), {wrapper})
    expect(result.current.allowed.allowed).toBe(false)
  })
})

describe("useCommandForm", () => {
  it("validates on the client before sending, and marks required fields", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => {
      const command = useCommand(client, "invoices.create")
      return useCommandForm(command, {initialValues: {number: "", amountCents: 0}})
    }, {wrapper})
    expect(result.current.field("number").required).toBe(true)
    await act(() => result.current.submit())
    expect(calls.filter((call) => call.method === "invoices.create")).toHaveLength(0)
    expect(result.current.field("number").error).toBeDefined()
    expect(result.current.field("amountCents").invalid).toBe(true)
  })

  it("puts the server's message on its field until the field changes", async () => {
    const {client} = fakeClient({
      create: async () => {
        throw validationError({number: ["Number is taken."]})
      },
    })
    const {wrapper} = harness()
    const {result} = renderHook(() => {
      const command = useCommand(client, "invoices.create")
      return useCommandForm(command, {initialValues: {number: "7", amountCents: 100}})
    }, {wrapper})
    await act(() => result.current.submit())
    expect(result.current.field("number").error).toBe("Number is taken.")
    act(() => result.current.field("number").onChange("8"))
    expect(result.current.field("number").error).toBeUndefined()
    expect(result.current.values).toEqual({number: "8", amountCents: 100})
  })

  it("resets the form after a success", async () => {
    const {client} = fakeClient()
    const {wrapper} = harness()
    const {result} = renderHook(() => {
      const command = useCommand(client, "invoices.create")
      return useCommandForm(command, {initialValues: {number: "", amountCents: 0}})
    }, {wrapper})
    act(() => {
      result.current.field("number").onChange("9")
      result.current.field("amountCents").onChange(500)
    })
    const outcome = await act(() => result.current.submit())
    expect(outcome?.status).toBe("succeeded")
    expect(result.current.values).toEqual({number: "", amountCents: 0})
  })
})

describe("useListFilter", () => {
  it("follows the address from the first page, and reads nothing again for the same filter", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = harness()
    const {result, rerender} = renderHook(({filter}: { filter: { status: string } | undefined }) => {
      const list = useList(client, "invoices.list", {initial: {filters: {filter}}})
      useListFilter(list, "filter", filter)
      return list
    }, {wrapper, initialProps: {filter: {status: "open"} as { status: string } | undefined}})
    await waitFor(() => expect(result.current.isPending).toBe(false))
    act(() => result.current.next())
    await waitFor(() => expect(calls.at(-1)?.params).toMatchObject({page: 2, filter: {status: "open"}}))
    const before = calls.length

    rerender({filter: {status: "open"}})
    expect(calls).toHaveLength(before)

    rerender({filter: {status: "paid"}})
    await waitFor(() => expect(calls.at(-1)?.params).toMatchObject({page: 1, filter: {status: "paid"}}))
    rerender({filter: undefined})
    await waitFor(() => expect((calls.at(-1)?.params as { filter?: unknown }).filter).toBeUndefined())
    expect(calls).toHaveLength(before + 2)
  })
})

describe("useListSearch", () => {
  it("sets one filter after typing pauses, from the first page, and says when more rows match", async () => {
    vi.useFakeTimers({shouldAdvanceTime: true})
    try {
      const {client, calls} = fakeClient()
      const {wrapper} = harness()
      const {result} = renderHook(() => {
        const list = useList(client, "invoices.list", {initial: {page: 2}})
        return {list, search: useListSearch(list, "query", {delayMs: 200})}
      }, {wrapper})
      await waitFor(() => expect(result.current.list.isPending).toBe(false))
      act(() => result.current.search.setText("a"))
      act(() => result.current.search.setText("ac"))
      expect(result.current.search.isSearching).toBe(true)
      await act(async () => {
        await vi.advanceTimersByTimeAsync(250)
      })
      await waitFor(() => expect(calls.at(-1)?.params).toMatchObject({query: "ac", page: 1}))
      expect(calls.filter((call) => (call.params as { query?: string }).query === "a")).toHaveLength(0)
      await waitFor(() => expect(result.current.search.hasMore).toBe(true))
      act(() => result.current.search.setText(""))
      await act(async () => {
        await vi.advanceTimersByTimeAsync(250)
      })
      await waitFor(() => expect(result.current.list.state.filters).toEqual({}))
    } finally {
      vi.useRealTimers()
    }
  })
})

