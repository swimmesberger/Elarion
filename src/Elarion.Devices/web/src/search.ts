// What the application's search finds of this module: a device by its exact id. The devices page searches names and hardware
// ids; the server is asked here only for a text that is an id.
import {isId, unlessMissing} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {createDevicesClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export async function searchDevices(text: string, {signal, transport}: SearchContext): Promise<readonly SearchResult[]> {
  if (!isId(text)) return []
  const found = await unlessMissing(createDevicesClient(transport).call("devices.get", {id: text}, {signal}))
  if (found === undefined) return []
  const {id, name, kind} = found.device
  return [{id, title: name, description: kind, to: "~/$deviceId", module: Modules.Devices, params: {deviceId: id}}]
}
