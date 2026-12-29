// The entries and the filter of the AuditTrail operations, as the page names them.
import type {RpcMethods} from "./generated/rpc-types.js"

/** An entry as a list shows it: who, what and when, without the changed values. */
export type TrailItem = RpcMethods["auditTrail.list"]["result"]["items"][number]
/** A page of entries, with the time it looked at. */
export type TrailPageResult = RpcMethods["auditTrail.list"]["result"]
/** The filter of `auditTrail.list`. */
export type TrailFilter = NonNullable<RpcMethods["auditTrail.list"]["params"]["filter"]>
/** One entry with everything it holds. */
export type TrailEntry = RpcMethods["auditTrail.get"]["result"]
/** One change of an entry. */
export type TrailChange = TrailEntry["changes"][number]
/** Whether the trail is sealed, and how far it reaches. */
export type TrailStatus = RpcMethods["auditTrail.status"]["result"]
export type Outcome = TrailItem["outcome"]
