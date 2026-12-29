// The state of a list over one list method: which page, how many rows, which sort, which preset, which filters,
// and the params that state sends. Everything here is a pure function of the state and the method's exports
// (rpcSortKeys, rpcMaxSortLevels, rpcPresets, rpcLimits), so the React hook only stores the state and runs the
// query. Wire names follow the request contracts: an offset list sends `page` (1-based), `size` and `sort`
// (IOffsetPageRequest), a keyset list `after`, `before` and `size` (IKeysetPageRequest).
import type {ElarionClient, MethodMap, MethodName, SortKeyInfo} from "./client.js"

/** How a list method pages: by page number (`OffsetPage<T>`), by cursor (`Page<T>`), or not at all. */
export type PagingMode = "offset" | "keyset" | "none"

/** One term of a sort: a key the method allows and its direction. */
export interface SortTerm {
  readonly key: string
  readonly direction: "ascending" | "descending"
}

/** What a list asks for. */
export interface ListState {
  /** The 1-based page of an offset list. */
  readonly page: number
  readonly size: number
  /** The cursor a keyset list pages forward from (an `endCursor`). */
  readonly after: string | undefined
  /** The cursor a keyset list pages backward from (a `startCursor`). */
  readonly before: string | undefined
  /** The sort the person chose; empty for the method's default. */
  readonly sort: readonly SortTerm[]
  /** The name of the applied preset, from the method's `rpcPresets`. */
  readonly preset: string | undefined
  /** Params members the page sets (a search text, a status filter). */
  readonly filters: Readonly<Record<string, unknown>>
}

/** What a list knows about its method, read once from the client's exports. */
export interface ListConfig {
  readonly method: string
  readonly paging: PagingMode
  readonly sortKeys: readonly SortKeyInfo[]
  readonly maxSortLevels: number
  readonly presets: Readonly<Record<string, Readonly<Record<string, unknown>>>>
  readonly minSize: number
  readonly maxSize: number | undefined
  readonly defaultSize: number
  /** Params every request of this list carries, under the preset, filters and paging. */
  readonly params: Readonly<Record<string, unknown>>
}

/** Options of {@link createListConfig}. */
export interface ListConfigOptions {
  /** How the method pages. Defaults to `"offset"`. */
  readonly paging?: PagingMode
  /** The page size to start with; clamped to the method's limits. Defaults to 20. */
  readonly defaultSize?: number
  /** Params every request carries. */
  readonly params?: Readonly<Record<string, unknown>>
}

/** Reads a list method's sort keys, sort level cap, presets and page size limits from the client. */
export function createListConfig<M extends MethodMap<M>>(
  client: ElarionClient<M>,
  method: MethodName<M>,
  options: ListConfigOptions = {}
): ListConfig {
  const paging = options.paging ?? "offset"
  const sizeLimits = readSizeLimits(client.limits?.[method])
  const minSize = Math.max(1, sizeLimits.minimum ?? 1)
  const maxSize = sizeLimits.maximum
  return {
    method,
    paging,
    sortKeys: client.sortKeys?.[method] ?? [],
    maxSortLevels: Math.max(1, client.maxSortLevels?.[method] ?? 1),
    presets: (client.presets?.[method] ?? {}) as Readonly<Record<string, Readonly<Record<string, unknown>>>>,
    minSize,
    maxSize,
    defaultSize: clamp(options.defaultSize ?? 20, minSize, maxSize),
    params: options.params ?? {},
  }
}

function readSizeLimits(limits: unknown): { minimum?: number; maximum?: number } {
  if (typeof limits !== "object" || limits === null) return {}
  const size = (limits as { size?: unknown }).size
  if (typeof size !== "object" || size === null) return {}
  const {minimum, maximum} = size as { minimum?: unknown; maximum?: unknown }
  return {
    minimum: typeof minimum === "number" ? minimum : undefined,
    maximum: typeof maximum === "number" ? maximum : undefined,
  }
}

function clamp(value: number, min: number, max: number | undefined): number {
  const floored = Math.max(min, Math.floor(value))
  return max === undefined ? floored : Math.min(max, floored)
}

