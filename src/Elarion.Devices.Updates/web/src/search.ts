// What the application's search finds of this module: a rollout by its exact id, or a release by its. The page shows all of both,
// so a hit leads to the page.
import {isId} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {createDeviceUpdatesClient} from "./generated/module-client.js"
import {Modules, Permissions} from "./generated/vocabulary.js"
import type {Release} from "./types.js"

export async function searchDeviceUpdates(text: string, {signal, transport, can}: SearchContext): Promise<readonly SearchResult[]> {
  if (!isId(text)) return []
  const client = createDeviceUpdatesClient(transport)
  const id = text.toLowerCase()
  const [rollouts, releases] = await Promise.all([
    client.call("deviceUpdates.rollouts.list", {}, {signal}),
    can(Permissions["deviceUpdates.releases"].list) ? client.call("deviceUpdates.releases.list", {}, {signal}) : {items: []},
  ])
  const found = rollouts.items.find((rollout) => rollout.id === id)?.release ?? releases.items.find((release) => release.id === id)
  return found === undefined ? [] : [hit(id, found)]
}

function hit(id: string, {kind, version}: Release): SearchResult {
  return {id, title: `${kind} ${version}`, to: "~/", module: Modules.DeviceUpdates}
}
