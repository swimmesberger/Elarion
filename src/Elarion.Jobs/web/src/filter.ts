// The filter of `jobs.list`, as the page's form holds it and as the request carries it. The list, `jobs.retryMany` and
// `jobs.cancelMany` take the same filter, so what the operator sees is what a change to many jobs acts on. Pure
// functions: the form's text in, the request's filter out.
import {wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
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
  readonly enqueuedFrom: string
  readonly enqueuedBefore: string
  readonly endedFrom: string
  readonly endedBefore: string
}

/** A form with nothing set. */
export const emptyFilterForm: JobFilterForm = {
  name: "", queue: "", state: "", key: "", enqueuedFrom: "", enqueuedBefore: "", endedFrom: "", endedBefore: "",
}

const TIMES = ["enqueuedFrom", "enqueuedBefore", "endedFrom", "endedBefore"] as const

/**
 * The request's filter of a form: each part that is set, text trimmed, each time a UTC instant read as a wall time in
 * `timeZone` (the zone the page shows its times in; the browser's when undefined). `undefined` when nothing is set: a
 * list of every job, and no change to many jobs.
 */
export function toJobFilter(form: JobFilterForm, timeZone?: string): JobFilter | undefined {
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
  return Object.keys(filter).length === 0 ? undefined : (filter as JobFilter)
}

/** Whether a filter names no part: the operations refuse a change to many jobs by it. */
export function isEmptyFilter(filter: JobFilter | null | undefined): boolean {
  return filter === undefined || filter === null || Object.values(filter).every((value) => value === undefined || value === null)
}
