// The module's own client (packaged modules, section 8.2): generated from a schema of the DeviceUpdates operations alone, so
// the page calls only its module's operations. It takes its transport from the shell contract, so it calls whichever
// host it is composed into, with that host's URL, headers and fetch.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcParamsSchemas} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

export type UpdatesMethods = RpcMethods
export type UpdatesClient = ElarionClient<RpcMethods>

/** The module's client, bound for Elarion's commands and gates. */
export function useUpdatesClient(): UpdatesClient {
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

/** A release of device software. */
export type Release = RpcMethods["deviceUpdates.releases.list"]["result"]["items"][number]
/** A rollout with its progress. */
export type Rollout = RpcMethods["deviceUpdates.rollouts.list"]["result"]["items"][number]
/** A device whose update failed. */
export type Failure = RpcMethods["deviceUpdates.rollouts.failures"]["result"]["items"][number]
/** How a release goes to the devices. */
export type RolloutOptions = NonNullable<RpcMethods["deviceUpdates.rollouts.start"]["params"]["options"]>
