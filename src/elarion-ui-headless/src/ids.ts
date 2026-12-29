// What a typed text can be: a search provider asks the server for an exact id only when the text is one. And the time a trace
// is looked for in, since the lists of jobs and of runs have no index of the traces.

const ID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const TRACE_ID = /^(?!0{32}$)[0-9a-f]{32}$/i

/** Whether a text is an id as the framework's records have one: a UUID, such as `0190f3a2-0000-7000-8000-000000000001`. */
export function isId(text: string): boolean {
  return ID.test(text)
}

/** Whether a text is a trace id: 32 hexadecimal digits that are not all zero, as an error message and a span name it. */
export function isTraceId(text: string): boolean {
  return TRACE_ID.test(text)
}

const HOUR = 3_600_000
/** The longest time a filter by trace may name: 31 days (`JobsModule.MaxTraceDays`, `WorkflowsModule.MaxTraceDays`). */
const TRACE_TIME = 31 * 24 * HOUR

/** A time from an instant on and before another one; a part that is not set is open. */
export interface TimeRange {
  readonly from?: string | null
  readonly before?: string | null
}

/**
 * The time to look for a trace in, which a list that takes a trace id asks for: the time that is set, and for a part that is
 * open the longest one the lists take, 31 days, up to an hour from now.
 */
export function traceTime({from, before}: TimeRange = {}, now: number = Date.now()): { readonly from: string; readonly before: string } {
  const isSet = (part: string | null | undefined): part is string => typeof part === "string"
  const last = Math.min(isSet(from) ? Date.parse(from) + TRACE_TIME : Number.POSITIVE_INFINITY, now + HOUR)
  const end = isSet(before) ? before : new Date(last).toISOString()
  return {from: isSet(from) ? from : new Date(Date.parse(end) - TRACE_TIME).toISOString(), before: end}
}
