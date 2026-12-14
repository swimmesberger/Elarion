// The Invoicing module's own client (ADR-0214): generated from a schema of the Invoicing operations alone, so the UI
// package calls only its module's operations. It takes its transport from the shell contract.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcLimits, rpcParamsSchemas} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

export type InvoicingMethods = RpcMethods

/** The module's client, bound for Elarion's lists, commands and gates. */
export function useInvoicingClient(): ElarionClient<RpcMethods> {
  const {transport} = useShell()
  return useMemo(() => {
    const rpc = createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})
    return defineElarionClient<RpcMethods>({
      call: rpc.call,
      methodInfo: rpcMethodInfo,
      paramsSchemas: rpcParamsSchemas,
      invalidatedBy: queriesInvalidatedBy,
      limits: rpcLimits,
    })
  }, [transport])
}
