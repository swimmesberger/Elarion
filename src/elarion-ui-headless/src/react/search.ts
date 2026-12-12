// useListSearch: one filter of a list, set from what a person types, after a pause. A combobox over a list method
// uses it: the list asks again with the search text in the member the method declares for it (spec 0043, FR-002).
import {useEffect, useRef, useState} from "react"
import type {ListHandle} from "./list.js"

/** Options of {@link useListSearch}. */
export interface UseListSearchOptions {
  /** How long typing must pause before the list asks again, in milliseconds. Defaults to 250. */
  readonly delayMs?: number
}

/** The search text of a list and what its current page holds. */
export interface ListSearchHandle {
  /** What the person typed. */
  readonly text: string
  /** Sets the text; the list asks again once typing pauses. An empty text removes the filter. */
  setText(text: string): void
  /** Whether more rows match than the current page holds. */
  readonly hasMore: boolean
  /** The list has not answered for the current text yet. */
  readonly isSearching: boolean
}

/** Sets the params member `member` of `list` from typed text, debounced. */
export function useListSearch<Row>(list: ListHandle<Row>, member: string, options: UseListSearchOptions = {}): ListSearchHandle {
  const delay = options.delayMs ?? 250
  const applied = list.state.filters[member]
  const [text, setText] = useState(() => (typeof applied === "string" ? applied : ""))
  const setFilter = useRef(list.setFilter)
  setFilter.current = list.setFilter

  useEffect(() => {
    const value = text.trim() === "" ? undefined : text.trim()
    if (value === (typeof applied === "string" ? applied : undefined)) return
    const timer = setTimeout(() => setFilter.current(member, value), delay)
    return () => clearTimeout(timer)
  }, [text, member, delay, applied])

  const page = list.page
  const hasMore = page.total !== undefined ? page.total > page.rows.length : page.hasNext
  const pendingText = (text.trim() === "" ? undefined : text.trim()) !== (typeof applied === "string" ? applied : undefined)
  return {text, setText, hasMore, isSearching: pendingText || list.isFetching}
}
