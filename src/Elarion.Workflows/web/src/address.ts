// The filter of the runs in the page's address, so that a link to what somebody found can be sent, and the way back from a run
// leads to the same list. The names `trace`, `from` and `before` are those the related links of other modules' pages use; both
// times are of the runs' start. Pure functions.
import {instantToWallTime, traceTime, wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
import type {RunFilter} from "./types.js"

/** The states to choose from: a run's own, and the open runs whose last advance failed, which are running. */
export const CHOICES = ["Running", "InTrouble", "Stalled", "Failed", "Cancelled", "Succeeded"] as const
export type StateChoice = (typeof CHOICES)[number]

/** The filter as the address holds it; a part that is not set is not there. */
export interface RunsAddress {
  readonly workflow?: string
  readonly state?: StateChoice
  readonly key?: string
  readonly trace?: string
  /** An instant: the runs that started from then on. */
  readonly from?: string
  /** An instant: the runs that started before it. */
  readonly before?: string
  /** An instant: the runs that ended from then on. */
  readonly endedFrom?: string
  /** An instant: the runs that ended before it. */
  readonly endedBefore?: string
}

const TEXTS = ["workflow", "key", "trace"] as const
const TIMES = ["from", "before", "endedFrom", "endedBefore"] as const

/** What an address says, whatever a person typed into it: a part that cannot be one is left out. */
export function toAddress(search: Readonly<Record<string, unknown>>): RunsAddress {
  const address: Record<string, string> = {}
  for (const part of TEXTS) {
    const value = text(search[part])
    if (value !== undefined) address[part] = value
  }
  for (const part of TIMES) {
    const value = Date.parse(text(search[part]) ?? "")
    if (!Number.isNaN(value)) address[part] = new Date(value).toISOString()
  }
  const state = CHOICES.find((choice) => choice === search.state)
  return state === undefined ? address : {...address, state}
}

// The router reads `?key=42` as a number where a person typed it.
function text(value: unknown): string | undefined {
  if (typeof value !== "string" && typeof value !== "number" && typeof value !== "boolean") return undefined
  const trimmed = String(value).trim()
  return trimmed === "" ? undefined : trimmed
}

/**
 * The filter the operations take, or undefined for every run: the list and a change of many runs take the same one, so what
 * the operator sees is what the change acts on. A trace gets the time the address leaves open.
 */
export function toFilter({workflow, state, key, trace, from, before, endedFrom, endedBefore}: RunsAddress, now?: number): RunFilter | undefined {
  const started = trace === undefined ? {from, before} : traceTime({from, before}, now)
  const filter: RunFilter = {
    ...(workflow !== undefined && {workflow}),
    ...(state === "InTrouble" ? {inTrouble: true} : state !== undefined && {state}),
    ...(key !== undefined && {key}),
    ...(trace !== undefined && {traceId: trace.toLowerCase()}),
    ...(started.from !== undefined && {startedFrom: started.from}),
    ...(started.before !== undefined && {startedBefore: started.before}),
    ...(endedFrom !== undefined && {endedFrom}),
    ...(endedBefore !== undefined && {endedBefore}),
  }
  return Object.keys(filter).length === 0 ? undefined : filter
}

/** The path to the list of runs with a filter, relative to the module's routes, for a `ShellLink` with the module. */
export function pathTo(address: RunsAddress): string {
  const parts = Object.entries(address).filter((part): part is [string, string] => part[1] !== undefined)
  return parts.length === 0 ? "~/runs" : `~/runs?${new URLSearchParams(parts)}`
}

/** What the filter's form holds: text as typed, and times as `datetime-local` values in the page's time zone. */
export type RunsForm = { readonly [Part in keyof RunsAddress]-?: Part extends "state" ? StateChoice | "" : string }

export function toForm(address: RunsAddress, timeZone?: string): RunsForm {
  const time = (value: string | undefined) => value === undefined ? "" : instantToWallTime(value, timeZone)
  return {
    workflow: address.workflow ?? "", state: address.state ?? "", key: address.key ?? "", trace: address.trace ?? "",
    from: time(address.from), before: time(address.before), endedFrom: time(address.endedFrom), endedBefore: time(address.endedBefore),
  }
}

export function fromForm(form: RunsForm, timeZone?: string): RunsAddress {
  const times = Object.fromEntries(TIMES.map((part) => [part, wallTimeToInstant(form[part], timeZone)]))
  return toAddress({...form, ...times})
}
