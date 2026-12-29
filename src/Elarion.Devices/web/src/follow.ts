// How the page follows the devices: the module's client event `devices.changed`, through the shell's client events. It says
// which device changed; what became of it is read. A contact alone is no change and sends no event, so the page reads once a
// minute as well, for "last heard". Without client events in the host, or without the permission of `devices.get` (the
// topic's), that and the refresh button are the ways to read again. Only an open pairing code is asked for more often, since
// somebody stands next to the device and waits.
import {useQueryClient} from "@tanstack/react-query"
import {useCanCall, useFollow, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import {rpcEventPayloadSchemas} from "./generated/rpc-schemas.js"

/** The module's client event: a device changed, reported, went offline or came back. */
export const DEVICES_CHANGED = "devices.changed"

/** How often a page reads by itself, in milliseconds: when a device was last heard changes without an event. */
export const READ_EVERY_MS = 60_000

const DEVICE = ["devices.get", "devices.history", "devices.commands.list"] as const

/** Keeps the list of devices current: any event and a reconnect read it again. */
export function useFollowDevices(): void {
  const queryClient = useQueryClient()
  const allowed = useMayFollow()
  useFollow(DEVICES_CHANGED, {
    schema: rpcEventPayloadSchemas[DEVICES_CHANGED], allowed,
    read: () => queryClient.invalidateQueries({queryKey: ["devices.list"]}),
  })
}

/**
 * Keeps one device current. With `all` an event of any device reads it again: a chip that is another device already takes
 * that device's place, and the one its code was issued for is gone without an event of its own.
 */
export function useFollowDevice(deviceId: string, all: boolean): void {
  const allowed = useMayFollow()
  useFollow(DEVICES_CHANGED, {
    schema: rpcEventPayloadSchemas[DEVICES_CHANGED], allowed,
    concerns: ({id}) => all || id === deviceId,
    read: useReadDevice(deviceId),
  })
}

/** Reads all that the page of one device shows. */
export function useReadDevice(deviceId: string): () => Promise<unknown> {
  const queryClient = useQueryClient()
  return () => Promise.all(DEVICE.map((method) => queryClient.invalidateQueries({queryKey: [method, {id: deviceId}]})))
}

/** Whether the page is told of a change of a device: the host has client events, and the caller holds the topic's permission. */
export function useIsFollowing(): boolean {
  const {events} = useShell()
  return useMayFollow() && events !== undefined
}

function useMayFollow(): boolean {
  return useCanCall(useDevicesClient(), "devices.get").allowed
}
