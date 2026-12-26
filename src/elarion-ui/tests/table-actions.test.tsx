import {describe, expect, it, vi} from "vitest"
import {act, render, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useList, type Shell} from "@swimmesberger/elarion-ui-headless/react"
import {DataTable, defineColumns, type DataTableProps} from "../src/index.js"
import {fakeClient, providers, violations, type Invoice} from "./harness.js"

const columns = defineColumns<Invoice>((c) => [c.text("number", {label: "Number"})])

async function show(props: Partial<DataTableProps<Invoice>>, shell: Partial<Shell> & {permissions?: readonly string[]} = {}, client = fakeClient().client) {
  function Invoices() {
    return <DataTable list={useList(client, "invoices.list")} columns={columns} label="Invoices" {...props}/>
  }
  const all = providers(shell)
  const view = render(<Invoices/>, {wrapper: all.wrapper})
  await screen.findByText("INV-1")
  return {...view, ...all}
}

const bar = () => screen.getByRole("group", {name: "Selected rows"})
const selectAll = () => userEvent.click(screen.getByRole("checkbox", {name: "Select all rows"}))
const selectRow = (index: number) => userEvent.click(screen.getAllByRole("checkbox", {name: "Select row"})[index]!)

describe("a refused row action", () => {
  const actions = [{id: "void", label: "Void", method: "invoices.void", onSelect: vi.fn()}]

  it("is hidden unless the table explains it", async () => {
    const {unmount} = await show({rowActions: actions, actionsAs: "buttons"})
    expect(screen.queryByRole("button", {name: "Void"})).toBeNull()
    unmount()
    await show({rowActions: actions, actionsAs: "buttons", refusedActions: "explain"})
    const [closed] = screen.getAllByRole("button", {name: "Void"})
    expect(document.getElementById(closed!.getAttribute("aria-describedby")!)!.textContent).toBe("You lack the permission invoices.void.")
  })

  it("is explained on the row that refuses it, whatever the table says", async () => {
    const onSelect = vi.fn()
    await show({
      actionsAs: "buttons",
      rowActions: [{id: "send", label: "Send", onSelect, refusal: (row) => (row.id === "a" ? "It was sent." : undefined)}],
    })
    const [first, second] = screen.getAllByRole("button", {name: "Send"})
    expect(first!.getAttribute("aria-disabled")).toBe("true")
    await userEvent.click(first!)
    expect(onSelect).not.toHaveBeenCalled()
    await userEvent.click(second!)
    expect(onSelect).toHaveBeenCalledOnce()
  })

  it("is reached with the arrow keys in a menu, says why, and does nothing", async () => {
    const onSelect = vi.fn()
    await show({rowActions: [{...actions[0]!, onSelect}], refusedActions: "explain"})
    screen.getAllByRole("button", {name: "Actions"})[0]!.focus()
    await userEvent.keyboard("{Enter}")
    const item = await screen.findByRole("menuitem", {name: "Void You lack the permission invoices.void."})
    expect(item.getAttribute("aria-disabled")).toBe("true")
    await waitFor(() => expect(document.activeElement).toBe(item))
    await userEvent.keyboard("{Enter}")
    expect(onSelect).not.toHaveBeenCalled()
  })
})

