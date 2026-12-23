// One job (`jobs.get`): what the list shows of it, its progress with its time, its last error in full, the stored
// command and the saved state as formatted JSON, and retry and cancel with their outcomes. The job is a query under
// `["jobs.get", {id}]`, the key the generated invalidations of retry and cancel name and the key a later subscription
// to the job's client events touches (follow.ts).
import {useState, type ReactNode} from "react"
import {useQuery} from "@tanstack/react-query"
import {RefreshCw} from "lucide-react"
import {Button, ErrorState, PageHeader, Skeleton, cn} from "@swimmesberger/elarion-ui"
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {ShellLink, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient, type JobRow, type JobsMethods} from "./client.js"
import {errorText} from "./errors.js"
import {useFollowJob} from "./follow.js"
import {durationText, formatJson, progressText, timeText} from "./format.js"
import {Modules} from "./generated/vocabulary.js"
import {StateBadge} from "./StateBadge.js"

type Details = JobsMethods["jobs.get"]["result"]

export function JobPage({jobId}: { readonly jobId: string }) {
  const client = useJobsClient()
  const labels = useLabels()
  const params = {id: jobId}
  const query = useQuery({
    queryKey: ["jobs.get", params],
    queryFn: ({signal}) => client.call("jobs.get", params, {signal}),
  })
  useFollowJob(jobId)
  const job = query.data?.job
  return (
    <section>
      <ShellLink module={Modules.Jobs} to="~/" className="mb-2 inline-block text-sm text-muted-foreground hover:text-foreground">
        {labels.t("jobs.detail.back")}
      </ShellLink>
      <PageHeader
        title={labels.t("jobs.detail.title", {name: job?.name ?? ""})}
        description={<span className="font-mono text-xs">{jobId}</span>}
        actions={
          <Button variant="outline" size="sm" onClick={() => void query.refetch()} disabled={query.isFetching}>
            <RefreshCw aria-hidden className={cn(query.isFetching && "animate-spin")}/>
            {labels.t("jobs.refresh")}
          </Button>
        }
      />
      {query.isPending && <Skeleton className="h-40 w-full"/>}
      {query.error !== null && <ErrorState error={classifyError(query.error)} onRetry={() => void query.refetch()}/>}
      {query.data !== undefined && <JobDetails details={query.data}/>}
    </section>
  )
}

function JobDetails({details}: { readonly details: Details }) {
  const labels = useLabels()
  const {job} = details
  const time = (value: string | null | undefined) => timeText(labels, value)
  return (
    <div className="flex flex-col gap-6">
      <JobActions job={job}/>
      <dl className="grid grid-cols-1 gap-x-6 gap-y-3 text-sm sm:grid-cols-[max-content_1fr]">
        <Item label="jobs.detail.name">{job.name}</Item>
        <Item label="jobs.detail.key">{job.key ?? labels.t("jobs.none")}</Item>
        <Item label="jobs.detail.queue">{job.queue}</Item>
        {job.role !== null && job.role !== undefined && <Item label="jobs.detail.role">{job.role}</Item>}
        <Item label="jobs.detail.state">
          <div className="flex flex-col items-start gap-1">
            <StateBadge job={job}/>
            {(job.blocked || job.holdsKey) && (
              <span className="text-muted-foreground">{labels.t(job.blocked ? "jobs.detail.blocked" : "jobs.detail.holdsKey")}</span>
            )}
          </div>
        </Item>
        <Item label="jobs.detail.attempts">{labels.formatNumber(job.attempts)}</Item>
        <Item label="jobs.detail.enqueuedAt">{time(job.enqueuedAt)}</Item>
        <Item label="jobs.detail.dueAt">{time(job.dueAt)}</Item>
        <Item label="jobs.detail.startedAt">{time(job.startedAt)}</Item>
        <Item label="jobs.detail.endedAt">{time(job.endedAt)}</Item>
        {job.plannedFor !== null && job.plannedFor !== undefined && <Item label="jobs.detail.plannedFor">{time(job.plannedFor)}</Item>}
        <Item label="jobs.detail.progress"><Progress progress={job.progress}/></Item>
        <Item label="jobs.detail.postponement"><Postponement postponement={job.postponement}/></Item>
        <Item label="jobs.detail.lastError">
          {job.lastError === null || job.lastError === undefined ? labels.t("jobs.detail.lastError.none") : (
            <div className="flex flex-col gap-1">
              <span className="font-mono text-xs text-muted-foreground">{job.lastError.kind} · {job.lastError.code}</span>
              <span className="whitespace-pre-wrap">{job.lastError.message}</span>
            </div>
          )}
        </Item>
      </dl>
      <Json title={labels.t("jobs.detail.command")} value={details.command}/>
      {details.savedState === null || details.savedState === undefined
        ? <p className="text-sm text-muted-foreground">{labels.t("jobs.detail.savedState.none")}</p>
        : <Json title={labels.t("jobs.detail.savedState")} value={details.savedState}/>}
    </div>
  )
}

