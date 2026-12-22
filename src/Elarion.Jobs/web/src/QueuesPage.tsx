// The queues (`jobs.queues.list`): waiting and running jobs, the oldest overdue job, the limits, the priority and the weight as
// the answering node is configured, the pause with its note and the hold of a busy service with its end and reason (spec
// 0092, FR-027); pause with a note and resume, which ends both, each offered only to a caller who may call it (FR-031). A
// refusal `jobs.application_wide` is said as what it is.
import {useState} from "react"
import {RefreshCw} from "lucide-react"
import {Button, DataTable, EmptyState, PageHeader, cn, defineColumns} from "@swimmesberger/elarion-ui"
import {useCanCall, useCommand, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient, type QueueRow} from "./client.js"
import {errorText} from "./errors.js"
import {PauseDialog} from "./PauseDialog.js"
import {Sections} from "./sections.js"

export function QueuesPage() {
  const client = useJobsClient()
  const mayList = useCanCall(client, "jobs.queues.list").allowed
  return mayList ? <Queues/> : <Forbidden/>
}

function Queues() {
  const client = useJobsClient()
  const labels = useLabels()
  const list = useList(client, "jobs.queues.list", {paging: "none", rows: (result) => result.queues, rowKey: (queue) => queue.name})
  const [pausing, setPausing] = useState<string | undefined>(undefined)
  const [error, setError] = useState<string | undefined>(undefined)
  const onError = (failure: unknown) => setError(errorText(labels, failure))
  const pause = useCommand(client, "jobs.queues.pause", {
    notifyErrors: false,
    successMessage: (_, params) => labels.t("jobs.queues.paused", {name: params.name}),
    onSuccess: () => setPausing(undefined),
    onError: (failure) => {
      setPausing(undefined)
      onError(failure)
    },
  })
  const resume = useCommand(client, "jobs.queues.resume", {
    notifyErrors: false,
    successMessage: (_, params) => labels.t("jobs.queues.resumed", {name: params.name}),
    onError,
  })
  const mayPause = useCanCall(client, "jobs.queues.pause").allowed
  const mayResume = useCanCall(client, "jobs.queues.resume").allowed
  const paused = (queue: QueueRow) => queue.pausedAt !== null && queue.pausedAt !== undefined
  const held = (queue: QueueRow) => queue.heldUntil !== null && queue.heldUntil !== undefined
  const limit = (value: number | null | undefined) => value === null || value === undefined ? labels.t("jobs.queues.limit.none") : labels.formatNumber(value)
  const columns = defineColumns<QueueRow>((c) => [
    c.text("name", {label: "jobs.queues.column.name"}),
    c.number("waiting", {label: "jobs.queues.column.waiting", align: "right", className: "tabular-nums"}),
    c.number("running", {label: "jobs.queues.column.running", align: "right", className: "tabular-nums"}),
    c.custom("oldestOverdueAt", {
      label: "jobs.queues.column.oldestOverdueAt",
      cell: (queue) => queue.oldestOverdueAt === null || queue.oldestOverdueAt === undefined ? labels.t("jobs.none") : labels.formatDateTime(queue.oldestOverdueAt),
    }),
    c.custom("limits", {
      label: "jobs.queues.column.limits",
      cell: (queue) => labels.t("jobs.queues.limits", {perNode: limit(queue.perNode), acrossNodes: limit(queue.acrossNodes)}),
    }),
    c.number("priority", {label: "jobs.queues.column.priority", align: "right", className: "tabular-nums"}),
    c.number("weight", {label: "jobs.queues.column.weight", align: "right", className: "tabular-nums"}),
    c.custom("pause", {
      label: "jobs.queues.column.pause",
      cell: (queue) => queue.pausedAt === null || queue.pausedAt === undefined ? labels.t("jobs.none") : (
        <span className="flex flex-col">
          <span>{labels.t("jobs.pausedSince", {time: labels.formatDateTime(queue.pausedAt)})}</span>
          {queue.pauseNote !== null && queue.pauseNote !== undefined && <span className="text-muted-foreground">{queue.pauseNote}</span>}
        </span>
      ),
    }),
    c.custom("hold", {
      label: "jobs.queues.column.hold",
      cell: (queue) => queue.heldUntil === null || queue.heldUntil === undefined ? labels.t("jobs.none") : (
        <span className="flex flex-col">
          <span>{labels.t("jobs.queues.heldUntil", {time: labels.formatDateTime(queue.heldUntil)})}</span>
          {queue.holdReason !== null && queue.holdReason !== undefined && <span className="text-muted-foreground">{queue.holdReason}</span>}
        </span>
      ),
    }),
    ...(mayPause || mayResume ? [c.custom("actions", {
      label: "elarion.action.actions",
      cell: (queue) => (
        <span className="flex gap-2">
          {mayResume && (paused(queue) || held(queue)) && (
            <Button size="sm" variant="outline" disabled={resume.isPending}
                    onClick={() => {
                      setError(undefined)
                      void resume.submit({name: queue.name})
                    }}>
              {labels.t("jobs.queues.resume")}
            </Button>
          )}
          {mayPause && !paused(queue) && (
            <Button size="sm" variant="outline"
                    onClick={() => {
                      setError(undefined)
                      setPausing(queue.name)
                    }}>
              {labels.t("jobs.queues.pause")}
            </Button>
          )}
        </span>
      ),
    })] : []),
  ])
  return (
    <section>
      <PageHeader
        title={labels.t("jobs.queues.title")}
        description={labels.t("jobs.queues.description")}
        actions={<Refresh fetching={list.isFetching} onClick={list.refetch}/>}
      />
      <Sections current="queues"/>
      {error !== undefined && <p role="alert" className="mb-3 text-sm text-destructive">{error}</p>}
      <DataTable
        list={list}
        columns={columns}
        label={labels.t("jobs.queues.table.label")}
        empty={labels.t("jobs.queues.table.empty")}
      />
      <PauseDialog
        title={labels.t("jobs.queues.pause.title", {name: pausing ?? ""})}
        description={labels.t("jobs.queues.pause.description")}
        open={pausing !== undefined}
        onOpenChange={(open) => !open && setPausing(undefined)}
        pending={pause.isPending}
        onPause={(note) => pausing !== undefined && void pause.submit({name: pausing, note})}
      />
    </section>
  )
}

export function Refresh({fetching, onClick}: { readonly fetching: boolean; readonly onClick: () => void }) {
  const labels = useLabels()
  return (
    <Button variant="outline" size="sm" onClick={onClick} disabled={fetching}>
      <RefreshCw aria-hidden className={cn(fetching && "animate-spin")}/>
      {labels.t("jobs.refresh")}
    </Button>
  )
}

export function Forbidden() {
  const labels = useLabels()
  return <EmptyState title={labels.t("jobs.forbidden")}/>
}
