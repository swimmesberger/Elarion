// How the page follows the devices: the module's client event `devices.changed`, through the shell's client events. It says
// which device changed; what became of it is read. A contact alone is no change and sends no event, so the page reads once a
// minute as well, for "last heard". Without client events in the host, or without the permission of `devices.get` (the
// topic's), that and the refresh button are the ways to read again. Only an open pairing code is asked for more often, since
// somebody stands next to the device and waits.
import {useEffect, useRef} from "react"
import {useQueryClient} from "@tanstack/react-query"
import type {ClientEventSource} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import {rpcEventPayloadSchemas} from "./generated/rpc-schemas.js"

/** The module's client event: a device changed, reported, went offline or came back. */
export const DEVICES_CHANGED = "devices.changed"

/** How long the page waits after an event before it reads again, in milliseconds: the events of that time are one read. */
export const READ_DELAY_MS = 500

/** How often a page reads by itself, in milliseconds: when a device was last heard changes without an event. */
export const READ_EVERY_MS = 60_000

const LIST = ["devices.list"] as const
const DEVICE = ["devices.get", "devices.history", "devices.commands.list"] as const

/** Keeps the list of devices current: any event and a reconnect read it again. */
export function useFollowDevices(): void {
  const queryClient = useQueryClient()
  useFollow(() => true, () => Promise.all(LIST.map((method) => queryClient.invalidateQueries({queryKey: [method]}))))
}

/**
 * Keeps one device current. With `all` an event of any device reads it again: a chip that is another device already takes
 * that device's place, and the one its code was issued for is gone without an event of its own.
 */
export function useFollowDevice(deviceId: string, all: boolean): void {
  useFollow((id) => all || id === deviceId, useReadDevice(deviceId))
}

/** Reads all that the page of one device shows. */
export function useReadDevice(deviceId: string): () => Promise<unknown> {
  const queryClient = useQueryClient()
  return () => Promise.all(DEVICE.map((method) => queryClient.invalidateQueries({queryKey: [method, {id: deviceId}]})))
}

/** The shell's client events, when the host has them and the caller holds the topic's permission. */
export function useDeviceEvents(): ClientEventSource | undefined {
  const {events} = useShell()
  const mayGet = useCanCall(useDevicesClient(), "devices.get").allowed
  return mayGet ? events : undefined
}

function useFollow(concerns: (deviceId: string | null | undefined) => boolean, read: () => Promise<unknown>): void {
  const events = useDeviceEvents()
  const latest = useRef({concerns, read})
  latest.current = {concerns, read}
  useEffect(() => {
    if (events === undefined) return
    let timer: ReturnType<typeof setTimeout> | undefined
    let reading = false
    let isDue = false
    let ended = false
    const readSoon = () => {
      timer ??= setTimeout(readNow, READ_DELAY_MS)
    }
    // One read after the other: a new one cancels the one under way, and with events that never pause none would end.
    const readNow = () => {
      if (timer !== undefined) clearTimeout(timer)
      timer = undefined
      isDue = reading
      if (reading) return
      reading = true
      void latest.current.read().finally(() => {
        reading = false
        if (isDue && !ended) readSoon()
      })
    }
    const unsubscribe = events.subscribe(DEVICES_CHANGED, (payload) => {
      const parsed = rpcEventPayloadSchemas[DEVICES_CHANGED].safeParse(payload)
      if (parsed.success && (parsed.data.readAgain || latest.current.concerns(parsed.data.id))) readSoon()
    })
    // After a reconnect an event may have been lost.
    const connected = events.onConnected?.(readNow)
    return () => {
      ended = true
      unsubscribe()
      connected?.()
      if (timer !== undefined) clearTimeout(timer)
    }
  }, [events, latest])
}
