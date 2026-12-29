import {Suspense, useMemo, useState} from "react"
import {useContributions} from "@swimmesberger/elarion-contributions/react"
import {matchedParts} from "@swimmesberger/elarion-ui-headless"
import {useList, useListSearch, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {DataTable, defineColumns, EmptyState, Input, type RowAction} from "@swimmesberger/elarion-ui"
import {useClientsClient} from "../generated/module-client.js"
import {clientRowActions, type ClientRow} from "../points.js"

export function ClientsTable() {
  const {labels} = useShell()
  const client = useClientsClient()
  const list = useList(client, "clients.search")
  // The list asks again once typing pauses; `searched` is the text the rows were asked with.
  const search = useListSearch(list, "search")
  const searched = String(list.state.filters.search ?? "")
  const columns = useMemo(
    () =>
      defineColumns<ClientRow>((c) => [
        c.custom("number", {
          label: "Number",
          className: "font-mono",
          cell: (row) => <Marked text={row.number} typed={searched}/>,
        }),
        c.custom("name", {label: "Name", cell: (row) => <Marked text={row.name} typed={searched}/>}),
        c.custom("email", {label: "Email", cell: (row) => <Marked text={row.email} typed={searched}/>}),
      ]),
    [searched]
  )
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
      <Input
        type="search"
        className="mb-3 max-w-sm"
        maxLength={100}
        aria-label={labels.t("clients.search")}
        placeholder={labels.t("clients.search")}
        value={search.text}
        onChange={(event) => search.setText(event.target.value)}
      />
      {/* The rows only resemble the text then, and the page says so instead of showing them as hits. */}
      <p role="status" className="mb-2 text-sm text-muted-foreground empty:hidden">
        {list.page.similar && !search.isSearching ? labels.t("clients.search.similar", {search: searched}) : null}
      </p>
      <DataTable
        list={list}
        columns={columns}
        rowActions={rowActions}
        actionsAs="buttons"
        label="Clients"
        empty={
          <EmptyState
            className="border-0"
            title={searched === "" ? "No clients yet." : labels.t("clients.search.none", {search: searched})}
          />
        }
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

/** A text with the parts the search matched marked. Each part is rendered as text, so a name is never markup. */
function Marked({text, typed}: { readonly text: string; readonly typed: string }) {
  return matchedParts(text, typed).map((part, index) =>
    part.match ? <mark key={index}>{part.text}</mark> : part.text
  )
}