/** The first state of a list: page 1, the default size, the method's default sort, no preset, no filters. */
export function initialListState(config: ListConfig, initial: Partial<ListState> = {}): ListState {
  return {
    page: initial.page ?? 1,
    size: clamp(initial.size ?? config.defaultSize, config.minSize, config.maxSize),
    after: initial.after,
    before: initial.before,
    sort: initial.sort ?? [],
    preset: initial.preset !== undefined && hasOwn(config.presets, initial.preset) ? initial.preset : undefined,
    filters: initial.filters ?? {},
  }
}

/**
 * The params the state sends: the list's own params, then the preset's (the exact request the server counts
 * with), then the filters, then paging and the chosen sort. A preset's own sort and size stay unless the person
 * changed them.
 */
export function listParams(config: ListConfig, state: ListState): Record<string, unknown> {
  const preset = state.preset === undefined ? {} : config.presets[state.preset] ?? {}
  const params: Record<string, unknown> = {...config.params, ...preset, ...withoutUndefined(state.filters)}
  if (config.paging === "none") return params
  params.size = state.size
  if (state.sort.length > 0) params.sort = formatSort(state.sort)
  if (config.paging === "offset") {
    params.page = state.page
  } else {
    if (state.after !== undefined) params.after = state.after
    if (state.before !== undefined) params.before = state.before
  }
  return params
}

/** A sort as the request carries it: every term with an explicit direction, `+key` or `-key`, comma-separated. */
export function formatSort(sort: readonly SortTerm[]): string {
  return sort.map((term) => `${term.direction === "ascending" ? "+" : "-"}${term.key}`).join(",")
}

/** The key's declared sort, or undefined when the method does not allow it. */
export function sortKeyInfo(config: ListConfig, key: string): SortKeyInfo | undefined {
  return config.sortKeys.find((info) => info.key.toLowerCase() === key.toLowerCase())
}

/** The direction a key sorts in now: from the chosen sort, else the method's default key, else none. */
export function sortDirectionOf(config: ListConfig, state: ListState, key: string): SortTerm["direction"] | undefined {
  const chosen = state.sort.find((term) => term.key.toLowerCase() === key.toLowerCase())
  if (chosen !== undefined) return chosen.direction
  if (state.sort.length > 0) return undefined
  const fallback = config.sortKeys.find((info) => info.default === true)
  return fallback !== undefined && fallback.key.toLowerCase() === key.toLowerCase() ? fallback.direction : undefined
}

/**
 * Sorts by `key`: first in its declared direction, then the other, then back to the default sort. With
 * `additive`, the key is added to the chosen sort (up to the method's level cap, the oldest term dropped)
 * instead of replacing it. A key the method does not allow leaves the state unchanged. Paging restarts.
 */
export function toggleSort(config: ListConfig, state: ListState, key: string, additive = false): ListState {
  const info = sortKeyInfo(config, key)
  if (info === undefined) return state
  const current = sortDirectionOf(config, state, info.key)
  const explicit = state.sort.some((term) => term.key === info.key)
  let next: SortTerm["direction"] | undefined
  if (current === undefined) {
    next = info.direction
  } else if (current === info.direction || !explicit) {
    next = current === "ascending" ? "descending" : "ascending"
  } else {
    next = undefined
  }

  const others = additive ? state.sort.filter((term) => term.key !== info.key) : []
  let sort: SortTerm[] = next === undefined ? others : [...others, {key: info.key, direction: next}]
  while (sort.length > config.maxSortLevels) sort = sort.slice(1)
  return restart({...state, sort})
}

/** Goes to a page of an offset list. */
export function goToPage(state: ListState, page: number): ListState {
  return {...state, page: Math.max(1, Math.floor(page)), after: undefined, before: undefined}
}

/** Goes one page forward: the next page number, or after the page's last cursor. */
export function nextPage(config: ListConfig, state: ListState, page: PageView<unknown>): ListState {
  if (!page.hasNext) return state
  if (config.paging === "keyset") {
    return page.endCursor === undefined ? state : {...state, after: page.endCursor, before: undefined}
  }
  return goToPage(state, state.page + 1)
}

/** Goes one page back: the previous page number, or before the page's first cursor. */
export function previousPage(config: ListConfig, state: ListState, page: PageView<unknown>): ListState {
  if (!page.hasPrevious) return state
  if (config.paging === "keyset") {
    return page.startCursor === undefined ? state : {...state, before: page.startCursor, after: undefined}
  }
  return goToPage(state, state.page - 1)
}

/** Changes the page size within the method's limits; paging restarts. */
export function setPageSize(config: ListConfig, state: ListState, size: number): ListState {
  return restart({...state, size: clamp(size, config.minSize, config.maxSize)})
}

