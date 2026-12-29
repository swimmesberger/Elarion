// The runs that match the filter of the page's address, newest first a page at a time, with what each waits for or failed at,
// and a change of all of them (spec 0165, FR-013, FR-014, FR-020 and FR-025).
import {useMemo} from "react"
import {DataTable, defineColumns, EmptyState, PageHeader, RefreshButton} from "@swimmesberger/elarion-ui"
import {shorten, type Labels} from "@swimmesberger/elarion-ui-headless"
import {ShellLink, useCanCall, useLabels, useList, useListFilter} from "@swimmesberger/elarion-ui-headless/react"
import {toFilter, type RunsAddress} from "./address.js"
import {FilterForm} from "./FilterForm.js"
import {useWorkflowsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {ManyAtOnce} from "./ManyAtOnce.js"
import {RunBadge, Time, WorkflowsError} from "./parts.js"
import {useFollowRuns, useWorkflows} from "./queries.js"
import type {Run} from "./types.js"
import {has, retentionText, waitText, workflowTitle} from "./words.js"

export function RunsPage({address, onAddress}: {
  readonly address: RunsAddress
  /** Moves to the page with another filter in its address. */
  readonly onAddress: (address: RunsAddress) => void
}) {
  const client = useWorkflowsClient()
  const labels = useLabels()
  const asked = JSON.stringify(address)
  // Made once for an address: the time of a trace reaches up to now.
  const filter = useMemo(() => toFilter(JSON.parse(asked) as RunsAddress), [asked])
  const list = useList(client, "workflows.runs.list", {paging: "keyset", initial: {filters: {filter}}})
  useListFilter(list, "filter", filter)
  useFollowRuns()
  const {data: workflows} = useWorkflows()
  const mayListWorkflows = useCanCall(client, "workflows.list").allowed
  const mayGet = useCanCall(client, "workflows.runs.get").allowed
  const hasTenants = list.page.rows.some(({tenantId}) => has(tenantId))

  const columns = defineColumns<Run>((c) => [
    c.custom("key", {
      label: "workflows.runs.column.key", className: "min-w-44 max-w-xs whitespace-normal",
      cell: (run) => mayGet
        ? <ShellLink module={Modules.Workflows} to="~/runs/$runId" params={{runId: run.id}} className="font-medium wrap-anywhere underline-offset-4 hover:underline">{run.key}</ShellLink>
        : <span className="wrap-anywhere">{run.key}</span>,
    }),
    c.custom("workflow", {label: "workflows.runs.column.workflow", cell: (run) => <span title={run.workflow}>{workflowTitle(labels, run.workflow)}</span>}),
    ...(hasTenants ? [c.custom("tenantId", {label: "workflows.runs.column.tenant", cell: (run) => run.tenantId ?? labels.t("workflows.none")})] : []),
    c.custom("state", {label: "workflows.runs.column.state", cell: (run) => <RunBadge run={run}/>}),
    c.custom("now", {label: "workflows.runs.column.now", className: "max-w-sm whitespace-normal text-muted-foreground", cell: (run) => <Now run={run}/>}),
    c.relativeTime("startedAt", {label: "workflows.runs.column.startedAt"}),
    c.custom("endedAt", {label: "workflows.runs.column.endedAt", cell: (run) => <Time value={run.endedAt}/>}),
  ])
  return (
    <section>
      <PageHeader
        back={mayListWorkflows && <ShellLink module={Modules.Workflows} to="~/" className="hover:text-foreground">{labels.t("workflows.title")}</ShellLink>}
        title={labels.t("workflows.runs.title")}
        description={labels.t("workflows.runs.description")}
        actions={<RefreshButton fetching={list.isFetching} onClick={list.refetch}/>}
      />
      <FilterForm address={address} list={workflows} onAddress={onAddress}/>
      <ManyAtOnce key={asked} address={address} filter={filter}/>
      {has(list.error) && list.error.code.startsWith("workflows.")
        ? <WorkflowsError error={list.error} onRetry={list.refetch}/>
        : (
          <DataTable
            list={list} columns={columns} label={labels.t("workflows.runs.title")}
            empty={<EmptyState className="border-0" title={labels.t(emptyKey(address))} description={retentionText(labels, workflows)}/>}
          />
        )}
    </section>
  )
}

// What an empty list means: with a state, and at most a workflow beside it, that no run is in that state.
function emptyKey({state, workflow: _workflow, ...rest}: RunsAddress): string {
  if (Object.keys(rest).length > 0) return "workflows.runs.empty.filter"
  if (state !== undefined) return `workflows.runs.empty.${state}`
  return _workflow === undefined ? "workflows.runs.empty" : "workflows.runs.empty.filter"
}

function Now({run}: { readonly run: Run }) {
  const labels = useLabels()
  const [text, more] = situationOf(labels, run)
  if (text === undefined) return <>{more ?? labels.t("workflows.none")}</>
  return (
    <span className="flex flex-col">
      <span title={text}>{shorten(text)}</span>
      {more !== undefined && <span className="text-xs">{more}</span>}
    </span>
  )
}

function situationOf(labels: Labels, run: Run): readonly [string | undefined, string | undefined] {
  const {state, error, trouble, stalledAt, undoIncomplete} = run
  if (state === "Stalled") return [undefined, has(stalledAt) ? labels.t("workflows.stalledSince", {time: labels.formatDateTime(stalledAt)}) : undefined]
  if (has(trouble)) {
    const attempts = labels.formatNumber(trouble.attempts)
    return [error?.message, has(trouble.nextAt)
      ? labels.t("workflows.trouble.next", {attempts, time: labels.formatDateTime(trouble.nextAt)})
      : labels.t("workflows.trouble", {attempts})]
  }
  // A run that was cancelled holds the framework's own words for that, which say no more than its state.
  if (has(run.endedAt)) return [state === "Failed" ? error?.message : undefined, undoIncomplete ? labels.t("workflows.undoIncomplete") : undefined]
  return [waitText(labels, run), undefined]
}
