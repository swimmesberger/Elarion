// useList: a list over one list method on TanStack Query. The query key is `[method, params]`, the convention of the
// generated `invalidationKeys`, so a successful command makes every page of the lists it touches stale.
import {useCallback, useEffect, useMemo, useRef, useState} from "react"
import {keepPreviousData, useQuery, useQueryClient} from "@tanstack/react-query"
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import type {ElarionClient, MethodMap, MethodName, ResultOf} from "../client.js"
import {classifyError, type ErrorView} from "../errors.js"
import {clientEventSource, decideCall, type ClientEvents} from "../gating.js"
import {
  applyPreset,
  createListConfig,
  goToPage,
  initialListState,
  listParams,
  nextPage,
  pageSizeOptions,
  previousPage,
  readPage,
  setFilter,
  setPageSize,
  sortDirectionOf,
  sortKeyInfo,
  toggleSort,
  type ListConfig,
  type ListConfigOptions,
  type ListState,
  type PageView,
  type SortTerm,
} from "../list.js"
import {useShell} from "./shell.js"

/** Options of {@link useList}. */
export interface UseListOptions<Row, Result> extends ListConfigOptions {
  /** The state to start with: a page, a size, a sort, a preset, filters. */
  readonly initial?: Partial<ListState>
  /** The rows of a result that is not a page envelope (`(result) => result.clients`). */
  readonly rows?: (result: Result) => readonly Row[]
  /** A row's stable key, for selection and rendering; `row.id` when omitted. */
  readonly rowKey?: (row: Row) => string
  /** Client-event topics after which the list queries again. */
  readonly requeryOn?: readonly string[]
  /** The source of those events; the shell's when omitted. */
  readonly events?: ClientEvents
  /**
   * False reads a page only when the person does something: not when the window gets the focus again, nor after the network
   * was gone. For a list whose reads leave a trace, such as an audit trail's.
   */
  readonly requeryOnFocus?: boolean
  /** False holds the query. */
  readonly enabled?: boolean
}

/** A list's state, its current page and what a page can do with it. */
export interface ListHandle<Row> {
  readonly method: string
  readonly config: ListConfig
  readonly state: ListState
  /** The params the current page was asked with. */
  readonly params: Readonly<Record<string, unknown>>
  readonly page: PageView<Row>
  /** No page has arrived yet. */
  readonly isPending: boolean
  /** A query is running (the first or a later one). */
  readonly isFetching: boolean
  readonly error: ErrorView | undefined
  refetch(): void
  rowKey(row: Row): string
  /** Whether `key` is one of the method's sort keys. */
  isSortable(key: string): boolean
  sortDirection(key: string): SortTerm["direction"] | undefined
  toggleSort(key: string, additive?: boolean): void
  goToPage(page: number): void
  next(): void
  previous(): void
  setSize(size: number): void
  readonly sizeOptions: readonly number[]
  /** The names of the method's presets. */
  readonly presets: readonly string[]
  applyPreset(name: string | undefined): void
  setFilter(name: string, value: unknown): void
  readonly selection: ReadonlySet<string>
  toggleSelected(key: string): void
  /** Selects every row of the page, or none. */
  setAllSelected(selected: boolean): void
  /** Whether the caller may call `method` (an action's method), from its requirements. */
  canCall(method: string, params?: unknown): CallDecision
}

