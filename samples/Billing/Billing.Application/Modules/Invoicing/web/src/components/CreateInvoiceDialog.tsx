import {useState} from "react"
import {useCanCall} from "@swimmesberger/elarion-ui-headless/react"
import {Button, Dialog, DialogContent, DialogHeader, DialogTitle, DialogTrigger} from "@swimmesberger/elarion-ui"
import {useInvoicingClient} from "../generated/module-client.js"
import {useSendStatus} from "../hooks/useSendStatus.js"
import {InvoiceForm} from "./InvoiceForm.js"

export function CreateInvoiceDialog() {
  const [open, setOpen] = useState(false)
  const [invoiceId, setInvoiceId] = useState<string>()
  const client = useInvoicingClient()
  const allowed = useCanCall(client, "invoices.create")
  // The email goes out in the background; the dialog's trigger stays mounted, so it follows the invoice.
  useSendStatus(invoiceId)

  if (!allowed.allowed) return null
  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogTrigger asChild>
        <Button>New invoice</Button>
      </DialogTrigger>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>New invoice</DialogTitle>
        </DialogHeader>
        <InvoiceForm
          onCreated={(invoice) => {
            setInvoiceId(invoice.invoiceId)
            setOpen(false)
          }}
        />
      </DialogContent>
    </Dialog>
  )
}
