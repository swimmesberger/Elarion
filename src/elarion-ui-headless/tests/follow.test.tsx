// @vitest-environment jsdom
// A page that follows its module's client event: when it reads again, and when it does not.
import {afterEach, beforeEach, describe, expect, it, vi} from "vitest"
import {act, cleanup, renderHook} from "@testing-library/react"
import type {ReactNode} from "react"
import {z} from "zod"
import {createLabels, type ClientEventSource} from "../src/index.js"
import {createShell, FOLLOW_DELAY_MS, ShellProvider, useFollow, type FollowOptions} from "../src/react/index.js"
import {caps} from "./fakes.js"

const TOPIC = "orders.changed"
const schema = z.object({id: z.string().optional(), readAgain: z.boolean().optional()})
type OrderChanged = z.infer<typeof schema>

function fakeEvents() {
  const handlers = new Set<(payload: unknown) => void>()
  const connected = new Set<() => void>()
  const source: ClientEventSource = {
    subscribe(topic, handler) {
      expect(topic).toBe(TOPIC)
      handlers.add(handler)
      return () => void handlers.delete(handler)
    },
    onConnected(handler) {
      connected.add(handler)
      return () => void connected.delete(handler)
    },
  }
  return {
    source,
    subscribers: () => handlers.size + connected.size,
    emit: (...payloads: unknown[]) => payloads.forEach((payload) => handlers.forEach((handler) => handler(payload))),
    reconnect: () => connected.forEach((handler) => handler()),
  }
}

function follow(options: Partial<FollowOptions<OrderChanged>> = {}, events: ReturnType<typeof fakeEvents> | null = fakeEvents()) {
  const read = vi.fn(options.read ?? (async () => {}))
  const shell = createShell({
    capabilities: caps(),
    transport: {rpcUrl: "/rpc"},
    events: events?.source,
    labels: createLabels(),
    navigation: {Link: () => null, navigate: () => {}},
  })
  const wrapper = ({children}: { children: ReactNode }) => <ShellProvider value={shell}>{children}</ShellProvider>
  const view = renderHook(() => useFollow(TOPIC, {schema, allowed: true, ...options, read}), {wrapper})
  return {read, view, events: events ?? fakeEvents()}
}

const pass = (ms: number) => act(() => vi.advanceTimersByTimeAsync(ms))

beforeEach(() => void vi.useFakeTimers())
afterEach(() => {
  cleanup()
  vi.useRealTimers()
})

describe("useFollow", () => {
  it("reads once for the events of half a second", async () => {
    const {read, events} = follow()

    events.emit(...Array.from({length: 50}, (_, index) => ({id: String(index)})))
    await pass(FOLLOW_DELAY_MS - 1)
    expect(read).not.toHaveBeenCalled()
    await pass(1)
    expect(read).toHaveBeenCalledTimes(1)
    await pass(10 * FOLLOW_DELAY_MS)
    expect(read).toHaveBeenCalledTimes(1)
  })

  it("does not read for an event about something else or one it cannot read, and always for one that names nothing", async () => {
    const {read, events} = follow({concerns: ({id}) => id === "7"})

    events.emit({id: "8"}, {id: 7}, null)
    await pass(2 * FOLLOW_DELAY_MS)
    expect(read).not.toHaveBeenCalled()

    events.emit({readAgain: true})
    await pass(FOLLOW_DELAY_MS)
    expect(read).toHaveBeenCalledTimes(1)
    events.emit({id: "7"})
    await pass(FOLLOW_DELAY_MS)
    expect(read).toHaveBeenCalledTimes(2)
  })

  it("reads at once after a reconnect", async () => {
    const {read, events} = follow()

    events.reconnect()
    expect(read).toHaveBeenCalledTimes(1)
  })

  it("lets a read end before the next one starts, also when it fails", async () => {
    let fail: (error: Error) => void = () => {}
    const {read, events} = follow({read: () => new Promise((_, reject) => (fail = reject))})
    events.emit({id: "1"})
    await pass(FOLLOW_DELAY_MS)
    events.emit({id: "2"})
    await pass(5 * FOLLOW_DELAY_MS)
    expect(read).toHaveBeenCalledTimes(1)

    fail(new Error("offline"))
    await pass(FOLLOW_DELAY_MS)
    expect(read).toHaveBeenCalledTimes(2)
  })

  it("subscribes to nothing where the caller may not, or the host has no client events, and lets go when the page closes", async () => {
    const refused = follow({allowed: false})
    expect(refused.events.subscribers()).toBe(0)
    follow({}, null)

    const {read, view, events} = follow()
    expect(events.subscribers()).toBe(2)
    events.emit({id: "1"})
    view.unmount()
    await pass(2 * FOLLOW_DELAY_MS)
    expect(events.subscribers()).toBe(0)
    expect(read).not.toHaveBeenCalled()
  })
})