/** The page sizes a size picker offers: common sizes within the method's limits, and the current one. */
export function pageSizeOptions(config: ListConfig, state: ListState): number[] {
  const sizes = new Set([10, 20, 50, 100, state.size].map((size) => clamp(size, config.minSize, config.maxSize)))
  return [...sizes].sort((a, b) => a - b)
}

/** Applies a preset by name, or none with undefined; paging restarts and the chosen sort is reset. */
export function applyPreset(config: ListConfig, state: ListState, preset: string | undefined): ListState {
  if (preset !== undefined && !hasOwn(config.presets, preset)) return state
  return restart({...state, preset, sort: []})
}

/** Sets one filter; undefined removes it. Paging restarts. */
export function setFilter(state: ListState, name: string, value: unknown): ListState {
  const filters = {...state.filters}
  if (value === undefined) {
    delete filters[name]
  } else {
    filters[name] = value
  }
  return restart({...state, filters})
}

function restart(state: ListState): ListState {
  return {...state, page: 1, after: undefined, before: undefined}
}

/** One page of rows as the components show it, whatever envelope the method returns. */
export interface PageView<Row> {
  readonly rows: readonly Row[]
  /** The number of rows over all pages, when the method counts. */
  readonly total: number | undefined
  /** The number of pages of an offset list that counts. */
  readonly pageCount: number | undefined
  /**
   * Whether the rows only resemble what was searched, because nothing held it: a method that answers a `SearchPage<T>`
   * says so. False for every other page.
   */
  readonly similar: boolean
  readonly hasNext: boolean
  readonly hasPrevious: boolean
  readonly startCursor: string | undefined
  readonly endCursor: string | undefined
}

/**
 * Reads a result as a page: an `OffsetPage<T>` or a `Page<T>` (`items`, `total`, `hasNext`, …), or for a method
 * that does not page, the rows `select` picks (or the result itself when it is an array). An offset list counts its
 * pages by the `size` the page reports, the size the server used.
 */
export function readPage<Row>(
  config: ListConfig,
  state: ListState,
  result: unknown,
  select?: (result: never) => readonly Row[]
): PageView<Row> {
  // No result yet (the first page is on its way, or failed): an empty page, with no total to show.
  if (result === undefined) return {...pageOf<Row>([], config, state, undefined), total: undefined}
  if (select !== undefined) {
    const rows = select(result as never)
    const envelope = asRecord(result)
    return pageOf(rows, config, state, envelope)
  }
  if (Array.isArray(result)) return pageOf(result as Row[], config, state, undefined)
  const envelope = asRecord(result)
  const items = envelope?.items
  return pageOf(Array.isArray(items) ? (items as Row[]) : [], config, state, envelope)
}

function pageOf<Row>(
  rows: readonly Row[],
  config: ListConfig,
  state: ListState,
  envelope: Readonly<Record<string, unknown>> | undefined
): PageView<Row> {
  const total = typeof envelope?.total === "number" ? envelope.total : undefined
  // An offset page says the size the server read it with, which may be smaller than the one asked for; count pages by
  // it. A result that does not say keeps the size of the request.
  const size = typeof envelope?.size === "number" && envelope.size > 0 ? envelope.size : state.size
  const paged = config.paging !== "none"
  return {
    rows,
    total: total ?? (paged ? undefined : rows.length),
    pageCount: config.paging === "offset" && total !== undefined ? Math.max(1, Math.ceil(total / size)) : undefined,
    similar: envelope?.similar === true,
    hasNext: paged && envelope?.hasNext === true,
    hasPrevious: paged && (envelope?.hasPrevious === true || (config.paging === "offset" && state.page > 1)),
    startCursor: typeof envelope?.startCursor === "string" ? envelope.startCursor : undefined,
    endCursor: typeof envelope?.endCursor === "string" ? envelope.endCursor : undefined,
  }
}

function asRecord(value: unknown): Readonly<Record<string, unknown>> | undefined {
  return typeof value === "object" && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : undefined
}

function hasOwn(record: object, key: string): boolean {
  return Object.prototype.hasOwnProperty.call(record, key)
}

function withoutUndefined(record: Readonly<Record<string, unknown>>): Record<string, unknown> {
  return Object.fromEntries(Object.entries(record).filter(([, value]) => value !== undefined))
}
