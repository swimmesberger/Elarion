// The Clients module's UI entry for a link from another module's page (ADR-0214, decision 3): it names its own
// module and its own path, so the shell's navigation resolves it against wherever the application mounted Clients;
// the caller never spells a Clients URL. Without children it shows the client's number and name, read through the
// module's own clients.list, which every link on a page shares.
import type {ReactNode} from "react"
import {useQuery} from "@tanstack/react-query"
import {useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useClientsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export interface ClientLinkProps {
  readonly clientId: string
  readonly className?: string
  /** What the link shows; the client's number and name when omitted. */
  readonly children?: ReactNode
}

export function ClientLink({clientId, className, children}: ClientLinkProps) {
  const {navigation} = useShell()
  const name = useClientName(clientId, children === undefined)
  return (
    <navigation.Link module={Modules.Clients} to="~/$clientId" params={{clientId}} className={className}>
      {children ?? name ?? clientId}
    </navigation.Link>
  )
}

function useClientName(clientId: string, enabled: boolean): string | undefined {
  const client = useClientsClient()
  const clients = useQuery({
    queryKey: ["clients.list", {}],
    queryFn: ({signal}) => client.call("clients.list", {}, {signal}),
    enabled,
  })
  const row = clients.data?.clients.find((candidate) => candidate.id === clientId)
  return row === undefined ? undefined : `${row.number} · ${row.name}`
}
