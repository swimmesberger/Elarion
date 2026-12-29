// Why a run does not go on, in the operator's words, above everything else of its page (SC-002): what it waits for, what it
// failed at and when it is tried again, or that its steps no longer fit the code or its input cannot be read.
import type {ReactNode} from "react"
import {Alert} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {Records} from "./repairs.js"
import type {RunDetails, RunError} from "./types.js"
import {firstUndone, has, isOpen, waitText} from "./words.js"

export function Situation({details}: { readonly details: RunDetails }) {
  const labels = useLabels()
  const {run, stall, cancelRequested, undoing, steps} = details
  const time = (value: string) => labels.formatDateTime(value)
  const waits = waitText(labels, run)
  const ending: ReactNode = isOpen(run) && (
    <>
      {cancelRequested && <p>{labels.t("workflows.run.cancelRequested")}</p>}
      {undoing && <p>{labels.t("workflows.run.undoing")}</p>}
    </>
  )
  if (run.state === "Stalled") {
    const title = has(stall) && !has(stall.position) ? "workflows.run.stalled.input" : "workflows.run.stalled"
    return (
      <Alert variant="warning" title={labels.t(title, {time: has(run.stalledAt) ? time(run.stalledAt) : ""})}>
        <div className="flex flex-col gap-2">
          {has(stall) && <p>{stall.reason}</p>}
          <p>{labels.t("workflows.run.stalled.itself")}</p>
          {has(stall) && stall.repeats.length > 0 && (
            <>
              <p>{labels.t("workflows.run.stalled.repeats")}</p>
              <Records names={stall.repeats} details={details}/>
            </>
          )}
          {ending}
        </div>
      </Alert>
    )
  }
  if (has(run.trouble)) {
    const attempts = labels.formatNumber(run.trouble.attempts)
    return (
      <Alert variant="warning" title={labels.t("workflows.run.trouble")}>
        <Failure error={run.error}/>
        <p>
          {has(run.trouble.nextAt)
            ? labels.t("workflows.run.trouble.next", {attempts, time: time(run.trouble.nextAt)})
            : labels.t("workflows.run.trouble.now", {attempts})}
        </p>
        {ending}
      </Alert>
    )
  }
  if (run.state === "Failed" || run.state === "Cancelled") {
    return (
      <Alert variant={run.state === "Failed" ? "destructive" : "default"} title={labels.t(run.state === "Failed" ? "workflows.run.failed" : "workflows.run.cancelled")}>
        {run.state === "Failed" && <Failure error={run.error}/>}
        {run.undoIncomplete && <p>{labels.t("workflows.undoIncomplete")}</p>}
        {firstUndone(steps) !== undefined && <p>{labels.t("workflows.run.undone")}</p>}
      </Alert>
    )
  }
  if (!isOpen(run) || (waits === undefined && !cancelRequested && !undoing)) return null
  return <Alert title={waits ?? labels.t("workflows.state.Running")}>{ending}</Alert>
}

/** An error with its code, which a search in the logs needs. */
export function Failure({error}: { readonly error: RunError | null | undefined }) {
  if (!has(error)) return null
  return (
    <div className="flex flex-col">
      <span className="whitespace-pre-wrap wrap-anywhere">{error.message}</span>
      <span className="font-mono text-xs opacity-80">{error.kind} · {error.code}</span>
    </div>
  )
}
