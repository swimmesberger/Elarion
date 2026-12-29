import {describe, expect, it} from "vitest"
import {
  applyPreset,
  createListConfig,
  defineElarionClient,
  initialListState,
  listParams,
  nextPage,
  pageSizeOptions,
  previousPage,
  readPage,
  setFilter,
  setPageSize,
  sortDirectionOf,
  toggleSort,
} from "../src/index.js"

interface Methods {
  "invoices.list": {
    params: { page?: number; size?: number; sort?: string; status?: string; overdue?: boolean }
    result: { items: { id: string }[]; total: number; hasNext: boolean; hasPrevious: boolean }
  }
  "invoices.feed": {
    params: { after?: string; before?: string; size?: number }
    result: { items: { id: string }[]; startCursor?: string; endCursor?: string; hasNext: boolean; hasPrevious: boolean }
  }
  "clients.list": {
    params: unknown
    result: { clients: { id: string; name: string }[] }
  }
}

const client = defineElarionClient<Methods>({
  call: async () => {
    throw new Error("not called")
  },
  sortKeys: {
    "invoices.list": [
      {key: "createdAt", direction: "descending", default: true},
      {key: "number", direction: "ascending", default: false},
      {key: "total", direction: "descending", default: false},
    ],
  },
  maxSortLevels: {"invoices.list": 2},
  presets: {"invoices.list": {overdue: {overdue: true, sort: "-total"}, drafts: {status: "draft"}}},
  limits: {"invoices.list": {size: {minimum: 1, maximum: 50}}},
})

const offset = createListConfig(client, "invoices.list")
const keyset = createListConfig(client, "invoices.feed", {paging: "keyset"})

describe("list config", () => {
  it("reads the method's sort keys, level cap, presets and size limits", () => {
    expect(offset.sortKeys.map((key) => key.key)).toEqual(["createdAt", "number", "total"])
    expect(offset.maxSortLevels).toBe(2)
    expect(Object.keys(offset.presets)).toEqual(["overdue", "drafts"])
    expect(offset.maxSize).toBe(50)
  })

  it("clamps the default size to the method's limits", () => {
    expect(createListConfig(client, "invoices.list", {defaultSize: 500}).defaultSize).toBe(50)
    expect(createListConfig(client, "invoices.list", {defaultSize: 0}).defaultSize).toBe(1)
  })
})

describe("list params", () => {
  it("sends page, size and no sort for the method's default", () => {
    expect(listParams(offset, initialListState(offset))).toEqual({page: 1, size: 20})
  })

  it("sends a keyset list's cursors instead of a page", () => {
    const state = {...initialListState(keyset), after: "c2"}
    expect(listParams(keyset, state)).toEqual({size: 20, after: "c2"})
  })

  it("sends a list that does not page its params only", () => {
    const none = createListConfig(client, "clients.list", {paging: "none", params: {search: "a"}})
    expect(listParams(none, initialListState(none))).toEqual({search: "a"})
  })

  it("layers the list's params, the preset, the filters, then paging", () => {
    const config = createListConfig(client, "invoices.list", {params: {status: "open"}})
    let state = applyPreset(config, initialListState(config), "drafts")
    state = setFilter(state, "overdue", false)
    expect(listParams(config, state)).toEqual({status: "draft", overdue: false, page: 1, size: 20})
  })

  it("keeps a preset's own sort until the person sorts", () => {
    let state = applyPreset(offset, initialListState(offset), "overdue")
    expect(listParams(offset, state).sort).toBe("-total")
    state = toggleSort(offset, state, "number")
    expect(listParams(offset, state).sort).toBe("+number")
  })

  it("ignores a preset the method does not have", () => {
    const state = initialListState(offset)
    expect(applyPreset(offset, state, "missing")).toBe(state)
  })

  it("removes a filter set to undefined", () => {
    const state = setFilter(setFilter(initialListState(offset), "status", "open"), "status", undefined)
    expect(listParams(offset, state)).toEqual({page: 1, size: 20})
  })
})

