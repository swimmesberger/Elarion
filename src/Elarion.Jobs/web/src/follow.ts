// How the page follows the jobs (spec 0082, FR-033): the module's client event `jobs.changed`, through the shell's
// client events. The page never polls: the lists and the detail read on open, after a change the page makes (the
// generated invalidations), when an event says a job changed, after every reconnect (an event may have been lost), and
// on the operator's refresh.
//
// Every read of the page is a TanStack Query under the key `[method, params]`: `["jobs.get", {id}]` for the detail,
// `["jobs.list", params]` for the list. An event touches those keys only. Without client events in the host, or without
// the permission of `jobs.get` (the topic's), the page subscribes to nothing and the refresh button is the way to read
// again.
import {useEffect} from "react"
import {useQueryClient, type QueryClient} from "@tanstack/react-query"
import type {ClientEventSource} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import type {JobsMethods} from "./types.js"
import {isPostponed} from "./format.js"
import type {RpcEventPayload} from "./generated/events-client.js"
import {rpcEventPayloadSchemas} from "./generated/rpc-schemas.js"

/** The module's client event: a job changed its state or stored a progress report. */
export const JOBS_CHANGED = "jobs.changed"

/** What `jobs.changed` carries: a job as it stands after the change, or, with `readAgain`, no job at all. */
export type JobChanged = RpcEventPayload<"jobs.changed">

/**
 * How long the list waits after an event before it reads again, in milliseconds: the events of that time are one read.
 * A node sends the changes of a quarter of a second together, so a busy queue costs a read every half second at most.
 */
export const LIST_READ_DELAY_MS = 500

type Details = JobsMethods["jobs.get"]["result"]

/**
 * Keeps the open job current with its client events: a progress report is taken into the job as it is shown; a change of
 * its state or attempts, an event that tells to read again, and a reconnect read the job again.
 */
export function useFollowJob(jobId: string): void {
  const events = useFollowedEvents()
  const queryClient = useQueryClient()
  useEffect(() => {
    if (events === undefined) return
    const key = ["jobs.get", {id: jobId}] as const
    const read = () => void queryClient.invalidateQueries({queryKey: key, exact: true})
    const unsubscribe = events.subscribe(JOBS_CHANGED, (payload) => {
      const change = readChange(payload)
      if (change === undefined) return
      if (change.readAgain) read()
      else if (change.id === jobId && !patch(queryClient, key, change)) read()
    })
    const connected = events.onConnected?.(read)
    return () => {
      unsubscribe()
      connected?.()
    }
  }, [events, queryClient, jobId])
}

/**
 * Keeps the job list current with the jobs' client events: any event, and a reconnect, read the list again, once per
 * {@link LIST_READ_DELAY_MS} however many events came in that time.
 */
export function useFollowJobList(): void {
  const events = useFollowedEvents()
  const queryClient = useQueryClient()
  useEffect(() => {
    if (events === undefined) return
    let timer: ReturnType<typeof setTimeout> | undefined
    const readNow = () => {
      if (timer !== undefined) clearTimeout(timer)
      timer = undefined
      void queryClient.invalidateQueries({queryKey: ["jobs.list"]})
    }
    const readSoon = () => {
      timer ??= setTimeout(readNow, LIST_READ_DELAY_MS)
    }
    const unsubscribe = events.subscribe(JOBS_CHANGED, (payload) => {
      if (readChange(payload) !== undefined) readSoon()
    })
    // After a reconnect the list may have missed events: read at once.
    const connected = events.onConnected?.(readNow)
    return () => {
      unsubscribe()
      connected?.()
      if (timer !== undefined) clearTimeout(timer)
    }
  }, [events, queryClient])
}

// The shell's client events, when the host has them and the user holds the topic's permission (`jobs.get`): a
// subscription the server would refuse is never made.
function useFollowedEvents(): ClientEventSource | undefined {
  const {events} = useShell()
  const mayGet = useCanCall(useJobsClient(), "jobs.get").allowed
  return mayGet ? events : undefined
}

function readChange(payload: unknown): JobChanged | undefined {
  const parsed = rpcEventPayloadSchemas[JOBS_CHANGED].safeParse(payload)
  return parsed.success ? parsed.data : undefined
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
