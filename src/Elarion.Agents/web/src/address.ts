// The filter of the tasks in the page's address, so that a link to what somebody found can be sent. Pure functions.
import {instantToWallTime, isId, wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
import type {TaskFilter} from "./types.js"

export const STATES = ["Waiting", "Running", "Completed", "Failed", "Interrupted", "Expired", "Cancelled"] as const
export const EFFECTS = ["Changed", "ChangedNothing", "EndedBadly"] as const

/** The filter as the address holds it; a part that is not set is not there. */
export interface TasksAddress {
  /** The id of the agent's service account. */
  readonly agent?: string
  readonly state?: (typeof STATES)[number]
  readonly effect?: (typeof EFFECTS)[number]
  readonly key?: string
  /** An instant: the tasks given from then on. */
  readonly from?: string
  /** An instant: the tasks given before it. */
  readonly before?: string
}

const TIMES = ["from", "before"] as const

/** What an address says, whatever a person typed into it: a part that cannot be one is left out. */
export function toAddress(search: Readonly<Record<string, unknown>>): TasksAddress {
  const agent = text(search.agent)
  const key = text(search.key)
  const state = STATES.find((one) => one === search.state)
  const effect = EFFECTS.find((one) => one === search.effect)
  const times: Record<string, string> = {}
  for (const part of TIMES) {
    const value = Date.parse(text(search[part]) ?? "")
    if (!Number.isNaN(value)) times[part] = new Date(value).toISOString()
  }
  return {
    ...(agent !== undefined && isId(agent) && {agent}),
    ...(state !== undefined && {state}),
    ...(effect !== undefined && {effect}),
    ...(key !== undefined && {key}),
    ...times,
  }
}

// The router reads `?key=42` as a number where a person typed it.
function text(value: unknown): string | undefined {
  if (typeof value !== "string" && typeof value !== "number" && typeof value !== "boolean") return undefined
  const trimmed = String(value).trim()
  return trimmed === "" ? undefined : trimmed
}

/** The filter the operation takes. */
export function toFilter({agent, state, effect, key, from, before}: TasksAddress): TaskFilter {
  return {
    ...(agent !== undefined && {serviceAccountId: agent}),
    ...(state !== undefined && {state}),
    ...(effect !== undefined && {effect}),
    ...(key !== undefined && {key}),
    ...(from !== undefined && {givenFrom: from}),
    ...(before !== undefined && {givenBefore: before}),
  }
}

/** What the filter's form holds: times as `datetime-local` values in the page's time zone. */
export type TasksForm = { readonly [Part in keyof TasksAddress]-?: string }

export function toForm({agent, state, effect, key, from, before}: TasksAddress, timeZone?: string): TasksForm {
  const time = (value: string | undefined) => value === undefined ? "" : instantToWallTime(value, timeZone)
  return {agent: agent ?? "", state: state ?? "", effect: effect ?? "", key: key ?? "", from: time(from), before: time(before)}
}

export function fromForm(form: TasksForm, timeZone?: string): TasksAddress {
  return toAddress({...form, from: wallTimeToInstant(form.from, timeZone), before: wallTimeToInstant(form.before, timeZone)})
}
