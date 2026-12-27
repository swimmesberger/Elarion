// Lists that go on: the module's lists answer a page with the cursor of the next one, and the page adds it below the ones
// it shows. The query is under the key `[method, params, "pages"]`: the generated invalidations and the client events name
// its beginning, and a query of the application under `[method, params]`, which holds one page, is another one. A new read
// reads the shown pages again.
import {keepPreviousData, useInfiniteQuery} from "@tanstack/react-query"
import {Button} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"

interface PageOf<Item, Cursor> {
  readonly items: readonly Item[]
  readonly next?: Cursor | null
}

export interface PagedList<Item> {
  readonly items: readonly Item[]
  /** What `QueryState` takes. */
  readonly query: { readonly data: readonly Item[] | undefined; readonly error: unknown; readonly refetch: () => unknown }
  readonly isFetching: boolean
  readonly hasMore: boolean
  readonly isReadingMore: boolean
  readonly readMore: () => void
}

/** A list of a method that pages by a cursor. */
export function usePagedList<Item, Cursor>(
  method: string,
  params: Readonly<Record<string, unknown>>,
  read: (cursor: Cursor | undefined, signal: AbortSignal) => Promise<PageOf<Item, Cursor>>,
  options: { readonly enabled?: boolean; readonly keepPrevious?: boolean; readonly refetchInterval?: number } = {}
): PagedList<Item> {
  const query = useInfiniteQuery({
    queryKey: [method, params, "pages"],
    queryFn: ({pageParam, signal}) => read(pageParam as Cursor | undefined, signal),
    initialPageParam: undefined as Cursor | undefined,
    getNextPageParam: (last) => last.next ?? undefined,
    enabled: options.enabled ?? true,
    refetchInterval: options.refetchInterval ?? false,
    ...(options.keepPrevious === true ? {placeholderData: keepPreviousData} : {}),
  })
  const items = query.data?.pages.flatMap((page) => page.items)
  return {
    items: items ?? [],
    query: {data: items, error: query.error, refetch: query.refetch},
    isFetching: query.isFetching,
    hasMore: query.hasNextPage,
    isReadingMore: query.isFetchingNextPage,
    readMore: () => void query.fetchNextPage(),
  }
}

/** The button below a list that goes on. */
export function More({list, label}: { readonly list: PagedList<unknown>; readonly label: string }) {
  const labels = useLabels()
  if (!list.hasMore) return null
  return (
    <Button type="button" variant="outline" size="sm" className="mt-3" disabled={list.isReadingMore} onClick={list.readMore}>
      {labels.t(label)}
    </Button>
  )
}
