import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {DataTable, defineColumns} from "@swimmesberger/elarion-ui"
import {ClientLink} from "@billing/clients"
import type {RpcMethods} from "../generated/rpc-types.js"
import {useInvoicingClient} from "../generated/module-client.js"

type InvoiceRow = RpcMethods["invoices.list"]["result"]["invoices"][number]

// Money and dates are formatted by the shell's labels: its locale, its time zone.
const columns = defineColumns<InvoiceRow>((c) => [
  c.text("number", {label: "Number", className: "font-mono"}),
  // The Clients module's link: it resolves its own page, wherever the application mounted Clients (ADR-0214).
  c.custom("client", {label: "Client", cell: (row) => <ClientLink clientId={row.clientId} className="underline-offset-4 hover:underline"/>}),
  c.money("amountCents", {label: "Amount", currency: (row) => row.currency, minorUnits: true}),
  c.text("status", {label: "Status"}),
  c.date("dueDate", {label: "Due"}),
])

export function InvoicesTable({number}: { readonly number?: string | undefined }) {
  // `invoices.list` is not paged: the whole result is one page, its rows under `invoices`.
  const client = useInvoicingClient()
  const list = useList(client, "invoices.list", {paging: "none", rows: ({invoices}) => number === undefined ? invoices : invoices.filter((invoice) => invoice.number === number)})
  return <DataTable list={list} columns={columns} label="Invoices" empty="No invoices yet."/>
}
