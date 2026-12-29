// Calendar dates as people type them and as a calendar lays them out. A date is a day, not an instant: it is held as
// ISO 8601 text (`2026-12-31`), the form a .NET DateOnly takes on the wire, and computed in UTC so no time zone moves
// it (spec 0045, FR-007 to FR-009).

/** The parts of a numeric date, in the order a locale writes them. */
export type DatePart = "day" | "month" | "year"

const SAMPLE = Date.UTC(2026, 11, 31)

/** The order in which `locale` writes a numeric date: `["day", "month", "year"]` for `de`. */
export function localDateOrder(locale: string): readonly DatePart[] {
  try {
    const parts = new Intl.DateTimeFormat(locale, {year: "numeric", month: "2-digit", day: "2-digit", timeZone: "UTC"})
      .formatToParts(SAMPLE)
      .map((part) => part.type)
      .filter((type): type is DatePart => type === "day" || type === "month" || type === "year")
    return parts.length === 3 ? parts : ["year", "month", "day"]
  } catch {
    return ["year", "month", "day"]
  }
}

/** Whether `text` is an ISO 8601 calendar date of a day that exists. */
export function isIsoDate(text: string): boolean {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(text)
  return match !== null && isoDate(Number(match[1]), Number(match[2]), Number(match[3])) === text
}

/** The ISO text of a day, or undefined when it does not exist (`2026-02-30`). */
export function isoDate(year: number, month: number, day: number): string | undefined {
  if (!Number.isInteger(year) || !Number.isInteger(month) || !Number.isInteger(day)) return undefined
  if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1) return undefined
  const date = new Date(Date.UTC(year, month - 1, day))
  date.setUTCFullYear(year)
  if (date.getUTCMonth() !== month - 1 || date.getUTCDate() !== day) return undefined
  return `${String(year).padStart(4, "0")}-${pad(month)}-${pad(day)}`
}

/**
 * The ISO date `text` names, or undefined when it names no day that exists. Read: an ISO date, and a date in
 * `locale`'s numeric order with any separator (`31.12.2026`, `12/31/2026`). A two-digit year is 20yy; a date without a
 * year takes the year of `today` (ISO text; the current day when omitted).
 */
export function parseLocalDate(text: string, locale: string, today?: string): string | undefined {
  const input = text.trim()
  if (input === "") return undefined
  if (/^\d{4}-\d{1,2}-\d{1,2}$/.test(input)) {
    const [year, month, day] = input.split("-").map(Number)
    return isoDate(year!, month!, day!)
  }
  const numbers = input.split(/[^\d]+/).filter((part) => part !== "")
  if (numbers.length < 2 || numbers.length > 3 || numbers.some((part) => part.length > 4)) return undefined
  const order = localDateOrder(locale).filter((part) => numbers.length === 3 || part !== "year")
  const values: Partial<Record<DatePart, number>> = {}
  order.forEach((part, index) => {
    values[part] = Number(numbers[index])
  })
  const yearText = numbers.length === 3 ? numbers[order.indexOf("year")]! : undefined
  let year = values.year ?? Number((today ?? todayIso()).slice(0, 4))
  if (yearText !== undefined && yearText.length <= 2) year = 2000 + Number(yearText)
  else if (yearText !== undefined && yearText.length === 3) return undefined
  return isoDate(year, values.month ?? 0, values.day ?? 0)
}

/** Today's date in the browser's time zone, as ISO text. */
export function todayIso(now: Date = new Date()): string {
  return `${String(now.getFullYear()).padStart(4, "0")}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`
}

// Regions whose week starts on Sunday or Saturday, for runtimes without Intl.Locale week info (CLDR).
const SUNDAY = new Set(["AG", "AS", "BD", "BR", "BS", "BT", "BW", "BZ", "CA", "CN", "CO", "DM", "DO", "ET", "GT", "GU", "HK", "HN", "ID", "IL", "IN", "JM", "JP", "KE", "KH", "KR", "LA", "MH", "MM", "MO", "MT", "MX", "MZ", "NI", "NP", "PA", "PE", "PH", "PK", "PR", "PT", "PY", "SA", "SG", "SV", "TH", "TT", "TW", "UM", "US", "VE", "VI", "WS", "YE", "ZA", "ZW"])
const SATURDAY = new Set(["AE", "AF", "BH", "DJ", "DZ", "EG", "IQ", "IR", "JO", "KW", "LY", "OM", "QA", "SD", "SY"])
// A language without a region takes the region it is most often written in.
const LIKELY_REGION: Readonly<Record<string, string>> = {en: "US", ja: "JP", ko: "KR", zh: "CN", he: "IL", pt: "BR", ar: "EG", hi: "IN", th: "TH"}

interface WeekInfoLocale {
  readonly region?: string
  readonly language: string
  getWeekInfo?(): { readonly firstDay: number }
  readonly weekInfo?: { readonly firstDay: number }
}

/** The first day of `locale`'s week, ISO-numbered: 1 is Monday, 7 is Sunday. */
export function weekStart(locale: string): number {
  try {
    const info = new Intl.Locale(locale) as unknown as WeekInfoLocale
    const firstDay = info.getWeekInfo?.().firstDay ?? info.weekInfo?.firstDay
    if (firstDay !== undefined) return firstDay
    const region = info.region ?? LIKELY_REGION[info.language]
    if (region !== undefined && SUNDAY.has(region)) return 7
    if (region !== undefined && SATURDAY.has(region)) return 6
    return 1
  } catch {
    return 1
  }
}

/** One day of a calendar month's grid. */
export interface CalendarDay {
  readonly date: string
  readonly day: number
  /** Whether the day belongs to the month shown, not to its neighbours. */
  readonly inMonth: boolean
  /** ISO weekday: 1 is Monday, 7 is Sunday. */
  readonly weekday: number
}

