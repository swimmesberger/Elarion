// What a typed text can be: a search provider asks the server for an exact id only when the text is one.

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
