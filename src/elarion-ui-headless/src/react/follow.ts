// How a page keeps what it shows current with a client event of its module (ADR-0043): it reads again what an event says has
// changed, and never polls. Client events are at-most-once hints, so it reads again after every reconnect as well.
import {useEffect, useRef} from "react"
import {useShell} from "./shell.js"

/** How long a page waits after an event before it reads again, in milliseconds: the events of that time are one read. */
export const FOLLOW_DELAY_MS = 500

/** What a page follows, and how it reads it again. */
export interface FollowOptions<E> {
  /** Reads an event's payload, as the generated `rpcEventPayloadSchemas[topic]` does. One it cannot read is ignored. */
  readonly schema: { safeParse(payload: unknown): { readonly success: boolean; readonly data?: E } }
  /**
   * Whether the caller holds the topic's permission (`useCanCall(client, method).allowed`): a subscription the server would
   * refuse is never made. The page then reads again when the person asks.
   */
  readonly allowed: boolean
  /**
   * Whether an event is about what the page shows; every one when omitted. A page that takes an event into what it shows
   * answers false for it. An event with `readAgain`, which names nothing, is not asked about and always leads to a read.
   */
  readonly concerns?: (event: E) => boolean
  /** Reads again what the page shows; settles when that is done. */
  readonly read: () => Promise<unknown>
}

/**
 * Keeps what a page shows current with the client event `topic` of the shell's client events: reads again once for the events
 * of half a second, and at once after a reconnect, since one may have been lost. One read follows the other: with events that
 * never pause, a new read that cancels the one under way would let none end. Does nothing in a host without client events.
 */
export function useFollow<E extends { readonly readAgain?: boolean }>(topic: string, options: FollowOptions<E>): void {
  const shell = useShell()
  const events = options.allowed ? shell.events : undefined
  const latest = useRef(options)
  latest.current = options
  useEffect(() => {
    if (events === undefined) return
    let timer: ReturnType<typeof setTimeout> | undefined
    let reading = false
    let isDue = false
    let ended = false
    const readSoon = () => {
      timer ??= setTimeout(readNow, FOLLOW_DELAY_MS)
    }
    const readNow = () => {
      if (timer !== undefined) clearTimeout(timer)
      timer = undefined
      isDue = reading
      if (reading) return
      reading = true
      const done = () => {
        reading = false
        if (isDue && !ended) readSoon()
      }
      latest.current.read().then(done, done)
    }
    const unsubscribe = events.subscribe(topic, (payload) => {
      const {schema, concerns} = latest.current
      const {success, data} = schema.safeParse(payload)
      if (!success || data === undefined) return
      if (data.readAgain === true || (concerns?.(data) ?? true)) readSoon()
    })
    const connected = events.onConnected?.(readNow)
    return () => {
      ended = true
      unsubscribe()
      connected?.()
      if (timer !== undefined) clearTimeout(timer)
    }
  }, [events, topic])
}
