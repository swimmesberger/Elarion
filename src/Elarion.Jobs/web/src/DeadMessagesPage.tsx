// The dead messages (`jobs.deadMessages.list`, spec 0122): what the queues hold that failed for good and is no job, newest
// first a page at a time, by name and queue; one with its stored body on request; send again or remove one, and send all
// of the filter again after the page said how many there are. Each is offered only to a caller who may call it.
import {useState, type FormEvent} from "react"
import {useQuery} from "@tanstack/react-query"
import {Button, DataTable, Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle, ErrorState, Input, Label, PageHeader, Skeleton, defineColumns} from "@swimmesberger/elarion-ui"
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useCommand, useLabels, useList, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient, type DeadMessageFilter, type DeadMessageRow, type JobsMethods} from "./client.js"
import {errorText} from "./errors.js"
import {formatJson, shorten} from "./format.js"
import {Forbidden, Refresh} from "./QueuesPage.js"
import {Sections} from "./sections.js"

export function DeadMessagesPage() {
  const client = useJobsClient()
  const mayList = useCanCall(client, "jobs.deadMessages.list").allowed
  return mayList ? <DeadMessages/> : <Forbidden/>
}

function DeadMessages() {
  const client = useJobsClient()
  const labels = useLabels()
  const shell = useShell()
  const list = useList(client, "jobs.deadMessages.list", {paging: "keyset"})
  const filter = list.params.filter as DeadMessageFilter | undefined
  const [reading, setReading] = useState<DeadMessageRow | undefined>(undefined)
  const [outcome, setOutcome] = useState<string | undefined>(undefined)
  const [error, setError] = useState<string | undefined>(undefined)
  const onError = (failure: unknown) => setError(errorText(labels, failure))
  const start = () => {
    setOutcome(undefined)
    setError(undefined)
  }
  const retry = useCommand(client, "jobs.deadMessages.retry", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.deadMessages.retry.outcome.${result.outcome}`)),
    onError,
  })
  const remove = useCommand(client, "jobs.deadMessages.remove", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.deadMessages.remove.outcome.${result.outcome}`)),
    onError,
  })
  const mayGet = useCanCall(client, "jobs.deadMessages.get").allowed
  const mayRetry = retry.allowed.allowed
  const mayRemove = remove.allowed.allowed

  async function confirmRemove(message: DeadMessageRow) {
    start()
    const confirmed = await shell.confirm({
      title: labels.t("jobs.deadMessages.remove.confirm.title"),
      description: labels.t("jobs.deadMessages.remove.confirm.description", {name: message.name}),
      confirmLabel: labels.t("jobs.deadMessages.remove.action"),
      destructive: true,
    })
    if (confirmed) void remove.submit({id: message.id})
  }

  const columns = defineColumns<DeadMessageRow>((c) => [
    c.text("name", {label: "jobs.column.name"}),
    c.text("queue", {label: "jobs.column.queue"}),
    c.custom("key", {label: "jobs.column.key", className: "text-muted-foreground", cell: (message) => message.key ?? labels.t("jobs.none")}),
    c.number("attempts", {label: "jobs.column.attempts", align: "right", className: "tabular-nums"}),
    c.dateTime("enqueuedAt", {label: "jobs.deadMessages.column.enqueuedAt"}),
    c.custom("error", {
      label: "jobs.column.lastError",
      className: "max-w-xs text-muted-foreground",
      cell: (message) => message.error === null || message.error === undefined
        ? labels.t("jobs.none")
        : <span title={message.error.message}>{shorten(message.error.message)}</span>,
    }),
    ...(mayGet || mayRetry || mayRemove ? [c.custom("actions", {
      label: "elarion.action.actions",
      cell: (message) => (
        <span className="flex gap-2">
          {mayGet && (
            <Button size="sm" variant="ghost" onClick={() => setReading(message)}>{labels.t("jobs.deadMessages.read")}</Button>
          )}
          {mayRetry && (
            <Button size="sm" variant="outline" disabled={retry.isPending}
                    onClick={() => {
                      start()
                      void retry.submit({id: message.id})
                    }}>
              {labels.t("jobs.deadMessages.retry.action")}
            </Button>
          )}
          {mayRemove && (
            <Button size="sm" variant="outline" disabled={remove.isPending} onClick={() => void confirmRemove(message)}>
              {labels.t("jobs.deadMessages.remove.action")}
            </Button>
          )}
        </span>
      ),
    })] : []),
  ])
  return (
    <section>
      <PageHeader
        title={labels.t("jobs.deadMessages.title")}
        description={labels.t("jobs.deadMessages.description")}
        actions={<Refresh fetching={list.isFetching} onClick={list.refetch}/>}
      />
      <Sections current="deadMessages"/>
      <FilterForm onApply={(next) => list.setFilter("filter", next)}/>
      <RetryAll filter={filter} onStart={start} onOutcome={setOutcome} onError={onError}/>
      {outcome !== undefined && <p role="status" className="mb-3 text-sm">{outcome}</p>}
      {error !== undefined && <p role="alert" className="mb-3 text-sm text-destructive">{error}</p>}
      <DataTable list={list} columns={columns} label={labels.t("jobs.deadMessages.title")} empty={labels.t("jobs.deadMessages.empty")}/>
      <Dialog open={reading !== undefined} onOpenChange={(open) => !open && setReading(undefined)}>
        {reading !== undefined && <MessageBody message={reading}/>}
      </Dialog>
    </section>
  )
}

