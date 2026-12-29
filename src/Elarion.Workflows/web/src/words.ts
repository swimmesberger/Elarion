// What the pages say about a workflow, a run and its records.
import {classifyError, formatTimeSpan, type Labels} from "@swimmesberger/elarion-ui-headless"
import type {Run, RunStep, WorkflowList} from "./types.js"

export function has<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}

const own = (labels: Labels, key: string) => labels.has(key) ? labels.t(key) : undefined

/** A workflow by the application's title for it, and by its name otherwise. */
export function workflowTitle(labels: Labels, workflow: string): string {
  return own(labels, `workflows.workflow.${workflow}`) ?? workflow
}

/** Where the application's words for a signal and the fields of its value are. */
export function signalWords(workflow: string, signal: string): string {
  return `workflows.workflow.${workflow}.signal.${signal}`
}

export function signalTitle(labels: Labels, workflow: string, signal: string): string {
  return own(labels, signalWords(workflow, signal)) ?? signal
}

const RECORD = /^@(?:(signal):(.+)|(delay))#(\d+)$/
const UNDO = "@undo:"

/** The step an undo's record takes back; undefined for another record. */
export function undoneStep(record: string): string | undefined {
  return record.startsWith(UNDO) ? record.slice(UNDO.length) : undefined
}

/** A record in words: a step by its name, a wait and an undo by what they are. */
export function recordTitle(labels: Labels, workflow: string, record: string): string {
  const undone = undoneStep(record)
  if (undone !== undefined) return labels.t("workflows.record.undo", {name: undone})
  const [, , signal, , number] = RECORD.exec(record) ?? []
  if (number === undefined) return record
  const title = signal === undefined ? labels.t("workflows.record.delay") : labels.t("workflows.record.signal", {name: signalTitle(labels, workflow, signal)})
  return number === "1" ? title : labels.t("workflows.record.again", {record: title, number})
}

/** The first step whose undo ran, or began to: an ended run cannot go on after it, only again from it. */
export function firstUndone(steps: readonly RunStep[]): string | undefined {
  const undone = new Set(steps.map(({name}) => undoneStep(name)).filter(has))
  return steps.find(({name}) => undone.has(name))?.name
}

export function isOpen({state}: Pick<Run, "state">): boolean {
  return state === "Running" || state === "Stalled"
}

/** What an open run waits for, in one line; undefined for one that is due or advances. */
export function waitText(labels: Labels, {workflow, waitsFor}: Run): string | undefined {
  if (!has(waitsFor)) return undefined
  const {kind, record, signal, until} = waitsFor
  if (kind === "Job") return labels.t("workflows.wait.job", {step: recordTitle(labels, workflow, record)})
  const values = {signal: signalTitle(labels, workflow, signal ?? record), time: has(until) ? labels.formatDateTime(until) : ""}
  const key = kind === "Signal" ? "workflows.wait.signal" : "workflows.wait.delay"
  return labels.t(has(until) ? `${key}.until` : key, values)
}

/** How long ended runs are kept, or undefined for a caller who may not list the workflows. */
export function retentionText(labels: Labels, list: WorkflowList | undefined): string | undefined {
  return list === undefined ? undefined : labels.t("workflows.retention", {
    succeeded: formatTimeSpan(list.succeededRetention, labels, "long"), failed: formatTimeSpan(list.failedRetention, labels, "long"),
  })
}

// The refusals that name a step (`workflows.step_undone`, `workflows.step_job_open`) keep the server's sentence.
const CODES: Readonly<Record<string, string>> = {
  "workflows.not_found": "workflows.error.notFound",
  "workflows.tenant_required": "workflows.error.tenantRequired",
  "workflows.invalid_request": "workflows.error.invalidRequest",
  "workflows.malformed_cursor": "workflows.error.malformedCursor",
  "workflows.empty_filter": "workflows.error.emptyFilter",
  "workflows.not_retryable": "workflows.error.notRetryable",
  "workflows.nothing_failed": "workflows.error.nothingFailed",
  "workflows.not_stalled": "workflows.error.notStalled",
  "workflows.nothing_to_accept": "workflows.error.nothingToAccept",
  "workflows.run_advancing": "workflows.error.runAdvancing",
  "workflows.newer_run": "workflows.error.newerRun",
  "workflows.signal_not_found": "workflows.error.signalNotFound",
}

/** The module's text for an error of its own; undefined for any other. */
export function errorText(error: unknown): string | undefined {
  return has(error) ? CODES[classifyError(error).code] : undefined
}
