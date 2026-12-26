// What a failed call of the module's operations says. The module's own codes get the module's labels, so the refusal
// `jobs.application_wide` (a caller in a tenant, on a host whose tenants share one store, asks for a change that holds
// for the whole application) reads as what it is, not as a generic "forbidden".
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {ErrorState, type ErrorStateProps} from "@swimmesberger/elarion-ui"

const CODES: Readonly<Record<string, string>> = {
  "jobs.application_wide": "jobs.error.applicationWide",
  "jobs.not_found": "jobs.error.notFound",
  "jobs.dead_message_not_found": "jobs.error.deadMessageNotFound",
  "jobs.empty_filter": "jobs.error.emptyFilter",
  "jobs.malformed_cursor": "jobs.error.malformedCursor",
  "jobs.schedule_not_found": "jobs.error.scheduleNotFound",
  "jobs.invalid_request": "jobs.error.invalidRequest",
}

/** The module's text for an error of its own; undefined for any other. */
export function jobsErrorText(error: unknown): string | undefined {
  return CODES[classifyError(error).code]
}

/** Elarion's error state with the module's text for the module's codes. */
export function JobsError({error, ...props}: Omit<ErrorStateProps, "message">) {
  return <ErrorState error={error} message={error === undefined ? undefined : jobsErrorText(error)} {...props}/>
}
