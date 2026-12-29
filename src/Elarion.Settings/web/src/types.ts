// The settings as `settings.list` answers them.
import type {RpcMethods} from "./generated/rpc-types.js"

/** One setting with the value in force. */
export type Setting = RpcMethods["settings.list"]["result"]["settings"][number]