describe("bulk actions", () => {
  it("show a hint, then the count and the actions, and hand over the selected rows", async () => {
    const onSelect = vi.fn()
    const {container} = await show({bulkActions: [{id: "send", label: "Send", onSelect}]})
    expect(within(bar()).getByRole("status").textContent).toBe("Select rows to act on several at once.")
    expect(within(bar()).queryByRole("button")).toBeNull()
    await selectAll()
    expect(within(bar()).getByRole("status").textContent).toBe("2 selected")
    expect(screen.getAllByText("2 selected").length).toBe(1)
    expect(await violations(container)).toEqual([])
    await userEvent.click(within(bar()).getByRole("button", {name: "Send"}))
    expect(onSelect.mock.calls[0]![0].map((row: Invoice) => row.id)).toEqual(["a", "b"])
    await waitFor(() => expect(within(bar()).queryByRole("button")).toBeNull())
  })

  it("can be left without acting", async () => {
    await show({bulkActions: [{id: "send", label: "Send", onSelect: vi.fn()}]})
    await selectRow(0)
    await userEvent.click(within(bar()).getByRole("button", {name: "Clear selection"}))
    expect(within(bar()).queryByRole("button")).toBeNull()
  })

  it("run after a yes only", async () => {
    const onSelect = vi.fn()
    const confirm = vi.fn(async () => false)
    await show({bulkActions: [{id: "send", label: "Send", confirm: (rows) => ({title: `Send ${rows.length}?`}), onSelect}]}, {confirm})
    await selectAll()
    await userEvent.click(screen.getByRole("button", {name: "Send"}))
    expect(confirm).toHaveBeenCalledWith({title: "Send 2?"})
    expect(onSelect).not.toHaveBeenCalled()
    expect(within(bar()).getByRole("status").textContent).toBe("2 selected")
    confirm.mockResolvedValue(true)
    await userEvent.click(screen.getByRole("button", {name: "Send"}))
    expect(onSelect).toHaveBeenCalledOnce()
  })

  it("block the bar while they run", async () => {
    let finish!: () => void
    const onSelect = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)))
    await show({bulkActions: [{id: "send", label: "Send", onSelect}]})
    await selectAll()
    await userEvent.click(screen.getByRole("button", {name: "Send"}))
    expect(bar().getAttribute("aria-busy")).toBe("true")
    expect((screen.getByRole("button", {name: "Send"}) as HTMLButtonElement).disabled).toBe(true)
    await act(async () => finish())
    expect(bar().getAttribute("aria-busy")).toBe("false")
    expect(within(bar()).queryByRole("button")).toBeNull()
  })

  it("keep the selection after a failure, and show a rejection", async () => {
    const onSelect = vi.fn<() => Promise<unknown>>().mockRejectedValueOnce(Object.assign(new Error("No"), {kind: "conflict", code: "conflict"}))
      .mockResolvedValueOnce({status: "cancelled"})
    await show({bulkActions: [{id: "send", label: "Send", onSelect}]})
    await selectAll()
    await userEvent.click(screen.getByRole("button", {name: "Send"}))
    expect((await within(bar()).findByRole("alert")).dataset.kind).toBe("conflict")
    expect(within(bar()).getByRole("status").textContent).toBe("2 selected")
    await userEvent.click(screen.getByRole("button", {name: "Send"}))
    expect(within(bar()).queryByRole("alert")).toBeNull()
    expect(within(bar()).getByRole("status").textContent).toBe("2 selected")
  })

  it("leave no trace for a caller who may use none, unless the table explains them", async () => {
    const bulkActions = [{id: "void", label: "Void", method: "invoices.void", onSelect: vi.fn()}]
    const {unmount} = await show({bulkActions})
    expect(screen.queryByRole("group", {name: "Selected rows"})).toBeNull()
    expect(screen.queryByRole("checkbox")).toBeNull()
    unmount()
    await show({bulkActions, refusedActions: "explain"})
    await selectAll()
    expect(screen.getByRole("button", {name: "Void"}).getAttribute("aria-disabled")).toBe("true")
  })

  it("do not count a selected row that is gone", async () => {
    let rows = [{id: "a", number: "INV-1"}, {id: "b", number: "INV-2"}]
    const {client} = fakeClient(async () => ({items: rows, total: rows.length, hasNext: false, hasPrevious: false}))
    const {queryClient} = await show({bulkActions: [{id: "send", label: "Send", onSelect: vi.fn()}]}, {}, client)
    await selectAll()
    rows = rows.slice(0, 1)
    await act(() => queryClient.invalidateQueries())
    await waitFor(() => expect(within(bar()).getByRole("status").textContent).toBe("1 selected"))
  })
})
