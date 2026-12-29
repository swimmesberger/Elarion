// How the page follows the jobs (spec 0082, FR-033): the module's client event `jobs.changed`, through the shell's
// client events. The page never polls: the lists and the detail read on open, after a change the page makes (the
// generated invalidations), when an event says a job changed, after every reconnect (an event may have been lost), and
// on the operator's refresh.
//
// Every read of the page is a TanStack Query under the key `[method, params]`: `["jobs.get", {id}]` for the detail,
// `["jobs.list", params]` for the list. An event touches those keys only. Without client events in the host, or without
// the permission of `jobs.get` (the topic's), the page subscribes to nothing and the refresh button is the way to read
// again.
import {useQueryClient, type QueryClient} from "@tanstack/react-query"
import {useCanCall, useFollow} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import type {JobsMethods} from "./types.js"
import {isPostponed} from "./format.js"
import type {RpcEventPayload} from "./generated/events-client.js"
import {rpcEventPayloadSchemas} from "./generated/rpc-schemas.js"

/** The module's client event: a job changed its state or stored a progress report. */
export const JOBS_CHANGED = "jobs.changed"

/** What `jobs.changed` carries: a job as it stands after the change, or, with `readAgain`, no job at all. */
export type JobChanged = RpcEventPayload<"jobs.changed">

type Details = JobsMethods["jobs.get"]["result"]

/**
 * Keeps the open job current with its client events: a progress report is taken into the job as it is shown; a change of
 * its state or attempts, an event that tells to read again, and a reconnect read the job again.
 */
export function useFollowJob(jobId: string): void {
  const queryClient = useQueryClient()
  const key = ["jobs.get", {id: jobId}] as const
  useFollow<JobChanged>(JOBS_CHANGED, {
    schema: rpcEventPayloadSchemas[JOBS_CHANGED],
    allowed: useMayFollow(),
    concerns: (change) => change.id === jobId && !patch(queryClient, key, change),
    read: () => queryClient.invalidateQueries({queryKey: key, exact: true}),
  })
}

/** Keeps the job list current with the jobs' client events: any event, and a reconnect, read the list again. */
export function useFollowJobList(): void {
  const queryClient = useQueryClient()
  useFollow<JobChanged>(JOBS_CHANGED, {
    schema: rpcEventPayloadSchemas[JOBS_CHANGED],
    allowed: useMayFollow(),
    read: () => queryClient.invalidateQueries({queryKey: ["jobs.list"]}),
  })
}

// Whether the caller holds the topic's permission (`jobs.get`).
function useMayFollow(): boolean {
  return useCanCall(useJobsClient(), "jobs.get").allowed
}

// Takes a change into the shown job when it changes only what the event carries in full: its progress, under the same
// state and attempts. Anything else (a new state, a new attempt, an error, a postponement that began or was reset) is
// read again. Answers whether it patched.
function patch(queryClient: QueryClient, key: readonly unknown[], change: JobChanged): boolean {
  const shown = queryClient.getQueryData<Details>(key)
  if (shown === undefined || shown.job.state !== change.state || shown.job.attempts !== change.attempts) return false
  if (isPostponed(shown.job) !== (change.postponed ?? false)) return false
  queryClient.setQueryData<Details>(key, {
    ...shown,
    job: {...shown.job, progress: change.progress ?? null, endedAt: change.endedAt ?? null},
  })
  return true
}
