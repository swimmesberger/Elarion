// The Invoicing side of the cross-module row action: mounted by the Clients table (through the
// clientRowActions point) with the row's client already picked, so the form skips the client selector.
// This file loads lazily on first use: it lives in Invoicing's chunk, not in Clients'.
import {Dialog, DialogContent, DialogHeader, DialogTitle} from "@swimmesberger/elarion-ui"
import type {ContextOf} from "@swimmesberger/elarion-contributions"
import {clientRowActions} from "@billing/clients"
import {InvoiceForm} from "./InvoiceForm.js"

// ContextOf single-sources the props from the point's declaration: if Clients evolves what its slot
// supplies, this component's signature follows, so the payload and the slot site can't drift.
export function CreateInvoiceForClient({client, onClose}: ContextOf<typeof clientRowActions>) {
  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>New invoice for {client.name}</DialogTitle>
        </DialogHeader>
        <InvoiceForm clientId={client.id} onCreated={onClose}/>
      </DialogContent>
    </Dialog>
  )
}
