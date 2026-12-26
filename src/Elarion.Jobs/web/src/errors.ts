// What a failed call of the module's operations says. The module's own codes get the module's labels, so the refusal
// `jobs.application_wide` (a caller in a tenant, on a host whose tenants share one store, asks for a change that holds
// for the whole application) reads as what it is, not as a generic "forbidden".
import {classifyError, type ErrorView, type Labels} from "@swimmesberger/elarion-ui-headless"

const CODES: Readonly<Record<string, string>> = {
  "jobs.application_wide": "jobs.error.applicationWide",
  "jobs.not_found": "jobs.error.notFound",
  "jobs.dead_message_not_found": "jobs.error.deadMessageNotFound",
  "jobs.empty_filter": "jobs.error.emptyFilter",
  "jobs.malformed_cursor": "jobs.error.malformedCursor",
  "jobs.schedule_not_found": "jobs.error.scheduleNotFound",
  "jobs.invalid_request": "jobs.error.invalidRequest",
}

/** The text of a failed call: the module's label of its code, else Elarion's title of its kind. */
export function errorText(labels: Labels, error: unknown): string {
  const view: ErrorView = isErrorView(error) ? error : classifyError(error)
  const key = CODES[view.code]
  if (key !== undefined) return labels.t(key)
  return labels.t(`elarion.error.${view.kind}.title`)
}

function isErrorView(value: unknown): value is ErrorView {
  return typeof value === "object" && value !== null && "kind" in value && "fieldErrors" in value && "retryable" in value
}
