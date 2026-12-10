import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {DataTable, defineColumns} from "@swimmesberger/elarion-ui"
import type {RpcMethods} from "@/generated/rpc-types"
import {billing} from "@/lib/rpc"

type InvoiceRow = RpcMethods["invoices.list"]["result"]["invoices"][number]

// Money and dates are formatted by the shell's labels: its locale, its time zone.
const columns = defineColumns<InvoiceRow>((c) => [
  c.text("number", {label: "Number", className: "font-mono"}),
  c.money("amountCents", {label: "Amount", currency: (row) => row.currency, minorUnits: true}),
  c.text("status", {label: "Status"}),
  c.date("dueDate", {label: "Due"}),
])

export function InvoicesTable() {
  // `invoices.list` is not paged: the whole result is one page, its rows under `invoices`.
  const list = useList(billing, "invoices.list", {paging: "none", rows: (result) => result.invoices})
  return <DataTable list={list} columns={columns} label="Invoices" empty="No invoices yet."/>
}
