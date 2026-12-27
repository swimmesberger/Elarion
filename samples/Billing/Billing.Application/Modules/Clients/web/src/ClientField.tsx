// The Clients module's UI entry for a form of another module (ADR-0214, decision 3): a field that picks one of the
// caller's clients, over the module's own clients.list. Invoicing renders it instead of calling clients.list itself.
// It needs the caller's clients.list permission; without it the list reports the denial as its own state.
import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {ComboboxField} from "@swimmesberger/elarion-ui"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useClientsClient} from "./generated/module-client.js"
import type {RpcMethods} from "./generated/rpc-types.js"

type ClientRow = RpcMethods["clients.list"]["result"]["clients"][number]

export interface ClientFieldProps {
  /** The form field the client's id is written to. */
  readonly name: string
}

export function ClientField({name}: ClientFieldProps) {
  const {labels} = useShell()
  const client = useClientsClient()
  const clients = useList(client, "clients.list", {paging: "none", rows: (result) => result.clients})
  return (
    <ComboboxField
      name={name}
      label={labels.t("clients.field.client")}
      list={clients}
      search="search"
      option={clientOption}
      placeholder={labels.t("clients.field.client.placeholder")}
    />
  )
}

function clientOption(row: ClientRow) {
  return {value: row.id, label: `${row.number} · ${row.name}`}
}
