// Let every run of the list's filter go on, or cancel them (spec 0165, FR-020). The page asks the operation how many runs it
// would look at, says that number and asks to confirm; afterwards it shows what became of them, and goes on when more match than
// one call changes. Only the changes that can act on the state of the filter are offered.
import {useState} from "react"
import {Button} from "@swimmesberger/elarion-ui"
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import {useChangeMany, useLabels, type UseChangeManyOptions} from "@swimmesberger/elarion-ui-headless/react"
import type {RunsAddress, StateChoice} from "./address.js"
import {useWorkflowsClient} from "./generated/module-client.js"
import {WorkflowsError} from "./parts.js"
import type {RunFilter, WorkflowsMethods} from "./types.js"

const KINDS = ["retryMany", "acceptChangeMany", "cancelMany", "undoMany"] as const
type Kind = (typeof KINDS)[number]

const OPEN: readonly StateChoice[] = ["Running", "InTrouble", "Stalled"]
const STATES: Readonly<Record<Kind, readonly StateChoice[]>> = {
  retryMany: ["Running", "InTrouble", "Failed", "Cancelled"], acceptChangeMany: ["Stalled"], cancelMany: OPEN, undoMany: OPEN,
}

type Repaired = WorkflowsMethods["workflows.runs.retryMany"]["result"]
type Cancelled = WorkflowsMethods["workflows.runs.cancelMany"]["result"]

export function ManyAtOnce({address: {state}, filter}: { readonly address: RunsAddress; readonly filter: RunFilter | undefined }) {
  const labels = useLabels()
  const client = useWorkflowsClient()
  const retry = useChangeMany(client, "workflows.runs.retryMany", questionOf(labels, "retryMany"))
  const accept = useChangeMany(client, "workflows.runs.acceptChangeMany", questionOf(labels, "acceptChangeMany"))
  const cancel = useChangeMany(client, "workflows.runs.cancelMany", questionOf(labels, "cancelMany"))
  const undo = useChangeMany(client, "workflows.runs.cancelMany", questionOf(labels, "undoMany"))
  const changes = {retryMany: retry, acceptChangeMany: accept, cancelMany: cancel, undoMany: undo}
  const [last, setLast] = useState<Kind>("retryMany")
  const offered = KINDS.filter((kind) => changes[kind].allowed.allowed && (state === undefined || STATES[kind].includes(state)))
  if (offered.length === 0) return null

  const start = (kind: Kind) => {
    if (filter === undefined) return
    setLast(kind)
    if (kind === "retryMany") void retry.run({filter})
    else if (kind === "acceptChangeMany") void accept.run({filter})
    else void changes[kind].run({filter, undo: kind === "undoMany"})
  }
  const busy = KINDS.some((kind) => changes[kind].isPending)
  const {isCounting, foundNothing, error, result, goOn} = changes[last]
  return (
    <section aria-label={labels.t("workflows.many.title")} className="mb-4 flex flex-col gap-2 rounded-lg border p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-col">
          <h2 className="text-sm font-medium">{labels.t("workflows.many.title")}</h2>
          <p className="text-sm text-muted-foreground">{labels.t(filter === undefined ? "workflows.many.needsFilter" : "workflows.many.description")}</p>
        </div>
        <div className="flex flex-wrap gap-2">
          {offered.map((kind) => (
            <Button key={kind} type="button" size="sm" variant="secondary" disabled={filter === undefined || busy} onClick={() => start(kind)}>
              {labels.t(`workflows.${kind}.open`)}
            </Button>
          ))}
        </div>
      </div>
      {isCounting && <p role="status" className="text-sm text-muted-foreground">{labels.t("workflows.many.counting")}</p>}
      {foundNothing && <p role="status" className="text-sm">{labels.t("workflows.many.nothing")}</p>}
      <WorkflowsError compact error={error}/>
      {result !== undefined && (
        <div role="status" className="flex flex-col items-start gap-2 text-sm">
          {resultText(labels, result).map((line) => <p key={line}>{line}</p>)}
          {goOn !== undefined && (
            <div className="flex flex-wrap items-center gap-2">
              <span className="text-muted-foreground">{labels.t("workflows.many.more")}</span>
              <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void goOn()}>{labels.t("workflows.many.goOn")}</Button>
            </div>
          )}
        </div>
      )}
    </section>
  )
}

function questionOf(labels: Labels, kind: Kind): UseChangeManyOptions {
  const text = (part: string, count: string) => labels.t(`workflows.${kind}.confirm.${part}`, {count})
  return {
    question: ({count, isOne, more}) => ({
      title: text(isOne ? "titleOne" : "title", count),
      description: [text("description", count), ...(more ? [labels.t("workflows.many.first", {count})] : [])].join(" "),
      confirmLabel: text("action", count),
      cancelLabel: kind === "cancelMany" || kind === "undoMany" ? "workflows.cancel.keep" : undefined,
      destructive: kind === "cancelMany" || kind === "undoMany",
    }),
  }
}

// What became of the runs: how many go on, and why others do not; or the outcomes of the cancels.
function resultText(labels: Labels, result: Repaired | Cancelled): readonly string[] {
  const count = labels.formatNumber
  if ("repaired" in result) {
    return [labels.t("workflows.many.repaired", {repaired: count(result.repaired)}), ...result.notRepaired.map(({code, count: runs}) => {
      const reason = `workflows.notRepaired.${code}`
      return labels.t("workflows.many.notRepaired", {count: count(runs), reason: labels.has(reason) ? labels.t(reason) : code})
    })]
  }
  const {cancelled, undoing, stopRequested, alreadyEnded, notFound} = result
  return [labels.t("workflows.many.cancelled", {
    cancelled: count(cancelled), undoing: count(undoing), stopRequested: count(stopRequested), alreadyEnded: count(alreadyEnded), notFound: count(notFound),
  })]
}
