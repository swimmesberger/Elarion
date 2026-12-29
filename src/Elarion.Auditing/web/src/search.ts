// What the application's search finds of this module: the entries of a trace, by the trace id an error message shows. The search
// leaves an entry as every read does, so it asks for nothing but a trace id.
import {isTraceId} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {pathTo} from "./address.js"
import {createAuditTrailClient} from "./generated/module-client.js"
import {Modules, Permissions} from "./generated/vocabulary.js"

const MOST = 5

export async function searchAuditTrail(text: string, {signal, transport, can}: SearchContext): Promise<readonly SearchResult[]> {
  if (!isTraceId(text)) return []
  const trace = text.toLowerCase()
  const {items} = await createAuditTrailClient(transport).call("auditTrail.list", {filter: {traceId: trace}, size: MOST}, {signal})
  const module = Modules.AuditTrail
  return items.map(({id, action, resource, resourceId}) => ({
    id, title: action, description: [resource, resourceId].filter((part) => part !== null && part !== undefined).join(" "),
    ...(can(Permissions.auditTrail.get) ? {to: "~/$entryId", module, params: {entryId: id}} : {to: pathTo({trace}), module}),
  }))
}
