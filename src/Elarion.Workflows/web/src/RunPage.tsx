// One run (`workflows.runs.get`): why it does not go on, what the operator may do about it, its steps, the signals it keeps and its
// input (spec 0165, FR-025 to FR-027). It follows the run without a reload.
import {useState, type ReactNode} from "react"
import {Button, CopyButton, Fact, Facts, JsonBlock, PageHeader, QueryState, RefreshButton, RelatedLinks} from "@swimmesberger/elarion-ui"
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {ShellLink, useCanCall, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {pathTo} from "./address.js"
import {useWorkflowsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {RunBadge, Time, WorkflowsError} from "./parts.js"
import {useFollowRun, useRun, useWorkflows, workflowOf} from "./queries.js"
import {useRepairs, type Repairs, type Said} from "./repairs.js"
import {Signals} from "./Signals.js"
import {Situation} from "./Situation.js"
import {Steps} from "./Steps.js"
import type {RunDetails, Workflow} from "./types.js"
import {errorText, firstUndone, has, isOpen, recordTitle, retentionText, signalTitle, workflowTitle} from "./words.js"

export function RunPage({runId}: { readonly runId: string }) {
  const client = useWorkflowsClient()
  const labels = useLabels()
  const query = useRun(runId)
  useFollowRun(runId)
  const {data: workflows} = useWorkflows()
  const mayListRuns = useCanCall(client, "workflows.runs.list").allowed
  const run = query.data?.run
  // A run that ended is deleted after a time, which is the likely reason that an address no longer leads to one.
  const message = (error: unknown) => classifyError(error).code === "workflows.not_found"
    ? [labels.t("workflows.error.notFound"), retentionText(labels, workflows)].filter(has).join(" ")
    : errorText(error)
  return (
    <section>
      <PageHeader
        back={mayListRuns && <ShellLink module={Modules.Workflows} to="~/runs" className="hover:text-foreground">{labels.t("workflows.run.back")}</ShellLink>}
        title={run?.key ?? labels.t("workflows.run.title")}
        status={run !== undefined && <RunBadge run={run}/>}
        description={run !== undefined && workflowTitle(labels, run.workflow)}
        meta={<span className="font-mono text-xs wrap-anywhere">{runId}</span>}
        actions={<RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>}
      />
      <QueryState query={query} message={message}>
        {(details) => <Details details={details} workflow={workflowOf(workflows, details.run.workflow)} mayListRuns={mayListRuns}/>}
      </QueryState>
    </section>
  )
}

function Details({details, workflow, mayListRuns}: {
  readonly details: RunDetails
  readonly workflow: Workflow | undefined
  readonly mayListRuns: boolean
}) {
  const labels = useLabels()
  const [said, say] = useState<Said>({})
  const repairs = useRepairs(details, say)
  const {run, dueAt, traceId, input, keptSignals} = details
  const title = workflowTitle(labels, run.workflow)
  return (
    <div className="flex flex-col gap-6">
      <Situation details={details}/>
      <Actions details={details} repairs={repairs} say={say}/>
      {(said.text !== undefined || said.error !== undefined) && (
        <div>
          {said.text !== undefined && <p role="status" className="text-sm">{labels.t(said.text)}</p>}
          <WorkflowsError compact error={said.error}/>
        </div>
      )}
      {repairs.dialogs}
      <Signals run={run} workflow={workflow} say={say}/>
      <RelatedLinks resource="workflows.runs" id={run.id} traceId={traceId} at={run.startedAt}/>
      <Facts>
        <Fact label="workflows.run.workflow">
          {mayListRuns
            ? <ShellLink module={Modules.Workflows} to={pathTo({workflow: run.workflow})} className="underline-offset-4 hover:underline">{title}</ShellLink>
            : title}
        </Fact>
        <Fact label="workflows.run.key">{run.key}</Fact>
        {has(run.tenantId) && <Fact label="workflows.run.tenant">{run.tenantId}</Fact>}
        <Fact label="workflows.run.startedAt"><Time value={run.startedAt}/></Fact>
        {has(dueAt) && <Fact label="workflows.run.dueAt"><Time value={dueAt}/></Fact>}
        {has(run.endedAt) && <Fact label="workflows.run.endedAt"><Time value={run.endedAt}/></Fact>}
        {has(traceId) && (
          <Fact label="workflows.run.trace" action={<CopyButton text={traceId} what="workflows.run.trace.what"/>}>
            <span className="font-mono text-xs wrap-anywhere">{traceId}</span>
          </Fact>
        )}
      </Facts>
      <Steps details={details} repairs={repairs}/>
      {keptSignals.length > 0 && (
        <Part title={labels.t("workflows.signal.kept")}>
          <p className="text-sm text-muted-foreground">{labels.t("workflows.signal.kept.description")}</p>
          <ul className="flex flex-col gap-3">
            {keptSignals.map(({name, sentAt, value}, index) => (
              <li key={index} className="flex flex-col gap-1 text-sm">
                <span>
                  <span className="font-medium">{signalTitle(labels, run.workflow, name)}</span>{" "}
                  <span className="text-muted-foreground">{labels.t("workflows.signal.sentAt", {time: labels.formatDateTime(sentAt)})}</span>
                </span>
                <JsonBlock value={value} aria-label={name}/>
              </li>
            ))}
          </ul>
        </Part>
      )}
      <Part title={labels.t("workflows.run.input")}><JsonBlock value={input}/></Part>
    </div>
  )
}

function Part({title, children}: { readonly title: string; readonly children: ReactNode }) {
  return (
    <section aria-label={title} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{title}</h2>
      {children}
    </section>
  )
}

// What can be done with the run as it stands, each for a caller who may do it.
function Actions({details: {run, steps, stall}, repairs, say}: {
  readonly details: RunDetails
  readonly repairs: Repairs
  readonly say: (said: Said) => void
}) {
  const labels = useLabels()
  const shell = useShell()
  const cancel = useCommand(useWorkflowsClient(), "workflows.runs.cancel", {
    notifyErrors: false,
    invalidate: {also: [["workflows.list"]]},
    onSuccess: ({outcome}) => say({text: `workflows.cancel.outcome.${outcome}`}),
    onError: (error) => say({error}),
  })
  const open = isOpen(run)
  const undone = open ? undefined : firstUndone(steps)
  const goesOn = run.state === "Failed" || run.state === "Cancelled" || has(run.trouble)
  const {retry, retryFrom, acceptChange} = repairs

  async function confirmCancel(kind: "cancel" | "cancelUndo") {
    say({})
    const confirmed = await shell.confirm({
      title: labels.t(`workflows.${kind}.confirm.title`),
      description: labels.t(`workflows.${kind}.confirm.description`),
      confirmLabel: labels.t(`workflows.${kind}.action`),
      cancelLabel: labels.t("workflows.cancel.keep"),
      destructive: true,
    })
    if (confirmed) void cancel.submit({id: run.id, undo: kind === "cancelUndo"})
  }

  const buttons = [
    goesOn && undone === undefined && retry.allowed && (
      <Button key="retry" type="button" size="sm" disabled={retry.isPending} onClick={retry.start}>{labels.t("workflows.retry.action")}</Button>
    ),
    // What was undone has to be done again: the operation refuses to go on after it.
    goesOn && undone !== undefined && retryFrom.allowed && (
      <Button key="retryFrom" type="button" size="sm" disabled={retryFrom.isPending} onClick={() => retryFrom.start(undone)}>
        {labels.t("workflows.steps.again.of", {step: recordTitle(labels, run.workflow, undone)})}
      </Button>
    ),
    // A run whose input cannot be read stalled at no step, and the operation refuses it.
    run.state === "Stalled" && has(stall?.position) && acceptChange.allowed && (
      <Button key="acceptChange" type="button" size="sm" disabled={acceptChange.isPending} onClick={acceptChange.start}>
        {labels.t("workflows.acceptChange.action")}
      </Button>
    ),
    ...(["cancel", "cancelUndo"] as const).map((kind) => open && cancel.allowed.allowed && (
      <Button key={kind} type="button" size="sm" variant="outline" disabled={cancel.isPending} onClick={() => void confirmCancel(kind)}>
        {labels.t(`workflows.${kind}.action`)}
      </Button>
    )),
  ].filter((button) => button !== false)
  return buttons.length === 0 ? null : <div className="flex flex-wrap gap-2">{buttons}</div>
}
