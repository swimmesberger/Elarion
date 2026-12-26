// The new-invoice form, shared by the page's dialog and the action on a client's row. The command and the form
// come from the UI packages: the generated request schema validates the values and marks the required fields,
// and a validation error from the server lands on its field.
import {useEffect, useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {formatDuration} from "@swimmesberger/elarion-ui-headless"
import {
  useCommand,
  useCommandForm,
  useLabels,
  type FieldBinding,
} from "@swimmesberger/elarion-ui-headless/react"
import {CommandForm, DateField, FormField, Input, TextField, type FieldControl} from "@swimmesberger/elarion-ui"
import {ClientField} from "@billing/clients"
import type {RpcMethods} from "../generated/rpc-types.js"
import {useInvoicingClient} from "../generated/module-client.js"

export type CreatedInvoice = RpcMethods["invoices.create"]["result"]

export function InvoiceForm({clientId, onCreated}: {
  /** The client, when the form is opened for one; the form asks for it otherwise. */
  readonly clientId?: string
  readonly onCreated: (invoice: CreatedInvoice) => void
}) {
  const client = useInvoicingClient()
  const command = useCommand(client, "invoices.create", {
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
      {clientId === undefined && <ClientField name="clientId"/>}
      <div className="grid grid-cols-[2fr_1fr] gap-4">
        <AmountField/>
        <TextField name="currency" label="Currency" autoComplete="off"/>
      </div>
      <DateField name="dueDate" label="Due date"/>
      <UnbilledTime clientId={form.values.clientId}/>
    </CommandForm>
  )
}

// The time booked on the client that no invoice covers yet: Invoicing keeps it from the time-tracking module's
// TimeBooked events, so it reads its own table, not the module's.
function UnbilledTime({clientId}: { readonly clientId: string }) {
  const labels = useLabels()
  const client = useInvoicingClient()
  const unbilled = useQuery({
    queryKey: ["invoices.unbilledTime", {clientId}],
    queryFn: ({signal}) => client.call("invoices.unbilledTime", {clientId}, {signal}),
    enabled: clientId !== "",
  })
  if (unbilled.data === undefined || unbilled.data.minutes === 0) return null
  return (
    <p className="text-sm text-muted-foreground">
      {labels.t("invoicing.invoices.unbilled", {duration: formatDuration(unbilled.data.minutes)})}
    </p>
  )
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