describe("sorting", () => {
  it("sorts a key first in its declared direction, then the other, then back to the default", () => {
    let state = initialListState(offset)
    state = toggleSort(offset, state, "number")
    expect(listParams(offset, state).sort).toBe("+number")
    state = toggleSort(offset, state, "number")
    expect(listParams(offset, state).sort).toBe("-number")
    state = toggleSort(offset, state, "number")
    expect(listParams(offset, state).sort).toBeUndefined()
  })

  it("shows the default key's direction while nothing is chosen, and flips it first", () => {
    const state = initialListState(offset)
    expect(sortDirectionOf(offset, state, "createdAt")).toBe("descending")
    expect(listParams(offset, toggleSort(offset, state, "createdAt")).sort).toBe("+createdAt")
  })

  it("leaves the state unchanged for a key the method does not allow", () => {
    const state = initialListState(offset)
    expect(toggleSort(offset, state, "secret")).toBe(state)
  })

  it("combines keys up to the method's level cap, dropping the oldest", () => {
    let state = initialListState(offset)
    state = toggleSort(offset, state, "number", true)
    state = toggleSort(offset, state, "total", true)
    expect(listParams(offset, state).sort).toBe("+number,-total")
    state = toggleSort(offset, state, "createdAt", true)
    expect(listParams(offset, state).sort).toBe("-total,-createdAt")
  })

  it("restarts paging", () => {
    const state = {...initialListState(offset), page: 4}
    expect(toggleSort(offset, state, "number").page).toBe(1)
  })
})

describe("paging", () => {
  it("reads an offset page with its page count", () => {
    const page = readPage(offset, initialListState(offset), {items: [{id: "a"}], total: 41, hasNext: true, hasPrevious: false})
    expect(page.rows).toEqual([{id: "a"}])
    expect(page.pageCount).toBe(3)
    expect(page.hasNext).toBe(true)
  })

  it("counts pages by the size the server reports, not the size asked for", () => {
    const state = {...initialListState(offset), size: 50}
    const page = readPage(offset, state, {items: [], page: 1, size: 20, total: 41, hasNext: true, hasPrevious: false})
    expect(page.pageCount).toBe(3)
  })

  // Spec 0166, FR-019.
  it("tells whether a searched page holds similar hits", () => {
    const state = initialListState(offset)
    expect(readPage(offset, state, {items: [{id: "a"}], total: 1, similar: true}).similar).toBe(true)
    expect(readPage(offset, state, {items: [{id: "a"}], total: 1, similar: false}).similar).toBe(false)
    expect(readPage(offset, state, {items: [], total: 0}).similar).toBe(false)
    expect(readPage(offset, state, undefined).similar).toBe(false)
  })

  it("goes forward and back by page number", () => {
    const state = initialListState(offset)
    const page = readPage(offset, state, {items: [], total: 41, hasNext: true, hasPrevious: false})
    const second = nextPage(offset, state, page)
    expect(second.page).toBe(2)
    expect(previousPage(offset, second, readPage(offset, second, {items: [], total: 41, hasNext: true, hasPrevious: true})).page).toBe(1)
  })

  it("goes forward and back by cursor", () => {
    const state = initialListState(keyset)
    const page = readPage(keyset, state, {items: [], startCursor: "s", endCursor: "e", hasNext: true, hasPrevious: true})
    expect(nextPage(keyset, state, page)).toMatchObject({after: "e", before: undefined})
    expect(previousPage(keyset, state, page)).toMatchObject({before: "s", after: undefined})
  })

  it("does not go past the last page", () => {
    const state = initialListState(offset)
    const page = readPage(offset, state, {items: [], total: 1, hasNext: false, hasPrevious: false})
    expect(nextPage(offset, state, page)).toBe(state)
  })

  it("reads the rows of a result that is not an envelope", () => {
    const none = createListConfig(client, "clients.list", {paging: "none"})
    const page = readPage(none, initialListState(none), {clients: [{id: "1", name: "A"}]}, (result: { clients: { id: string }[] }) => result.clients)
    expect(page.rows).toHaveLength(1)
    expect(page.total).toBe(1)
    expect(page.hasNext).toBe(false)
  })

  it("reads no result yet as an empty page, without asking the row selector", () => {
    const none = createListConfig(client, "clients.list", {paging: "none"})
    const page = readPage(none, initialListState(none), undefined, (result: { clients: { id: string }[] }) => result.clients)
    expect(page.rows).toEqual([])
    expect(page.total).toBeUndefined()
  })

  it("keeps the page size within the method's limits and offers sizes within them", () => {
    const state = setPageSize(offset, initialListState(offset), 500)
    expect(state.size).toBe(50)
    expect(pageSizeOptions(offset, state)).toEqual([10, 20, 50])
  })
})