function FilterForm({onApply}: { readonly onApply: (filter: DeadMessageFilter | undefined) => void }) {
  const labels = useLabels()
  const [name, setName] = useState("")
  const [queue, setQueue] = useState("")
  const submit = (event: FormEvent) => {
    event.preventDefault()
    const filter = {...(name.trim() !== "" && {name: name.trim()}), ...(queue.trim() !== "" && {queue: queue.trim()})}
    onApply(Object.keys(filter).length === 0 ? undefined : filter)
  }
  return (
    <form role="search" aria-label={labels.t("jobs.filter.label")} onSubmit={submit} className="mb-4 flex flex-wrap items-end gap-3 rounded-lg border p-3">
      <div className="flex flex-col gap-1.5">
        <Label htmlFor="jobs-dead-name">{labels.t("jobs.filter.name")}</Label>
        <Input id="jobs-dead-name" value={name} onChange={(event) => setName(event.target.value)}/>
      </div>
      <div className="flex flex-col gap-1.5">
        <Label htmlFor="jobs-dead-queue">{labels.t("jobs.filter.queue")}</Label>
        <Input id="jobs-dead-queue" value={queue} onChange={(event) => setQueue(event.target.value)}/>
      </div>
      <Button type="submit" size="sm">{labels.t("jobs.filter.apply")}</Button>
      <Button type="button" size="sm" variant="ghost" onClick={() => {
        setName("")
        setQueue("")
        onApply(undefined)
      }}>
        {labels.t("jobs.filter.clear")}
      </Button>
    </form>
  )
}

// Counts first and asks, as the change of many jobs does; a filter is needed, since the operation refuses an empty one.
function RetryAll({filter, onStart, onOutcome, onError}: {
  readonly filter: DeadMessageFilter | undefined
  readonly onStart: () => void
  readonly onOutcome: (text: string) => void
  readonly onError: (failure: unknown) => void
}) {
  const client = useJobsClient()
  const labels = useLabels()
  const shell = useShell()
  const retryMany = useCommand(client, "jobs.deadMessages.retryMany", {notifyErrors: false})
  const [counting, setCounting] = useState(false)
  const [next, setNext] = useState<{ readonly filter: DeadMessageFilter; readonly after: string } | undefined>(undefined)
  if (!retryMany.allowed.allowed) return null
  // Only for the filter it belongs to: another one starts from its newest message.
  const after = next !== undefined && next.filter === filter ? next.after : undefined

  async function run(chosen: DeadMessageFilter) {
    onStart()
    setCounting(true)
    let counted: JobsMethods["jobs.deadMessages.retryMany"]["result"]
    try {
      counted = await client.call("jobs.deadMessages.retryMany", {filter: chosen, after, countOnly: true})
    } catch (failure) {
      onError(failure)
      return
    } finally {
      setCounting(false)
    }
    if (counted.matched === 0) {
      setNext(undefined)
      onOutcome(labels.t("jobs.deadMessages.retryMany.nothing"))
      return
    }
    const count = labels.formatNumber(counted.matched)
    const confirmed = await shell.confirm({
      title: labels.t("jobs.deadMessages.retryMany.confirm.title"),
      description: labels.t(counted.more ? "jobs.deadMessages.retryMany.confirm.descriptionMore" : "jobs.deadMessages.retryMany.confirm.description", {count}),
      confirmLabel: labels.t("jobs.deadMessages.retryMany.confirm.action", {count}),
    })
    if (!confirmed) return
    const done = await retryMany.submit({filter: chosen, after})
    if (done.status === "failed") onError(done.error)
    if (done.status !== "succeeded") return
    const {retried, anotherWaits, notDead, more, next: goOn} = done.result
    setNext(more && goOn !== null && goOn !== undefined ? {filter: chosen, after: goOn} : undefined)
    onOutcome(labels.t("jobs.deadMessages.retryMany.result", {
      retried: labels.formatNumber(retried), anotherWaits: labels.formatNumber(anotherWaits), notDead: labels.formatNumber(notDead),
    }))
  }

  return (
    <div className="mb-4 flex flex-wrap items-center gap-3">
      <Button size="sm" variant="secondary" disabled={filter === undefined || counting || retryMany.isPending}
              onClick={() => filter !== undefined && void run(filter)}>
        {labels.t(after === undefined ? "jobs.deadMessages.retryMany.open" : "jobs.deadMessages.retryMany.goOn")}
      </Button>
      {filter === undefined && <span className="text-sm text-muted-foreground">{labels.t("jobs.deadMessages.retryMany.needsFilter")}</span>}
    </div>
  )
}

function MessageBody({message}: { readonly message: DeadMessageRow }) {
  const client = useJobsClient()
  const labels = useLabels()
  const params = {id: message.id}
  const query = useQuery({
    queryKey: ["jobs.deadMessages.get", params],
    queryFn: ({signal}) => client.call("jobs.deadMessages.get", params, {signal}),
  })
  return (
    <DialogContent>
      <DialogHeader>
        <DialogTitle>{message.name}</DialogTitle>
        <DialogDescription className="font-mono text-xs">{message.id}</DialogDescription>
      </DialogHeader>
      {message.error !== null && message.error !== undefined && <p className="whitespace-pre-wrap text-sm">{message.error.message}</p>}
      {query.isPending && <Skeleton className="h-24 w-full"/>}
      {query.error !== null && <ErrorState error={classifyError(query.error)} onRetry={() => void query.refetch()}/>}
      {query.data !== undefined && (
        <pre aria-label={labels.t("jobs.deadMessages.body")} className="max-h-96 overflow-auto rounded-md border bg-muted/40 p-3 font-mono text-xs">
          {formatJson(query.data.body)}
        </pre>
      )}
    </DialogContent>
  )
}
