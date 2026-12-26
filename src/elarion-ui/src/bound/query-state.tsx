// What a query loaded, or that it loads, or why it failed (spec 0115).
import type {ReactNode} from "react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {Skeleton} from "../primitives/display.js"
import {ErrorState} from "./states.js"

/** The props of {@link QueryState}. */
export interface QueryStateProps<T> {
  /** What `useQuery` returns, or anything of its shape. */
  readonly query: { readonly data: T | undefined; readonly error: unknown; readonly refetch: () => unknown }
  /** What shows while nothing is there yet; a grey block when omitted. */
  readonly loading?: ReactNode
  /** What to say for an error instead of the text for its kind: a label key or a text, undefined to keep that text. */
  readonly message?: (error: unknown) => string | undefined
  readonly children: (data: T) => ReactNode
}

/** The states of a query. Data stays while a later query fails, with the error above it. */
export function QueryState<T>({query: {data, error, refetch}, loading, message, children}: QueryStateProps<T>) {
  const labels = useLabels()
  const failed = error !== undefined && error !== null
  const state = <ErrorState error={error} compact={data !== undefined} message={failed ? message?.(error) : undefined} onRetry={() => void refetch()}/>
  if (data !== undefined) return <>{state}{children(data)}</>
  if (failed) return state
  return (
    <div data-slot="query-loading">
      <span role="status" className="sr-only">{labels.t("elarion.list.loading")}</span>
      {loading ?? <Skeleton className="h-40 w-full"/>}
    </div>
  )
}
