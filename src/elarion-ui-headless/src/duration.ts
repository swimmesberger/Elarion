// Lengths of time as people type them, and as a request carries them. A duration is held in whole minutes; a member
// whose schema is a .NET TimeSpan carries it as TimeSpan text ("01:30:00", "1.02:00:00"), an integer member as the
// number of minutes. Which one a member is follows from its schema (spec 0045, FR-012).
import type {Labels} from "./labels.js"
import {memberSchema, type StandardSchemaLike} from "./schema.js"

/** Options of {@link parseDuration}. */
export interface DurationParseOptions {
  /** The locale whose decimal separator a decimal number may use beside the dot. */
  readonly locale?: string
  /** What a number without a unit counts: hours (the default) or minutes. */
  readonly bare?: "hours" | "minutes"
}

const NUMBER = String.raw`(\d+(?:[.,]\d+)?|[.,]\d+)`
const CLOCK = /^(-)?(\d+):([0-5]?\d)$/
const UNITS = new RegExp(String.raw`^(-)?(?:${NUMBER}\s*h)?\s*(?:${NUMBER}\s*m(?:in)?)?$`)
const BARE = new RegExp(String.raw`^(-)?${NUMBER}$`)

/**
 * The whole minutes `text` describes, or undefined when it describes no duration. Read: `h:mm` (`1:30`), hours and
 * minutes with units (`1h 30m`, `1.5h`, `90m`, `45 min`), and a bare number in the `bare` unit (`1.5`). A decimal
 * number takes a dot, or the locale's decimal separator when that is a comma. The result is rounded to whole
 * minutes, half away from zero. An empty text is no duration.
 */
export function parseDuration(text: string, options: DurationParseOptions = {}): number | undefined {
  const input = text.trim().toLowerCase().replace(/\s+/g, " ")
  if (input === "") return undefined
  const comma = decimalSeparator(options.locale) === ","
  const number = (raw: string | undefined): number | undefined => {
    if (raw === undefined) return 0
    if (raw.includes(",") && !comma) return undefined
    return Number(raw.replace(",", "."))
  }

  const clock = CLOCK.exec(input)
  if (clock !== null) return signed(clock[1], Number(clock[2]) * 60 + Number(clock[3]))

  const units = UNITS.exec(input)
  if (units !== null && (units[2] !== undefined || units[3] !== undefined)) {
    const hours = number(units[2])
    const minutes = number(units[3])
    if (hours === undefined || minutes === undefined) return undefined
    return signed(units[1], hours * 60 + minutes)
  }

  const bare = BARE.exec(input)
  if (bare !== null) {
    const value = number(bare[2])
    if (value === undefined) return undefined
    return signed(bare[1], options.bare === "minutes" ? value : value * 60)
  }
  return undefined
}

function signed(sign: string | undefined, minutes: number): number | undefined {
  if (!Number.isFinite(minutes)) return undefined
  const rounded = Math.round(minutes)
  // Math.round rounds half up; half away from zero only differs for negatives, which are rounded as their magnitude.
  return sign === "-" ? -rounded || 0 : rounded
}

/** `minutes` as `h:mm`: `90` is `1:30`, `-5` is `-0:05`. */
export function formatDuration(minutes: number): string {
  const sign = minutes < 0 ? "-" : ""
  const magnitude = Math.abs(Math.round(minutes))
  return `${sign}${Math.floor(magnitude / 60)}:${String(magnitude % 60).padStart(2, "0")}`
}

/** `minutes` as .NET TimeSpan text: `90` is `01:30:00`, a day or more `1.02:00:00`. */
export function toTimeSpan(minutes: number): string {
  const sign = minutes < 0 ? "-" : ""
  const magnitude = Math.abs(Math.round(minutes))
  const days = Math.floor(magnitude / 1440)
  const hours = Math.floor((magnitude % 1440) / 60)
  const rest = magnitude % 60
  const clock = `${String(hours).padStart(2, "0")}:${String(rest).padStart(2, "0")}:00`
  return days > 0 ? `${sign}${days}.${clock}` : `${sign}${clock}`
}