function Item({label, children}: { readonly label: string; readonly children: ReactNode }) {
  const labels = useLabels()
  return (
    <>
      <dt className="text-muted-foreground">{labels.t(label)}</dt>
      <dd>{children}</dd>
    </>
  )
}

function Progress({progress}: { readonly progress: JobRow["progress"] }) {
  const labels = useLabels()
  const text = progressText(labels, progress)
  if (progress === null || progress === undefined || text === undefined) return <>{labels.t("jobs.detail.progress.none")}</>
  const percent = progress.percent ?? undefined
  return (
    <div className="flex max-w-md flex-col gap-1">
      {percent !== undefined && (
        <div role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label={labels.t("jobs.detail.progress")}
             className="h-2 w-full overflow-hidden rounded-full bg-muted">
          <div className="h-full bg-primary" style={{width: `${Math.max(0, Math.min(100, percent))}%`}}/>
        </div>
      )}
      <span>{text}</span>
      <span className="text-xs text-muted-foreground">
        {labels.t("jobs.detail.progress.reportedAt", {time: labels.formatDateTime(progress.reportedAt)})}
      </span>
    </div>
  )
}

// How long the job was postponed beside its limit, which a node that does not know the job cannot tell, and why.
function Postponement({postponement}: { readonly postponement: JobRow["postponement"] }) {
  const labels = useLabels()
  if (postponement === null || postponement === undefined) return <>{labels.t("jobs.detail.postponement.none")}</>
  const {count, limit, reason} = postponement
  const total = durationText(labels, postponement.total)
  return (
    <div className="flex flex-col gap-1">
      <span>
        {limit === null || limit === undefined
          ? labels.t("jobs.detail.postponement.total", {total, count})
          : labels.t("jobs.detail.postponement.limited", {total, limit: durationText(labels, limit), count})}
      </span>
      {reason !== null && reason !== undefined && <span className="whitespace-pre-wrap text-muted-foreground">{reason}</span>}
    </div>
  )
}

function Json({title, value}: { readonly title: string; readonly value: unknown }) {
  return (
    <section aria-label={title} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{title}</h2>
      <pre className="max-h-96 overflow-auto rounded-md border bg-muted/40 p-3 font-mono text-xs">{formatJson(value)}</pre>
    </section>
  )
}

// Retry and cancel, each offered only to a caller who may call it (FR-031), each with its outcome in words.
function JobActions({job}: { readonly job: JobRow }) {
  const client = useJobsClient()
  const labels = useLabels()
  const shell = useShell()
  const [outcome, setOutcome] = useState<string | undefined>(undefined)
  const [error, setError] = useState<string | undefined>(undefined)
  const onError = (failure: unknown) => setError(errorText(labels, failure))
  const retry = useCommand(client, "jobs.retry", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.retry.outcome.${result.outcome}`)),
    onError,
  })
  const cancel = useCommand(client, "jobs.cancel", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.cancel.outcome.${result.outcome}`)),
    onError,
  })
  if (!retry.allowed.allowed && !cancel.allowed.allowed) return null
  const start = () => {
    setOutcome(undefined)
    setError(undefined)
  }
  return (
    <div className="flex flex-col gap-2">
      <div className="flex gap-2">
        {retry.allowed.allowed && (
          <Button size="sm" disabled={retry.isPending} onClick={() => {
            start()
            void retry.submit({id: job.id})
          }}>
            {labels.t("jobs.retry.action")}
          </Button>
        )}
        {cancel.allowed.allowed && (
          <Button size="sm" variant="outline" disabled={cancel.isPending} onClick={async () => {
            start()
            const confirmed = await shell.confirm({
              title: labels.t("jobs.cancel.confirm.title"),
              description: labels.t("jobs.cancel.confirm.description"),
              confirmLabel: labels.t("jobs.cancel.action"),
              destructive: true,
            })
            if (confirmed) void cancel.submit({id: job.id})
          }}>
            {labels.t("jobs.cancel.action")}
          </Button>
        )}
      </div>
      {outcome !== undefined && <p role="status" className="text-sm">{outcome}</p>}
      {error !== undefined && <p role="alert" className="text-sm text-destructive">{error}</p>}
    </div>
  )
}
