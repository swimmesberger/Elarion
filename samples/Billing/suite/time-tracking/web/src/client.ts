// The module's own client (packaged modules, section 8.2): generated from a schema of the TimeTracking operations alone
// (`--module TimeTracking`), so the UI package calls only its module's operations. It takes its transport from the shell
// contract, so it calls whichever host it is composed into, with that host's URL, headers and fetch.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcLimits, rpcMaxSortLevels, rpcParamsSchemas, rpcSortKeys} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

export type TimeTrackingMethods = RpcMethods

/** The module's client, bound for Elarion's lists, commands and gates. */
export function useTimeTrackingClient(): ElarionClient<RpcMethods> {
  const {transport} = useShell()
  return useMemo(() => {
    const rpc = createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})
    return defineElarionClient<RpcMethods>({
      call: rpc.call,
      methodInfo: rpcMethodInfo,
      paramsSchemas: rpcParamsSchemas,
      invalidatedBy: queriesInvalidatedBy,
      sortKeys: rpcSortKeys,
      maxSortLevels: rpcMaxSortLevels,
      limits: rpcLimits,
    })
  }, [transport])
}
