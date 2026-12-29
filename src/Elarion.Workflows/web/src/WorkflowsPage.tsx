// The workflows of the application with their signals, their schedule and how their runs stand (spec 0165, FR-012 and FR-025).
// Each number leads to the runs it counts.
import {useQuery} from "@tanstack/react-query"
import {Workflow as WorkflowIcon} from "lucide-react"
import {
  Badge, buttonVariants, EmptyState, PageHeader, QueryState, RefreshButton, Table, TableBody, TableCell, TableHead, TableHeader, TableRow,
} from "@swimmesberger/elarion-ui"
import {formatTimeSpan} from "@swimmesberger/elarion-ui-headless"
import {RecordLink, ShellLink, useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {pathTo, type StateChoice} from "./address.js"
import {useWorkflowsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {Time} from "./parts.js"
import {useFollowWorkflows, useWorkflows} from "./queries.js"
import type {Workflow, WorkflowList, WorkflowSchedule} from "./types.js"
import {errorText, has, retentionText, signalTitle, workflowTitle} from "./words.js"

const HOW_TO_WRITE = "https://elarion.wimmesberger.dev/docs/capabilities/workflows"
const LINK = "underline-offset-4 hover:underline"

export function WorkflowsPage() {
  const client = useWorkflowsClient()
  const labels = useLabels()
  const query = useWorkflows()
  useFollowWorkflows()
  const mayListRuns = useCanCall(client, "workflows.runs.list").allowed
  return (
    <section>
      <PageHeader
        title={labels.t("workflows.title")}
        description={labels.t("workflows.description")}
        actions={
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {mayListRuns && (
              <ShellLink module={Modules.Workflows} to="~/runs" className={buttonVariants({variant: "outline", size: "sm"})}>
                {labels.t("workflows.allRuns")}
              </ShellLink>
            )}
          </>
        }
      />
      <QueryState query={query} message={errorText}>
        {(list) => list.workflows.length === 0
          ? (
            <EmptyState
              icon={WorkflowIcon} title={labels.t("workflows.empty")}
              action={<a href={HOW_TO_WRITE} target="_blank" rel="noreferrer" className="text-sm underline underline-offset-4">{labels.t("workflows.empty.how")}</a>}
            />
          )
          : <Workflows list={list} mayListRuns={mayListRuns}/>}
      </QueryState>
    </section>
  )
}

function Workflows({list, mayListRuns}: { readonly list: WorkflowList; readonly mayListRuns: boolean }) {
  const labels = useLabels()
  const {workflows} = list
  const counted = workflows.some(({runs}) => has(runs))
  return (
    <div className="flex flex-col gap-4">
      {counted ? <NoRuns workflows={workflows} mayListRuns={mayListRuns}/> : <p className="text-sm text-muted-foreground">{labels.t("workflows.perTenant")}</p>}
      <div className="rounded-lg border">
        <Table aria-label={labels.t("workflows.title")}>
          <TableHeader>
            <TableRow>
              <TableHead>{labels.t("workflows.column.workflow")}</TableHead>
              <TableHead>{labels.t("workflows.column.signals")}</TableHead>
              <TableHead>{labels.t("workflows.column.schedule")}</TableHead>
              {counted && (["running", "inTrouble", "stalled", "failed"] as const).map((column) => (
                <TableHead key={column} className="text-right">{labels.t(`workflows.column.${column}`)}</TableHead>
              ))}
            </TableRow>
          </TableHeader>
          <TableBody>
            {workflows.map((workflow) => <Row key={workflow.name} {...{workflow, counted, mayListRuns}}/>)}
          </TableBody>
        </Table>
      </div>
      <p className="text-sm text-muted-foreground">{retentionText(labels, list)}</p>
    </div>
  )
}

function Row({workflow, counted, mayListRuns}: { readonly workflow: Workflow; readonly counted: boolean; readonly mayListRuns: boolean }) {
  const labels = useLabels()
  const {name, module, isKnown, formerNames, signals, schedule, runs} = workflow
  const title = workflowTitle(labels, name)
  const count = (state: StateChoice, amount: number | undefined) => (
    <TableCell key={state} className="text-right align-top tabular-nums">
      <Count {...{title, state, amount}} to={mayListRuns ? pathTo({workflow: name, state}) : undefined}/>
    </TableCell>
  )
  return (
    <TableRow>
      <TableCell className="align-top">
        <div className="flex flex-col items-start gap-1">
          <span className="font-medium">
            {mayListRuns ? <ShellLink module={Modules.Workflows} to={pathTo({workflow: name})} className={LINK}>{title}</ShellLink> : title}
          </span>
          {(title !== name || has(module)) && (
            <span className="text-xs text-muted-foreground">{[title !== name ? name : undefined, module].filter(has).join(" · ")}</span>
          )}
          {!isKnown && <Badge variant="warning">{labels.t("workflows.unknown")}</Badge>}
          {formerNames.length > 0 && <span className="text-xs text-muted-foreground">{labels.t("workflows.formerNames", {names: formerNames.join(", ")})}</span>}
        </div>
      </TableCell>
      <TableCell className="align-top whitespace-normal">
        {signals.length === 0 ? labels.t("workflows.none") : signals.map((signal) => signalTitle(labels, name, signal.name)).join(", ")}
      </TableCell>
      <TableCell className="align-top">{has(schedule) ? <Schedule schedule={schedule}/> : labels.t("workflows.none")}</TableCell>
      {counted && [
        count("Running", has(runs) ? runs.open - runs.stalled : undefined), count("InTrouble", runs?.inTrouble),
        count("Stalled", runs?.stalled), count("Failed", runs?.failed),
      ]}
    </TableRow>
  )
}

function Count({title, state, amount, to}: {
  readonly title: string
  readonly state: StateChoice
  readonly amount: number | undefined
  readonly to: string | undefined
}) {
  const labels = useLabels()
  if (amount === undefined) return <>{labels.t("workflows.none")}</>
  const count = labels.formatNumber(amount)
  if (amount === 0) return <span className="text-muted-foreground">{count}</span>
  if (to === undefined) return <>{count}</>
  return (
    <ShellLink
      module={Modules.Workflows} to={to} className="font-medium underline underline-offset-4"
      aria-label={labels.t("workflows.count.show", {count, workflow: title, state: labels.t(`workflows.state.${state}`)})}
    >
      {count}
    </ShellLink>
  )
}

// Its plan is a link to the jobs page, which pauses it and runs it now, for a person who may open that.
function Schedule({schedule: {name, cron, timeZone, every, nextAt, pausedAt}}: { readonly schedule: WorkflowSchedule }) {
  const labels = useLabels()
  const plan = has(cron)
    ? [cron, timeZone].filter(has).join(" · ")
    : has(every) ? labels.t("workflows.schedule.every", {time: formatTimeSpan(every, labels, "long")}) : name
  return (
    <div className="flex flex-col items-start gap-1">
      <RecordLink resource="jobs.schedules" id={name} className={LINK}>{plan}</RecordLink>
      {has(pausedAt)
        ? <Badge variant="warning">{labels.t("workflows.schedule.paused")}</Badge>
        : has(nextAt) && <span className="text-xs text-muted-foreground">{labels.t("workflows.schedule.next")} <Time value={nextAt}/></span>}
    </div>
  )
}

// The numbers say nothing of the runs that succeeded: one run is asked for before the page says that there is none.
function NoRuns({workflows, mayListRuns}: { readonly workflows: readonly Workflow[]; readonly mayListRuns: boolean }) {
  const client = useWorkflowsClient()
  const labels = useLabels()
  const params = {size: 1}
  const {data} = useQuery({
    queryKey: ["workflows.runs.list", params],
    queryFn: ({signal}) => client.call("workflows.runs.list", params, {signal}),
    enabled: mayListRuns && workflows.every(({runs}) => !has(runs) || runs.open + runs.failed === 0),
  })
  return data?.items.length === 0 ? <p role="status" className="text-sm">{labels.t("workflows.noRuns")}</p> : null
}
