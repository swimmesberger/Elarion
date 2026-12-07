// The new-invoice form, shared by the page's dialog and the action on a client's row. The command and the form
// come from the UI packages: the generated request schema validates the values and marks the required fields,
// and a validation error from the server lands on its field.
import {useEffect, useState} from "react"
import {useCommand, useCommandForm, type FieldBinding} from "@swimmesberger/elarion-ui-headless/react"
import {CommandForm, FormField, Input, SelectField, TextField, type FieldControl} from "@swimmesberger/elarion-ui"
import type {RpcMethods} from "@/generated/rpc-types"
import {billing} from "@/lib/rpc"
// Cross-module data access goes through the Clients module's public entry (its published hook), never through
// its internals.
import {useClients} from "@/modules/clients"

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
      <TextField name="dueDate" label="Due date" type="date"/>
    </CommandForm>
  )
}

function ClientField() {
  const clients = useClients()
  const options = (clients.data?.clients ?? []).map((client) => ({
    value: client.id,
    label: `${client.number} · ${client.name}`,
  }))
  return <SelectField name="clientId" label="Client" options={options} placeholder="Select a client…"/>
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
