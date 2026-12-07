import {createRpcApi, createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "@/generated/rpc-client"
import {rpcLimits, rpcParamsSchemas} from "@/generated/rpc-schemas"
import type {RpcMethods} from "@/generated/rpc-types"
import {defineElarionClient} from "@swimmesberger/elarion-ui-headless"

// The API base URL is injected by the Aspire app host (VITE_API_URL); falls back to localhost for a
// standalone `npm run dev`. No token resolver here: in Development the host stamps a dev principal, so
// the endpoints are callable without an issuer. In production you would pass
// `headers: () => ({ Authorization: \`Bearer ${getAccessToken()}\` })`.
const baseUrl = import.meta.env.VITE_API_URL ?? "http://localhost:5000"

export const rpcUrl = `${baseUrl.replace(/\/$/, "")}/rpc`

const client = createRpcClient({url: rpcUrl})

/** The generated client as a typed API (`rpc.elarion.session(...)`), for the calls no list or form makes. */
export const rpc = createRpcApi({url: rpcUrl})

/**
 * The generated client bound for the UI packages: lists, commands and gates read the method requirements,
 * request schemas, limits and invalidation rules from here. The Billing API has no paged lists, sort keys,
 * presets or decisions, so the generator emits none and this binding passes none.
 */
export const billing = defineElarionClient<RpcMethods>({
  call: client.call,
  methodInfo: rpcMethodInfo,
  paramsSchemas: rpcParamsSchemas,
  invalidatedBy: queriesInvalidatedBy,
  limits: rpcLimits,
})
