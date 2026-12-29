// The records of a run in their order: its steps, waits and undos, each with its answer, its error and the job it runs as, and the
// way to run the run again from there.
import {Button, JsonBlock, Table, TableBody, TableCell, TableHead, TableHeader, TableRow} from "@swimmesberger/elarion-ui"
import {RecordLink, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {StepBadge, Time} from "./parts.js"
import type {Repairs} from "./repairs.js"
import {Failure} from "./Situation.js"
import type {RunDetails, RunStep} from "./types.js"
import {has, recordTitle} from "./words.js"

export function Steps({details: {run, steps}, repairs}: { readonly details: RunDetails; readonly repairs: Repairs }) {
  const labels = useLabels()
  // A run that succeeded has nothing to repeat: the operation refuses it.
  const mayRepeat = repairs.retryFrom.allowed && run.state !== "Succeeded"
  return (
    <section aria-label={labels.t("workflows.steps")} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{labels.t("workflows.steps")}</h2>
      {steps.length === 0 ? <p className="text-sm text-muted-foreground">{labels.t("workflows.steps.empty")}</p> : (
        <div className="rounded-lg border">
          <Table aria-label={labels.t("workflows.steps")}>
            <TableHeader>
              <TableRow>
                {(["position", "step", "state", "recordedAt", "details"] as const).map((column) => (
                  <TableHead key={column}>{labels.t(`workflows.steps.column.${column}`)}</TableHead>
                ))}
                {mayRepeat && <TableHead><span className="sr-only">{labels.t("elarion.action.actions")}</span></TableHead>}
              </TableRow>
            </TableHeader>
            <TableBody>
              {steps.map((step) => {
                const title = recordTitle(labels, run.workflow, step.name)
                return (
                  <TableRow key={step.name} className="align-top">
                    <TableCell className="align-top tabular-nums">{labels.formatNumber(step.position)}</TableCell>
                    <TableCell className="min-w-36 align-top font-medium wrap-anywhere whitespace-normal" title={step.name}>{title}</TableCell>
                    <TableCell className="align-top"><StepBadge state={step.state}/></TableCell>
                    <TableCell className="align-top"><Time value={step.recordedAt}/></TableCell>
                    <TableCell className="min-w-44 max-w-md align-top whitespace-normal"><Details step={step}/></TableCell>
                    {mayRepeat && (
                      <TableCell className="text-right align-top">
                        <Button
                          type="button" size="sm" variant="outline" disabled={repairs.retryFrom.isPending}
                          aria-label={labels.t("workflows.steps.again.of", {step: title})} onClick={() => repairs.retryFrom.start(step.name)}
                        >
                          {labels.t("workflows.steps.again")}
                        </Button>
                      </TableCell>
                    )}
                  </TableRow>
                )
              })}
            </TableBody>
          </Table>
        </div>
      )}
    </section>
  )
}

function Details({step: {kind, state, until, error, answer, job, stepId}}: { readonly step: RunStep }) {
  const labels = useLabels()
  const said = labels.t(kind === "Signal" ? "workflows.steps.value" : "workflows.steps.answer")
  return (
    <div className="flex flex-col items-start gap-1">
      {has(until) && state === "Waiting" && <span>{labels.t("workflows.steps.until", {time: labels.formatDateTime(until)})}</span>}
      {has(job) && <Job job={job} id={stepId}/>}
      <Failure error={error ?? (state === "Waiting" ? job?.lastError : undefined)}/>
      {has(answer) && (
        <details className="w-full">
          <summary className="cursor-pointer text-muted-foreground">{said}</summary>
          <JsonBlock value={answer} aria-label={said} className="mt-1"/>
        </details>
      )}
    </div>
  )
}

// The job's state is the run's to tell; its page is a link only for a person who may open it (FR-015).
function Job({job, id}: { readonly job: NonNullable<RunStep["job"]>; readonly id: string }) {
  const labels = useLabels()
  return (
    <span className="flex flex-wrap items-baseline gap-x-1.5">
      <span className="text-muted-foreground">{labels.t("workflows.steps.job")}</span>
      <RecordLink resource="jobs" id={id} className="underline underline-offset-4">{job.name}</RecordLink>
      <span>{labels.t("workflows.steps.job.attempts", {state: labels.t(`workflows.jobState.${job.state}`), attempts: labels.formatNumber(job.attempts)})}</span>
      {has(job.dueAt) && <span>{labels.t("workflows.steps.job.due", {time: labels.formatDateTime(job.dueAt)})}</span>}
    </span>
  )
}
