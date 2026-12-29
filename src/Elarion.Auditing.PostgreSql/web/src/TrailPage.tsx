// The entries of the audit trail that match the filter of the page's address, newest first a page at a time (spec 0164, FR-031).
// Every read leaves an entry, so nothing is read that nobody asked for: no polling, no read when the window gets the focus.
import {useState} from "react"
import {skipToken, useQuery} from "@tanstack/react-query"
import {Download} from "lucide-react"
import {Button, DataTable, defineColumns, EmptyState, ErrorState, PageHeader, RefreshButton} from "@swimmesberger/elarion-ui"
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import {ShellLink, useCanCall, useLabels, useList, useListFilter, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {toFilter, type TrailAddress} from "./address.js"
import {ExportDialog} from "./ExportDialog.js"
import {FilterForm} from "./FilterForm.js"
import {useAuditTrailClient} from "./generated/module-client.js"
import {Modules, Permissions} from "./generated/vocabulary.js"
import {actionName, has, OutcomeBadge, Person, RecordName, refusalText} from "./names.js"
import {Status} from "./Status.js"
import type {TrailItem, TrailPageResult} from "./types.js"

export function TrailPage({address, onAddress}: {
  readonly address: TrailAddress
  /** Moves to the page with another filter in its address. */
  readonly onAddress: (address: TrailAddress) => void
}) {
  const client = useAuditTrailClient()
  const labels = useLabels()
  const {capabilities} = useShell()
  const [exporting, setExporting] = useState(false)
  const filter = toFilter(address)
  const list = useList(client, "auditTrail.list", {paging: "keyset", requeryOnFocus: false, initial: {filters: {filter}}})
  useListFilter(list, "filter", filter)
  // The page the list has read, for the time it looked at.
  const {data: result} = useQuery<TrailPageResult>({queryKey: [list.method, list.params], queryFn: skipToken})
  const mayGet = useCanCall(client, "auditTrail.get").allowed
  // Without a tenant and the permission for all of them nothing here answers, whatever the filter.
  const refusal = refusalText(list.error)

  const columns = defineColumns<TrailItem>((c) => [
    c.custom("occurredAt", {
      label: "auditTrail.column.at",
      cell: (item) => {
        const time = <time dateTime={item.occurredAt}>{labels.formatDateTime(item.occurredAt, {timeStyle: "medium"})}</time>
        return mayGet
          ? <ShellLink module={Modules.AuditTrail} to="~/$entryId" params={{entryId: item.id}} className="font-medium underline-offset-4 hover:underline">{time}</ShellLink>
          : time
      },
    }),
    c.custom("person", {label: "auditTrail.column.person", cell: (item) => <Person item={item}/>}),
    c.custom("action", {label: "auditTrail.column.action", cell: (item) => <span title={item.action}>{actionName(labels, item.action)}</span>}),
    c.custom("record", {
      label: "auditTrail.column.record", className: "max-w-xs whitespace-normal",
      cell: (item) => <RecordName resource={item.resource} id={item.resourceId}/>,
    }),
    c.custom("outcome", {label: "auditTrail.column.outcome", cell: (item) => <OutcomeBadge outcome={item.outcome}/>}),
    c.number("changeCount", {label: "auditTrail.column.changes", align: "right", className: "tabular-nums"}),
  ])

  return (
    <section>
      <PageHeader
        title={labels.t("auditTrail.title")}
        description={labels.t("auditTrail.description")}
        actions={
          <>
            <RefreshButton fetching={list.isFetching} onClick={list.refetch}/>
            {refusal === undefined && capabilities.hasPermission(Permissions.auditTrail.export) && (
              <Button type="button" size="sm" variant="outline" onClick={() => setExporting(true)}>
                <Download aria-hidden/>
                {labels.t("auditTrail.export")}
              </Button>
            )}
          </>
        }
      />
      <Status/>
      <FilterForm address={address} onAddress={onAddress}/>
      {result !== undefined && (
        <p className="mb-2 flex flex-wrap items-center gap-x-2 text-sm text-muted-foreground">
          {timeText(labels, "auditTrail.list", result, address)}
          {result.readsLeftOut && (
            <>
              <span>{labels.t("auditTrail.list.readsLeftOut")}</span>
              <Button type="button" variant="link" size="sm" className="h-auto p-0" onClick={() => onAddress({...address, reads: true})}>
                {labels.t("auditTrail.list.showReads")}
              </Button>
            </>
          )}
        </p>
      )}
      {refusal !== undefined
        ? <ErrorState error={list.error} message={refusal}/>
        : (
          <DataTable
            list={list}
            columns={columns}
            label={labels.t("auditTrail.list")}
            empty={result !== undefined && <EmptyState className="border-0" title={timeText(labels, "auditTrail.list.empty", result, address)}/>}
          />
        )}
      <ExportDialog address={address} open={exporting} onOpenChange={setExporting}/>
    </section>
  )
}

// The time the list looked at: the server says from when, the filter until when.
function timeText(labels: Labels, group: "auditTrail.list" | "auditTrail.list.empty", {from}: TrailPageResult, {before}: TrailAddress): string {
  const time = (value: string) => labels.formatDateTime(value)
  if (has(from)) {
    return before === undefined
      ? labels.t(`${group}.since`, {from: time(from)})
      : labels.t(`${group}.between`, {from: time(from), before: time(before)})
  }
  return before === undefined ? labels.t(`${group}.all`) : labels.t(`${group}.until`, {before: time(before)})
}
