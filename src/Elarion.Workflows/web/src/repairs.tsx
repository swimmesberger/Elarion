// The three ways to let a run go on (spec 0165, FR-017 to FR-019). Each is a previewable command: the page shows which records it
// deletes, and so which steps run again, before the operator applies it. When the run went on in between, the dialog shows what the
// repair would do now.
import type {ReactNode} from "react"
import {PreviewDialog} from "@swimmesberger/elarion-ui"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useCommand, useLabels, type CommandHandle, type UseCommandOptions} from "@swimmesberger/elarion-ui-headless/react"
import {useWorkflowsClient} from "./generated/module-client.js"
import {StepBadge} from "./parts.js"
import type {Repair, RunDetails} from "./types.js"
import {recordTitle} from "./words.js"

/** What the last action of the page did, or why it did nothing. */
export interface Said {
  /** A label key. */
  readonly text?: string
  readonly error?: ErrorView
}

/** A way to let the run go on, for a caller who may call its operation. */
export interface RepairAction {
  readonly allowed: boolean
  readonly isPending: boolean
}

export interface Repairs {
  readonly retry: RepairAction & { start(): void }
  readonly acceptChange: RepairAction & { start(): void }
  readonly retryFrom: RepairAction & { start(step: string): void }
  /** The previews; render them once. */
  readonly dialogs: ReactNode
}

export function useRepairs(details: RunDetails, say: (said: Said) => void): Repairs {
  const client = useWorkflowsClient()
  const {id} = details.run
  const options: UseCommandOptions<unknown, Repair> = {
    preview: true,
    notifyErrors: false,
    invalidate: {also: [["workflows.list"]]},
    onSuccess: () => say({text: "workflows.repair.done"}),
    onError: (error) => say({error}),
  }
  const retry = useCommand(client, "workflows.runs.retry", options)
  const acceptChange = useCommand(client, "workflows.runs.acceptChange", options)
  const retryFrom = useCommand(client, "workflows.runs.retryFrom", options)
  const action = <P, >(command: CommandHandle<P, Repair>, params: P) => ({
    allowed: command.allowed.allowed,
    isPending: command.isPending,
    start: () => {
      say({})
      void command.submit(params)
    },
  })
  const dialog = <P, >(command: CommandHandle<P, Repair>, title: string) => (
    <PreviewDialog command={command} title={title}>{(repair) => <Preview repair={repair} details={details}/>}</PreviewDialog>
  )
  return {
    retry: action(retry, {id}),
    acceptChange: action(acceptChange, {id}),
    retryFrom: {
      allowed: retryFrom.allowed.allowed,
      isPending: retryFrom.isPending,
      start: (step) => {
        say({})
        void retryFrom.submit({id, step})
      },
    },
    dialogs: (
      <>
        {dialog(retry, "workflows.retry.title")}
        {dialog(acceptChange, "workflows.acceptChange.title")}
        {dialog(retryFrom, "workflows.retryFrom.title")}
      </>
    ),
  }
}

function Preview({repair: {deleted, reopened}, details}: { readonly repair: Repair; readonly details: RunDetails }) {
  const labels = useLabels()
  return (
    <div className="flex flex-col gap-3 text-sm">
      <p>{labels.t(deleted.length === 0 ? "workflows.repair.nothing" : "workflows.repair.deletes")}</p>
      <Records names={deleted} details={details}/>
      {details.steps.some(({name, kind, state}) => kind === "Step" && state === "Succeeded" && deleted.includes(name)) && (
        <p className="font-medium">{labels.t("workflows.repair.succeeded")}</p>
      )}
      {reopened && <p>{labels.t("workflows.repair.reopens")}</p>}
    </div>
  )
}

/** Records of the run by name, each with what became of it. */
export function Records({names, details: {run, steps}}: { readonly names: readonly string[]; readonly details: RunDetails }) {
  const labels = useLabels()
  if (names.length === 0) return null
  return (
    <ul className="flex flex-col gap-1">
      {names.map((name) => {
        const step = steps.find((candidate) => candidate.name === name)
        return (
          <li key={name} className="flex flex-wrap items-center gap-2">
            <span className="wrap-anywhere" title={name}>{recordTitle(labels, run.workflow, name)}</span>
            {step !== undefined && <StepBadge state={step.state}/>}
          </li>
        )
      })}
    </ul>
  )
}