/** A list over `method`: server paging, sort keys and limits, presets, selection, and a query again on events. */
export function useList<M extends MethodMap<M>, K extends MethodName<M>, Row = DefaultRow<ResultOf<M, K>>>(
  client: ElarionClient<M>,
  method: K,
  options: UseListOptions<Row, ResultOf<M, K>> = {}
): ListHandle<Row> {
  const shell = useShell()
  const queryClient = useQueryClient()
  const {paging, defaultSize, params: baseParams} = options
  const baseKey = JSON.stringify(baseParams ?? {})
  // The params are compared by value (baseKey), so an inline object does not restart the list.
  const config = useMemo(() => createListConfig(client, method, {paging, defaultSize, params: baseParams}), [client, method, paging, defaultSize, baseKey])
  const [state, setState] = useState(() => initialListState(config, options.initial))
  const [selection, setSelection] = useState<ReadonlySet<string>>(() => new Set())
  const params = useMemo(() => listParams(config, state), [config, state])

  const query = useQuery({
    queryKey: [method, params],
    queryFn: ({signal}) => client.call(method, params as never, {signal}),
    placeholderData: keepPreviousData,
    enabled: options.enabled ?? true,
    ...(options.requeryOnFocus === false ? {refetchOnWindowFocus: false, refetchOnReconnect: false} : {}),
  })

  const select = options.rows
  const page = useMemo(
    () => readPage<Row>(config, state, query.data, select as ((result: never) => readonly Row[]) | undefined),
    [config, state, query.data, select]
  )

  const events = options.events === undefined ? shell.events : clientEventSource(options.events)
  const topics = (options.requeryOn ?? []).join("\n")
  useEffect(() => {
    if (events === undefined || topics === "") return
    const requery = () => void queryClient.invalidateQueries({queryKey: [method]})
    const unsubscribes = topics.split("\n").map((topic) => events.subscribe(topic, requery))
    // After a reconnect the list may have missed events.
    const connected = events.onConnected?.(requery)
    return () => {
      for (const unsubscribe of unsubscribes) unsubscribe()
      connected?.()
    }
  }, [events, topics, queryClient, method])

  const rowKeyOption = options.rowKey
  const rowKey = useCallback(
    (row: Row) => (rowKeyOption !== undefined ? rowKeyOption(row) : String((row as { id?: unknown }).id)),
    [rowKeyOption]
  )

  // A changed page, sort or filter drops a selection the person can no longer see.
  useEffect(() => setSelection((current) => (current.size === 0 ? current : new Set())), [params])

  const caps = shell.capabilities
  return {
    method,
    config,
    state,
    params,
    page,
    isPending: query.isPending,
    isFetching: query.isFetching,
    error: query.error === null ? undefined : classifyError(query.error),
    refetch: () => void query.refetch(),
    rowKey,
    isSortable: (key) => sortKeyInfo(config, key) !== undefined,
    sortDirection: (key) => sortDirectionOf(config, state, key),
    toggleSort: (key, additive) => setState((current) => toggleSort(config, current, key, additive)),
    goToPage: (target) => setState((current) => goToPage(current, target)),
    next: () => setState((current) => nextPage(config, current, page)),
    previous: () => setState((current) => previousPage(config, current, page)),
    setSize: (size) => setState((current) => setPageSize(config, current, size)),
    sizeOptions: pageSizeOptions(config, state),
    presets: Object.keys(config.presets),
    applyPreset: (name) => setState((current) => applyPreset(config, current, name)),
    setFilter: (name, value) => setState((current) => setFilter(current, name, value)),
    selection,
    toggleSelected: (key) =>
      setSelection((current) => {
        const next = new Set(current)
        if (!next.delete(key)) next.add(key)
        return next
      }),
    setAllSelected: (selected) => setSelection(selected ? new Set(page.rows.map(rowKey)) : new Set()),
    canCall: (actionMethod, actionParams) => decideCall(client, actionMethod as MethodName<M>, caps, actionParams),
  }
}

// The row type of a page envelope (`items`), or unknown for any other result.
type DefaultRow<R> = R extends { readonly items: readonly (infer T)[] } ? T : unknown

/**
 * Keeps the filter `name` of a list at `value`, which the page has from its address: when the address changes, by a link or by
 * the browser's back button, the list starts again at its first page. Give the list the same value as its `initial` filter, so
 * that its first read has it already. The value is compared by its content; what it names has to be JSON.
 */
export function useListFilter<Row>(list: ListHandle<Row>, name: string, value: unknown): void {
  const setFilter = useRef(list.setFilter)
  setFilter.current = list.setFilter
  const asked = JSON.stringify(value) as string | undefined
  const shown = useRef(asked)
  useEffect(() => {
    if (shown.current === asked) return
    shown.current = asked
    setFilter.current(name, asked === undefined ? undefined : JSON.parse(asked))
  }, [name, asked])
}
