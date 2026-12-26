// The rows and the filter of the Jobs operations, as the pages name them.
import type {RpcMethods} from "./generated/rpc-types.js"

export type JobsMethods = RpcMethods

/** A job as the list and the detail show it. */
export type JobRow = RpcMethods["jobs.list"]["result"]["items"][number]
/** The filter of `jobs.list`, `jobs.retryMany` and `jobs.cancelMany`. */
export type JobFilter = NonNullable<RpcMethods["jobs.list"]["params"]["filter"]>
/** A job's state. */
export type JobState = JobRow["state"]
/** A queue as `jobs.queues.list` answers it. */
export type QueueRow = RpcMethods["jobs.queues.list"]["result"]["queues"][number]
/** A schedule as `jobs.schedules.list` answers it. */
export type ScheduleRow = RpcMethods["jobs.schedules.list"]["result"]["schedules"][number]
