// The module's own client: generated from the schema of this module's operations alone (rpc-schema.json, which the
// host's schema export writes into this folder), so the UI package calls only its module's operations. It takes its
// transport from the shell contract, so it calls whichever host composes the module, with that host's URL, headers and
// fetch. Private to the package: the entry never exports it.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcParamsSchemas} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

/** The module's client, bound for Elarion's lists, commands and gates. */
export function useTemplateModuleClient(): ElarionClient<RpcMethods> {
  const {transport} = useShell()
  return useMemo(() => {
    const rpc = createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})
    return defineElarionClient<RpcMethods>({
      call: rpc.call,
      methodInfo: rpcMethodInfo,
      paramsSchemas: rpcParamsSchemas,
      invalidatedBy: queriesInvalidatedBy,
      // Once an operation's params declare a limit ([MaxLength], [Range]), the generator writes rpcLimits: import it from
      // ./generated/rpc-schemas.js and pass `limits: rpcLimits`, so a list keeps to its page size bounds. A schema with no
      // limit has no rpcLimits. The same holds for rpcSortKeys, rpcMaxSortLevels and rpcPresets.
    })
  }, [transport])
}
