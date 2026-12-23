import {createRpcApi, rpcPrefix} from "./generated/rpc-client.ts"

// The host serves this web UI from its own executable, so the operations are at the same origin: no address to configure.
// Under `npm run dev` the dev server passes them on to the host (vite.config.ts).
export const rpc = createRpcApi({url: rpcPrefix})
