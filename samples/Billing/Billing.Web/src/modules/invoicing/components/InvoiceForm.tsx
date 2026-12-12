// The new-invoice form, shared by the page's dialog and the action on a client's row. The command and the form
// come from the UI packages: the generated request schema validates the values and marks the required fields,
// and a validation error from the server lands on its field.
import {useEffect, useState} from "react"
import {useCommand, useCommandForm, useList, type FieldBinding} from "@swimmesberger/elarion-ui-headless/react"
import {ComboboxField, CommandForm, DateField, FormField, Input, TextField, type FieldControl} from "@swimmesberger/elarion-ui"
import type {RpcMethods} from "@/generated/rpc-types"
import {billing} from "@/lib/rpc"

export type CreatedInvoice = RpcMethods["invoices.create"]["result"]

export function InvoiceForm({clientId, onCreated}: {
  /** The client, when the form is opened for one; the form asks for it otherwise. */
  readonly clientId?: string
  readonly onCreated: (invoice: CreatedInvoice) => void
}) {
  const command = useCommand(billing, "invoices.create", {
    successMessage: (invoice) => `Created invoice ${invoice.number}, sending…`,
    onSuccess: onCreated,
  })
  const form = useCommandForm(command, {
    initialValues: {
      clientId: clientId ?? "",
      amountCents: 1999,
      currency: "EUR",
      dueDate: new Date().toISOString().slice(0, 10),
    },
  })
  return (
    <CommandForm form={form} submitLabel="Create">
      {clientId === undefined && <ClientField/>}
      <div className="grid grid-cols-[2fr_1fr] gap-4">
        <AmountField/>
        <TextField name="currency" label="Currency" autoComplete="off"/>
      </div>
      <DateField name="dueDate" label="Due date"/>
    </CommandForm>
  )
}

type ClientRow = RpcMethods["clients.list"]["result"]["clients"][number]

// The client picker searches clients.list as the person types: the operation is the Clients module's public
// surface, so the invoicing module reads it without reaching into the module's internals.
function ClientField() {
  const clients = useList(billing, "clients.list", {paging: "none", rows: (result) => result.clients})
  return (
    <ComboboxField
      name="clientId"
      label="Client"
      list={clients}
      search="search"
      option={clientOption}
      placeholder="Select a client…"
    />
  )
}

function clientOption(client: ClientRow) {
  return {value: client.id, label: `${client.number} · ${client.name}`}
}

// The API takes the amount in cents; a person types it in the currency's units. The field keeps the typed text
// and hands the form the cents, so the request schema checks what is sent.
function AmountField() {
  return (
    <FormField name="amountCents" label="Amount">
      {(field, control) => <AmountInput field={field} control={control}/>}
    </FormField>
  )
}

function AmountInput({field, control}: { readonly field: FieldBinding; readonly control: FieldControl }) {
  const [text, setText] = useState(() => unitsOf(field.value))
  // A reset of the form puts the field's value back; the text follows it. Only a change from outside matters,
  // so the effect runs on the value alone.
  useEffect(() => {
    if (centsOf(text) !== field.value) setText(unitsOf(field.value))
  }, [field.value])
  const {required: _required, ...aria} = control
  return (
    <Input
      {...aria}
      type="number"
      inputMode="decimal"
      step="0.01"
      min="0"
      value={text}
      onChange={(event) => {
        setText(event.target.value)
        field.onChange(centsOf(event.target.value))
      }}
      onBlur={field.onBlur}
    />
  )
}

function centsOf(text: string): number | undefined {
  const units = Number.parseFloat(text)
  return Number.isNaN(units) ? undefined : Math.round(units * 100)
}

function unitsOf(cents: unknown): string {
  return typeof cents === "number" ? (cents / 100).toFixed(2) : ""
}
