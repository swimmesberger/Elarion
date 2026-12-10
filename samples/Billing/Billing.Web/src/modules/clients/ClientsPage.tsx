import {PageHeader} from "@swimmesberger/elarion-ui"
import {ClientsTable} from "./components/ClientsTable"
import {CreateClientDialog} from "./components/CreateClientDialog"

export function ClientsPage() {
  return (
    <section className="max-w-3xl">
      <PageHeader title="Clients" actions={<CreateClientDialog/>}/>
      <ClientsTable/>
    </section>
  )
}
