// What the module gives to the shell's search field: the clients that hold what a person typed.
import {isId, isTraceId} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {createClientsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export async function searchClients(text: string, {signal, transport}: SearchContext): Promise<readonly SearchResult[]> {
  // An id and a trace belong to other providers, and the operation refuses a longer text.
  if (isId(text) || isTraceId(text) || text.length > 100) return []
  const found = await createClientsClient(transport).call("clients.search", {search: text, size: 5}, {signal})
  // The field has no place to say that a client only resembles the text; the clients page does.
  if (found.similar) return []
  return found.items.map(({id, name, number}) => ({
    id, title: name, description: number, to: "~/$clientId", module: Modules.Clients, params: {clientId: id},
  }))
}
