// A client's page. It gets its id as a typed prop from its route (ADR-0214, decision 3): the route factory reads
// the params, so this lazily loaded page never touches the router.
import {useQuery} from "@tanstack/react-query"
import {PageHeader, RelatedLinks} from "@swimmesberger/elarion-ui"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useClientsClient} from "./generated/module-client.js"

export function ClientDetailPage({clientId}: { readonly clientId: string }) {
  const {labels} = useShell()
  const client = useClientsClient()
  const detail = useQuery({
    queryKey: ["clients.get", {id: clientId}],
    queryFn: ({signal}) => client.call("clients.get", {id: clientId}, {signal}),
  })
  if (detail.data === undefined) return null
  return (
    <section className="max-w-3xl">
      <PageHeader title={labels.t("clients.detail.title", {number: detail.data.number})}/>
      <p className="text-sm text-muted-foreground">{detail.data.name} · {detail.data.email}</p>
      {/* What other modules have about this client: its audit entries, for a person who may read them. */}
      <RelatedLinks resource="clients" id={clientId} className="mt-4"/>
    </section>
  )
}
