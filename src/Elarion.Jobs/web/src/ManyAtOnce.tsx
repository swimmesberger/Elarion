// Retry or cancel every job of the list's filter (FR-032). Before the change the page asks the operation how many jobs
// it would look at (`countOnly`: the same filter, the same states, up to the operation's limit of 1,000, nothing
// changed), says that number and asks to confirm; only a confirmed change is sent. Afterwards it shows the counts by
// outcome and, when more match, offers to go on after the jobs the call looked at.
import {useState} from "react"
import {Button} from "@swimmesberger/elarion-ui"
import {classifyError, type ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import type {JobFilter, JobsMethods} from "./types.js"
import {isEmptyFilter} from "./filter.js"
import {JobsError} from "./JobsError.js"

type Kind = "retryMany" | "cancelMany"
type Answer = JobsMethods["jobs.retryMany"]["result"] | JobsMethods["jobs.cancelMany"]["result"]

interface Done {
  readonly kind: Kind
  readonly answer: Answer
  readonly filter: JobFilter
}

export function ManyAtOnce({filter}: { readonly filter: JobFilter | undefined }) {
  const client = useJobsClient()
  const labels = useLabels()
  const mayRetry = useCanCall(client, "jobs.retryMany").allowed
  const mayCancel = useCanCall(client, "jobs.cancelMany").allowed
  const change = useChangeMany()
  if (!mayRetry && !mayCancel) return null
  const empty = isEmptyFilter(filter)
  const busy = change.busy
  return (
    <section aria-label={labels.t("jobs.many.title")} className="mb-4 flex flex-col gap-2 rounded-lg border p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-col">
          <h2 className="text-sm font-medium">{labels.t("jobs.many.title")}</h2>
          <p className="text-sm text-muted-foreground">
            {empty ? labels.t("jobs.many.needsFilter") : labels.t("jobs.many.description")}
          </p>
        </div>
        <div className="flex gap-2">
          {mayRetry && (
            <Button size="sm" variant="secondary" disabled={empty || busy}
                    onClick={() => filter !== undefined && void change.run("retryMany", filter)}>
              {labels.t("jobs.retryMany.open")}
            </Button>
          )}
          {mayCancel && (
            <Button size="sm" variant="secondary" disabled={empty || busy}
                    onClick={() => filter !== undefined && void change.run("cancelMany", filter)}>
              {labels.t("jobs.cancelMany.open")}
            </Button>
          )}
        </div>
      </div>
      {change.counting && <p role="status" className="text-sm text-muted-foreground">{labels.t("jobs.many.counting")}</p>}
      {change.message !== undefined && <p role="status" className="text-sm">{change.message}</p>}
      <JobsError compact error={change.error}/>
      {change.done !== undefined && (
        <div role="status" className="flex flex-wrap items-center gap-2 text-sm">
          <span>{resultText(labels, change.done)}</span>
          {change.done.answer.more && (
            <>
              <span className="text-muted-foreground">{labels.t("jobs.many.more")}</span>
              <Button size="sm" variant="outline" disabled={busy}
                      onClick={() => change.done !== undefined && void change.run(change.done.kind, change.done.filter, change.done.answer.next ?? undefined)}>
                {labels.t("jobs.many.goOn")}
              </Button>
            </>
          )}
        </div>
      )}
    </section>
  )
}

function resultText(labels: ReturnType<typeof useLabels>, done: Done): string {
  const answer = done.answer as Record<string, number | boolean | string | null | undefined>
  const counts: Record<string, string> = {}
  for (const [name, value] of Object.entries(answer)) if (typeof value === "number") counts[name] = labels.formatNumber(value)
  return labels.t(`jobs.${done.kind}.result`, counts)
}

// The count, the question and the change, one after the other.
function useChangeMany() {
  const client = useJobsClient()
  const labels = useLabels()
  const shell = useShell()
  const [counting, setCounting] = useState(false)
  const [message, setMessage] = useState<string | undefined>(undefined)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const [done, setDone] = useState<Done | undefined>(undefined)
  const retryMany = useCommand(client, "jobs.retryMany", {notifyErrors: false})
  const cancelMany = useCommand(client, "jobs.cancelMany", {notifyErrors: false})

  async function run(kind: Kind, filter: JobFilter, after?: string) {
    setMessage(undefined)
    setError(undefined)
    setDone(undefined)
    setCounting(true)
    let matched: number
    let more: boolean
    try {
      const counted = await client.call(`jobs.${kind}`, {filter, after, countOnly: true})
      matched = counted.matched
      more = counted.more
    } catch (failure) {
      setError(classifyError(failure))
      return
    } finally {
      setCounting(false)
    }
    if (matched === 0) {
      setMessage(labels.t("jobs.many.nothing"))
      return
    }
    const count = labels.formatNumber(matched)
    const confirmed = await shell.confirm({
      title: labels.t(`jobs.${kind}.confirm.title`),
      description: labels.t(more ? `jobs.${kind}.confirm.descriptionMore` : `jobs.${kind}.confirm.description`, {count}),
      confirmLabel: labels.t(`jobs.${kind}.confirm.action`, {count}),
      destructive: kind === "cancelMany",
    })
    if (!confirmed) return
    const command = kind === "retryMany" ? retryMany : cancelMany
    const outcome = await command.submit({filter, after})
    if (outcome.status === "succeeded") setDone({kind, answer: outcome.result, filter})
    else if (outcome.status === "failed") setError(outcome.error)
  }

  return {
    run,
    counting,
    message,
    error,
    done,
    busy: counting || retryMany.isPending || cancelMany.isPending,
  }
}
