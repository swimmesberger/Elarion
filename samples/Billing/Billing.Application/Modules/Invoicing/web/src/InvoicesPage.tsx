import {PageHeader} from "@swimmesberger/elarion-ui"
import {CreateInvoiceDialog} from "./components/CreateInvoiceDialog.js"
import {InvoicesTable} from "./components/InvoicesTable.js"

export function InvoicesPage() {
  return (
    <section className="max-w-3xl">
      <PageHeader title="Invoices" actions={<CreateInvoiceDialog/>}/>
      <InvoicesTable/>
    </section>
  )
}
