import {describe, expect, it, vi} from "vitest"
import {render, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {Ban} from "lucide-react"
import {DataTable, defineColumns, type RowAction} from "../src/index.js"
import {fakeClient, providers, violations, type Invoice} from "./harness.js"

const columns = defineColumns<Invoice>((c) => [
  c.text("number", {label: "Number"}),
  c.money("amountCents", {label: "Amount", currency: (row) => row.currency, minorUnits: true, sortKey: "amount"}),
])

function InvoicesTable(props: {
  client: ReturnType<typeof fakeClient>["client"]
  actions?: readonly RowAction<Invoice>[]
  selectable?: boolean
  rowLink?: (row: Invoice) => string
}) {
  const list = useList(props.client, "invoices.list")
  return (
    <DataTable
      list={list}
      columns={columns}
      rowActions={props.actions}
      actionsAs="buttons"
      selectable={props.selectable}
      rowLink={props.rowLink}
      label="Invoices"
    />
  )
}

describe("DataTable", () => {
  it("shows the page's rows, formatted, with the total", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    expect(await screen.findByText("INV-1")).toBeTruthy()
    expect(screen.getByText("€19.99")).toBeTruthy()
    expect(screen.getByText("3 total")).toBeTruthy()
  })

  it("offers sorting only on the method's sort keys and sends the chosen sort", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    await screen.findByText("INV-1")
    const number = screen.getByRole("columnheader", {name: /number/i})
    expect(number.getAttribute("aria-sort")).toBe("ascending")
    expect(within(screen.getByRole("columnheader", {name: "Amount"})).queryByRole("button")).toBeNull()
    await userEvent.click(within(number).getByRole("button"))
    await waitFor(() => expect(calls.at(-1)?.params.sort).toBe("-number"))
    expect(screen.getByRole("columnheader", {name: /number/i}).getAttribute("aria-sort")).toBe("descending")
  })

  it("sorts from the keyboard", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    await screen.findByText("INV-1")
    const user = userEvent.setup()
    // The preset chips come first, then the sortable header.
    await user.tab()
    expect(document.activeElement?.textContent).toBe("All")
    await user.tab()
    await user.tab()
    expect(document.activeElement?.getAttribute("aria-label")).toBe("Sort by Number")
    await user.keyboard("{Enter}")
    await waitFor(() => expect(calls.at(-1)?.params.sort).toBe("-number"))
  })

  it("applies a preset from its chip", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    await screen.findByText("INV-1")
    const chip = screen.getByRole("button", {name: "open"})
    expect(chip.getAttribute("aria-pressed")).toBe("false")
    await userEvent.click(chip)
    await waitFor(() => expect(calls.at(-1)?.params).toEqual({status: "open", page: 1, size: 20}))
    expect(screen.getByRole("button", {name: "open"}).getAttribute("aria-pressed")).toBe("true")
  })

  it("pages forward", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    await screen.findByText("INV-1")
    expect(screen.getByText("Page 1 of 1")).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Next page"}))
    expect(await screen.findByText("INV-3")).toBeTruthy()
  })

  it("hides a row action the caller may not call, and asks before a confirmed one", async () => {
    const {client} = fakeClient()
    const confirm = vi.fn(async () => true)
    const onVoid = vi.fn()
    const onOpen = vi.fn()
    const {wrapper} = providers({confirm, permissions: ["invoices.list"]})
    const actions: RowAction<Invoice>[] = [
      {id: "void", label: "Void", icon: Ban, method: "invoices.void", onSelect: onVoid},
      {id: "open", label: "Open", onSelect: onOpen, confirm: {title: "Open it?"}},
    ]
    render(<InvoicesTable client={client} actions={actions}/>, {wrapper})
    await screen.findByText("INV-1")
    expect(screen.queryAllByRole("button", {name: "Void"})).toHaveLength(0)
    await userEvent.click(screen.getAllByRole("button", {name: "Open"})[0]!)
    expect(confirm).toHaveBeenCalledWith({title: "Open it?"})
    await waitFor(() => expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({id: "a"})))
  })

  it("does not run an action the person declined", async () => {
    const {client} = fakeClient()
    const onOpen = vi.fn()
    const {wrapper} = providers({confirm: async () => false})
    render(<InvoicesTable client={client} actions={[{id: "open", label: "Open", onSelect: onOpen, confirm: {}}]}/>, {wrapper})
    await screen.findByText("INV-1")
    await userEvent.click(screen.getAllByRole("button", {name: "Open"})[0]!)
    await new Promise((resolve) => setTimeout(resolve, 10))
    expect(onOpen).not.toHaveBeenCalled()
  })

  it("selects rows, one or all of the page", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client} selectable/>, {wrapper})
    await screen.findByText("INV-1")
    await userEvent.click(screen.getByRole("checkbox", {name: "Select all rows"}))
    expect(screen.getByText("2 selected")).toBeTruthy()
    await userEvent.click(screen.getAllByRole("checkbox", {name: "Select row"})[0]!)
    expect(screen.getByText("1 selected")).toBeTruthy()
  })

  it("links a row through the shell's navigation", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    render(<InvoicesTable client={client} rowLink={(row) => `/invoices/${row.id}`}/>, {wrapper})
    const link = await screen.findByRole("link", {name: "INV-1"})
    expect(link.getAttribute("href")).toBe("/invoices/a")
  })

  it("shows an unpaged list's rows, read by its row selector once they arrive", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = providers()
    function Unpaged() {
      const list = useList(client, "invoices.list", {paging: "none", rows: (result) => result.items})
      return <DataTable list={list} columns={columns} label="Invoices"/>
    }
    render(<Unpaged/>, {wrapper})
    expect(await screen.findByText("INV-2")).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Next page"})).toBeNull()
    expect(calls.at(-1)?.params).toEqual({})
  })

  it("shows an empty list as its empty state", async () => {
    const {client} = fakeClient(async () => ({items: [], total: 0, hasNext: false, hasPrevious: false}))
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    expect(await screen.findByText("Nothing here yet.")).toBeTruthy()
  })

  it("shows a failed load by its kind, with a retry where one can help", async () => {
    let fail = true
    const {client} = fakeClient(async () => {
      if (fail) throw Object.assign(new Error("Boom"), {status: 500, kind: "internal", code: "internal", reference: "R-42"})
      return {items: [{id: "z", number: "INV-9", amountCents: 1, currency: "EUR"}], total: 1, hasNext: false, hasPrevious: false}
    })
    const {wrapper} = providers()
    render(<InvoicesTable client={client}/>, {wrapper})
    const alert = await screen.findByRole("alert")
    expect(alert.textContent).toContain("Something went wrong")
    expect(alert.textContent).toContain("Reference: R-42")
    fail = false
    await userEvent.click(within(alert).getByRole("button", {name: "Try again"}))
    expect(await screen.findByText("INV-9")).toBeTruthy()
  })

  it("has no accessibility violations", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    const {container} = render(<InvoicesTable client={client} selectable actions={[{id: "open", label: "Open", onSelect: () => {}}]}/>, {wrapper})
    await screen.findByText("INV-1")
    expect(await violations(container)).toEqual([])
  })
})
