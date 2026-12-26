// How an action a component runs for the page ended: by its promise, or by the outcome of a command's `submit`.
import {classifyError, isErrorView, type ErrorView} from "@swimmesberger/elarion-ui-headless"

/** Why the action did not happen; without an error when the person cancelled it, in a decision dialog for example. */
export interface Failure {
  readonly error: ErrorView | undefined
}

export function isPromise(value: unknown): value is PromiseLike<unknown> {
  return typeof value === "object" && value !== null && "then" in value && typeof value.then === "function"
}

export function failureOfRejection(reason: unknown): Failure {
  const error = classifyError(reason)
  return {error: error.kind === "cancelled" ? undefined : error}
}

// A command's `submit` resolves when it failed too (CommandOutcome). Its cancelled outcome is the status alone, which
// tells it from a result that has a status of its own.
export function failureOf(value: unknown): Failure | undefined {
  if (typeof value !== "object" || value === null || !("status" in value)) return undefined
  if (value.status === "failed" && "error" in value && isErrorView(value.error)) return {error: value.error}
  if (value.status === "cancelled" && Object.keys(value).length === 1) return {error: undefined}
  return undefined
}
