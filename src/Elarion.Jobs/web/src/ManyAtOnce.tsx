// Retry or cancel every job of the list's filter (FR-032). Before the change the page asks the operation how many jobs
// it would look at, says that number and asks to confirm. Afterwards it shows the counts by outcome and, when more match
// than one call changes, offers to go on after the jobs the call looked at.
import {useState} from "react"
import {Button} from "@swimmesberger/elarion-ui"
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import {useChangeMany, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import type {JobFilter} from "./types.js"
import {isEmptyFilter} from "./filter.js"
import {JobsError} from "./JobsError.js"

const KINDS = ["retryMany", "cancelMany"] as const
type Kind = (typeof KINDS)[number]

export function ManyAtOnce({filter}: { readonly filter: JobFilter | undefined }) {
  const labels = useLabels()
  const changes = {retryMany: useChange("retryMany"), cancelMany: useChange("cancelMany")}
  const [last, setLast] = useState<Kind>("retryMany")
  const offered = KINDS.filter((kind) => changes[kind].allowed.allowed)
  if (offered.length === 0) return null
  const empty = isEmptyFilter(filter)
  const busy = KINDS.some((kind) => changes[kind].isPending)
  const {isCounting, foundNothing, error, result, goOn} = changes[last]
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
          {offered.map((kind) => (
            <Button key={kind} size="sm" variant="secondary" disabled={empty || busy} onClick={() => {
              if (filter === undefined) return
              setLast(kind)
              void changes[kind].run({filter})
            }}>
              {labels.t(`jobs.${kind}.open`)}
            </Button>
          ))}
        </div>
      </div>
      {isCounting && <p role="status" className="text-sm text-muted-foreground">{labels.t("jobs.many.counting")}</p>}
      {foundNothing && <p role="status" className="text-sm">{labels.t("jobs.many.nothing")}</p>}
      <JobsError compact error={error}/>
      {result !== undefined && (
        <div role="status" className="flex flex-wrap items-center gap-2 text-sm">
          <span>{labels.t(`jobs.${last}.result`, countsOf(labels, result))}</span>
          {goOn !== undefined && (
            <>
              <span className="text-muted-foreground">{labels.t("jobs.many.more")}</span>
              <Button size="sm" variant="outline" disabled={busy} onClick={() => void goOn()}>{labels.t("jobs.many.goOn")}</Button>
            </>
          )}
        </div>
      )}
    </section>
  )
}

function countsOf(labels: Labels, answer: object): Record<string, string> {
  return Object.fromEntries(Object.entries(answer)
    .filter((entry): entry is [string, number] => typeof entry[1] === "number")
    .map(([name, count]) => [name, labels.formatNumber(count)]))
}

function useChange(kind: Kind) {
  const labels = useLabels()
  return useChangeMany(useJobsClient(), `jobs.${kind}`, {
    question: ({count, isOne, more}) => ({
      title: labels.t(`jobs.${kind}.confirm.title${isOne ? "One" : ""}`),
      description: labels.t(`jobs.${kind}.confirm.description${more ? "More" : isOne ? "One" : ""}`, {count}),
      confirmLabel: labels.t(`jobs.${kind}.confirm.action${isOne ? "One" : ""}`, {count}),
      destructive: kind === "cancelMany",
    }),
  })
}
