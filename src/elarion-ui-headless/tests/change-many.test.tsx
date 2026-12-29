// @vitest-environment jsdom
// A change of every record of a filter: the count, the question, the change, and where it goes on.
import {afterEach, describe, expect, it, vi} from "vitest"
import {act, cleanup, renderHook} from "@testing-library/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import type {ReactNode} from "react"
import {createLabels, defineElarionClient} from "../src/index.js"
import {createShell, ShellProvider, useChangeMany, type ChangeManyMethod, type ConfirmRequest} from "../src/react/index.js"
import {caps} from "./fakes.js"

afterEach(cleanup)

interface Methods {
  "orders.list": { params: { filter?: { name: string } }; result: { items: string[] } }
  "orders.retryMany": {
    params: { filter: { name: string }; undo: boolean; after?: string | null; countOnly?: boolean }
    result: { retried: number; matched: number; more: boolean; next?: string | null }
  }
}

type Params = Methods["orders.retryMany"]["params"]
type Answer = Methods["orders.retryMany"]["result"]

function change(answer: (params: Params) => Answer | Promise<Answer>, confirm: () => Promise<boolean> = async () => true) {
  const calls: Params[] = []
  const asked: ConfirmRequest[] = []
  const client = defineElarionClient<Methods>({
    call: (async (_: string, params: Params) => {
      calls.push(params)
      return await answer(params)
    }) as never,
    methodInfo: {"orders.retryMany": {requires: {authenticated: true, permissions: ["orders.retryMany"]}}},
  })
  const notify = vi.fn()
  const shell = createShell({
    capabilities: caps(["orders.retryMany"]),
    transport: {rpcUrl: "/rpc"},
    labels: createLabels({locale: "en-GB"}),
    navigation: {Link: () => null, navigate: () => {}},
    confirm: (request) => {
      asked.push(request)
      return confirm()
    },
    notify,
  })
  const queryClient = new QueryClient()
  const wrapper = ({children}: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}><ShellProvider value={shell}>{children}</ShellProvider></QueryClientProvider>
  )
  const {result} = renderHook(() => useChangeMany(client, "orders.retryMany", {
    question: ({count, isOne, more}) => ({title: isOne ? "Retry the only one?" : `Retry ${more ? "the first " : ""}${count}?`}),
  }), {wrapper})
  return {result, calls, asked, notify}
}

const PARAMS = {filter: {name: "ship"}, undo: true}

describe("useChangeMany", () => {
  it("counts, asks with the number, and changes only after a yes", async () => {
    const {result, calls, asked} = change(({countOnly}) => ({retried: countOnly === true ? 0 : 1200, matched: 1200, more: false}))

    await act(() => result.current.run(PARAMS))

    expect(calls).toEqual([{...PARAMS, after: undefined, countOnly: true}, {...PARAMS, after: undefined}])
    expect(asked).toEqual([{title: "Retry 1,200?"}])
    expect(result.current.result?.retried).toBe(1200)
    expect(result.current.goOn).toBeUndefined()
    expect(result.current.isPending).toBe(false)
  })

  it("tells the question that it is about a single record, for which a text needs other words", async () => {
    const {result, asked} = change(() => ({retried: 0, matched: 1, more: false}))

    await act(() => result.current.run(PARAMS))

    expect(asked).toEqual([{title: "Retry the only one?"}])
  })

  it("changes nothing after a no", async () => {
    const {result, calls} = change(() => ({retried: 0, matched: 2, more: false}), async () => false)

    await act(() => result.current.run(PARAMS))

    expect(calls).toHaveLength(1)
    expect(result.current.result).toBeUndefined()
    expect(result.current.isPending).toBe(false)
  })

  it("says that nothing was found, and asks nothing", async () => {
    const {result, asked} = change(() => ({retried: 0, matched: 0, more: false}))

    await act(() => result.current.run(PARAMS))

    expect(result.current.foundNothing).toBe(true)
    expect(asked).toEqual([])
  })

  it("goes on after the records it looked at, with a question of its own, until none are left", async () => {
    const {result, calls, asked} = change(({after}) => after === "page-2"
      ? {retried: 3, matched: 3, more: false, next: null}
      : {retried: 1000, matched: 1000, more: true, next: "page-2"})

    await act(() => result.current.run(PARAMS))
    await act(() => result.current.goOn!())

    expect(calls.map(({after, countOnly}) => [after, countOnly === true])).toEqual([
      [undefined, true], [undefined, false], ["page-2", true], ["page-2", false],
    ])
    expect(asked.map(({title}) => title)).toEqual(["Retry the first 1,000?", "Retry 3?"])
    expect(result.current.goOn).toBeUndefined()
  })

  it.each([true, false])("shows why it failed without a notification (while counting: %s), and forgets it at the next run", async (counting) => {
    let failing = true
    const {result, notify} = change(({countOnly}) => {
      if (failing && (countOnly === true) === counting) throw Object.assign(new Error("No tenant"), {status: 403, kind: "forbidden", code: "x"})
      return {retried: 1, matched: 1, more: false}
    })

    await act(() => result.current.run(PARAMS))
    expect(result.current.error?.kind).toBe("forbidden")
    expect(result.current.isPending).toBe(false)
    expect(notify).not.toHaveBeenCalled()

    failing = false
    await act(() => result.current.run(PARAMS))
    expect(result.current.error).toBeUndefined()
    expect(result.current.result?.retried).toBe(1)
  })

  it("does one change at a time", async () => {
    const {result, calls} = change(() => ({retried: 1, matched: 1, more: false}))

    await act(async () => {
      await Promise.all([result.current.run(PARAMS), result.current.run(PARAMS)])
    })

    expect(calls).toHaveLength(2)
  })

  it("takes only methods that answer what a change of many does", () => {
    const method: ChangeManyMethod<Methods> = "orders.retryMany"
    // @ts-expect-error a list changes nothing
    const list: ChangeManyMethod<Methods> = "orders.list"
    expect([method, list]).toHaveLength(2)
  })
})
