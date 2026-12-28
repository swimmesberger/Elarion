// Small texts the lists and the detail share.
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import type {JobRow} from "./types.js"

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

/** Whether the job waits because a busy service postponed it, not because it failed. */
export function isPostponed(job: JobRow): boolean {
  return job.postponement?.waits === true
}

/** A JSON value as indented text. */
export function formatJson(value: unknown): string {
  return JSON.stringify(value, null, 2)
}
