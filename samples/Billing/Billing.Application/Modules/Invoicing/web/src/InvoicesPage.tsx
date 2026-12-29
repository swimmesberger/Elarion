import {Button, PageHeader} from "@swimmesberger/elarion-ui"
import {CreateInvoiceDialog} from "./components/CreateInvoiceDialog.js"
import {InvoicesTable} from "./components/InvoicesTable.js"

export interface InvoicesPageProps {
  /** The one invoice the address names; every invoice without it. */
  readonly number?: string | undefined
  readonly onShowAll: () => void
}

export function InvoicesPage({number, onShowAll}: InvoicesPageProps) {
  return (
    <section className="max-w-3xl">
      <PageHeader title="Invoices" actions={<CreateInvoiceDialog/>}/>
      {number !== undefined && <Button variant="outline" size="sm" className="mb-3" onClick={onShowAll}>Show all invoices</Button>}
      <InvoicesTable number={number}/>
    </section>
  )
}
