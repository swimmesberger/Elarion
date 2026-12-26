// The module's own client (packaged modules, section 8.2): generated from a schema of the Jobs operations alone, so the
// page calls only its module's operations (FR-030). It takes its transport from the shell contract, so it calls
// whichever host it is composed into, with that host's URL, headers and fetch.
import {useMemo} from "react"
import {defineElarionClient, type ElarionClient} from "@swimmesberger/elarion-ui-headless"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {createRpcClient, queriesInvalidatedBy, rpcMethodInfo} from "./generated/rpc-client.js"
import {rpcParamsSchemas} from "./generated/rpc-schemas.js"
import type {RpcMethods} from "./generated/rpc-types.js"

export type JobsMethods = RpcMethods
export type JobsClient = ElarionClient<RpcMethods>

/** The module's client, bound for Elarion's lists, commands and gates. */
export function useJobsClient(): JobsClient {
  const {transport} = useShell()
  return useMemo(() => {
    const rpc = createRpcClient({url: transport.rpcUrl, headers: transport.headers, fetch: transport.fetch})
    return defineElarionClient<RpcMethods>({
      call: rpc.call,
      methodInfo: rpcMethodInfo,
      paramsSchemas: rpcParamsSchemas,
      invalidatedBy: queriesInvalidatedBy,
    })
  }, [transport])
}

/** A job as the list and the detail show it. */
export type JobRow = RpcMethods["jobs.list"]["result"]["items"][number]
/** The filter of `jobs.list`, `jobs.retryMany` and `jobs.cancelMany`. */
export type JobFilter = NonNullable<RpcMethods["jobs.list"]["params"]["filter"]>
/** A job's state. */
export type JobState = JobRow["state"]
/** A queue as `jobs.queues.list` answers it. */
export type QueueRow = RpcMethods["jobs.queues.list"]["result"]["queues"][number]
/** A dead message as `jobs.deadMessages.list` answers it. */
export type DeadMessageRow = RpcMethods["jobs.deadMessages.list"]["result"]["items"][number]
/** The filter of `jobs.deadMessages.list` and `jobs.deadMessages.retryMany`. */
export type DeadMessageFilter = NonNullable<RpcMethods["jobs.deadMessages.list"]["params"]["filter"]>
/** A schedule as `jobs.schedules.list` answers it. */
export type ScheduleRow = RpcMethods["jobs.schedules.list"]["result"]["schedules"][number]
