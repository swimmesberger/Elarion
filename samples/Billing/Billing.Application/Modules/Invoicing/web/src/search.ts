// What the module gives to the shell's search field: the invoices whose number holds what a person typed.
import {isId, isTraceId} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {createInvoicingClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export async function searchInvoices(text: string, {signal, transport}: SearchContext): Promise<readonly SearchResult[]> {
  // An id and a trace belong to other providers, and the operation refuses a longer text.
  if (isId(text) || isTraceId(text) || text.length > 100) return []
  const found = await createInvoicingClient(transport).call("invoices.search", {search: text, size: 5}, {signal})
  return found.items.map(({id, number, status}) => ({
    id, title: number, description: status, to: `~/?${new URLSearchParams({number})}`, module: Modules.Invoicing,
  }))
}
