// The filter of `jobs.list`, as the page's form holds it and as the request carries it. The list, `jobs.retryMany` and
// `jobs.cancelMany` take the same filter, so what the operator sees is what a change to many jobs acts on. Pure
// functions: the form's text in, the request's filter out.
import {instantToWallTime, wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
import type {JobFilter, JobState} from "./types.js"

/** The states a job can be in, in the order of the module's enum. */
export const jobStates: readonly JobState[] = [
  "Waiting", "Running", "Succeeded", "Failed", "Interrupted", "Cancelled", "Superseded",
]

/** What the form holds: text as typed, a state or "", and times as `datetime-local` values (`2026-03-02T14:00`). */
export interface JobFilterForm {
  readonly name: string
  readonly queue: string
  readonly state: JobState | ""
  readonly key: string
  readonly trace: string
  readonly enqueuedFrom: string
  readonly enqueuedBefore: string
  readonly endedFrom: string
  readonly endedBefore: string
}

/** A form with nothing set. */
export const emptyFilterForm: JobFilterForm = {
  name: "", queue: "", state: "", key: "", trace: "", enqueuedFrom: "", enqueuedBefore: "", endedFrom: "", endedBefore: "",
}

const TIMES = ["enqueuedFrom", "enqueuedBefore", "endedFrom", "endedBefore"] as const

/**
 * The request's filter of a form: each part that is set, text trimmed, each time a UTC instant read as a wall time in
 * `timeZone` (the zone the page shows its times in; the browser's when undefined). `undefined` when nothing is set: a
 * list of every job, and no change to many jobs. A trace gets the time the form leaves open (`withTime`).
 */
export function toJobFilter(form: JobFilterForm, timeZone?: string, now: number = Date.now()): JobFilter | undefined {
  const filter: Record<string, string> = {}
  for (const part of ["name", "queue", "key"] as const) {
    const value = form[part].trim()
    if (value !== "") filter[part] = value
  }
  if (form.state !== "") filter.state = form.state
  for (const part of TIMES) {
    const instant = wallTimeToInstant(form[part], timeZone)
    if (instant !== undefined) filter[part] = instant
  }
  const trace = form.trace.trim()
  if (trace !== "") Object.assign(filter, withTime(trace, filter, now))
  return Object.keys(filter).length === 0 ? undefined : (filter as JobFilter)
}

const HOUR = 3_600_000
/** The longest time a filter by trace may name (`JobsModule.MaxTraceDays`). */
const TRACE_TIME = 31 * 24 * HOUR

/**
 * The filter of a trace, which names the time its jobs were enqueued in: the time that is set, and for a part that is open
 * the longest one, up to an hour from now.
 */
export function withTime(traceId: string, time: Pick<JobFilter, "enqueuedFrom" | "enqueuedBefore">, now: number = Date.now()): JobFilter {
  const {enqueuedFrom, enqueuedBefore} = time
  const last = Math.min(typeof enqueuedFrom === "string" ? Date.parse(enqueuedFrom) + TRACE_TIME : Number.POSITIVE_INFINITY, now + HOUR)
  const before = typeof enqueuedBefore === "string" ? enqueuedBefore : new Date(last).toISOString()
  const from = typeof enqueuedFrom === "string" ? enqueuedFrom : new Date(Date.parse(before) - TRACE_TIME).toISOString()
  return {traceId, enqueuedFrom: from, enqueuedBefore: before}
}

/** What the page's address may name, as the related links of other modules' pages do: a trace and its time. */
export interface JobsAddress {
  readonly trace?: string
  /** An instant. */
  readonly from?: string
  /** An instant. */
  readonly before?: string
}

/** What an address says, whatever a person typed into it: a part that cannot be one is left out. */
export function toAddress(search: Readonly<Record<string, unknown>>): JobsAddress {
  const address: { trace?: string; from?: string; before?: string } = {}
  // The router reads a text of digits alone as a number.
  if (typeof search.trace === "string" || typeof search.trace === "number") address.trace = String(search.trace)
  for (const part of ["from", "before"] as const) {
    const value = Date.parse(String(search[part] ?? ""))
    if (!Number.isNaN(value)) address[part] = new Date(value).toISOString()
  }
  return address
}

/** The form an address opens the page with. */
export function toForm({trace, from, before}: JobsAddress, timeZone?: string): JobFilterForm {
  const time = (value: string | undefined) => value === undefined ? "" : instantToWallTime(value, timeZone)
  return {...emptyFilterForm, trace: trace ?? "", enqueuedFrom: time(from), enqueuedBefore: time(before)}
}

/** Whether a filter names no part: the operations refuse a change to many jobs by it. */
export function isEmptyFilter(filter: JobFilter | null | undefined): boolean {
  return filter === undefined || filter === null || Object.values(filter).every((value) => value === undefined || value === null)
}
