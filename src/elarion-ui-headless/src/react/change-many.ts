// A change of every record of a filter, as the operations for many take it: they act on the filter of a list, look at a
// documented number of records per call, count without changing when asked to (`countOnly`), and answer where to go on. The
// person learns how many it is about before anything changes.
import {useRef, useState} from "react"
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import type {ElarionClient, MethodMap, MethodName, ParamsOf, ResultOf} from "../client.js"
import {classifyError, type ErrorView} from "../errors.js"
import {useCommand} from "./command.js"
import {useShell, type ConfirmRequest} from "./shell.js"

/** What an operation that changes every record of a filter answers, beside its counts by outcome. */
export interface ChangedMany {
  /** How many records the call looked at, or would look at. */
  readonly matched: number
  /** Whether more records match than one call looks at. */
  readonly more: boolean
  /** Where the next call goes on, when more match. */
  readonly next?: string | null
}

/** The methods of a client that change every record of a filter. */
export type ChangeManyMethod<M extends MethodMap<M>> = {
  [K in MethodName<M>]: ResultOf<M, K> extends ChangedMany ? K : never
}[MethodName<M>]

/** Options of {@link useChangeMany}. */
export interface UseChangeManyOptions {
  /**
   * What to ask before the change: `count` is how many records it looks at, as a text of the locale, and with `more` they are
   * only the first. `isOne` says that it is a single record, for which a text may need other words.
   */
  readonly question: (found: { readonly count: string; readonly isOne: boolean; readonly more: boolean }) => ConfirmRequest
}

/** A change of many records and what a page shows of it. */
export interface ChangeManyHandle<P, R> {
  /** Whether the caller may call the method. */
  readonly allowed: CallDecision
  /** Whether it counts, asks or changes now. */
  readonly isPending: boolean
  readonly isCounting: boolean
  /** Whether the last count found no record to change. */
  readonly foundNothing: boolean
  /** The answer of the last change. */
  readonly result: R | undefined
  readonly error: ErrorView | undefined
  /** Counts the records of the filter in `params`, asks, and changes them once the person said yes. */
  run(params: Omit<P, "after" | "countOnly">): Promise<void>
  /** Does the same with the records after those the last change looked at; undefined when there are none. */
  readonly goOn: (() => Promise<void>) | undefined
  /** Forgets the last change. */
  reset(): void
}

interface Done<P, R> {
  readonly params: Omit<P, "after" | "countOnly">
  readonly result: R
}

/** One operation that changes every record of a filter, such as `jobs.retryMany`. */
export function useChangeMany<M extends MethodMap<M>, K extends ChangeManyMethod<M>>(
  client: ElarionClient<M>,
  method: K,
  {question}: UseChangeManyOptions
): ChangeManyHandle<ParamsOf<M, K>, ResultOf<M, K>> {
  type P = ParamsOf<M, K>
  type R = ResultOf<M, K>
  const shell = useShell()
  const command = useCommand(client, method, {notifyErrors: false})
  const [step, setStep] = useState<"counting" | "changing" | undefined>(undefined)
  const [foundNothing, setFoundNothing] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const [done, setDone] = useState<Done<P, R> | undefined>(undefined)
  const busy = useRef(false)

  const reset = () => {
    setFoundNothing(false)
    setError(undefined)
    setDone(undefined)
  }

  async function change(params: Omit<P, "after" | "countOnly">, after: string | undefined) {
    const request = {...params, after}
    setStep("counting")
    const {matched, more} = await client.call(method, {...request, countOnly: true} as P) as ChangedMany
    if (matched === 0) {
      setFoundNothing(true)
      return
    }
    setStep("changing")
    if (!await shell.confirm(question({count: shell.labels.formatNumber(matched), isOne: matched === 1, more}))) return
    const outcome = await command.submit(request as P)
    if (outcome.status === "succeeded") setDone({params, result: outcome.result})
    else if (outcome.status === "failed") setError(outcome.error)
  }

  async function run(params: Omit<P, "after" | "countOnly">, after?: string) {
    if (busy.current) return
    busy.current = true
    reset()
    try {
      await change(params, after)
    } catch (failure) {
      setError(classifyError(failure))
    } finally {
      busy.current = false
      setStep(undefined)
    }
  }

  const {more, next} = (done?.result ?? {more: false}) as Partial<ChangedMany>
  return {
    allowed: command.allowed,
    isPending: step !== undefined,
    isCounting: step === "counting",
    foundNothing,
    result: done?.result,
    error,
    run: (params) => run(params),
    goOn: done !== undefined && more === true && typeof next === "string" ? () => run(done.params, next) : undefined,
    reset,
  }
}
