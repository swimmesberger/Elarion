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

/** A time, or the page's sign for none. */
export function timeText(labels: Labels, value: string | null | undefined): string {
  return value === null || value === undefined ? labels.t("jobs.none") : labels.formatDateTime(value)
}

/** A JSON value as indented text. */
export function formatJson(value: unknown): string {
  return JSON.stringify(value, null, 2)
}