/**
 * The weeks of the month that holds `date` (ISO text): each week seven days, starting on `firstDay` (ISO-numbered),
 * with the neighbouring months' days filling the first and last week.
 */
export function calendarMonth(date: string, firstDay: number): readonly (readonly CalendarDay[])[] {
  const [year, month] = date.split("-").map(Number)
  const first = new Date(Date.UTC(year!, month! - 1, 1))
  first.setUTCFullYear(year!)
  const lead = (isoWeekday(first) - firstDay + 7) % 7
  const cursor = new Date(first.getTime() - lead * 86400000)
  const weeks: CalendarDay[][] = []
  do {
    const week: CalendarDay[] = []
    for (let index = 0; index < 7; index++) {
      week.push({
        date: isoOf(cursor),
        day: cursor.getUTCDate(),
        inMonth: cursor.getUTCMonth() === month! - 1,
        weekday: isoWeekday(cursor),
      })
      cursor.setUTCDate(cursor.getUTCDate() + 1)
    }
    weeks.push(week)
  } while (cursor.getUTCMonth() === month! - 1)
  return weeks
}

/** `date` (ISO text) moved by `days`. */
export function addDays(date: string, days: number): string {
  const moved = utc(date)
  moved.setUTCDate(moved.getUTCDate() + days)
  return isoOf(moved)
}

/** `date` (ISO text) moved by `months`; a day the target month lacks becomes its last day. */
export function addMonths(date: string, months: number): string {
  const [year, month, day] = date.split("-").map(Number)
  const index = year! * 12 + (month! - 1) + months
  const targetYear = Math.floor(index / 12)
  const targetMonth = index - targetYear * 12 + 1
  const last = daysInMonth(targetYear, targetMonth)
  return isoDate(targetYear, targetMonth, Math.min(day!, last))!
}

/** The ISO weekday of `date` (ISO text): 1 is Monday, 7 is Sunday. */
export function weekdayOf(date: string): number {
  return isoWeekday(utc(date))
}

/** The names of the weekdays in `locale`, starting on `firstDay`, in the given width. */
export function weekdayNames(locale: string, firstDay: number, width: "narrow" | "short" | "long" = "short"): readonly string[] {
  const format = new Intl.DateTimeFormat(locale, {weekday: width, timeZone: "UTC"})
  // 2024-01-01 was a Monday.
  return Array.from({length: 7}, (_, index) => format.format(Date.UTC(2024, 0, 1 + ((firstDay - 1 + index) % 7))))
}

/** The month and year of `date` (ISO text) as `locale` names them (`Dezember 2026`). */
export function monthTitle(date: string, locale: string): string {
  return new Intl.DateTimeFormat(locale, {month: "long", year: "numeric", timeZone: "UTC"}).format(utc(date))
}

function daysInMonth(year: number, month: number): number {
  return new Date(Date.UTC(year, month, 0)).getUTCDate()
}

function utc(date: string): Date {
  const [year, month, day] = date.split("-").map(Number)
  const value = new Date(Date.UTC(year!, month! - 1, day!))
  value.setUTCFullYear(year!)
  return value
}

function isoOf(date: Date): string {
  return `${String(date.getUTCFullYear()).padStart(4, "0")}-${pad(date.getUTCMonth() + 1)}-${pad(date.getUTCDate())}`
}

function isoWeekday(date: Date): number {
  return date.getUTCDay() === 0 ? 7 : date.getUTCDay()
}

function pad(value: number): string {
  return String(value).padStart(2, "0")
}

/**
 * A `datetime-local` value (`2026-03-02T14:00`, seconds optional) as an ISO instant, read as the wall time of
 * `timeZone`; `undefined` for an empty or unreadable value.
 */
export function wallTimeToInstant(value: string, timeZone?: string): string | undefined {
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2}))?$/.exec(value.trim())
  if (match === null) return undefined
  const [year, month, day, hour, minute, second] = match.slice(1).map((part) => Number(part ?? 0))
  if (timeZone === undefined) {
    const local = new Date(year, month - 1, day, hour, minute, second)
    return Number.isNaN(local.getTime()) ? undefined : local.toISOString()
  }
  // The wall time as if it were UTC, then moved by the zone's offset at that instant; once more for a time near a change
  // of the offset (daylight saving time).
  const asUtc = Date.UTC(year, month - 1, day, hour, minute, second)
  let instant = asUtc - offsetOf(asUtc, timeZone)
  instant = asUtc - offsetOf(instant, timeZone)
  return new Date(instant).toISOString()
}

// The offset of `timeZone` from UTC at an instant, in milliseconds.
function offsetOf(instant: number, timeZone: string): number {
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit",
    second: "2-digit",
  }).formatToParts(new Date(instant))
  const part = (type: string) => Number(parts.find((candidate) => candidate.type === type)?.value ?? 0)
  const wall = Date.UTC(part("year"), part("month") - 1, part("day"), part("hour"), part("minute"), part("second"))
  return wall - Math.floor(instant / 1000) * 1000
}

/**
 * An instant as a `datetime-local` value (`2026-03-02T14:00`), the wall time of `timeZone`: the opposite of
 * {@link wallTimeToInstant}. Seconds are written only where the instant has some.
 */
export function instantToWallTime(value: string | number | Date, timeZone?: string): string {
  const instant = Math.floor(new Date(value).getTime() / 1000) * 1000
  const offset = timeZone === undefined ? -new Date(instant).getTimezoneOffset() * 60_000 : offsetOf(instant, timeZone)
  return new Date(instant + offset).toISOString().slice(0, 19).replace(/:00$/, "")
}
