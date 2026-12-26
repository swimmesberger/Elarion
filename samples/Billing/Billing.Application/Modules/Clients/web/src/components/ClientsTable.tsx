import {Suspense, useState} from "react"
import {useContributions} from "@swimmesberger/elarion-contributions/react"
import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {DataTable, defineColumns, type RowAction} from "@swimmesberger/elarion-ui"
import {useClientsClient} from "../generated/module-client.js"
import {clientRowActions, type ClientRow} from "../points.js"

const columns = defineColumns<ClientRow>((c) => [
  c.text("number", {label: "Number", className: "font-mono"}),
  c.text("name", {label: "Name"}),
  c.text("email", {label: "Email"}),
])

export function ClientsTable() {
  // `clients.list` is not paged: the whole result is one page, its rows under `clients`.
  const client = useClientsClient()
  const list = useList(client, "clients.list", {paging: "none", rows: (result) => result.clients})
  // This module renders its row actions without knowing who contributes: Invoicing adds "new invoice" through
  // the published clientRowActions point, and a module that is disabled contributes nothing.
  const contributed = useContributions(clientRowActions)
  const [active, setActive] = useState<{ actionId: string; client: ClientRow } | null>(null)
  const activeAction = active === null ? undefined : contributed.find((action) => action.id === active.actionId)
  const rowActions: RowAction<ClientRow>[] = contributed.map((action) => ({
    id: action.id,
    label: action.label,
    icon: action.icon,
    onSelect: (client) => setActive({actionId: action.id, client}),
  }))

  return (
    <>
      <DataTable
        list={list}
        columns={columns}
        rowActions={rowActions}
        actionsAs="buttons"
        label="Clients"
        empty="No clients yet."
      />
      {/* The invoked action's component mounts lazily: a contributed dialog's chunk downloads on first use. */}
      {activeAction !== undefined && active !== null && (
        <Suspense>
          <activeAction.component client={active.client} onClose={() => setActive(null)}/>
        </Suspense>
      )}
    </>
  )
}
