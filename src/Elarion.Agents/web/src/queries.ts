// What several pages read: every read is a query under the key `[method, params]`, which the generated invalidations of a change name.
import {useQuery} from "@tanstack/react-query"
import {useCanCall} from "@swimmesberger/elarion-ui-headless/react"
import {useIndependentAgentsClient} from "./generated/module-client.js"

/** The agents of the store and the accounts that can become one. There are tens of them, and one is found among them. */
export function useAgents() {
  const client = useIndependentAgentsClient()
  return useQuery({
    queryKey: ["independentAgents.list", {}],
    queryFn: ({signal}) => client.call("independentAgents.list", {}, {signal}),
    enabled: useCanCall(client, "independentAgents.list").allowed,
  })
}

/** What can wake an agent, for a person who may know it. */
export function useOccasions() {
  const client = useIndependentAgentsClient()
  return useQuery({
    queryKey: ["independentAgents.occasions.list", {}],
    queryFn: ({signal}) => client.call("independentAgents.occasions.list", {}, {signal}),
    enabled: useCanCall(client, "independentAgents.occasions.list").allowed,
  })
}

/** The queries a change makes stale beside those the schema names: a task counts in the list of the agents, and the other way round. */
export const ALSO = {also: [["independentAgents.list"], ["independentAgents.occasions.list"], ["independentAgents.tasks.list"]]} as const
