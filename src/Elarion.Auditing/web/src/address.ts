// The filter in the page's address, so that a link to a finding can be sent (FR-032). The names are those the related links
// of other modules' pages use: `?resource=invoices&id=7`, `?trace=…`. Pure functions.
import {addDays, instantToWallTime, wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
import type {Outcome, TrailFilter} from "./types.js"

export const OUTCOMES: readonly Outcome[] = ["Succeeded", "Failed", "Denied"]

/** The filter as the address holds it; a part that is not set is not there. */
export interface TrailAddress {
  readonly resource?: string
  readonly id?: string
  readonly user?: string
  readonly action?: string
  readonly outcome?: Outcome
  readonly trace?: string
  /** An instant. */
  readonly from?: string
  /** An instant. */
  readonly before?: string
  /** Whether the entries that reading the trail made are shown too. */
  readonly reads?: true
}

const TEXTS = ["resource", "id", "user", "action", "trace"] as const

/** What an address says, whatever a person typed into it: a part that cannot be one is left out. */
export function toAddress(search: Readonly<Record<string, unknown>>): TrailAddress {
  const address: Record<string, unknown> = {}
  for (const part of TEXTS) {
    const value = text(search[part])
    if (value !== undefined) address[part] = value
  }
  for (const part of ["from", "before"] as const) {
    const value = Date.parse(text(search[part]) ?? "")
    if (!Number.isNaN(value)) address[part] = new Date(value).toISOString()
  }
  const outcome = OUTCOMES.find((candidate) => candidate === search.outcome)
  if (outcome !== undefined) address.outcome = outcome
  if (search.reads === true || search.reads === "true") address.reads = true
  return address
}

// The router reads `?id=42` as a number where a person typed it.
function text(value: unknown): string | undefined {
  if (typeof value !== "string" && typeof value !== "number" && typeof value !== "boolean") return undefined
  const trimmed = String(value).trim()
  return trimmed === "" ? undefined : trimmed
}

/** The filter the operations take; undefined for the last thirty days of everything. */
export function toFilter({resource, id, user, action, outcome, trace, from, before, reads}: TrailAddress): TrailFilter | undefined {
  const filter: TrailFilter = {
    ...(resource !== undefined && {resource}),
    ...(id !== undefined && {resourceId: id}),
    ...(user !== undefined && {userId: user}),
    ...(action !== undefined && {action}),
    ...(outcome !== undefined && {outcome}),
    ...(trace !== undefined && {traceId: trace}),
    ...(from !== undefined && {from}),
    ...(before !== undefined && {before}),
    ...(reads === true && {includeReads: true}),
  }
  return Object.keys(filter).length === 0 ? undefined : filter
}

/** The path to the page with a filter, relative to the module's routes, for a `ShellLink` with the module. */
export function pathTo(address: TrailAddress): string {
  return `~/?${new URLSearchParams(Object.entries(address).map(([name, value]) => [name, String(value)]))}`
}

/** What the filter's form holds: text as typed, and times as `datetime-local` values in the page's time zone. */
export interface TrailForm {
  readonly resource: string
  readonly id: string
  readonly user: string
  readonly action: string
  readonly outcome: Outcome | ""
  readonly trace: string
  readonly from: string
  readonly before: string
  readonly reads: boolean
}

export function toForm(address: TrailAddress, timeZone?: string): TrailForm {
  const time = (value: string | undefined) => value === undefined ? "" : instantToWallTime(value, timeZone)
  return {
    resource: address.resource ?? "", id: address.id ?? "", user: address.user ?? "", action: address.action ?? "",
    outcome: address.outcome ?? "", trace: address.trace ?? "", from: time(address.from), before: time(address.before),
    reads: address.reads === true,
  }
}

export function fromForm(form: TrailForm, timeZone?: string): TrailAddress {
  return toAddress({...form, from: wallTimeToInstant(form.from, timeZone), before: wallTimeToInstant(form.before, timeZone)})
}

export const PRESETS = ["hour", "today", "yesterday", "month"] as const
export type Preset = (typeof PRESETS)[number]

/** The time of a preset at `now`, as instants, so that a link that is sent still shows the same time tomorrow. */
export function timeOf(preset: Preset, now: number, timeZone?: string): Pick<TrailAddress, "from" | "before"> {
  const today = instantToWallTime(now, timeZone).slice(0, 10)
  const midnight = (day: string) => wallTimeToInstant(`${day}T00:00`, timeZone)
  switch (preset) {
    case "hour": return {from: new Date(now - 3_600_000).toISOString()}
    case "today": return {from: midnight(today)}
    case "yesterday": return {from: midnight(addDays(today, -1)), before: midnight(today)}
    case "month": return {from: new Date(now - 30 * 86_400_000).toISOString()}
  }
}
