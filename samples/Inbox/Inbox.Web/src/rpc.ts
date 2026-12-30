import {createRpcApi, rpcPrefix} from "./generated/rpc-client.ts"

// The host serves this web UI itself, so the operations are at the same origin.
export const rpc = createRpcApi({url: rpcPrefix})
