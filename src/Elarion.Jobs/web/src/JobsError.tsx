// What a failed call of the module's operations says. The module's own codes get the module's labels, so the refusal
// `jobs.application_wide` (a caller in a tenant, on a host whose tenants share one store, asks for a change that holds
// for the whole application) reads as what it is, not as a generic "forbidden", and so does `jobs.tenant_required` (a
// caller in no tenant who may not reach the jobs of all tenants).
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {DataTable, type DataTableProps, ErrorState, type ErrorStateProps} from "@swimmesberger/elarion-ui"

const CODES: Readonly<Record<string, string>> = {
  "jobs.application_wide": "jobs.error.applicationWide",
  "jobs.tenant_required": "jobs.error.tenantRequired",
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

/** Elarion's table; a person in no tenant who may not see those of all reads what to do instead of "not allowed". */
export function JobsTable<TRow>(props: DataTableProps<TRow>) {
  const {error, refetch} = props.list
  const refused = error !== undefined && error !== null && classifyError(error).code === "jobs.tenant_required"
  return refused ? <JobsError error={error} onRetry={refetch}/> : <DataTable {...props}/>
}
