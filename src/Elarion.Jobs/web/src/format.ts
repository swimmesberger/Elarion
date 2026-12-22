// Small texts the lists and the detail share.
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import type {JobRow} from "./client.js"

/** A text cut at `max` characters, with an ellipsis. */
export function shorten(text: string, max = 80): string {
  const single = text.replace(/\s+/g, " ").trim()
  return single.length <= max ? single : `${single.slice(0, max - 1)}…`
}

/** A job's latest progress as one line: "40 % · page 4 of 10", or undefined when it reported none. */
export function progressText(labels: Labels, progress: JobRow["progress"]): string | undefined {
  if (progress === null || progress === undefined) return undefined
  const parts: string[] = []
  if (progress.percent !== null && progress.percent !== undefined) parts.push(labels.t("jobs.progress.percent", {percent: progress.percent}))
  if (progress.text !== null && progress.text !== undefined && progress.text !== "") parts.push(progress.text)
  return parts.length === 0 ? undefined : parts.join(" · ")
}

const UNITS = ["day", "hour", "minute", "second"] as const

/**
 * A length of time as the operations write it (`d.hh:mm:ss`), in the reader's language with its two largest units:
 * "2 hrs 30 mins". Less than a second reads as none.
 */
export function durationText(labels: Labels, value: string): string {
  const match = /^-?(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})/.exec(value)
  if (match === null) return value
  const amounts = UNITS.map((unit, index) => ({unit, amount: Number(match[index + 1] ?? 0)}))
  const first = amounts.findIndex(({amount}) => amount !== 0)
  const shown = first < 0 ? amounts.slice(-1) : amounts.slice(first, first + 2).filter(({amount}) => amount !== 0)
  return shown.map(({unit, amount}) => labels.formatNumber(amount, {style: "unit", unit, unitDisplay: "short"})).join(" ")
}

/** Whether the job waits because a busy service postponed it, not because it failed. */
export function isPostponed(job: JobRow): boolean {
  return job.postponement?.waits === true
}

/** A time, or the page's sign for none. */
export function timeText(labels: Labels, value: string | null | undefined): string {
  return value === null || value === undefined ? labels.t("jobs.none") : labels.formatDateTime(value)
}

/** A JSON value as indented text. */
export function formatJson(value: unknown): string {
  return JSON.stringify(value, null, 2)
}