const TIMESPAN = /^(-)?(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?$/

/** The whole minutes of .NET TimeSpan text, or undefined when `text` is none; seconds are rounded. */
export function fromTimeSpan(text: string): number | undefined {
  const match = TIMESPAN.exec(text.trim())
  if (match === null) return undefined
  const seconds = Number(match[2] ?? 0) * 86400 + Number(match[3]) * 3600 + Number(match[4]) * 60 + Number(match[5])
  return signed(match[1], seconds / 60)
}

const PARTS = /^(?:(\d+)\s*d)?\s*(?:(\d+)\s*h)?\s*(?:(\d+)\s*m(?:in)?)?\s*(?:(\d+)\s*s(?:ec)?)?$/

/**
 * The .NET TimeSpan text (`[d.]hh:mm:ss`) of a duration to the second, as people type it: with units (`30s`, `1d 2h`), as
 * `h:mm` or `h:mm:ss`, or as TimeSpan text; undefined when `text` is no duration. {@link parseDuration} is for whole minutes.
 */
export function parseTimeSpan(text: string): string | undefined {
  const input = text.trim().toLowerCase()
  if (TIMESPAN.test(input) && Number(TIMESPAN.exec(input)![3]) < 24) return input.replace(/^(-?(?:\d+\.)?)(\d):/, "$10$2:")
  const clock = /^(\d+):([0-5]?\d)(?::([0-5]?\d))?$/.exec(input)
  if (clock !== null) return timeSpanOf(Number(clock[1]) * 3600 + Number(clock[2]) * 60 + Number(clock[3] ?? 0))
  const parts = input === "" ? null : PARTS.exec(input)
  if (parts === null) return undefined
  const [days, hours, minutes, seconds] = parts.slice(1).map((part) => Number(part ?? 0))
  return timeSpanOf(days! * 86400 + hours! * 3600 + minutes! * 60 + seconds!)
}

function timeSpanOf(seconds: number): string {
  const pad = (part: number) => String(part).padStart(2, "0")
  const days = Math.floor(seconds / 86400)
  const clock = `${pad(Math.floor((seconds % 86400) / 3600))}:${pad(Math.floor((seconds % 3600) / 60))}:${pad(seconds % 60)}`
  return days > 0 ? `${days}.${clock}` : clock
}

/** The seconds of .NET TimeSpan text, or undefined when `text` is none. */
export function timeSpanSeconds(text: string): number | undefined {
  const match = TIMESPAN.exec(text.trim())
  if (match === null) return undefined
  const seconds = Number(match[2] ?? 0) * 86400 + Number(match[3]) * 3600 + Number(match[4]) * 60 + Number(`${match[5]}.${match[6] ?? 0}`)
  return match[1] === "-" ? -seconds : seconds
}

const LENGTHS = [["day", 86400], ["hour", 3600], ["minute", 60], ["second", 1]] as const

/**
 * .NET TimeSpan text in the reader's language, its largest unit and the one below: "2 hr 30 min", or "2 hours 30 minutes" with
 * `unitDisplay` "long". Less than a second reads as none, and a text that is no TimeSpan stays as it is.
 */
export function formatTimeSpan(text: string, labels: Labels, unitDisplay: "short" | "long" = "short"): string {
  const seconds = timeSpanSeconds(text)
  if (seconds === undefined) return text
  let rest = Math.floor(Math.abs(seconds))
  const amounts = LENGTHS.map(([unit, length]) => {
    const amount = Math.floor(rest / length)
    rest %= length
    return {unit, amount}
  })
  const first = amounts.findIndex(({amount}) => amount !== 0)
  const shown = first < 0 ? amounts.slice(-1) : amounts.slice(first, first + 2).filter(({amount}) => amount !== 0)
  return shown.map(({unit, amount}) => labels.formatNumber(amount, {style: "unit", unit, unitDisplay})).join(" ")
}

/** How a member carries a duration: whole minutes, or .NET TimeSpan text. */
export type DurationKind = "minutes" | "timespan"

/**
 * How the member at `path` of a request schema carries a duration: TimeSpan text when its schema takes `"01:30:00"`
 * and refuses a number, whole minutes otherwise (an integer member, or no schema to ask).
 */
export function durationKind(schema: StandardSchemaLike | undefined, path: string): DurationKind {
  const member = memberSchema(schema, path)
  if (member === undefined) return "minutes"
  return member.safeParse("01:30:00").success && !member.safeParse(90).success ? "timespan" : "minutes"
}

/** The value a member of `kind` takes for `minutes`. */
export function durationValue(minutes: number, kind: DurationKind): number | string {
  return kind === "timespan" ? toTimeSpan(minutes) : minutes
}

/** The whole minutes of a member's value of either kind, or undefined when it holds none. */
export function durationMinutes(value: unknown): number | undefined {
  if (typeof value === "number" && Number.isFinite(value)) return Math.round(value)
  if (typeof value === "string") return fromTimeSpan(value)
  return undefined
}

/** The decimal separator of `locale`'s numbers. */
export function decimalSeparator(locale: string | undefined): string {
  try {
    return new Intl.NumberFormat(locale).formatToParts(1.5).find((part) => part.type === "decimal")?.value ?? "."
  } catch {
    return "."
  }
}
