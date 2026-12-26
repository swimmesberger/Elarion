// The module's own client (packaged modules, section 8.2): generated from a schema of the Devices operations alone, so
// the page calls only its module's operations. It takes its transport from the shell contract, so it calls whichever
// host it is composed into, with that host's URL, headers and fetch.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcParamsSchemas} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

export type DevicesMethods = RpcMethods
export type DevicesClient = ElarionClient<RpcMethods>

/** The module's client, bound for Elarion's commands and gates. */
export function useDevicesClient(): DevicesClient {
  const {transport} = useShell()
  return useMemo(() => {
    const rpc = createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})
    return defineElarionClient<RpcMethods>({
      call: rpc.call,
      methodInfo: rpcMethodInfo,
      paramsSchemas: rpcParamsSchemas,
      invalidatedBy: queriesInvalidatedBy,
    })
  }, [transport])
}

/** A device with its status and the state of its configuration, as `devices.get` answers it. */
export type DeviceDetails = RpcMethods["devices.get"]["result"]
/** A device, as the list and the detail show it. */
export type Device = DeviceDetails["device"]
/** What became of the newest version of a device's configuration. */
export type DeviceConfiguration = NonNullable<DeviceDetails["configuration"]>
/** The filter and the page of `devices.list`. */
export type DeviceFilter = RpcMethods["devices.list"]["params"]
/** A pairing code. */
export type PairingCode = RpcMethods["devices.issueCode"]["result"]
/** A command that was sent to a device. */
export type SentCommand = RpcMethods["devices.commands.list"]["result"]["items"][number]
/** One entry of a device's history. */
export type HistoryEntry = RpcMethods["devices.history"]["result"]["items"][number]
/** A kind the application declares. */
export type DeviceKind = RpcMethods["devices.kinds"]["result"]["kinds"][number]
