import {useQuery} from "@tanstack/react-query"
import {billing} from "@/lib/rpc"

/**
 * The clients, for another module's picker. The query key is `[method, params]`, the key the clients table's
 * list uses too, so both share one cache entry and a created client makes both stale.
 */
export function useClients() {
  return useQuery({
    queryKey: ["clients.list", {}],
    queryFn: ({signal}) => billing.call("clients.list", {}, {signal}),
  })
}
