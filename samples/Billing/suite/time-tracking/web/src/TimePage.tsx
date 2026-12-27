// The module's page: the caller's entries in Elarion's data table, paged and sorted by the server, and the sheet that
// books more. Links and texts go through the shell contract; styling is design tokens and Elarion's components only.
import {Button, DataTable, PageHeader, defineColumns} from "@swimmesberger/elarion-ui"
import {formatDuration} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {BookTimeSheet} from "./BookTimeSheet.js"
import {useTimeTrackingClient} from "./generated/module-client.js"
import type {RpcMethods} from "./generated/rpc-types.js"

type Entry = RpcMethods["timeTracking.listEntries"]["result"]["items"][number]

// The sort keys are the handler's (day, target, minutes); a column without one does not sort.
const columns = defineColumns<Entry>((c) => [
  c.date("day", {label: "timeTracking.column.day", sortKey: "day"}),
  c.text("targetName", {label: "timeTracking.column.target", sortKey: "target"}),
  c.text("taskName", {label: "timeTracking.column.task"}),
  c.custom("minutes", {
    label: "timeTracking.column.duration",
    sortKey: "minutes",
    align: "right",
    className: "tabular-nums",
    cell: (entry) => formatDuration(entry.minutes),
  }),
  c.text("note", {label: "timeTracking.column.note", className: "text-muted-foreground"}),
])

export function TimePage() {
  const client = useTimeTrackingClient()
  const labels = useLabels()
  const list = useList(client, "timeTracking.listEntries")
  const mayBook = useCanCall(client, "timeTracking.book")
  return (
    <section className="max-w-4xl">
      <PageHeader
        title={labels.t("timeTracking.page.title")}
        description={labels.t("timeTracking.page.description")}
        actions={mayBook.allowed && <BookTimeSheet trigger={<Button>{labels.t("timeTracking.book.open")}</Button>}/>}
      />
      <DataTable
        list={list}
        columns={columns}
        label={labels.t("timeTracking.table.label")}
        empty={labels.t("timeTracking.table.empty")}
      />
    </section>
  )
}
