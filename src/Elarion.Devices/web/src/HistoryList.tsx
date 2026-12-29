// What happened to a device, newest first: what Elarion saw, in the page's words, and what the device reported, in its own.
import {JsonBlock, QueryState} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {HistoryEntry} from "./types.js"
import {Part} from "./Part.js"
import {More, usePagedList} from "./pages.js"
import {devicesErrorText, DeviceTime, has} from "./parts.js"

const PAGE = 20

export function HistoryList({deviceId}: { readonly deviceId: string }) {
  const client = useDevicesClient()
  const labels = useLabels()
  const list = usePagedList("devices.history", {id: deviceId}, (before: number | undefined, signal) =>
    client.call("devices.history", {id: deviceId, before, limit: PAGE}, {signal}))
  return (
    <Part title="devices.history">
      <QueryState query={list.query} message={devicesErrorText}>
        {(entries) => entries.length === 0
          ? <p className="text-sm text-muted-foreground">{labels.t("devices.history.empty")}</p>
          : <ol className="flex flex-col divide-y rounded-md border">{entries.map((entry) => <Entry key={entry.id} entry={entry}/>)}</ol>}
      </QueryState>
      <div><More list={list} label="devices.history.more"/></div>
    </Part>
  )
}

function Entry({entry}: { readonly entry: HistoryEntry }) {
  const labels = useLabels()
  const key = `devices.history.${entry.kind}`
  const isOwn = entry.source === "Elarion"
  return (
    <li className="flex flex-col gap-1 px-3 py-2 text-sm">
      <span className="flex flex-wrap items-baseline justify-between gap-x-4">
        <span className={isOwn ? "font-medium" : "font-mono text-xs"}>{isOwn && labels.has(key) ? labels.t(key) : entry.kind}</span>
        <span className="text-muted-foreground"><DeviceTime value={entry.deviceAt ?? entry.at}/></span>
      </span>
      {has(entry.message) && <span className="whitespace-pre-wrap wrap-anywhere">{entry.message}</span>}
      {has(entry.data) && <JsonBlock value={entry.data}/>}
    </li>
  )
}
