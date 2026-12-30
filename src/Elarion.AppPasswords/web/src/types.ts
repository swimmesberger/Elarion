import type {RpcMethods} from "./generated/rpc-types.js"

export type AccountView = RpcMethods["serviceAccounts.get"]["result"]
export type Account = RpcMethods["serviceAccounts.list"]["result"]["accounts"][number]
export type Right = AccountView["rights"][number]
export type Offer = RpcMethods["serviceAccounts.permissions.list"]["result"]
export type OfferedModule = Offer["modules"][number]
export type OfferedSet = OfferedModule["sets"][number]
